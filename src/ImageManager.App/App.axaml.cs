using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Markup.Xaml;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Helpers;
using ImageManager.App.Recognition;
using ImageManager.App.Search;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.App.Views;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Hashing;
using ImageManager.Infrastructure.Media;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Services.Inference;
using ImageManager.Infrastructure.Video;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace ImageManager.App;

public partial class App : Application
{
    public static ServiceProvider Services { get; private set; } = null!;
    /// <summary>UI-thread dispatcher for safe cross-thread UI access. Set after DI container is built.</summary>
    public static IDispatcher UI { get; private set; } = null!;
    public static string CacheDirectoryPath { get; private set; } = StartupCacheConfig.DefaultCacheDirectory;
    private static StartupCacheConfig _startupCacheConfig = new();

    internal static bool TryRunWorkerMode(string[] args)
        => OnnxInferenceWorkerHost.TryRun(args);

    public static void ReleaseInferenceSessions()
    {
        if (Services == null)
            return;

        try { Services.GetService<ISemanticEmbeddingService>()?.ReleaseModel(); }
        catch (Exception ex) { AppLogger.Warn($"Release Qwen3-VL worker failed: {ex.Message}"); }
        try { Services.GetService<OnnxWorkerClient>()?.ShutdownWorker("App.ReleaseInferenceSessions"); }
        catch (Exception ex) { AppLogger.Warn($"Shutdown ONNX worker failed: {ex.Message}"); }
        try { Services.GetService<OnnxTagService>()?.ReleaseSession(); }
        catch (Exception ex) { AppLogger.Warn($"Release WD session failed: {ex.Message}"); }
        try { Services.GetService<PixaiTagService>()?.ReleaseSession(); }
        catch (Exception ex) { AppLogger.Warn($"Release PixAI session failed: {ex.Message}"); }
        try { Services.GetService<SscdEmbeddingService>()?.ReleaseSession(); }
        catch (Exception ex) { AppLogger.Warn($"Release SSCD session failed: {ex.Message}"); }
        try { Services.GetService<IKaloscopeArtistService>()?.ReleaseSession(); }
        catch (Exception ex) { AppLogger.Warn($"Release Kaloscope session failed: {ex.Message}"); }
        AppLogger.Memory("App.ReleaseInferenceSessions");
    }

    public static void ReleasePreviewServices()
    {
        if (Services == null) return;
        try { (Services.GetService<ThumbnailCacheService>() as IDisposable)?.Dispose(); }
        catch (Exception ex) { AppLogger.Warn($"Preview cache shutdown failed: {ex.Message}"); }
        try { (Services.GetService<VideoOriginalFrameCacheService>() as IDisposable)?.Dispose(); }
        catch (Exception ex) { AppLogger.Warn($"Video frame shutdown failed: {ex.Message}"); }
        try { (Services.GetService<IFolderDetailsService>() as IDisposable)?.Dispose(); }
        catch (Exception ex) { AppLogger.Warn($"Folder scan shutdown failed: {ex.Message}"); }
        try { (Services.GetService<FolderTreeCacheService>() as IDisposable)?.Dispose(); }
        catch (Exception ex) { AppLogger.Warn($"Folder tree cache shutdown failed: {ex.Message}"); }
        try { Services.GetService<ISidecarVectorStore>()?.Dispose(); }
        catch (Exception ex) { AppLogger.Warn($"Sidecar vector store shutdown failed: {ex.Message}"); }
        try { Services.GetService<ILightweightFeatureSidecarStore>()?.Dispose(); }
        catch (Exception ex) { AppLogger.Warn($"Lightweight feature sidecar store shutdown failed: {ex.Message}"); }
    }

    public static Task<bool> ShutdownMediaProcessesAsync(TimeSpan timeout)
        => FFmpegManager.ShutdownOwnedProcessesAsync(timeout);

