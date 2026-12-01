using System.ComponentModel;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Converters;
using ImageManager.App.Services;
using ImageManager.Core.Models;

namespace ImageManager.App.ViewModels;

public enum SettingsCenterSection
{
    Appearance,
    Gallery,
    Window,
    Search,
    Ai,
    Storage,
    Shortcuts
}

public sealed partial class SettingsCenterNavItem : ObservableObject
{
    public SettingsCenterSection Section { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string Glyph { get; init; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndicatorOpacity))]
    private bool _isSelected;

    public double IndicatorOpacity => IsSelected ? 1.0 : 0.0;
}

/// <summary>
/// Unified Settings Center ViewModel composing the existing per-feature settings
/// ViewModels with per-section dirty tracking, live thumbnail card preview, and
/// deduplicated AI settings orchestration.
/// </summary>
public sealed partial class SettingsCenterViewModel : ViewModelBase, IDisposable
{
    public AppearanceSettingViewModel Appearance { get; }
    public WallpaperSettingViewModel Wallpaper { get; }
    public ThumbnailSettingViewModel Thumbnail { get; }
    public SearchSettingViewModel Search { get; }
    public MemorySettingViewModel AiAndStorage { get; }
    public ShortcutSettingViewModel Shortcuts { get; }
    public VectorStorageHealthViewModel? VectorStorageHealth { get; }
    public bool HasVectorStorageHealth => VectorStorageHealth is not null;

    public IReadOnlyList<SettingsCenterNavItem> Sections { get; }

    [ObservableProperty] private SettingsCenterSection _selectedSection;
    [ObservableProperty] private string _currentSectionTitle = string.Empty;
    [ObservableProperty] private string _currentSectionSubtitle = string.Empty;
    [ObservableProperty] private bool _hasUnsavedChanges;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private bool _showApiKey;
    [ObservableProperty] private string _mainWindowSizeText = string.Empty;
    [ObservableProperty] private string _previewWindowSizeText = string.Empty;

    private bool _appearanceDirty;
    private bool _wallpaperDirty;
    private bool _thumbnailDirty;
    private bool _searchDirty;
    private bool _aiAndStorageDirty;
    private bool _shortcutsDirty;
    private bool _syncingThemeTone;
    private bool _disposed;

    public SettingsCenterViewModel(
        AppearanceSettingViewModel appearance,
        WallpaperSettingViewModel wallpaper,
        ThumbnailSettingViewModel thumbnail,
        SearchSettingViewModel search,
        MemorySettingViewModel aiAndStorage,
        ShortcutSettingViewModel shortcuts,
        double startupWidth,
        double startupHeight,
        double previewWidth,
        double previewHeight,
        SettingsCenterSection initialSection = SettingsCenterSection.Appearance,
        VectorStorageHealthViewModel? vectorStorageHealth = null,
        bool? activeWallpaperIsLightTone = null)
    {
        Appearance = appearance;
        Wallpaper = wallpaper;
        Thumbnail = thumbnail;
        Search = search;
        AiAndStorage = aiAndStorage;
        Shortcuts = shortcuts;
        VectorStorageHealth = vectorStorageHealth;

        Sections =
        [
            new SettingsCenterNavItem { Section = SettingsCenterSection.Appearance, Title = "外观与主题", Subtitle = "控制界面深浅主题与主画廊背景壁纸", Glyph = "\uE790" },
            new SettingsCenterNavItem { Section = SettingsCenterSection.Gallery, Title = "浏览与缩略图", Subtitle = "统一管理分页/连续模式、瀑布流排版、卡片信息与样式", Glyph = "\uE8B9" },
            new SettingsCenterNavItem { Section = SettingsCenterSection.Window, Title = "窗口与预览", Subtitle = "配置悬停预览尺寸以及主窗口/预览窗口默认大小", Glyph = "\uE737" },
            new SettingsCenterNavItem { Section = SettingsCenterSection.Search, Title = "搜索", Subtitle = "配置感知搜索展示模式与搜索结果数量上限", Glyph = "\uE721" },
            new SettingsCenterNavItem { Section = SettingsCenterSection.Ai, Title = "AI 与打标", Subtitle = "管理自动打标流水线、Kaloscope 性能显存参数与 DeepSeek 接口", Glyph = "\uE945" },
            new SettingsCenterNavItem { Section = SettingsCenterSection.Storage, Title = "存储与缓存", Subtitle = "管理磁盘缓存目录与图库数据维护快捷入口", Glyph = "\uE74E" },
            new SettingsCenterNavItem { Section = SettingsCenterSection.Shortcuts, Title = "快捷键", Subtitle = "自定义全局与编辑快捷键绑定", Glyph = "\uE765" }
        ];

        // 打开设置中心时若已启用壁纸，先无脏同步顶部深/浅单选框与壁纸当前透叠明暗一致
        if (Wallpaper.HasWallpaper)
        {
            var fallbackLight = activeWallpaperIsLightTone ?? (Appearance.ThemeIndex == 1);
            var effectiveLight = Wallpaper.ResolveEffectiveIsLightTone(fallbackLight);
            Appearance.ThemeIndex = effectiveLight ? 1 : 0;
        }

        UpdateWindowSizeSummary(startupWidth, startupHeight, previewWidth, previewHeight);
        SubscribeChildChanges();
        SelectSection(initialSection);
    }

