using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Reflection;
using ImageManager.App.Catalog;
using ImageManager.App.Gallery;
using ImageManager.App.Media;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class FolderWatcherAndFlickerStabilityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("im2-stability-tests-").FullName;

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
    public void FolderItemsReconciler_SkipsUnchangedAndReusesSurvivingCards()
    {
        var dirA = Path.Combine(_root, "Alpha");
        var dirB = Path.Combine(_root, "Beta");
        var dirC = Path.Combine(_root, "Gamma");
        var cardA = new FolderViewItem
        {
            FolderPath = dirA,
            DisplayName = "Alpha",
            CoverMediaPath = Path.Combine(dirA, "1.png"),
            ThumbnailData = [1, 2, 3],
            IsSelected = true
        };
        cardA.SetMediaCount(12);
        var cardB = new FolderViewItem { FolderPath = dirB, DisplayName = "Beta" };
        cardB.SetMediaCount(4);

        var unchanged = FolderItemsReconciler.Reconcile([cardA, cardB], [dirA, dirB]);
        Assert.False(unchanged.Changed);
        Assert.Equal(2, unchanged.ReusedCount);
        Assert.Equal(0, unchanged.AddedCount);

        var updated = FolderItemsReconciler.Reconcile([cardA, cardB], [dirA, dirC]);
        Assert.True(updated.Changed);
        Assert.Equal(1, updated.ReusedCount);
        Assert.Equal(1, updated.AddedCount);
        Assert.Equal(2, updated.Items.Count);
        Assert.Same(cardA, updated.Items[0]);
        Assert.Equal(12, updated.Items[0].MediaCount);
        Assert.True(updated.Items[0].IsMediaCountLoaded);
        Assert.True(updated.Items[0].IsSelected);
        Assert.Equal([1, 2, 3], updated.Items[0].ThumbnailData);
        Assert.Equal(dirC, updated.Items[1].FolderPath);
        Assert.Equal("Gamma", updated.Items[1].DisplayName);
        Assert.False(updated.Items[1].IsMediaCountLoaded);
    }

    [Theory]
    [InlineData(@"E:\pixiv\file.crdownload", true)]
    [InlineData(@"E:\pixiv\file.TMP", true)]
    [InlineData(@"E:\pixiv\file.part", true)]
    [InlineData(@"E:\pixiv\file.opdownload", true)]
    [InlineData(@"E:\pixiv\image.png", false)]
    [InlineData(@"E:\pixiv\L.H.B@FANBOX-1234", false)]
    public void FolderItemsReconciler_DetectsTemporaryDownloadFiles(string path, bool expected)
    {
        Assert.Equal(expected, FolderItemsReconciler.IsTemporaryDownloadFile(path));
    }

    [Fact]
    public void FolderItemsReconciler_TryEnumerateDirectories_HonorsCancelAndSorts()
    {
        var parent = Directory.CreateDirectory(Path.Combine(_root, "EnumTest")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(parent, "Beta")).FullName;
        var a = Directory.CreateDirectory(Path.Combine(parent, "Alpha")).FullName;

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            FolderItemsReconciler.TryEnumerateDirectories(parent, cts.Token));

        var dirs = FolderItemsReconciler.TryEnumerateDirectories(parent, CancellationToken.None);
        Assert.NotNull(dirs);
        Assert.Equal([a, b], dirs);
    }

    [Fact]
    public async Task FolderCardCountCoordinator_SkipLoadedAvoidsRecountingReusedItems()
    {
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "CountA")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "CountB")).FullName;
        File.WriteAllBytes(Path.Combine(dirA, "a.png"), [1]);
        File.WriteAllBytes(Path.Combine(dirB, "b1.png"), [1]);
        File.WriteAllBytes(Path.Combine(dirB, "b2.png"), [2]);

        var cardA = new FolderViewItem { FolderPath = dirA, DisplayName = "CountA" };
        cardA.SetMediaCount(99); // sentinel proving already-loaded cards are skipped
        var cardB = new FolderViewItem { FolderPath = dirB, DisplayName = "CountB" };
        var items = new[] { cardA, cardB };

        var version = 1;
        var coordinator = new FolderCardCountCoordinator(
            new ImmediateDispatcher(),
            () => null,
            () => version,
            () => new ImageDisplayRange(0, 2));

        coordinator.StartWorkers(version, items, isVirtual: false, CancellationToken.None, skipLoaded: true);

        await WaitUntilAsync(() => cardB.IsMediaCountLoaded, "new folder card count loaded");
        await Task.Delay(80);
        Assert.Equal(99, cardA.MediaCount);
        Assert.Equal(2, cardB.MediaCount);
    }

    [Fact]
    public async Task FolderWatcherCoordinator_CoalescesEventsWithoutCancelingInFlightRefresh()
    {
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCount = 0;
        var observedCanceledToken = false;

        var dispatcher = new ImmediateDispatcher();
        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "watcher-cache")).FullName;
        using var thumbCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);

        var watcher = new FolderWatcherCoordinator(
            thumbCache,
            dispatcher,
            () => _root,
            () => false,
            _ => { },
            () => { },
            _ => Task.CompletedTask,
            async ct =>
            {
                var run = Interlocked.Increment(ref refreshCount);
                if (run == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (ct.IsCancellationRequested)
                        observedCanceledToken = true;
                }
                else if (run == 2)
                {
                    secondCompleted.TrySetResult();
                }
            },
            (name, ct, work) =>
            {
                _ = Task.Run(async () =>
                {
                    try { await work(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                });
            });

        watcher.QueueRefreshForEvent(Path.Combine(_root, "NewDir1"), force: true, debounceMs: 15);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Burst of new events while first refresh is in flight must NOT cancel run #1,
        // and should coalesce into exactly one follow-up refresh (#2).
        for (var i = 0; i < 5; i++)
            watcher.QueueRefreshForEvent(Path.Combine(_root, $"NewDir_Burst_{i}"), force: true, debounceMs: 15);

        releaseFirst.TrySetResult();
        await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(60);

        Assert.False(observedCanceledToken);
        Assert.Equal(2, Volatile.Read(ref refreshCount));
        watcher.Stop();
    }

    [Fact]
    public async Task SameFolderRefresh_DoesNotClearExistingCardsWhenCanceledOrUnchanged()
    {
        using var ctx = new MainWindowTestContext();
        var parent = ctx.CreateEmptyTempFolder("SameFolderParent");
        var alpha = Directory.CreateDirectory(Path.Combine(parent, "Alpha")).FullName;
        var beta = Directory.CreateDirectory(Path.Combine(parent, "Beta")).FullName;
        using (var bmp = new SkiaSharp.SKBitmap(16, 16))
        {
            using var canvas = new SkiaSharp.SKCanvas(bmp);
            canvas.Clear(SkiaSharp.SKColors.CornflowerBlue);
            using var encoded = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
            File.WriteAllBytes(Path.Combine(alpha, "cover.png"), encoded.ToArray());
        }

        await ctx.ViewModel.LoadFolderAsync(parent);
        await WaitUntilAsync(() => ctx.ViewModel.FolderItems.Count == 2 && ctx.ViewModel.FolderItems[0].HasThumbnail,
            "initial folder cards and cover loaded");

        var originalAlpha = ctx.ViewModel.FolderItems[0];
        var originalCoverBytes = originalAlpha.ThumbnailData;
        Assert.NotNull(originalCoverBytes);
        originalAlpha.SetMediaCount(7);

        var willReplaceCount = 0;
        var replacedCount = 0;
        ctx.ViewModel.FolderItemsWillReplace += () => willReplaceCount++;
        ctx.ViewModel.FolderItemsReplaced += () => replacedCount++;

        // 1. Pre-canceled same-folder refresh must NOT clear FolderItems.
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await ctx.ViewModel.RefreshFolderItemsAsync(canceled.Token);
        }
        Assert.Equal(2, ctx.ViewModel.FolderItems.Count);
        Assert.Same(originalAlpha, ctx.ViewModel.FolderItems[0]);

        // 2. Unchanged same-folder refresh must be a zero-mutation no-op.
        await ctx.ViewModel.RefreshFolderItemsAsync();
        Assert.Equal(0, willReplaceCount);
        Assert.Equal(0, replacedCount);
        Assert.Equal(2, ctx.ViewModel.FolderItems.Count);
        Assert.Same(originalAlpha, ctx.ViewModel.FolderItems[0]);

        // 3. Adding a new directory reuses Alpha/Beta instances and raises anchor hooks once.
        var gamma = Directory.CreateDirectory(Path.Combine(parent, "Gamma")).FullName;
        await ctx.ViewModel.RefreshFolderItemsAsync();
        Assert.Equal(1, willReplaceCount);
        Assert.Equal(1, replacedCount);
        Assert.Equal(3, ctx.ViewModel.FolderItems.Count);
        Assert.Same(originalAlpha, ctx.ViewModel.FolderItems[0]);
        Assert.Equal(7, ctx.ViewModel.FolderItems[0].MediaCount);
        Assert.Same(originalCoverBytes, ctx.ViewModel.FolderItems[0].ThumbnailData);
        Assert.Equal(beta, ctx.ViewModel.FolderItems[1].FolderPath);
        Assert.Equal(gamma, ctx.ViewModel.FolderItems[2].FolderPath);
    }

    [Fact]
    public async Task ContinuousGeometryCoordinator_PreserveExistingUntilReady_SwapsAtomicallyAndKeepsThumbnails()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "ContSwap")).FullName;
        var files = new List<string>
        {
            Path.Combine(dir, "1.png"),
            Path.Combine(dir, "2.png"),
            Path.Combine(dir, "3.png")
        };
        foreach (var file in files)
            File.WriteAllBytes(file, [1, 2, 3]);

        var metaRepo = DispatchProxy.Create<IImageMetaRepository, TestMetaProxy>();
        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "cont-cache")).FullName;
        using var thumbCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);
        var dispatcher = new ImmediateDispatcher();

        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? itemSource = null;

        var coordinator = new ContinuousDisplayGeometryCoordinator(
            metaRepo,
            thumbCache,
            videoService: null,
            dispatcher,
            () => files,
            paths => paths.ToDictionary(p => p, _ => (200, 200), StringComparer.OrdinalIgnoreCase),
            () => 1,
            () => "None",
            () => 160,
            () => 1.0,
            () => ImageDisplayMode.Continuous,
            () => 0,
            () => snapshot,
            next => snapshot = next,
            next => geometry = next,
            () => itemSource,
            next => itemSource = next,
            _ => { },
            () => { },
            () => { },
            _ => [],
            _ => { },
            _ => false,
            () => null);

        Assert.True(await coordinator.PrepareAsync(800));
        Assert.NotNull(geometry);
        Assert.NotNull(itemSource);

        // Materialize item 0 and attach decoded thumbnail bytes.
        var initialItem0 = (ImageViewItem)itemSource![0]!;
        initialItem0.ThumbnailData = [42, 43, 44];
        initialItem0.ThumbnailVersion = "v1";
        initialItem0.IsLoaded = true;

        var geometryWasClearedMidFlight = false;
        var itemSourceWasClearedMidFlight = false;
        var previousGeometry = geometry;

        // Add a 4th image and swap with preserveExistingUntilReady: true.
        var file4 = Path.Combine(dir, "4.png");
        File.WriteAllBytes(file4, [4, 5, 6]);
        files = [files[0], files[1], files[2], file4];

        var swapCoordinator = new ContinuousDisplayGeometryCoordinator(
            metaRepo,
            thumbCache,
            videoService: null,
            dispatcher,
            () => files,
            paths => paths.ToDictionary(p => p, _ => (200, 200), StringComparer.OrdinalIgnoreCase),
            () => 1,
            () => "None",
            () => 160,
            () => 1.0,
            () => ImageDisplayMode.Continuous,
            () => 0,
            () => snapshot,
            next => snapshot = next,
            next =>
            {
                if (next is null) geometryWasClearedMidFlight = true;
                geometry = next;
            },
            () => itemSource,
            next =>
            {
                if (next is null) itemSourceWasClearedMidFlight = true;
                itemSource = next;
            },
            _ => { },
            () => { },
            () => { },
            _ => [],
            _ => { },
            _ => false,
            () => null);

        Assert.True(await swapCoordinator.PrepareAsync(800, CancellationToken.None, preserveExistingUntilReady: true));
        Assert.False(geometryWasClearedMidFlight);
        Assert.False(itemSourceWasClearedMidFlight);
        Assert.NotSame(previousGeometry, geometry);
        Assert.Equal(4, itemSource!.Count);

        var swappedItem0 = (ImageViewItem)itemSource[0]!;
        Assert.True(swappedItem0.IsLoaded);
        Assert.Equal([42, 43, 44], swappedItem0.ThumbnailData);
        Assert.Equal("v1", swappedItem0.ThumbnailVersion);
    }

    [Fact]
    public async Task PreviewFileChangeCoordinator_SoftRefreshesAndIgnoresTempAndUnchangedOverflow()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "PreviewSoft")).FullName;
        var img1 = Path.Combine(dir, "a.png");
        var img2 = Path.Combine(dir, "b.png");
        File.WriteAllBytes(img1, [1, 2, 3, 4]);
        File.WriteAllBytes(img2, [5, 6, 7, 8]);

        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "preview-cache")).FullName;
        using var thumbCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);
        var dispatcher = new ImmediateDispatcher();
        using var pageManager = new PageManager(thumbCache, new FakeFolderRepository(), DispatchProxy.Create<IImageMetaRepository, TestMetaProxy>(), dispatcher);

        var v1 = thumbCache.GetPreviewVersion(img1);
        var v2 = thumbCache.GetPreviewVersion(img2);
        var item1 = new ImageViewItem
        {
            FilePath = img1,
            FileName = "a.png",
            ThumbnailData = [10, 20, 30],
            ThumbnailVersion = v1,
            IsLoaded = true
        };
        var item2 = new ImageViewItem
        {
            FilePath = img2,
            FileName = "b.png",
            ThumbnailData = [40, 50, 60],
            ThumbnailVersion = v2,
            IsLoaded = true
        };
        var allItems = new[] { item1, item2 };
        var refreshedDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var coordinator = new PreviewFileChangeCoordinator(
            thumbCache,
            dispatcher,
            pageManager,
            () => null,
            () => false,
            () => dir,
            () => CancellationToken.None,
            () => allItems,
            () => null,
            () => false,
            () => null,
            targets => allItems.Where(i => targets.Contains(i.FilePath)),
            (_, _) => { },
            (_, _) => { },
            () => default,
            () => Array.Empty<FolderViewItem>(),
            () => 1,
            () => 240,
            (_, _, _, _, _) => Task.CompletedTask,
            () =>
            {
                refreshedDone.TrySetResult();
                return Task.CompletedTask;
            },
            (name, ct, work) =>
            {
                _ = Task.Run(async () =>
                {
                    try { await work(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                });
            });

        // 1. Temporary download files are ignored completely (no work queued).
        coordinator.QueueInvalidation(Path.Combine(dir, "dl.crdownload"), debounceMs: 5);
        await Task.Delay(40);
        Assert.False(refreshedDone.Task.IsCompleted);

        // 2. Direct media change soft-refreshes item1 WITHOUT clearing its existing ThumbnailData.
        coordinator.QueueInvalidation(img1, debounceMs: 10);
        await refreshedDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(item1.IsRefreshingThumbnail);
        Assert.NotNull(item1.ThumbnailData);
        Assert.Equal([10, 20, 30], item1.ThumbnailData);
        Assert.False(item2.IsRefreshingThumbnail);

        // 3. Overflow with >MaxQueuedPaths unrelated paths must NOT invalidate unchanged item2.
        refreshedDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var i = 0; i < PreviewFileChangeCoordinator.MaxQueuedPaths + 5; i++)
            coordinator.QueueInvalidation(Path.Combine(dir, $"unrelated_{i}.png"), debounceMs: 25);

        await refreshedDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(item2.IsRefreshingThumbnail);
        Assert.Equal([40, 50, 60], item2.ThumbnailData);
        Assert.Equal(v2, item2.ThumbnailVersion);
        coordinator.Stop();
    }

    [Fact]
    public void GalleryScrollAnchorCoordinator_PreservesFolderAndMediaOffsetsAccurately()
    {
        // Folder card shifted down by 1 row (+180 DIP) when new folders inserted above.
        var restoredFolderOffset = GalleryScrollAnchorCoordinator.ComputeFolderCardRestoredOffset(
            panelContentY: 30,
            newItemY: 3780,
            relativeY: 20,
            extentHeight: 20000,
            viewportHeight: 900);
        Assert.Equal(3790, restoredFolderOffset);

        // Viewing media section below folder grid when folder grid grows by +360 DIP.
        var restoredMediaOffset = GalleryScrollAnchorCoordinator.ComputeMediaSectionRestoredOffset(
            previousOffsetY: 5400,
            previousMediaOffsetY: 4800,
            newMediaOffsetY: 5160,
            extentHeight: 15000,
            viewportHeight: 900);
        Assert.Equal(5760, restoredMediaOffset);

        // User scrolled inside folder section above media panel -> media panel is NOT in viewport.
        Assert.False(GalleryScrollAnchorCoordinator.IsMediaPanelInViewport(
            offsetY: 1200,
            mediaPanelContentY: 5000,
            viewportHeight: 900));
        Assert.True(GalleryScrollAnchorCoordinator.IsMediaPanelInViewport(
            offsetY: 4500,
            mediaPanelContentY: 5000,
            viewportHeight: 900));

        // Anchor path resolution: moved path finds new index; deleted path clamps safely.
        var paths = new[] { @"E:\a", @"E:\b", @"E:\c", @"E:\d" };
        Assert.Equal(2, GalleryScrollAnchorCoordinator.ResolveAnchorPathIndex(paths, @"E:\c", fallbackIndex: 1));
        Assert.Equal(3, GalleryScrollAnchorCoordinator.ResolveAnchorPathIndex(paths, @"E:\deleted", fallbackIndex: 10));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for: {description}");
            await Task.Delay(15);
        }
    }
}