    internal static ServiceProvider ConfigureServices(string cacheDir)
    {
        var services = new ServiceCollection();

        CacheDirectoryPath = cacheDir;

        // Register GBK encoding provider for CSV reading
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        // Initialize ensemble logger
        Common.Helpers.AppLogger.Init(cacheDir);

        var dbPath = System.IO.Path.Combine(cacheDir, "data.db");
        System.IO.Directory.CreateDirectory(cacheDir);

        // Migrate DB from previous cache dir (if user switched dirs) or old boot dir
        if (!System.IO.File.Exists(dbPath))
        {
            MigrateDatabaseIfAvailable(dbPath);
        }

        // Create connection factory
        var dbFactory = new DbContextFactory(dbPath);

        // Initialize schema and validate a second connection without destructive recovery.
        // A lock, permission error, or malformed database must never turn into silent data loss.
        try
        {
            using (var initConn = dbFactory.CreateConnection())
            {
                DatabaseInitializer.Initialize(initConn);
            }

            using var testConn = dbFactory.CreateConnection();
        }
        catch (Exception ex)
        {
            SqliteConnection.ClearAllPools();
            AppLogger.Error($"Database startup failed; existing database was preserved: path={dbPath} error={ex}");
            throw new InvalidOperationException(
                $"无法打开或初始化数据库，原有数据未删除：{dbPath}", ex);
        }

        services.AddSingleton<IDbContextFactory>(dbFactory);

        // UI dispatcher abstraction (allows Infrastructure services to marshal to UI thread)
        services.AddSingleton<IDispatcher, Helpers.AvaloniaDispatcher>();

        // Event aggregator for cross-component communication
        services.AddSingleton<CommunityToolkit.Mvvm.Messaging.IMessenger>(
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default);

        services.AddSingleton<IHashDataVersionTracker, HashDataVersionTracker>();
        services.AddSingleton<TagInvertedBitmapCache>();
        services.AddSingleton<ITagBitmapCache>(sp => sp.GetRequiredService<TagInvertedBitmapCache>());
        services.AddSingleton<IImageMetaReadRepository, ImageMetaReadRepository>();
        services.AddSingleton<IImageMetaWriteRepository, ImageMetaWriteRepository>();
        services.AddSingleton<IImageTagRepository, ImageTagRepository>();
        services.AddSingleton<IImageHashRepository, ImageHashRepository>();
        services.AddSingleton<ImageMetaRepository>(sp => new ImageMetaRepository(
            sp.GetRequiredService<IImageMetaReadRepository>(),
            sp.GetRequiredService<IImageMetaWriteRepository>(),
            sp.GetRequiredService<IImageTagRepository>(),
            sp.GetRequiredService<IImageHashRepository>()));
        services.AddSingleton<IImageMetaRepository>(sp => sp.GetRequiredService<ImageMetaRepository>());
        services.AddSingleton<ITagRepository, TagRepository>();
        services.AddSingleton<ITagMappingRepository, TagMappingRepository>();
        services.AddSingleton<IFolderRepository, FolderRepository>();
        services.AddSingleton<IVirtualFolderRepository, VirtualFolderRepository>();
        services.AddSingleton<ISettingsRepository, SettingsRepository>();
        services.AddSingleton<ICharacterTagSuppressionRepository, CharacterTagSuppressionRepository>();
        services.AddSingleton<IArtistTagSuppressionRepository, ArtistTagSuppressionRepository>();
        services.AddSingleton<ImageEmbeddingRepository>();
        services.AddSingleton<IImageEmbeddingRepository>(sp => new TagCacheInvalidatingEmbeddingRepository(
            sp.GetRequiredService<ImageEmbeddingRepository>(),
            sp.GetRequiredService<ITagBitmapCache>()));
        services.AddSingleton<IRecognitionLibraryRepository, RecognitionLibraryRepository>();

        services.AddSingleton<IHashService, HashService>();
        services.AddSingleton(new Qwen3VlEmbeddingService(cacheDir));
        services.AddSingleton<ISemanticEmbeddingService>(sp => sp.GetRequiredService<Qwen3VlEmbeddingService>());
        var vectorsRoot = System.IO.Path.Combine(cacheDir, "vectors");
        services.AddSingleton<ISearchScopeResolver, DatabaseSearchScopeResolver>();
        services.AddSingleton<ISidecarVectorStore>(_ => new SidecarVectorStore(vectorsRoot, dbFactory));
        services.AddSingleton<ILightweightFeatureSidecarStore>(_ => new LightweightFeatureSidecarStore(vectorsRoot, dbFactory));
        services.AddSingleton<IVectorStorageMaintenanceService, VectorStorageMaintenanceService>();
        services.AddSingleton<ISimilarImageService, SimilarImageService>();
        var modelsRoot = System.IO.Path.Combine(cacheDir, "models");
        var onnxWorker = new OnnxWorkerClient(modelsRoot);
        services.AddSingleton(onnxWorker);
        services.AddSingleton(new SscdEmbeddingService(modelsRoot, onnxWorker));
        services.AddSingleton<SscdIndexWriter>();
        services.AddSingleton<IRegionSearchService>(sp => new RegionSearchService(
            sp.GetRequiredService<IImageEmbeddingRepository>(),
            sp.GetRequiredService<ImageEmbeddingRepository>(),
            sp.GetRequiredService<SscdEmbeddingService>(),
            sp.GetRequiredService<PixaiTagService>(),
            modelsRoot,
            snapshots: null,
            sidecarStore: sp.GetRequiredService<ISidecarVectorStore>(),
            metaRepository: sp.GetRequiredService<IImageMetaReadRepository>(),
            scopeResolver: sp.GetRequiredService<ISearchScopeResolver>()));
        services.AddSingleton<IScreenCaptureService, WindowsScreenCaptureService>();
        services.AddSingleton<ScreenCaptureCoordinator>();
        services.AddSingleton<IVectorIndexService, VectorIndexService>();
        services.AddSingleton<IDuplicateService, DuplicateService>();
        services.AddSingleton<IVideoService, VideoService>();

        // ==================== Media Processor Factory ====================
        services.AddSingleton(new VideoOriginalFrameCacheService(cacheDir));
        services.AddSingleton<IVideoOriginalFrameCacheService>(sp => sp.GetRequiredService<VideoOriginalFrameCacheService>());
        services.AddSingleton<IMediaProcessorFactory>(sp =>
            new MediaProcessorFactory(sp.GetRequiredService<VideoOriginalFrameCacheService>()));

        services.AddSingleton<ThumbnailCacheService>(sp =>
            new ThumbnailCacheService(
                sp.GetRequiredService<IMediaProcessorFactory>(),
                cacheDir,
                200));
        services.AddSingleton<IThumbnailCacheService>(sp => sp.GetRequiredService<ThumbnailCacheService>());
        services.AddSingleton<IMediaPreviewService>(sp => sp.GetRequiredService<ThumbnailCacheService>());
        services.AddSingleton<IFolderDetailsService, FolderDetailsService>();
        services.AddSingleton(new FolderTreeCacheService(cacheDir));
        services.AddSingleton<IFolderTreeCacheService>(sp => sp.GetRequiredService<FolderTreeCacheService>());
        services.AddSingleton<IMediaMoveService, MediaMoveService>();
        services.AddSingleton<IMediaRelinkService, MediaRelinkService>();
        services.AddSingleton<IMediaThumbnailPrewarmService, MediaThumbnailPrewarmService>();

        // Existing WD service
        services.AddSingleton(new OnnxTagService(onnxWorker));
        services.AddSingleton<IAutoTagService>(sp => sp.GetRequiredService<OnnxTagService>());

        // ==================== Ensemble Tag Services ====================
        var chineseLib = new ChineseTagLibrary();
        services.AddSingleton(chineseLib);
        services.AddSingleton<IChineseTagLibrary>(sp => sp.GetRequiredService<ChineseTagLibrary>());
        var artistStore = new ArtistEmbeddingStore(KaloscopeArtistConstants.EmbeddingDim);
        LoadArtistStoreBestEffort(artistStore, chineseLib, modelsRoot);
        services.AddSingleton(artistStore);
        services.AddSingleton<IArtistEmbeddingStore>(sp => sp.GetRequiredService<ArtistEmbeddingStore>());
        var characterStore = new CharacterEmbeddingStore();
        LoadCharacterStoreBestEffort(characterStore, modelsRoot);
        services.AddSingleton(characterStore);
        services.AddSingleton<ICharacterEmbeddingStore>(sp => sp.GetRequiredService<CharacterEmbeddingStore>());
        services.AddSingleton(new KaloscopeArtistService(modelsRoot, AppContext.BaseDirectory, onnxWorker));
        services.AddSingleton<IKaloscopeArtistService>(sp => sp.GetRequiredService<KaloscopeArtistService>());
        services.AddSingleton<IArtistMatchingService, ArtistMatchingService>();
        services.AddSingleton(new PixaiTagService(onnxWorker));
        services.AddSingleton<IImageEmbeddingExtractor>(sp => sp.GetRequiredService<PixaiTagService>());
        services.AddSingleton<ICharacterMatchingService, CharacterMatchingService>();
        services.AddSingleton<ILibraryBuilderService, LibraryBuilderService>();
        services.AddSingleton<WdRatingService>();
        services.AddSingleton<TagResultMerger>();
        services.AddSingleton<SingleModelTagService>();
        services.AddSingleton<EnsembleTagService>();
        services.AddSingleton<TagServiceFactory>();
        // Default → Ensemble mode, AutoTagController switches via TagServiceFactory
        services.AddSingleton<IEnsembleTagService>(sp => sp.GetRequiredService<EnsembleTagService>());

        services.AddSingleton<IAutoTagStateRepository, AutoTagStateRepository>();
        services.AddSingleton<AutoTagPipelineService>();
        services.AddSingleton<AutoTagOrchestrator>();
        services.AddSingleton<IAutoTagOrchestrator>(sp => sp.GetRequiredService<AutoTagOrchestrator>());
        services.AddSingleton<DeepSeekRecommendService>();
        services.AddSingleton<IAiRecommendService>(sp => sp.GetRequiredService<DeepSeekRecommendService>());


        services.AddSingleton<PageManager>();
        services.AddSingleton<TagSearchEngine>();
        services.AddSingleton<ITagSearchEngine>(sp => sp.GetRequiredService<TagSearchEngine>());
        services.AddSingleton<Services.ImagePreloader>();
        services.AddSingleton<AiWorkspaceDialogFactory>();
        services.AddTransient<BackgroundTaskCenterViewModel>();
        services.AddTransient<SearchWorkspaceViewModel>();
        services.AddTransient<FolderSidebarViewModel>();
        services.AddSingleton<MainWindowViewModel>();

        return services.BuildServiceProvider();
    }