    public bool IsAppearanceSection => SelectedSection == SettingsCenterSection.Appearance;
    public bool IsGallerySection => SelectedSection == SettingsCenterSection.Gallery;
    public bool IsWindowSection => SelectedSection == SettingsCenterSection.Window;
    public bool IsSearchSection => SelectedSection == SettingsCenterSection.Search;
    public bool IsAiSection => SelectedSection == SettingsCenterSection.Ai;
    public bool IsStorageSection => SelectedSection == SettingsCenterSection.Storage;
    public bool IsShortcutsSection => SelectedSection == SettingsCenterSection.Shortcuts;

    public bool IsDarkTheme
    {
        get => Appearance.ThemeIndex == 0;
        set
        {
            if (value && Appearance.ThemeIndex != 0)
                Appearance.ThemeIndex = 0;
        }
    }

    public bool IsLightTheme
    {
        get => Appearance.ThemeIndex == 1;
        set
        {
            if (value && Appearance.ThemeIndex != 1)
                Appearance.ThemeIndex = 1;
        }
    }

    public bool IsPagedMode => Appearance.IsPagedDisplayMode;
    public bool IsGridLayoutMode => Thumbnail.WaterfallModeIndex == 0;
    public char ApiKeyPasswordChar => ShowApiKey ? '\0' : '*';
    public string ToggleApiKeyLabel => ShowApiKey ? "隐藏" : "显示";

    // Live miniature card preview properties for the Gallery section
    public bool PreviewShowAnyText => Thumbnail.ShowFileName || Thumbnail.ShowTags || Thumbnail.ShowOrientation;
    public Thickness PreviewPadding => Thumbnail.KeepPadding ? new Thickness(4) : new Thickness(0);
    public Thickness PreviewBorderThickness => Thumbnail.KeepPadding ? new Thickness(1) : new Thickness(0);
    public CornerRadius PreviewOuterCornerRadius => new(ResolvePreviewCornerRadius());
    public CornerRadius PreviewInnerCornerRadius => new(Math.Max(0, ResolvePreviewCornerRadius() - (Thumbnail.KeepPadding ? 3 : 0)));
    public IBrush PreviewBorderBrush => HexToBrushConverter.GetBrush(Thumbnail.BorderColor) ?? Brushes.Gray;
    public IBrush PreviewBackgroundBrush => Thumbnail.KeepPadding
        ? (HexToBrushConverter.GetBrush(Thumbnail.BackgroundColor) ?? Brushes.Transparent)
        : Brushes.Transparent;
    public double PreviewOpacity => double.TryParse(Thumbnail.OpacityText, out var op) ? Math.Clamp(op, 0.1, 1.0) : 1.0;

    internal bool HasAppearanceChanges => _appearanceDirty;
    internal bool HasWallpaperChanges => _wallpaperDirty;
    internal bool HasThumbnailChanges => _thumbnailDirty;
    internal bool HasSearchChanges => _searchDirty;
    internal bool HasAiAndStorageChanges => _aiAndStorageDirty;
    internal bool HasShortcutsChanges => _shortcutsDirty;

    public void UpdateWindowSizeSummary(double startupWidth, double startupHeight, double previewWidth, double previewHeight)
    {
        MainWindowSizeText = startupWidth > 0 && startupHeight > 0
            ? $"当前：{startupWidth:F0} × {startupHeight:F0} px"
            : "当前：自动（跟随上次关闭窗口尺寸）";
        PreviewWindowSizeText = previewWidth > 0 && previewHeight > 0
            ? $"当前：{previewWidth:F0} × {previewHeight:F0} px"
            : "当前：800 × 600 px（默认）";
    }

