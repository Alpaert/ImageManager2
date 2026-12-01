using Avalonia;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class SettingsCenterViewModelTests
{
    private static (
        SettingsCenterViewModel Center,
        AppSettings Settings,
        SaveCounters Counters) CreateFixture(SettingsCenterSection initialSection = SettingsCenterSection.Appearance)
    {
        var settings = new AppSettings
        {
            ThemeVariant = "Dark",
            WaterfallMode = "Horizontal",
            ThumbnailCornerRadius = 6,
            ThumbnailNoTextKeepPadding = false,
            ShowThumbnailFileName = false,
            ShowThumbnailTags = false,
            ShowThumbnailOrientation = false,
            ShowThumbnailPersonalRating = false,
            SimilaritySearchResultLimit = 50,
            PerceptualSearchResultMode = PerceptualSearchResultMode.Ranked
        };
        var counters = new SaveCounters();

        var appearance = new AppearanceSettingViewModel(
            settings.ThemeVariant,
            ImageDisplayMode.Paged,
            (theme, mode) =>
            {
                counters.AppearanceSaves++;
                settings.ThemeVariant = theme;
                settings.ImageDisplayMode = mode.ToString();
            });
        var wallpaper = new WallpaperSettingViewModel(settings, () => counters.WallpaperSaves++);
        var thumbnail = new ThumbnailSettingViewModel(settings, () => counters.ThumbnailSaves++);
        var search = new SearchSettingViewModel(
            settings.PerceptualSearchResultMode,
            settings.SimilaritySearchResultLimit,
            (mode, limit) =>
            {
                counters.SearchSaves++;
                settings.PerceptualSearchResultMode = mode;
                settings.SimilaritySearchResultLimit = limit;
                return Task.CompletedTask;
            });
        var aiStorage = new MemorySettingViewModel(
            @"C:\cache",
            "old-key",
            1, 75, 0.30, 0.35, true, 0.35, 1, 0.15,
            _ => 2048L * 1024L,
            _ =>
            {
                counters.AiStorageSaves++;
                return Task.FromResult(true);
            });
        var shortcuts = new ShortcutSettingViewModel(
            new Dictionary<string, string>(),
            _ =>
            {
                counters.ShortcutSaves++;
                return Task.CompletedTask;
            });

        var center = new SettingsCenterViewModel(
            appearance, wallpaper, thumbnail, search, aiStorage, shortcuts,
            startupWidth: 0, startupHeight: 0, previewWidth: 813, previewHeight: 1168,
            initialSection: initialSection);

        return (center, settings, counters);
    }

    [Fact]
    public void Sections_ExposeSevenCategoriesAndCancelShortcutRecordingOnSwitch()
    {
        var (center, _, _) = CreateFixture(SettingsCenterSection.Shortcuts);
        using (center)
        {
            Assert.Equal(7, center.Sections.Count);
            Assert.True(center.IsShortcutsSection);

            var shortcut = center.Shortcuts.Shortcuts[0];
            center.Shortcuts.StartRecordingCommand.Execute(shortcut);
            Assert.True(shortcut.IsRecording);
            Assert.False(center.HasUnsavedChanges);

            center.SelectSection(SettingsCenterSection.Ai);
            Assert.True(center.IsAiSection);
            Assert.False(center.IsShortcutsSection);
            Assert.False(shortcut.IsRecording);
        }
    }

    [Fact]
    public async Task SaveAsync_OnlyInvokesDirtySectionsAndIgnoresTransientHints()
    {
        var (center, settings, counters) = CreateFixture();
        using (center)
        {
            await center.AiAndStorage.RefreshDiskUsageHintAsync();
            Assert.False(center.HasUnsavedChanges);

            center.Search.ResultLimit = 180;
            Assert.True(center.HasUnsavedChanges);
            Assert.True(center.HasSearchChanges);
            Assert.False(center.HasThumbnailChanges);
            Assert.False(center.HasWallpaperChanges);
            Assert.False(center.HasAppearanceChanges);
            Assert.False(center.HasAiAndStorageChanges);
            Assert.False(center.HasShortcutsChanges);

            var saved = await center.SaveAsync();
            Assert.True(saved);
            Assert.False(center.HasUnsavedChanges);
            Assert.Equal(180, settings.SimilaritySearchResultLimit);
            Assert.Equal(1, counters.SearchSaves);
            Assert.Equal(0, counters.AppearanceSaves);
            Assert.Equal(0, counters.WallpaperSaves);
            Assert.Equal(0, counters.ThumbnailSaves);
            Assert.Equal(0, counters.AiStorageSaves);
            Assert.Equal(0, counters.ShortcutSaves);
        }
    }

    [Fact]
    public void LivePreviewAndWindowSizeSummary_UpdateReactively()
    {
        var (center, _, _) = CreateFixture(SettingsCenterSection.Gallery);
        using (center)
        {
            Assert.False(center.IsGridLayoutMode);
            Assert.True(center.IsPagedMode);
            Assert.False(center.PreviewShowAnyText);
            Assert.Equal(new CornerRadius(6), center.PreviewOuterCornerRadius);
            Assert.Equal(new CornerRadius(6), center.PreviewInnerCornerRadius);
            Assert.Equal(new Thickness(0), center.PreviewPadding);

            center.Thumbnail.WaterfallModeIndex = 0;
            center.Thumbnail.KeepPadding = true;
            center.Thumbnail.ShowFileName = true;
            center.Appearance.IsContinuousDisplayMode = true;

            Assert.True(center.IsGridLayoutMode);
            Assert.False(center.IsPagedMode);
            Assert.True(center.PreviewShowAnyText);
            Assert.Equal(new CornerRadius(3), center.PreviewInnerCornerRadius);
            Assert.Equal(new Thickness(4), center.PreviewPadding);

            Assert.Contains("自动", center.MainWindowSizeText);
            Assert.Contains("813 × 1168", center.PreviewWindowSizeText);

            center.UpdateWindowSizeSummary(1440, 900, 960, 720);
            Assert.Contains("1440 × 900", center.MainWindowSizeText);
            Assert.Contains("960 × 720", center.PreviewWindowSizeText);
        }
    }

    [Fact]
    public void WallpaperSettingViewModel_ClampsOutOfRangeIndicesSafely()
    {
        var settings = new AppSettings();
        var applied = false;
        var vm = new WallpaperSettingViewModel(settings, () => applied = true)
        {
            StretchIndex = 99,
            AlignmentIndex = 99
        };

        vm.SaveCommand.Execute(null);

        Assert.True(applied);
        Assert.Equal("None", settings.WallpaperStretch);
        Assert.Equal("BottomRight", settings.WallpaperAlignment);
    }

    [Fact]
    public void ShortcutItem_NotifiesIsModifiedWhenKeyGestureChanges()
    {
        var (center, _, _) = CreateFixture(SettingsCenterSection.Shortcuts);
        using (center)
        {
            var item = center.Shortcuts.Shortcuts[0];
            var changed = new List<string>();
            item.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changed.Add(e.PropertyName); };

            center.Shortcuts.StartRecordingCommand.Execute(item);
            center.Shortcuts.RecordKey("Ctrl+E");

            Assert.True(item.IsModified);
            Assert.Contains(nameof(ShortcutItem.IsModified), changed);
            Assert.True(center.HasShortcutsChanges);
        }
    }

    [Fact]
    public async Task WallpaperMode_BidirectionallySyncsThemeModeAndWallpaperTone()
    {
        var settings = new AppSettings
        {
            ThemeVariant = "Light", // 旧保存为浅色，但壁纸当前实际是深色透叠
            WallpaperPath = @"C:\wallpapers\night.png",
            WallpaperToneMode = nameof(WallpaperToneMode.Dark)
        };
        var counters = new SaveCounters();
        var liveTones = new List<WallpaperToneMode>();

        var appearance = new AppearanceSettingViewModel(
            settings.ThemeVariant,
            ImageDisplayMode.Paged,
            (theme, mode) =>
            {
                counters.AppearanceSaves++;
                settings.ThemeVariant = theme;
                settings.ImageDisplayMode = mode.ToString();
            });
        var wallpaper = new WallpaperSettingViewModel(
            settings,
            onApply: () => counters.WallpaperSaves++,
            onLivePreview: (cfg, _, _) => liveTones.Add(cfg.ToneMode));
        var thumbnail = new ThumbnailSettingViewModel(settings, () => counters.ThumbnailSaves++);
        var search = new SearchSettingViewModel(
            settings.PerceptualSearchResultMode,
            settings.SimilaritySearchResultLimit,
            (_, _) => Task.CompletedTask);
        var aiStorage = new MemorySettingViewModel(
            @"C:\cache", string.Empty, 1, 75, 0.30, 0.35, true, 0.35, 1, 0.15,
            _ => 0L, _ => Task.FromResult(true));
        var shortcuts = new ShortcutSettingViewModel(new Dictionary<string, string>(), _ => Task.CompletedTask);

        using var center = new SettingsCenterViewModel(
            appearance, wallpaper, thumbnail, search, aiStorage, shortcuts,
            startupWidth: 0, startupHeight: 0, previewWidth: 800, previewHeight: 600,
            initialSection: SettingsCenterSection.Appearance,
            activeWallpaperIsLightTone: false);

        // 打开时自动无脏对齐顶部单选框到当前壁纸实际明暗（深色）
        Assert.True(center.IsDarkTheme);
        Assert.False(center.IsLightTheme);
        Assert.False(center.HasUnsavedChanges);

        // 1) 点顶部「浅色模式」→ 自动联动壁纸切为「浅色透叠」并触发实时预览
        center.IsLightTheme = true;
        Assert.Equal(WallpaperToneMode.Light, center.Wallpaper.CurrentToneMode);
        Assert.True(center.Wallpaper.IsLightTone);
        Assert.True(center.HasAppearanceChanges);
        Assert.True(center.HasWallpaperChanges);
        Assert.Contains(WallpaperToneMode.Light, liveTones);

        // 2) 点下方「深色透叠」→ 自动反向联动顶部切回「深色模式」
        center.Wallpaper.SelectToneModeCommand.Execute("1");
        Assert.True(center.IsDarkTheme);
        Assert.False(center.IsLightTheme);
        Assert.Equal(WallpaperToneMode.Dark, center.Wallpaper.CurrentToneMode);

        // 3) 再切「浅色模式」并保存 → 两个配置同时落盘一致
        center.IsLightTheme = true;
        var saved = await center.SaveAsync();
        Assert.True(saved);
        Assert.Equal("Light", settings.ThemeVariant);
        Assert.Equal(nameof(WallpaperToneMode.Light), settings.WallpaperToneMode);
        Assert.Equal(1, counters.AppearanceSaves);
        Assert.Equal(1, counters.WallpaperSaves);
    }

    private sealed class SaveCounters
    {
        public int AppearanceSaves { get; set; }
        public int WallpaperSaves { get; set; }
        public int ThumbnailSaves { get; set; }
        public int SearchSaves { get; set; }
        public int AiStorageSaves { get; set; }
        public int ShortcutSaves { get; set; }
    }
}