    private static void LoadArtistStoreBestEffort(
        ArtistEmbeddingStore store,
        ChineseTagLibrary chineseLib,
        string modelsRoot)
    {
        try
        {
            var storeDir = System.IO.Path.Combine(modelsRoot, "artist_store");
            var legacyPath = System.IO.Path.Combine(modelsRoot, "artist_embeddings.bin");
            if (Directory.Exists(storeDir))
                store.LoadVersioned(storeDir);
            if (store.Count == 0 && File.Exists(legacyPath))
                store.Load(legacyPath);

            var versionId = store.CurrentSnapshot.VersionId;
            var versionNamesPath = !string.IsNullOrWhiteSpace(versionId) &&
                                   !string.Equals(versionId, "empty", StringComparison.OrdinalIgnoreCase)
                ? System.IO.Path.Combine(storeDir, versionId, "artist_names.txt")
                : null;
            var fallbackNamesPath = System.IO.Path.Combine(modelsRoot, "artist_names.txt");

            var namesPath = versionNamesPath != null && File.Exists(versionNamesPath)
                ? versionNamesPath
                : File.Exists(fallbackNamesPath)
                    ? fallbackNamesPath
                    : null;

            if (namesPath != null)
                chineseLib.LoadArtistNames(namesPath);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Startup artist store preload skipped: {ex.Message}");
        }
    }

