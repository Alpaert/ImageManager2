using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;

namespace ImageManager.App.Views.Settings;

/// <summary>
/// Hosts folder pickers, settings dialogs, diagnostics popups, and wallpaper application for MainWindow.
/// </summary>
internal sealed class SettingsDialogCoordinator
{
    private readonly Window _owner;
    private readonly Func<MainWindowViewModel> _getVm;

    public SettingsDialogCoordinator(Window owner, Func<MainWindowViewModel> getVm)
    {
        _owner = owner;
        _getVm = getVm;
    }

    public async Task AddFolderWithPickerAsync()
    {
        var folders = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择要加入列表的图片文件夹",
            AllowMultiple = false
        });
        if (folders.Count > 0)
            await _getVm().AddFolderCommand.ExecuteAsync(folders[0].Path.LocalPath);
    }

    public async Task OpenFolderOrRelocateAsync(FolderTreeNode folder)
    {
        var vm = _getVm();
        if (vm.NeedsRelocation(folder))
        {
            var result = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"文件夹路径已变更，请定位到 \"{folder.DisplayName}\" 的新位置",
                AllowMultiple = false
            });
            if (result.Count > 0)
            {
                await vm.RelocateFolderAsync(folder.DbId, result[0].Path.LocalPath);
                await vm.SelectFolderAsync(folder);
            }
            else
            {
                vm.StatusText = $"文件夹路径已变更: {folder.Path}";
            }
            return;
        }
        await vm.SelectFolderAsync(folder);
    }

    public async Task SelectAndLoadFolderAsync()
    {
        var folders = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择图片文件夹",
            AllowMultiple = false
        });
        if (folders.Count > 0)
            await _getVm().LoadFolderAsync(folders[0].Path.LocalPath);
    }

    public async Task SelectAndDetectDuplicatesAsync()
    {
        AppLogger.Info("Menu.Tool.DetectDuplicates.Open");
        var folders = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择重复图片存放的目标文件夹",
            AllowMultiple = false
        });
        if (folders.Count == 0) return;

        var target = folders[0].Path.LocalPath;
        AppLogger.Info($"Menu.Tool.DetectDuplicates.Target path={target}");
        try
        {
            await _getVm().DetectDuplicatesCommand.ExecuteAsync(target);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Menu.Tool.DetectDuplicates.Error type={ex.GetType().FullName} message={ex.Message}");
            throw;
        }
    }

    public async Task ShowMainSizeSettingsAsync(Window? owner = null)
    {
        var vm = _getVm();
        var sizeVm = new SizeSettingViewModel(
            vm.AppSettings.StartupWidth > 0 ? vm.AppSettings.StartupWidth : _owner.Width,
            vm.AppSettings.StartupHeight > 0 ? vm.AppSettings.StartupHeight : _owner.Height,
            "设置主界面默认大小",
            (w, h) =>
            {
                vm.AppSettings.StartupWidth = w;
                vm.AppSettings.StartupHeight = h;
                _ = vm.SaveSettingsAsync();
            });
        await new SizeSettingWindow { DataContext = sizeVm }.ShowDialog(owner ?? _owner);
    }

    public async Task ShowPreviewSizeSettingsAsync(Window? owner = null)
    {
        var vm = _getVm();
        var sizeVm = new SizeSettingViewModel(
            vm.AppSettings.PreviewWidth > 0 ? vm.AppSettings.PreviewWidth : 800,
            vm.AppSettings.PreviewHeight > 0 ? vm.AppSettings.PreviewHeight : 600,
            "设置预览窗口默认大小",
            (w, h) =>
            {
                vm.AppSettings.PreviewWidth = w;
                vm.AppSettings.PreviewHeight = h;
                _ = vm.SaveSettingsAsync();
            });
        await new SizeSettingWindow { DataContext = sizeVm }.ShowDialog(owner ?? _owner);
    }

    public void ShowAiRecommend()
    {
        var win = new AiRecommendWindow { DataContext = _getVm().AiWorkspace.CreateAiRecommendViewModel() };
        win.Show(_owner);
    }

    public async Task ShowVectorIndexSettingsAsync(Window? owner = null)
    {
        var window = new VectorIndexWindow { DataContext = _getVm().AiWorkspace.CreateVectorIndexViewModel() };
        await window.ShowDialog(owner ?? _owner);
    }

    public void ApplyWallpaper()
    {
        var vm = _getVm();
        var path = vm.AppSettings.WallpaperPath;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            try
            {
                if (_owner.Background is ImageBrush { Source: IDisposable oldBitmap })
                    oldBitmap.Dispose();
                var brush = new ImageBrush(new Bitmap(path))
                {
                    Opacity = vm.AppSettings.WallpaperOpacity,
                    Stretch = vm.AppSettings.WallpaperStretch switch
                    {
                        "None" => Stretch.None,
                        "Fill" => Stretch.Fill,
                        "UniformToFill" => Stretch.UniformToFill,
                        _ => Stretch.Uniform
                    },
                    AlignmentX = vm.AppSettings.WallpaperAlignment switch
                    {
                        "TopLeft" or "BottomLeft" => AlignmentX.Left,
                        "TopRight" or "BottomRight" => AlignmentX.Right,
                        _ => AlignmentX.Center
                    },
                    AlignmentY = vm.AppSettings.WallpaperAlignment switch
                    {
                        "TopLeft" or "TopRight" => AlignmentY.Top,
                        "BottomLeft" or "BottomRight" => AlignmentY.Bottom,
                        _ => AlignmentY.Center
                    }
                };
                _owner.Background = brush;
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"应用壁纸失败: {path}, {ex.Message}");
            }
        }
        else
        {
            _owner.ClearValue(TemplatedControl.BackgroundProperty);
        }
        _ = vm.SaveSettingsAsync();
    }

    public async Task ShowArchivedFoldersAsync(Window? owner = null)
    {
        var vm = _getVm();
        var window = new ArchivedFoldersWindow { DataContext = new ArchivedFoldersViewModel(vm.FolderRepository) };
        await window.ShowDialog(owner ?? _owner);
        await vm.RefreshFolderTreeAsync();
    }

    public async Task ShowInfoDialogAsync(string message, Window? owner = null)
    {
        var dialog = new Window
        {
            Title = "诊断信息",
            Width = 500,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var btn = new Button
        {
            Content = "确定",
            Width = 80,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0)
        };
        btn.Click += (_, _) => dialog.Close();
        panel.Children.Add(btn);
        dialog.Content = panel;
        await dialog.ShowDialog(owner ?? _owner);
    }

    public async Task<bool> ShowConfirmDialogAsync(string message)
    {
        var tcs = new TaskCompletionSource<bool>();
        var dialog = new Window
        {
            Title = "确认",
            Width = 400,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var yesBtn = new Button { Content = "是", Width = 80, Margin = new Thickness(4) };
        var noBtn = new Button { Content = "否", Width = 80, Margin = new Thickness(4) };
        yesBtn.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
        noBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        btnPanel.Children.Add(yesBtn);
        btnPanel.Children.Add(noBtn);
        panel.Children.Add(btnPanel);
        dialog.Content = panel;

        await dialog.ShowDialog(_owner);
        return await tcs.Task;
    }

    public void CycleTagSuggestionCount()
    {
        var vm = _getVm();
        int current = vm.AppSettings.MaxTagSuggestionCount;
        if (current <= 0) current = 30;
        vm.AppSettings.MaxTagSuggestionCount = current >= 100 ? 10 : current + 10;
        _ = vm.SaveSettingsAsync();
    }

    public async Task ShowSettingsCenterAsync(SettingsCenterSection initialSection = SettingsCenterSection.Appearance)
    {
        var vm = _getVm();
        SettingsCenterWindow? win = null;

        var appearanceVm = new AppearanceSettingViewModel(
            vm.AppSettings.ThemeVariant,
            vm.DisplayMode,
            (theme, displayMode) =>
            {
                bool themeChanged = !string.Equals(vm.AppSettings.ThemeVariant, theme, StringComparison.OrdinalIgnoreCase);
                bool modeChanged = vm.DisplayMode != displayMode;
                if (themeChanged)
                {
                    vm.AppSettings.ThemeVariant = theme;
                    App.ApplyColors(!string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase));
                }
                if (modeChanged)
                    _ = ApplyAppearanceDisplayModeAsync(displayMode);
                else if (themeChanged)
                    _ = vm.SaveSettingsAsync();
            });

        var wallpaperVm = new WallpaperSettingViewModel(vm.AppSettings, ApplyWallpaper);

        var thumbVm = new ThumbnailSettingViewModel(vm.AppSettings, () =>
        {
            _ = vm.ApplyThumbnailSettingsAsync();
            _ = vm.ClearThumbnailCacheAsync();
        });

        var searchVm = new SearchSettingViewModel(
            vm.AppSettings.PerceptualSearchResultMode,
            vm.AppSettings.SimilaritySearchResultLimit,
            async (mode, resultLimit) =>
            {
                vm.AppSettings.PerceptualSearchResultMode = mode;
                vm.AppSettings.SimilaritySearchResultLimit = resultLimit;
                await vm.SaveSettingsAsync();
                await vm.RefreshRegionSearchSettingsAsync();
            });

        MemorySettingViewModel? aiStorageVm = null;
        aiStorageVm = new MemorySettingViewModel(
            App.GetConfiguredCacheDirectory(),
            vm.AppSettings.DeepSeekApiKey,
            vm.AppSettings.TagMode,
            vm.AppSettings.EnsembleMaxTagsPerImage,
            vm.AppSettings.EnsemblePixaiMinConfidence,
            vm.AppSettings.ArtistMatchThreshold,
            vm.AppSettings.EnableCharacterRecognition,
            vm.AppSettings.CharacterMatchThreshold,
            vm.AppSettings.CharacterMaxMatchesPerImage,
            vm.AppSettings.SingleModelMinConfidence,
            EstimateDirectoryUsage,
            async pathChanged =>
            {
                if (aiStorageVm == null) return false;
                try
                {
                    var selectedCachePath = aiStorageVm.CachePath;
                    var s = vm.AppSettings;
                    // Only persist tagging/runtime/cache settings; artist & character thresholds
                    // are exclusively owned by CustomLibraryManagerWindow to prevent stale overwrites.
                    s.DeepSeekApiKey = aiStorageVm.DeepSeekApiKey;
                    s.TagMode = aiStorageVm.TagMode;
                    s.EnsembleMaxTagsPerImage = aiStorageVm.EnsembleMaxTags;
                    s.EnsemblePixaiMinConfidence = aiStorageVm.PixaiMinConfidence;
                    s.SingleModelMinConfidence = aiStorageVm.SingleModelMinConfidence;
                    s.EnableKaloscopeAutoTagIntegration = aiStorageVm.EnableKaloscopeAutoTagIntegration;
                    s.KaloscopeBatchSize = aiStorageVm.KaloscopeBatchSize;
                    s.KaloscopeGpuMemLimitMb = aiStorageVm.KaloscopeGpuMemLimitMb;
                    s.KaloscopeAutoReleaseSessionOnIdle = aiStorageVm.KaloscopeAutoReleaseSessionOnIdle;
                    await vm.SaveSettingsAsync();

                    if (pathChanged)
                    {
                        App.RequestCacheDirectoryChange(selectedCachePath);
                        await ShowInfoDialogAsync(
                            "缓存位置已保存。缩略图、视频帧、临时文件和数据库将在重新启动后切换到新目录。", win);
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    await ShowInfoDialogAsync($"无法保存缓存与 AI 设置：{ex.Message}", win);
                    return false;
                }
            },
            vm.AppSettings.EnableKaloscopeAutoTagIntegration,
            vm.AppSettings.KaloscopeArtistSimilarityThreshold,
            vm.AppSettings.KaloscopeArtistMarginThreshold,
            vm.AppSettings.KaloscopeEnableBuiltInFallback,
            vm.AppSettings.KaloscopeBuiltInProbThreshold,
            vm.AppSettings.KaloscopeBatchSize,
            vm.AppSettings.KaloscopeGpuMemLimitMb,
            vm.AppSettings.KaloscopeAutoReleaseSessionOnIdle);

        var shortcutVm = new ShortcutSettingViewModel(
            vm.AppSettings.ShortcutBindings ?? new Dictionary<string, string>(),
            async bindings =>
            {
                vm.AppSettings.ShortcutBindings = bindings;
                await vm.SaveSettingsAsync();
            });

        var storageHealthVm = vm.AiWorkspace.CreateVectorStorageHealthViewModel(
            () => aiStorageVm.RefreshDiskUsageHintAsync());

        var centerVm = new SettingsCenterViewModel(
            appearanceVm,
            wallpaperVm,
            thumbVm,
            searchVm,
            aiStorageVm,
            shortcutVm,
            vm.AppSettings.StartupWidth,
            vm.AppSettings.StartupHeight,
            vm.AppSettings.PreviewWidth,
            vm.AppSettings.PreviewHeight,
            initialSection,
            storageHealthVm);

        win = new SettingsCenterWindow
        {
            DataContext = centerVm,
            AdjustMainSizeAsync = async owner =>
            {
                await ShowMainSizeSettingsAsync(owner);
                centerVm.UpdateWindowSizeSummary(
                    vm.AppSettings.StartupWidth, vm.AppSettings.StartupHeight,
                    vm.AppSettings.PreviewWidth, vm.AppSettings.PreviewHeight);
            },
            AdjustPreviewSizeAsync = async owner =>
            {
                await ShowPreviewSizeSettingsAsync(owner);
                centerVm.UpdateWindowSizeSummary(
                    vm.AppSettings.StartupWidth, vm.AppSettings.StartupHeight,
                    vm.AppSettings.PreviewWidth, vm.AppSettings.PreviewHeight);
            },
            OpenArtistLibraryAsync = owner => OpenCustomLibraryManagerAsync(LibraryBuildTarget.Artist, owner),
            OpenCharacterLibraryAsync = owner => OpenCustomLibraryManagerAsync(LibraryBuildTarget.Character, owner),
            OpenVectorIndexAsync = owner => ShowVectorIndexSettingsAsync(owner),
            OpenArchivedFoldersAsync = owner => ShowArchivedFoldersAsync(owner)
        };

        await win.ShowDialog(_owner);
    }

    private async Task ApplyAppearanceDisplayModeAsync(ImageDisplayMode displayMode)
    {
        var vm = _getVm();
        await vm.TrySetDisplayModeAsync(displayMode);
        vm.AppSettings.ImageDisplayMode = vm.DisplayMode.ToString();
        await vm.SaveSettingsAsync();
    }

    private static long EstimateDirectoryUsage(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return 0;

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*.jpg", SearchOption.AllDirectories))
            {
                try { total = checked(total + new FileInfo(file).Length); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return total;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public async Task OpenCustomLibraryManagerAsync(LibraryBuildTarget initialTab, Window? owner = null)
    {
        var mainVm = _getVm();
        var vm = mainVm.AiWorkspace.CreateCustomLibraryManagerViewModel(
            mainVm.AppSettings,
            mainVm.SaveSettingsAsync,
            (target, ct) => target == LibraryBuildTarget.Artist
                ? mainVm.BackgroundTasks.RunArtistMatchAsync(null, ArtistMatchComputeMode.RematchCachedOnly, recursive: true, ct)
                : mainVm.BackgroundTasks.RunCharacterMatchAsync(null, ct),
            mainVm.RenameTagAsync,
            mainVm.JumpToTagSearchAsync,
            () => mainVm.RefreshTagsAfterExternalWriteAsync(Array.Empty<string>()),
            initialTab);
        await new CustomLibraryManagerWindow { DataContext = vm }.ShowDialog(owner ?? _owner);
    }

    public async Task ShowTagManageAsync()
    {
        var vm = _getVm();
        await vm.RefreshTagCountsAsync(forceRefresh: true);
        var tagVm = new TagManageViewModel(
            vm.GetAllTagCounts(),
            onRename: (oldName, newName) => vm.RenameTagAsync(oldName, newName),
            onMerge: (oldName, newName) => vm.MergeTagsAsync(oldName, newName),
            onDelete: async tagName => await vm.DeleteTagFromAllImagesAsync(tagName));
        await new TagManageWindow { DataContext = tagVm }.ShowDialog(_owner);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    public async Task ShowHelpAsync()
    {
        await new HelpWindow().ShowDialog(_owner);
    }
}
