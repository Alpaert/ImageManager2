using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Views.Settings;

/// <summary>
/// Hosts folder pickers, settings dialogs, diagnostics popups, and wallpaper application for MainWindow.
/// </summary>
internal sealed class SettingsDialogCoordinator
{
    private readonly Window _owner;
    private readonly Func<MainWindowViewModel> _getVm;
    private CancellationTokenSource? _wallpaperApplyCts;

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
        AppLogger.Info("Menu.Tool.DuplicateWorkbench.Open");
        var vm = _getVm();
        var dupVm = vm.AiWorkspace.CreateDuplicateReviewViewModel(
            vm.AppSettings,
            vm.SaveSettingsAsync,
            vm.CurrentLocation,
            vm.SelectedFolderNode?.DisplayName,
            async disposalResult =>
            {
                vm.InvalidatePageCache();
                if (disposalResult.KeptPathsWithMergedMetadata.Count > 0 || disposalResult.DisposedCount > 0)
                    await vm.RefreshTagsAfterExternalWriteAsync(disposalResult.KeptPathsWithMergedMetadata, refreshCounts: true);

                if (vm.IsVirtualLocation)
                    await vm.RefreshFolderTreeAsync();
                else if (!string.IsNullOrWhiteSpace(vm.CurrentFolder))
                    await vm.LoadFolderAsync(vm.CurrentFolder, preserveCoverSelection: true);

                vm.StatusText = $"查重清理完成：已处置 {disposalResult.DisposedCount} 张副本";
            });