    private static void LoadCharacterStoreBestEffort(
        CharacterEmbeddingStore store,
        string modelsRoot)
    {
        try
        {
            var storeDir = System.IO.Path.Combine(modelsRoot, "character_store");
            var legacyPath = System.IO.Path.Combine(modelsRoot, "character_embeddings.bin");
            if (Directory.Exists(storeDir))
                store.LoadVersioned(storeDir);
            if (store.Count == 0 && File.Exists(legacyPath))
                store.Load(legacyPath);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Startup character store preload skipped: {ex.Message}");
        }
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopLifetime)
        {
            desktopLifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            ApplyColors(true);
            try
            {
                if (!await EnsureStartupCacheDirectoryAsync())
                {
                    desktopLifetime.Shutdown();
                    return;
                }
                Services = ConfigureServices(CacheDirectoryPath);
            }
            catch (Exception ex)
            {
                await ShowStartupFailureAsync(ex);
                desktopLifetime.Shutdown();
                return;
            }
        }
        else
        {
            Services = ConfigureServices(CacheDirectoryPath);
        }

        ConfigureReadOnlyCacheFallback();

        UI = Services.GetRequiredService<IDispatcher>();

        // ONNX Runtime 与 CUDA 驱动仅在独立推理子进程 (--onnx-worker) 中按需加载，主 UI 进程不预加载 onnxruntime.dll。

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            string? startupRecoveryNotice = null;
            try
            {
                var moveService = Services.GetRequiredService<IMediaMoveService>();
                var recovered = await moveService.RecoverPendingMovesAsync();
                if (recovered.Count > 0)
                {
                    int successCount = recovered.Count(r => r.Status == MediaMoveItemStatus.Success);
                    int compFailedCount = recovered.Count(r => r.Status == MediaMoveItemStatus.CompensationFailed);
                    int failedCount = recovered.Count(r => r.Status == MediaMoveItemStatus.Failed);

                    if (compFailedCount > 0)
                    {
                        startupRecoveryNotice = $"启动恢复检查：存在 {compFailedCount} 项移动未完成需人工核查（已恢复 {successCount} 项）";
                        AppLogger.Warn($"Startup recovery completed with items needing manual attention: success={successCount}, compFailed={compFailedCount}, failed={failedCount}");
                    }
                    else
                    {
                        startupRecoveryNotice = $"启动恢复完成：已恢复 {successCount} 项未完成的移动操作";
                        AppLogger.Info($"Startup recovery succeeded: {successCount} operation(s) recovered.");
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Startup recovery for pending media moves failed: {ex.Message}");
            }

            await ApplySavedThemeAsync();

            var vm = Services.GetRequiredService<MainWindowViewModel>();
            if (!string.IsNullOrEmpty(startupRecoveryNotice))
            {
                vm.StatusText = startupRecoveryNotice;
            }
            desktop.MainWindow = new MainWindow
            {
                DataContext = vm,
                ScreenCaptureCoordinator = Services.GetRequiredService<ScreenCaptureCoordinator>()
            };
            desktop.MainWindow.Closed += (_, _) => desktop.Shutdown();
            // MainWindow closes after bounded background inference cleanup.
            // Repeating it here would put the native wait back on the UI thread.
            desktop.Exit += (_, _) => ReleasePreviewServices();
            desktop.MainWindow.Show();
        }

        // ========== 全局未处理异常捕获 ==========
        // 捕获 fire-and-forget Task.Run 中被遗弃的异常（如 _ = Task.Run(...) 无 await）
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            var ex = args.Exception; // AggregateException，展开所有 inner
            var sb = new StringBuilder();
            sb.AppendLine("===== UnobservedTaskException =====");
            foreach (var inner in ex.InnerExceptions)
                sb.AppendLine(inner.ToString()); // 含完整类型、消息、堆栈
            AppLogger.Error(sb.ToString());
            args.SetObserved(); // 标记已处理，防止进程崩溃
        };