    [RelayCommand]
    public void SelectSection(SettingsCenterSection section)
    {
        if (SelectedSection != section)
            CancelShortcutRecording();

        SelectedSection = section;
        foreach (var item in Sections)
        {
            item.IsSelected = item.Section == section;
            if (item.IsSelected)
            {
                CurrentSectionTitle = item.Title;
                CurrentSectionSubtitle = item.Subtitle;
            }
        }
        NotifySectionFlags();
    }

    [RelayCommand]
    private void ToggleShowApiKey()
    {
        ShowApiKey = !ShowApiKey;
        OnPropertyChanged(nameof(ApiKeyPasswordChar));
        OnPropertyChanged(nameof(ToggleApiKeyLabel));
    }

    public void CancelShortcutRecording()
    {
        foreach (var shortcut in Shortcuts.Shortcuts)
            shortcut.IsRecording = false;
    }

    public async Task<bool> SaveAsync()
    {
        if (IsSaving)
            return false;

        IsSaving = true;
        try
        {
            CancelShortcutRecording();

            if (_appearanceDirty)
                Appearance.SaveCommand.Execute(null);

            if (_wallpaperDirty)
                await Wallpaper.SaveAndBakeAsync();

            if (_thumbnailDirty)
                Thumbnail.SaveCommand.Execute(null);

            if (_searchDirty)
                await Search.SaveCommand.ExecuteAsync(null);

            if (_aiAndStorageDirty)
            {
                var ok = await AiAndStorage.SaveSettingsAsync();
                if (!ok)
                    return false;
            }

            if (_shortcutsDirty)
                await Shortcuts.SaveCommand.ExecuteAsync(null);

            ClearDirtyFlags();
            return true;
        }
        finally
        {
            IsSaving = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Appearance.PropertyChanged -= OnAppearancePropertyChanged;
        Wallpaper.PropertyChanged -= OnWallpaperPropertyChanged;
        Wallpaper.Dispose();
        Thumbnail.PropertyChanged -= OnThumbnailPropertyChanged;
        Search.PropertyChanged -= OnSearchPropertyChanged;
        AiAndStorage.PropertyChanged -= OnAiAndStoragePropertyChanged;
        foreach (var item in Shortcuts.Shortcuts)
            item.PropertyChanged -= OnShortcutItemPropertyChanged;
    }

    private double ResolvePreviewCornerRadius()
    {
        if (!Thumbnail.EnableCornerRadius)
            return 0;
        return double.TryParse(Thumbnail.CornerRadiusText, out var radius) ? Math.Clamp(radius, 0, 24) : 0;
    }

    private void SubscribeChildChanges()
    {
        Appearance.PropertyChanged += OnAppearancePropertyChanged;
        Wallpaper.PropertyChanged += OnWallpaperPropertyChanged;
        Thumbnail.PropertyChanged += OnThumbnailPropertyChanged;
        Search.PropertyChanged += OnSearchPropertyChanged;
        AiAndStorage.PropertyChanged += OnAiAndStoragePropertyChanged;
        foreach (var item in Shortcuts.Shortcuts)
            item.PropertyChanged += OnShortcutItemPropertyChanged;
    }

    private void OnAppearancePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppearanceSettingViewModel.ThemeIndex))
        {
            OnPropertyChanged(nameof(IsDarkTheme));
            OnPropertyChanged(nameof(IsLightTheme));

            if (!_syncingThemeTone)
            {
                _appearanceDirty = true;
                if (Wallpaper.HasWallpaper)
                {
                    var targetTone = Appearance.ThemeIndex == 1
                        ? (int)WallpaperToneMode.Light
                        : (int)WallpaperToneMode.Dark;
                    if (Wallpaper.ToneModeIndex != targetTone)
                    {
                        _syncingThemeTone = true;
                        try
                        {
                            Wallpaper.ToneModeIndex = targetTone;
                            _wallpaperDirty = true;
                        }
                        finally
                        {
                            _syncingThemeTone = false;
                        }
                    }
                }
                UpdateDirtyState();
            }
        }
        else if (e.PropertyName is nameof(AppearanceSettingViewModel.DisplayMode)
                 or nameof(AppearanceSettingViewModel.IsPagedDisplayMode)
                 or nameof(AppearanceSettingViewModel.IsContinuousDisplayMode))
        {
            _appearanceDirty = true;
            OnPropertyChanged(nameof(IsPagedMode));
            UpdateDirtyState();
        }
    }

    private void OnWallpaperPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WallpaperSettingViewModel.LastAnalysis))
        {
            SyncAppearanceThemeFromWallpaper(markDirty: !Wallpaper.IsInitializing);
            return;
        }

        if (Wallpaper.IsInitializing)
            return;
        if (e.PropertyName is not (
            nameof(WallpaperSettingViewModel.WallpaperPath)
            or nameof(WallpaperSettingViewModel.Zoom)
            or nameof(WallpaperSettingViewModel.OffsetXPercent)
            or nameof(WallpaperSettingViewModel.OffsetYPercent)
            or nameof(WallpaperSettingViewModel.Opacity)
            or nameof(WallpaperSettingViewModel.VisibilityPercent)
            or nameof(WallpaperSettingViewModel.BlurRadius)
            or nameof(WallpaperSettingViewModel.FollowAccent)
            or nameof(WallpaperSettingViewModel.SelectedAccentHex)
            or nameof(WallpaperSettingViewModel.ToneModeIndex)
            or nameof(WallpaperSettingViewModel.StretchIndex)
            or nameof(WallpaperSettingViewModel.AlignmentIndex)))
            return;

        _wallpaperDirty = true;
        if (e.PropertyName == nameof(WallpaperSettingViewModel.ToneModeIndex))
            SyncAppearanceThemeFromWallpaper(markDirty: true);
        UpdateDirtyState();
    }

    private void SyncAppearanceThemeFromWallpaper(bool markDirty)
    {
        if (_syncingThemeTone || !Wallpaper.HasWallpaper)
            return;

        var fallbackLight = ThemeSkinManager.ActivePalette is { HasWallpaperSkin: true } active
            ? active.IsLightTone
            : Appearance.ThemeIndex == 1;
        var effectiveLight = Wallpaper.ResolveEffectiveIsLightTone(fallbackLight);
        var targetThemeIndex = effectiveLight ? 1 : 0;
        if (Appearance.ThemeIndex == targetThemeIndex)
            return;

        _syncingThemeTone = true;
        try
        {
            Appearance.ThemeIndex = targetThemeIndex;
            if (markDirty)
                _appearanceDirty = true;
            OnPropertyChanged(nameof(IsDarkTheme));
            OnPropertyChanged(nameof(IsLightTheme));
            UpdateDirtyState();
        }
        finally
        {
            _syncingThemeTone = false;
        }
    }

    private void OnThumbnailPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _thumbnailDirty = true;
        UpdateDirtyState();
        if (e.PropertyName == nameof(ThumbnailSettingViewModel.WaterfallModeIndex))
            OnPropertyChanged(nameof(IsGridLayoutMode));
        NotifyThumbnailPreviewProperties();
    }

    private void OnSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _searchDirty = true;
        UpdateDirtyState();
    }

    private void OnAiAndStoragePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MemorySettingViewModel.DiskUsageHint)
            or nameof(MemorySettingViewModel.IsSaving)
            or nameof(MemorySettingViewModel.TagModeHint))
            return;
        _aiAndStorageDirty = true;
        UpdateDirtyState();
    }

    private void OnShortcutItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShortcutItem.KeyGesture))
            return;
        _shortcutsDirty = true;
        UpdateDirtyState();
    }

    private void NotifyThumbnailPreviewProperties()
    {
        OnPropertyChanged(nameof(PreviewShowAnyText));
        OnPropertyChanged(nameof(PreviewPadding));
        OnPropertyChanged(nameof(PreviewBorderThickness));
        OnPropertyChanged(nameof(PreviewOuterCornerRadius));
        OnPropertyChanged(nameof(PreviewInnerCornerRadius));
        OnPropertyChanged(nameof(PreviewBorderBrush));
        OnPropertyChanged(nameof(PreviewBackgroundBrush));
        OnPropertyChanged(nameof(PreviewOpacity));
    }

    private void NotifySectionFlags()
    {
        OnPropertyChanged(nameof(IsAppearanceSection));
        OnPropertyChanged(nameof(IsGallerySection));
        OnPropertyChanged(nameof(IsWindowSection));
        OnPropertyChanged(nameof(IsSearchSection));
        OnPropertyChanged(nameof(IsAiSection));
        OnPropertyChanged(nameof(IsStorageSection));
        OnPropertyChanged(nameof(IsShortcutsSection));
    }

    private void UpdateDirtyState()
    {
        HasUnsavedChanges = _appearanceDirty || _wallpaperDirty || _thumbnailDirty ||
                            _searchDirty || _aiAndStorageDirty || _shortcutsDirty;
    }

    private void ClearDirtyFlags()
    {
        _appearanceDirty = false;
        _wallpaperDirty = false;
        _thumbnailDirty = false;
        _searchDirty = false;
        _aiAndStorageDirty = false;
        _shortcutsDirty = false;
        UpdateDirtyState();
    }
}