        var window = new DuplicateReviewWindow { DataContext = dupVm };
        await window.ShowDialog(_owner);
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
        // 从 UI 线程启动，确保 _getVm() 与后续控件更新都在主线程上下文执行
        _ = RunApplyWallpaperOnUiAsync();
    }

    public void FinalizeStartupWallpaper(StartupWallpaperHandoff? handoff)
    {
        if (handoff is { AppliedBeforeShow: true, NeedsDeferredFinalize: false })
            return;

        _ = RunFinalizeStartupWallpaperOnUiAsync(handoff);
    }

    private async Task RunApplyWallpaperOnUiAsync()
    {
        try
        {
            await ApplyWallpaperAsync(saveSettings: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error($"[WallpaperSkin] ApplyWallpaper 执行异常: {ex}");
        }
    }

    private async Task RunFinalizeStartupWallpaperOnUiAsync(StartupWallpaperHandoff? handoff)
    {
        try
        {
            var initialApplyCts = _wallpaperApplyCts;
            if (handoff?.PendingPreloadTask is { } pendingTask)
            {
                var preloaded = await pendingTask;
                if (!ReferenceEquals(_wallpaperApplyCts, initialApplyCts))
                {
                    preloaded?.Dispose();
                    return;
                }

                if (preloaded is not null)
                {
                    StartupWallpaperPreloader.TryApplyPendingResult(_owner, preloaded);
                    if (!preloaded.NeedsDeferredFinalize && ThemeSkinManager.HasOwnedBackdropBitmap)
                        return;
                }
            }

            if (!ReferenceEquals(_wallpaperApplyCts, initialApplyCts))
                return;

            await ApplyWallpaperAsync(saveSettings: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error($"[WallpaperSkin] FinalizeStartupWallpaper 执行异常: {ex}");
        }
    }

    public async Task ApplyWallpaperAsync(
        bool saveSettings = true,
        WallpaperAnalysisResult? cachedAnalysis = null,
        byte[]? cachedDisplayBytes = null)
    {
        _wallpaperApplyCts?.Cancel();
        _wallpaperApplyCts?.Dispose();
        var cts = new CancellationTokenSource();
        _wallpaperApplyCts = cts;
        var ct = cts.Token;

        var vm = _getVm();
        var settings = vm.AppSettings;
        var cfg = WallpaperSkinConfig.FromSettings(settings);
        var isBaseDark = !string.Equals(settings.ThemeVariant, "Light", StringComparison.OrdinalIgnoreCase);

        // 清理历史版本遗留在 Window.Background 上的旧 ImageBrush
        if (_owner.Background is ImageBrush { Source: IDisposable legacyBitmap })
        {
            legacyBitmap.Dispose();
            _owner.ClearValue(TemplatedControl.BackgroundProperty);
        }

        if (!cfg.HasWallpaper || !File.Exists(cfg.SourcePath))
        {
            ThemeSkinManager.ClearWallpaperSkin(_owner, isBaseDark);
            if (saveSettings)
                await vm.SaveSettingsAsync();
            return;
        }

        try
        {
            var skinService = ThemeSkinManager.SkinService;
            var needsSave = saveSettings;

            WallpaperAnalysisResult? analysis = cachedAnalysis;
            if (analysis is null && skinService is not null && StartupWallpaperPreloader.NeedsPaletteAnalysis(cfg))
                analysis = await skinService.AnalyzeImageAsync(cfg.SourcePath, cfg.ToneMode, ct);

            if (ct.IsCancellationRequested)
                return;

            byte[]? displayBytes = null;
            string? renderImagePath = cfg.SourcePath;

            if (cfg.BlurRadius > 0.1)
            {
                var bakedPath = settings.WallpaperBakedPath;
                var isLegacyBlurCache = StartupWallpaperPreloader.IsLegacyBlurCachePath(bakedPath);

                if ((string.IsNullOrWhiteSpace(bakedPath) || !File.Exists(bakedPath) || isLegacyBlurCache) && skinService is not null)
                {
                    var (refW, refH) = GetMainViewportSize();
                    bakedPath = await skinService.BakeWallpaperAsync(
                        cfg,
                        App.GetConfiguredCacheDirectory(),
                        referenceViewportWidth: refW,
                        referenceViewportHeight: refH,
                        ct: ct) ?? string.Empty;
                    if (ct.IsCancellationRequested)
                        return;
                    if (!string.IsNullOrWhiteSpace(bakedPath))
                    {
                        settings.WallpaperBakedPath = bakedPath;
                        needsSave = true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(bakedPath) && File.Exists(bakedPath))
                {
                    renderImagePath = bakedPath;
                    displayBytes = await Task.Run(() => File.ReadAllBytes(bakedPath), ct);
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.WallpaperBakedPath))
                {
                    settings.WallpaperBakedPath = string.Empty;
                    needsSave = true;
                }

                if (cachedDisplayBytes is { Length: > 0 })
                {
                    displayBytes = cachedDisplayBytes;
                }
                else if (skinService is not null)
                {
                    displayBytes = await skinService.LoadDisplayImageBytesAsync(cfg.SourcePath, maxEdge: 4096, ct);
                }
                else
                {
                    displayBytes = await Task.Run(() => File.ReadAllBytes(cfg.SourcePath), ct);
                }
            }

            if (ct.IsCancellationRequested)
                return;

            var accentHex = cfg.AccentHex ?? analysis?.PrimaryAccentHex;
            if (string.IsNullOrWhiteSpace(settings.WallpaperAccentHex) && !string.IsNullOrWhiteSpace(accentHex))
            {
                settings.WallpaperAccentHex = accentHex;
                needsSave = true;
            }

            if (analysis is not null
                && (!double.IsFinite(settings.WallpaperAverageLuminance)
                    || Math.Abs(settings.WallpaperAverageLuminance - analysis.AverageLuminance) > 0.005))
            {
                settings.WallpaperAverageLuminance = analysis.AverageLuminance;
                needsSave = true;
            }

            var avgLum = analysis?.AverageLuminance ?? cfg.AverageLuminance ?? (isBaseDark ? 0.25 : 0.80);
            var palette = DynamicThemePaletteGenerator.BuildPalette(
                hasWallpaper: true,
                isDarkThemeFallback: isBaseDark,
                toneMode: cfg.ToneMode,
                averageLuminance: avgLum,
                followAccent: cfg.FollowAccent,
                accentHex: accentHex,
                visibility: cfg.Visibility);

            var predecoded = await Task.Run(
                () => ThemeSkinManager.TryLoadAndDecodeBitmap(displayBytes, renderImagePath),
                ct);
            if (ct.IsCancellationRequested)
            {
                predecoded?.Dispose();
                return;
            }

            ThemeSkinManager.ApplyBakedSkin(
                _owner,
                isBaseDark,
                palette,
                imagePath: renderImagePath,
                config: cfg,
                preloadedBytes: displayBytes,
                predecodedBitmap: predecoded);

            if (needsSave)
                await vm.SaveSettingsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"[WallpaperSkin] 应用壁纸皮肤失败 ({cfg.SourcePath}): {ex.Message}");
        }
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

        var wallpaperSaved = false;
        WallpaperAnalysisResult? snapshotAnalysis = null;
        byte[]? snapshotDisplayBytes = null;
        WallpaperSettingViewModel? wallpaperVm = null;
        wallpaperVm = new WallpaperSettingViewModel(
            vm.AppSettings,
            onApply: () =>
            {
                wallpaperSaved = true;
                snapshotAnalysis = wallpaperVm?.LastAnalysis;
                snapshotDisplayBytes = wallpaperVm?.CachedDisplayBytes;
            },
            skinService: ThemeSkinManager.SkinService,
            cacheDirectory: App.GetConfiguredCacheDirectory(),
            onLivePreview: (liveConfig, analysis, previewBytes) =>
            {
                var isBaseDark = appearanceVm.ThemeIndex == 0;
                if (!liveConfig.HasWallpaper)
                {
                    ThemeSkinManager.ClearWallpaperSkin(_owner, isBaseDark);
                    return;
                }

                var avgLum = analysis?.AverageLuminance ?? liveConfig.AverageLuminance ?? (isBaseDark ? 0.25 : 0.80);
                var accent = liveConfig.AccentHex ?? analysis?.PrimaryAccentHex;
                var palette = DynamicThemePaletteGenerator.BuildPalette(
                    hasWallpaper: true,
                    isDarkThemeFallback: isBaseDark,
                    toneMode: liveConfig.ToneMode,
                    averageLuminance: avgLum,
                    followAccent: liveConfig.FollowAccent,
                    accentHex: accent,
                    visibility: liveConfig.Visibility);
                ThemeSkinManager.ApplyLivePreview(_owner, isBaseDark, palette, previewBytes, liveConfig);
            },
            onApplyAsync: () => vm.SaveSettingsAsync(),
            getReferenceViewport: GetMainViewportSize);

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

                    if (pathChanged && !App.IsSandboxMode)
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
            vm.AppSettings.KaloscopeAutoReleaseSessionOnIdle,
            isCachePathReadOnly: App.IsSandboxMode,
            cachePathModeHint: App.IsSandboxMode
                ? $"当前处于沙盒隔离模式（{App.SandboxName}），缓存目录由启动参数锁定，无法在此修改全局配置。\n只读共享模型目录：{App.StoragePaths.PretrainedModelsDirectory}"
                : null);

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
            storageHealthVm,
            activeWallpaperIsLightTone: ThemeSkinManager.ActivePalette is { HasWallpaperSkin: true } activePalette
                ? activePalette.IsLightTone
                : null);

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

        var dialogAccepted = await win.ShowDialog<bool>(_owner);
        var hasLivePreviewed = wallpaperVm.HasLivePreviewed;
        if (dialogAccepted && wallpaperSaved)
        {
            // 延后一帧等待 Win32 ShowDialog 模态禁用态与子窗口销毁完全收尾，彻底消除重入卡死
            Dispatcher.UIThread.Post(
                () => _ = ApplyWallpaperSafeAsync(saveSettings: false, snapshotAnalysis, snapshotDisplayBytes),
                DispatcherPriority.Background);
        }
        else if (!dialogAccepted && hasLivePreviewed)
        {
            Dispatcher.UIThread.Post(
                () => _ = ApplyWallpaperSafeAsync(saveSettings: false, cachedAnalysis: null, cachedDisplayBytes: null),
                DispatcherPriority.Background);
        }
    }

    private async Task ApplyWallpaperSafeAsync(
        bool saveSettings,
        WallpaperAnalysisResult? cachedAnalysis,
        byte[]? cachedDisplayBytes)
    {
        try
        {
            await ApplyWallpaperAsync(saveSettings, cachedAnalysis, cachedDisplayBytes);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error($"[WallpaperSkin] 关闭设置中心后应用壁纸失败: {ex}");
        }
    }

    private (double Width, double Height) GetMainViewportSize()
    {
        var w = _owner.ClientSize.Width > 64 ? _owner.ClientSize.Width : _owner.Width;
        var h = _owner.ClientSize.Height > 64 ? _owner.ClientSize.Height : _owner.Height;
        return (w > 64 ? w : WallpaperBlurMath.DefaultReferenceViewportWidth,
                h > 64 ? h : WallpaperBlurMath.DefaultReferenceViewportHeight);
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