        // 捕获 async void / UI 线程 / 线程池等未处理异常
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                AppLogger.Error($"===== UnhandledException =====\n{ex}");
            else
                AppLogger.Error($"===== UnhandledException (non-Exception) =====\n{args.ExceptionObject}");
        };

        base.OnFrameworkInitializationCompleted();
        Common.Helpers.AppLogger.Memory("App.Init");
    }

    private static void MigrateDatabaseIfAvailable(string dbPath)
    {
        CacheDatabaseMigration.MigrateIfMissing(dbPath,
            _startupCacheConfig.PreviousCacheDirectory,
            Path.GetDirectoryName(StartupCacheConfig.ConfigPath) ?? "");
    }

    public static string GetConfiguredCacheDirectory() => _startupCacheConfig.CacheDirectory;

    public static string RequestCacheDirectoryChange(string path)
    {
        _startupCacheConfig.RequestDirectoryChange(path, CacheDirectoryPath);
        return _startupCacheConfig.CacheDirectory;
    }

    private static async Task<bool> EnsureStartupCacheDirectoryAsync()
    {
        _startupCacheConfig = StartupCacheConfig.Load();
        // First launch uses LocalAppData directly. Explicit paths are never replaced
        // with an exe-relative Cache or CacheRecovery directory.
        while (!StartupCacheConfig.TryPrepareDirectory(_startupCacheConfig.CacheDirectory, out var error))
        {
            var repairWindow = new Views.Settings.StartupCacheWindow(
                _startupCacheConfig.CacheDirectory, isRepairRequired: true, repairReason: error);
            if (!await ShowStartupWindowAsync(repairWindow)) return false;

            _startupCacheConfig.SetCacheDirectory(repairWindow.SelectedPath, promptShown: true);
            _startupCacheConfig.Save();
        }

        CacheDirectoryPath = StartupCacheConfig.NormalizeDirectory(_startupCacheConfig.CacheDirectory);
        _startupCacheConfig.CacheDirectory = CacheDirectoryPath;
        if (!File.Exists(StartupCacheConfig.ConfigPath))
        {
            _startupCacheConfig.CachePromptShown = true;
            _startupCacheConfig.Save();
        }
        return true;
    }

    private static async Task ShowStartupFailureAsync(Exception error)
    {
        var window = new Window
        {
            Title = "无法打开缓存位置",
            Width = 620, Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        var close = new Button { Content = "关闭", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        close.Click += (_, _) => window.Close();
        var panel = new StackPanel { Margin = new Avalonia.Thickness(20), Spacing = 16 };
        panel.Children.Add(new TextBlock
        {
            Text = $"无法使用指定的缓存位置：{_startupCacheConfig.CacheDirectory}\n"
                + "原有数据和目录选择已保留。请根据下面的实际错误检查后重新启动。\n\n"
                + error.GetBaseException().Message,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(close);
        window.Content = panel;
        await ShowStartupWindowAsync(window);
    }

    private static void ConfigureReadOnlyCacheFallback()
    {
        var previous = _startupCacheConfig.PreviousCacheDirectory;
        if (string.IsNullOrWhiteSpace(previous)
            || string.Equals(previous.TrimEnd('\\', '/'),
                CacheDirectoryPath.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(previous))
        {
            return;
        }

        var thumbnails = Services.GetRequiredService<ThumbnailCacheService>();
        thumbnails.ReadOnlyFallbackCacheDirectory = previous;
        var videoFrames = Services.GetRequiredService<VideoOriginalFrameCacheService>();
        videoFrames.ReadOnlyFallbackCacheDirectory = previous;
        AppLogger.Info($"Using read-only legacy cache fallback: {previous}");
    }

    private static Task<bool> ShowStartupWindowAsync(Window window)
    {
        var tcs = new TaskCompletionSource<bool>();
        window.Closed += (_, _) =>
        {
            tcs.TrySetResult(window is Views.Settings.StartupCacheWindow startup
                && startup.IsAccepted);
        };
        window.Show();
        return tcs.Task;
    }

    private async Task ApplySavedThemeAsync()
    {
        var settings = await Services.GetRequiredService<ISettingsRepository>().LoadAsync();
        bool dark = !string.Equals(settings.ThemeVariant, "Light", StringComparison.OrdinalIgnoreCase);
        ApplyColors(dark);
    }

    public static void ApplyColors(bool dark)
    {
        var app = Current!;
        app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var resources = app.Resources;

        if (dark)
        {
            resources["AppBgBrush"]          = new SolidColorBrush(Color.Parse("#1A1A24"));
            resources["AppFgBrush"]          = new SolidColorBrush(Color.Parse("#E4E4E7"));
            resources["CtrlBgBrush"]         = new SolidColorBrush(Color.Parse("#3F3F46"));
            resources["CtrlFgBrush"]         = new SolidColorBrush(Color.Parse("#E4E4E7"));
            resources["CtrlHoverBgBrush"]    = new SolidColorBrush(Color.Parse("#52525B"));
            resources["CtrlBorderBrush"]     = new SolidColorBrush(Color.Parse("#52525B"));
            resources["InputBgBrush"]        = new SolidColorBrush(Color.Parse("#1A1A24"));
            resources["AccentBrush"]         = new SolidColorBrush(Color.Parse("#6366F1"));
            resources["SidebarBgBrush"]      = new SolidColorBrush(Color.Parse("#E8252530"));
            resources["SurfaceBrush"]        = new SolidColorBrush(Color.Parse("#252530"));
            resources["SelectedBgBrush"]     = new SolidColorBrush(Color.Parse("#4338CA"));
            resources["HoverBgBrush"]        = new SolidColorBrush(Color.Parse("#363648"));
            resources["SecondaryFgBrush"]    = new SolidColorBrush(Color.Parse("#A1A1AA"));
            resources["MutedFgBrush"]        = new SolidColorBrush(Color.Parse("#71717A"));
            resources["ToolbarDropBgBrush"]  = new SolidColorBrush(Color.Parse("#206366F1"));
            resources["ToolbarDropFgBrush"]  = new SolidColorBrush(Color.Parse("#AAB0FF"));
        }
        else
        {
            resources["AppBgBrush"]          = new SolidColorBrush(Color.Parse("#F3F3F3"));
            resources["AppFgBrush"]          = new SolidColorBrush(Color.Parse("#1A1A1A"));
            resources["CtrlBgBrush"]         = new SolidColorBrush(Color.Parse("#F9F9F9"));
            resources["CtrlFgBrush"]         = new SolidColorBrush(Color.Parse("#1A1A1A"));
            resources["CtrlHoverBgBrush"]    = new SolidColorBrush(Color.Parse("#E8E8E8"));
            resources["CtrlBorderBrush"]     = new SolidColorBrush(Color.Parse("#D0D0D0"));
            resources["InputBgBrush"]        = new SolidColorBrush(Color.Parse("#FFFFFF"));
            resources["AccentBrush"]         = new SolidColorBrush(Color.Parse("#6366F1"));
            resources["SidebarBgBrush"]      = new SolidColorBrush(Color.Parse("#E8E8EC"));
            resources["SurfaceBrush"]        = new SolidColorBrush(Color.Parse("#FFFFFF"));
            resources["SelectedBgBrush"]     = new SolidColorBrush(Color.Parse("#C7DBFF"));
            resources["HoverBgBrush"]        = new SolidColorBrush(Color.Parse("#E8E8EC"));
            resources["SecondaryFgBrush"]    = new SolidColorBrush(Color.Parse("#666666"));
            resources["MutedFgBrush"]        = new SolidColorBrush(Color.Parse("#999999"));
            resources["ToolbarDropBgBrush"]  = new SolidColorBrush(Color.Parse("#246366F1"));
            resources["ToolbarDropFgBrush"]  = new SolidColorBrush(Color.Parse("#4F46E5"));
        }
    }
}
