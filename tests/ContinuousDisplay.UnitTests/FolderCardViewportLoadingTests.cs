using System.Reflection;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Models;
using ImageManager.App.Recognition;
using ImageManager.App.Search;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class FolderCardViewportLoadingTests : IDisposable
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);
    private readonly string _root = Directory.CreateTempSubdirectory("im2-folder-viewport-tests-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void FolderViewItem_MediaCountTextIsBlankUntilLoaded()
    {
        var item = new FolderViewItem { FolderPath = @"C:\test", DisplayName = "test" };
        Assert.False(item.IsMediaCountLoaded);
        Assert.Equal(string.Empty, item.MediaCountText);

        item.SetMediaCount(0);
        Assert.True(item.IsMediaCountLoaded);
        Assert.Equal("0 个媒体文件", item.MediaCountText);

        item.SetMediaCount(1);
        Assert.Equal("1 个媒体文件", item.MediaCountText);

        item.SetMediaCount(7);
        Assert.Equal("7 个媒体文件", item.MediaCountText);
    }

    [Fact]
    public async Task LargeFolderList_LoadsOnlyViewportCoversInitially_WhileCountingAllFoldersInBackground()
    {
        var libRoot = Directory.CreateDirectory(Path.Combine(_root, "Lib")).FullName;
        var parentDir = Directory.CreateDirectory(Path.Combine(libRoot, "Many")).FullName;
        var pngBytes = CreateSamplePngBytes();

        const int folderCount = 80;
        for (var i = 0; i < folderCount; i++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(parentDir, $"Dir_{i:D3}")).FullName;
            File.WriteAllBytes(Path.Combine(dir, "cover.png"), pngBytes);
            if (i % 2 == 0)
                File.WriteAllBytes(Path.Combine(dir, "extra.png"), pngBytes);
        }

        using var harness = CreateHarness();
        await harness.FolderRepo.AddAsync(libRoot);
        await harness.ViewModel.RefreshFolderTreeAsync();

        // Restrict viewport to first 6 items before loading, simulating a small viewport.
        await harness.ViewModel.LoadFolderAsync(parentDir);
        await WaitUntilAsync(() => harness.ViewModel.FolderItems.Count == folderCount, "folder cards published");

        harness.ViewModel.UpdateFolderViewportRange(new ImageDisplayRange(0, 4), new ImageDisplayRange(0, 6));

        // Background count finishes for all 80 folders regardless of viewport.
        await WaitUntilAsync(() => harness.ViewModel.FolderItems.All(c => c.IsMediaCountLoaded), "all media counts loaded");
        Assert.Equal(2, harness.ViewModel.FolderItems[0].MediaCount);
        Assert.Equal(1, harness.ViewModel.FolderItems[79].MediaCount);

        // Wait for viewport covers to settle; initial fallback window is 40, so items >= 45 remain untouched.
        await WaitUntilAsync(() => harness.ViewModel.FolderItems.Take(6).All(c => c.HasThumbnail), "viewport covers ready");
        Assert.False(harness.ViewModel.FolderItems[65].HasThumbnail);
        Assert.Null(harness.ViewModel.FolderItems[65].CoverMediaPath);

        // Scrolling down to index 60..68 loads covers for that newly visible slice on demand.
        harness.ViewModel.UpdateFolderViewportRange(new ImageDisplayRange(62, 4), new ImageDisplayRange(60, 8));
        await WaitUntilAsync(() => Enumerable.Range(60, 8).All(idx => harness.ViewModel.FolderItems[idx].HasThumbnail),
            "scrolled slice covers ready");
    }

    [Fact]
    public async Task ExternalFolderDeletion_UpdatesLoadedParentTreeAndCacheWhenRefreshingCurrentFolder()
    {
        var libRoot = Directory.CreateDirectory(Path.Combine(_root, "LibSync")).FullName;
        var parentDir = Directory.CreateDirectory(Path.Combine(libRoot, "Parent")).FullName;
        var childA = Directory.CreateDirectory(Path.Combine(parentDir, "Alpha")).FullName;
        var childB = Directory.CreateDirectory(Path.Combine(parentDir, "Beta")).FullName;

        using var harness = CreateHarness();
        await harness.FolderRepo.AddAsync(libRoot);
        await harness.ViewModel.RefreshFolderTreeAsync();

        var rootNode = Assert.Single(harness.ViewModel.FolderTree);
        rootNode.IsExpanded = true;
        await rootNode.LoadTask!;
        var parentNode = Assert.Single(rootNode.Children);
        parentNode.IsExpanded = true;
        await parentNode.LoadTask!;
        Assert.Equal(["Alpha", "Beta"], parentNode.Children.Select(c => c.DisplayName).ToArray());

        // Case A: User is inside Parent, Beta is deleted externally, watcher/refresh runs on Parent.
        await harness.ViewModel.LoadFolderAsync(parentDir);
        await WaitUntilAsync(() => harness.ViewModel.FolderItems.Count == 2, "initial two child cards");

        Directory.Delete(childB, recursive: true);
        await harness.ViewModel.RefreshFolderItemsAsync();

        await WaitUntilAsync(() => parentNode.Children.Count == 1, "tree branch synced after refresh");
        Assert.Equal("Alpha", Assert.Single(parentNode.Children).DisplayName);
        var cached = await harness.TreeCache.TryGetChildrenAsync(parentDir);
        Assert.NotNull(cached);
        Assert.Equal("Alpha", Assert.Single(cached!).Name);
        Assert.Single(harness.ViewModel.FolderItems);
        Assert.Equal(childA, harness.ViewModel.FolderItems[0].FolderPath);
    }

    [Fact]
    public async Task StaleCachedDeletedChild_ClickDetectsMissingAndSyncsParentNodeAndCache()
    {
        var libRoot = Directory.CreateDirectory(Path.Combine(_root, "LibStale")).FullName;
        var childKeep = Directory.CreateDirectory(Path.Combine(libRoot, "Keep")).FullName;
        var childGone = Directory.CreateDirectory(Path.Combine(libRoot, "Gone")).FullName;

        using var harness = CreateHarness();
        await harness.FolderRepo.AddAsync(libRoot);
        await harness.ViewModel.RefreshFolderTreeAsync();

        var rootNode = Assert.Single(harness.ViewModel.FolderTree);
        rootNode.IsExpanded = true;
        await rootNode.LoadTask!;
        var goneNode = rootNode.Children.Single(c => c.DisplayName == "Gone");

        // Case B: External delete happens while user is not inside libRoot; tree/cache stays stale until clicked.
        Directory.Delete(childGone, recursive: true);
        Assert.Equal(2, rootNode.Children.Count);

        await harness.ViewModel.SelectFolderAsync(goneNode);
        await WaitUntilAsync(() => rootNode.Children.Count == 1, "stale node removed on click");
        Assert.Equal(childKeep, Assert.Single(rootNode.Children).Path);
        var cached = await harness.TreeCache.TryGetChildrenAsync(libRoot);
        Assert.NotNull(cached);
        Assert.Equal("Keep", Assert.Single(cached!).Name);
    }

    private static byte[] CreateSamplePngBytes()
    {
        using var bmp = new SKBitmap(32, 32);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.SeaGreen);
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 90);
        return encoded.ToArray();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for: {description}");
            await Task.Delay(20);
        }
    }

    private Harness CreateHarness() => new(_root);

    private sealed class Harness : IDisposable
    {
        private static readonly object AppLock = new();
        private readonly IServiceProvider? _prevServices;
        private readonly IDispatcher? _prevUi;
        private readonly ServiceProvider _services;
        private readonly string _cacheDir;

        public FakeFolderRepository FolderRepo { get; } = new();
        public FolderTreeCacheService TreeCache { get; }
        public ThumbnailCacheService ThumbCache { get; }
        public PageManager PageManager { get; }
        public MainWindowViewModel ViewModel { get; }

        public Harness(string root)
        {
            _cacheDir = Directory.CreateDirectory(Path.Combine(root, "cache-" + Guid.NewGuid().ToString("N"))).FullName;
            var settingsRepo = new FakeSettingsRepository();
            var metaRepo = DispatchProxy.Create<IImageMetaRepository, TestMetaProxy>();
            var tagRepo = new FakeTagRepository();
            var dispatcher = new ImmediateDispatcher();
            var messenger = new WeakReferenceMessenger();
            TreeCache = new FolderTreeCacheService(_cacheDir, TimeSpan.FromMilliseconds(20));
            ThumbCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), _cacheDir);
            PageManager = new PageManager(ThumbCache, FolderRepo, metaRepo, dispatcher);

            lock (AppLock)
            {
                _prevServices = (IServiceProvider?)typeof(ImageManager.App.App).GetProperty("Services")?.GetValue(null);
                _prevUi = (IDispatcher?)typeof(ImageManager.App.App).GetProperty("UI")?.GetValue(null);
                _services = new ServiceCollection().AddSingleton(PageManager).BuildServiceProvider();
                typeof(ImageManager.App.App).GetProperty("Services")!.SetValue(null, _services);
                typeof(ImageManager.App.App).GetProperty("UI")!.SetValue(null, dispatcher);
            }

            ViewModel = new MainWindowViewModel(
                settingsRepo,
                metaRepo,
                ThumbCache,
                PageManager,
                messenger,
                dispatcher,
                new SearchWorkspaceViewModel(
                    new TagSearchEngine(metaRepo, messenger, ImagePaging.Default),
                    messenger,
                    dispatcher,
                    new FakeSimilarImageService()),
                new FolderSidebarViewModel(
                    FolderRepo,
                    metaRepo,
                    ThumbCache,
                    dispatcher,
                    folderTreeCacheService: TreeCache),
                new BackgroundTaskCenterViewModel(messenger, dispatcher),
                tagRepo: tagRepo,
                aiWorkspace: new AiWorkspaceDialogFactory(
                    new FakeArtistEmbeddingStore(),
                    new FakeCharacterEmbeddingStore(),
                    ThumbCache,
                    characterTagSuppressionRepo: new FakeCharacterTagSuppressionRepository(),
                    chineseLib: new FakeChineseTagLibrary()));
        }

        public void Dispose()
        {
            ViewModel.ShutdownBackgroundWork();
            TreeCache.Dispose();
            PageManager.Dispose();
            ThumbCache.Dispose();
            _services.Dispose();
            lock (AppLock)
            {
                typeof(ImageManager.App.App).GetProperty("Services")!.SetValue(null, _prevServices);
                typeof(ImageManager.App.App).GetProperty("UI")!.SetValue(null, _prevUi);
            }
        }
    }
}
