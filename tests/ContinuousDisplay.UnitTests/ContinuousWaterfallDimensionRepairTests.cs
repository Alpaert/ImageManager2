using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.App.Gallery;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Services;
using SkiaSharp;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class ContinuousWaterfallDimensionRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "ImageManager_WaterfallDimRepairTests_" + Guid.NewGuid().ToString("N"));

    public ContinuousWaterfallDimensionRepairTests()
    {
        Directory.CreateDirectory(_root);
    }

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
    public async Task PrepareAsync_HorizontalWaterfall_ProbesMissingNewImageHeadersInlineForImmediateWaterfallLayout()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "Inline")).FullName;
        var wide = WritePng(Path.Combine(dir, "wide.png"), 400, 100);
        var portrait = WritePng(Path.Combine(dir, "portrait.png"), 100, 400);
        var square = WritePng(Path.Combine(dir, "square.png"), 200, 200);
        var files = new List<string> { wide, portrait, square };

        var metaRepo = RecordingMetaProxy.Create();
        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "cache-inline")).FullName;
        using var thumbCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);

        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? itemSource = null;

        var coordinator = CreateCoordinator(
            metaRepo.Proxy,
            thumbCache,
            videoService: null,
            () => files,
            () => "Horizontal",
            () => snapshot,
            next => snapshot = next,
            () => geometry,
            next => geometry = next,
            () => itemSource,
            next => itemSource = next);

        Assert.True(await coordinator.PrepareAsync(800));
        Assert.Null(coordinator.ActiveDimensionRepairTask);
        Assert.NotNull(snapshot);
        Assert.NotNull(geometry);
        Assert.Equal(3, snapshot!.DimensionHitCount);
        Assert.Equal(new ImageDisplayItemSize(400, 100), snapshot.Sizes[0]);
        Assert.Equal(new ImageDisplayItemSize(100, 400), snapshot.Sizes[1]);
        Assert.Equal(new ImageDisplayItemSize(200, 200), snapshot.Sizes[2]);

        Assert.True(geometry!.TryGetItemRect(0, out var wideRect));
        Assert.True(geometry.TryGetItemRect(1, out var portraitRect));
        Assert.True(geometry.TryGetItemRect(2, out var squareRect));
        Assert.True(wideRect.Width > squareRect.Width, "Wide image should be wider than square image on first display");
        Assert.True(squareRect.Width > portraitRect.Width, "Square image should be wider than portrait image on first display");

        // Fire-and-forget DB persistence should record all 3 probed dimensions.
        var persistedDeadline = DateTime.UtcNow.AddSeconds(3);
        while (metaRepo.PersistedDimensions.Count < 3 && DateTime.UtcNow < persistedDeadline)
            await Task.Delay(15);
        Assert.Equal((400, 100), metaRepo.PersistedDimensions[wide]);
        Assert.Equal((100, 400), metaRepo.PersistedDimensions[portrait]);
        Assert.Equal((200, 200), metaRepo.PersistedDimensions[square]);
    }

    [Fact]
    public async Task PrepareAsync_WhenMissingImagesExceedInlineLimit_ProbesTopInlineAndRepairsRestInPlaceWithoutClearingItemSource()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "Overflow")).FullName;
        var files = new List<string>
        {
            WritePng(Path.Combine(dir, "01_wide.png"), 400, 100),
            WritePng(Path.Combine(dir, "02_tall.png"), 100, 400),
            WritePng(Path.Combine(dir, "03_wide.png"), 300, 100),
            WritePng(Path.Combine(dir, "04_tall.png"), 100, 300),
            WritePng(Path.Combine(dir, "05_square.png"), 200, 200)
        };

        var metaRepo = RecordingMetaProxy.Create();
        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "cache-overflow")).FullName;
        using var innerCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);
        using var backgroundGate = new ManualResetEventSlim(initialState: false);
        var gatedCache = new CountingThumbnailCacheService(innerCache, gateAfterCount: 2, gate: backgroundGate);

        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? itemSource = null;
        var beforeHooks = 0;
        var afterHooks = 0;

        var coordinator = CreateCoordinator(
            metaRepo.Proxy,
            gatedCache,
            videoService: null,
            () => files,
            () => "Horizontal",
            () => snapshot,
            next => snapshot = next,
            () => geometry,
            next => geometry = next,
            () => itemSource,
            next => itemSource = next,
            onBeforeInPlace: () => beforeHooks++,
            onAfterInPlace: () => afterHooks++,
            inlineImageProbeLimit: 2,
            backgroundBatchSize: 2);

        Assert.True(await coordinator.PrepareAsync(900));
        Assert.NotNull(snapshot);
        Assert.NotNull(itemSource);
        var initialSource = itemSource!;
        var initialGeometry = geometry!;

        // Top 2 images were probed inline before initial render; the rest wait for background repair.
        Assert.Equal(2, snapshot!.DimensionHitCount);
        Assert.Equal(new ImageDisplayItemSize(400, 100), snapshot.Sizes[0]);
        Assert.Equal(new ImageDisplayItemSize(100, 400), snapshot.Sizes[1]);
        Assert.Equal(new ImageDisplayItemSize(0, 0), snapshot.Sizes[3]);

        // Materialize items 0 and 3 and attach a loaded thumbnail to item 0 to prove zero-flash preservation.
        var item0 = (ImageViewItem)initialSource[0]!;
        item0.ThumbnailData = [11, 22, 33];
        item0.IsLoaded = true;
        var item3 = (ImageViewItem)initialSource[3]!;
        Assert.Equal(1, item3.Width);
        Assert.Equal(1, item3.Height);

        var repairTask = coordinator.ActiveDimensionRepairTask;
        Assert.NotNull(repairTask);
        backgroundGate.Set();
        await repairTask!.WaitAsync(TimeSpan.FromSeconds(5));

        // Background repair updated geometry and sizes in-place without recreating itemSource.
        Assert.Same(initialSource, itemSource);
        Assert.NotSame(initialGeometry, geometry);
        Assert.True(beforeHooks >= 1);
        Assert.Equal(beforeHooks, afterHooks);
        Assert.Equal([11, 22, 33], item0.ThumbnailData);
        Assert.Equal(100, item3.Width);
        Assert.Equal(300, item3.Height);

        Assert.Equal(5, snapshot.DimensionHitCount);
        Assert.Equal(new ImageDisplayItemSize(300, 100), snapshot.Sizes[2]);
        Assert.Equal(new ImageDisplayItemSize(100, 300), snapshot.Sizes[3]);
        Assert.Equal(new ImageDisplayItemSize(200, 200), snapshot.Sizes[4]);
        Assert.Equal((100, 300), metaRepo.PersistedDimensions[files[3]]);
    }

    [Fact]
    public async Task PrepareAsync_CorruptImageFile_DoesNotRetryUntilFileChanges()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "Corrupt")).FullName;
        var corruptFile = Path.Combine(dir, "broken.png");
        File.WriteAllBytes(corruptFile, [0x01, 0x02, 0x03]);
        var files = new List<string> { corruptFile };

        var metaRepo = RecordingMetaProxy.Create();
        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "cache-corrupt")).FullName;
        using var innerCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);
        var countingCache = new CountingThumbnailCacheService(innerCache);

        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? itemSource = null;

        var coordinator = CreateCoordinator(
            metaRepo.Proxy,
            countingCache,
            videoService: null,
            () => files,
            () => "Vertical",
            () => snapshot,
            next => snapshot = next,
            () => geometry,
            next => geometry = next,
            () => itemSource,
            next => itemSource = next);

        Assert.True(await coordinator.PrepareAsync(800));
        Assert.Equal(1, countingCache.HeaderProbeCount);
        Assert.Equal(0, snapshot!.DimensionHitCount);
        Assert.Null(coordinator.ActiveDimensionRepairTask);

        // Second prepare on unchanged corrupt file must skip header re-probing.
        Assert.True(await coordinator.PrepareAsync(800));
        Assert.Equal(1, countingCache.HeaderProbeCount);

        // Once the file finishes writing (real PNG with newer mtime), it is automatically probed again.
        WritePng(corruptFile, 320, 160);
        File.SetLastWriteTimeUtc(corruptFile, DateTime.UtcNow.AddSeconds(5));

        Assert.True(await coordinator.PrepareAsync(800));
        Assert.Equal(2, countingCache.HeaderProbeCount);
        Assert.Equal(1, snapshot.DimensionHitCount);
        Assert.Equal(new ImageDisplayItemSize(320, 160), snapshot.Sizes[0]);
    }

    [Fact]
    public async Task PrepareAsync_GridMode_SkipsUnnecessarySourceHeaderProbing()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "Grid")).FullName;
        var image = WritePng(Path.Combine(dir, "grid.png"), 400, 100);
        var files = new List<string> { image };

        var metaRepo = RecordingMetaProxy.Create();
        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "cache-grid")).FullName;
        using var innerCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);
        var countingCache = new CountingThumbnailCacheService(innerCache);

        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? itemSource = null;

        var coordinator = CreateCoordinator(
            metaRepo.Proxy,
            countingCache,
            videoService: null,
            () => files,
            () => "None",
            () => snapshot,
            next => snapshot = next,
            () => geometry,
            next => geometry = next,
            () => itemSource,
            next => itemSource = next);

        Assert.True(await coordinator.PrepareAsync(800));
        Assert.Equal(0, countingCache.HeaderProbeCount);
        Assert.Null(coordinator.ActiveDimensionRepairTask);
    }

    [Fact]
    public async Task PrepareAsync_VideoDimensionRepair_UpdatesSnapshotInPlaceWithAnchorHooks()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "Video")).FullName;
        var videoFile = Path.Combine(dir, "clip.mp4");
        File.WriteAllBytes(videoFile, [0x00, 0x01, 0x02]);
        var files = new List<string> { videoFile };

        var metaRepo = RecordingMetaProxy.Create();
        var cacheDir = Directory.CreateDirectory(Path.Combine(_root, "cache-video")).FullName;
        using var thumbCache = new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);
        var videoGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var videoService = StubVideoProxy.Create(
            new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase)
            {
                [videoFile] = (1920, 1080)
            },
            videoGate.Task);

        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? itemSource = null;
        var beforeHooks = 0;
        var afterHooks = 0;

        var coordinator = CreateCoordinator(
            metaRepo.Proxy,
            thumbCache,
            videoService,
            () => files,
            () => "Horizontal",
            () => snapshot,
            next => snapshot = next,
            () => geometry,
            next => geometry = next,
            () => itemSource,
            next => itemSource = next,
            onBeforeInPlace: () => beforeHooks++,
            onAfterInPlace: () => afterHooks++);

        Assert.True(await coordinator.PrepareAsync(800));
        var initialSource = itemSource!;
        var videoItem = (ImageViewItem)initialSource[0]!;
        Assert.Equal(0, snapshot!.DimensionHitCount);

        var repairTask = coordinator.ActiveDimensionRepairTask;
        Assert.NotNull(repairTask);
        videoGate.TrySetResult();
        await repairTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(initialSource, itemSource);
        Assert.Equal(1, beforeHooks);
        Assert.Equal(1, afterHooks);
        Assert.Equal(1, snapshot.DimensionHitCount);
        Assert.Equal(new ImageDisplayItemSize(1920, 1080), snapshot.Sizes[0]);
        Assert.Equal(1920, videoItem.Width);
        Assert.Equal(1080, videoItem.Height);
        Assert.Equal((1920, 1080), metaRepo.PersistedDimensions[videoFile]);
    }

    private static ContinuousDisplayGeometryCoordinator CreateCoordinator(
        IImageMetaRepository metaRepo,
        IThumbnailCacheService thumbCache,
        IVideoService? videoService,
        Func<IReadOnlyList<string>> getFiles,
        Func<string> getWaterfallMode,
        Func<ContinuousDisplayGeometrySnapshot?> getSnapshot,
        Action<ContinuousDisplayGeometrySnapshot?> setSnapshot,
        Func<ImageDisplayGeometryIndex?> getGeometry,
        Action<ImageDisplayGeometryIndex?> setGeometry,
        Func<ContinuousImageItemSource?> getItemSource,
        Action<ContinuousImageItemSource?> setItemSource,
        Action? onBeforeInPlace = null,
        Action? onAfterInPlace = null,
        int inlineImageProbeLimit = ContinuousMediaDimensionProber.DefaultInlineImageProbeLimit,
        int backgroundBatchSize = ContinuousMediaDimensionProber.DefaultBackgroundBatchSize)
    {
        return new ContinuousDisplayGeometryCoordinator(
            metaRepo,
            thumbCache,
            videoService,
            new ImmediateTestDispatcher(),
            getFiles,
            _ => new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase),
            () => 1,
            getWaterfallMode,
            () => 160,
            () => 1.0,
            () => ImageDisplayMode.Continuous,
            () => 0,
            getSnapshot,
            setSnapshot,
            setGeometry,
            getItemSource,
            setItemSource,
            _ => { },
            () => { },
            () => { },
            _ => [],
            _ => { },
            _ => false,
            () => null,
            getGeometryIndex: getGeometry,
            onBeforeInPlaceGeometryUpdate: onBeforeInPlace,
            onAfterInPlaceGeometryUpdate: onAfterInPlace,
            inlineImageProbeLimit: inlineImageProbeLimit,
            backgroundDimensionBatchSize: backgroundBatchSize);
    }

    private static string WritePng(string path, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
        return path;
    }

    private sealed class ImmediateTestDispatcher : IDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task<T> InvokeAsync<T>(Func<T> func) => Task.FromResult(func());
        public Task InvokeAsync(Func<Task> func) => func();
        public Task<T> InvokeAsync<T>(Func<Task<T>> func) => func();
    }

    private sealed class CountingThumbnailCacheService : IThumbnailCacheService
    {
        private readonly IThumbnailCacheService _inner;
        private readonly int _gateAfterCount;
        private readonly ManualResetEventSlim? _gate;
        private int _headerProbeCount;

        public CountingThumbnailCacheService(
            IThumbnailCacheService inner,
            int gateAfterCount = int.MaxValue,
            ManualResetEventSlim? gate = null)
        {
            _inner = inner;
            _gateAfterCount = gateAfterCount;
            _gate = gate;
        }

        public int HeaderProbeCount => Volatile.Read(ref _headerProbeCount);
        public string CacheDirectory { get => _inner.CacheDirectory; set => _inner.CacheDirectory = value; }
        public long EstimatedMemoryBytes => _inner.EstimatedMemoryBytes;
        public Task<(byte[]? Data, int Width, int Height)> GetOrCreateThumbnailAsync(string filePath, int decodeWidth, CancellationToken ct = default)
            => _inner.GetOrCreateThumbnailAsync(filePath, decodeWidth, ct);
        public Task ClearAsync() => _inner.ClearAsync();
        public void Trim(long maxBytes, string? protectedKey = null) => _inner.Trim(maxBytes, protectedKey);
        public void MoveDiskCache(string oldPath, string newPath) => _inner.MoveDiskCache(oldPath, newPath);
        public void InvalidateThumbnail(string filePath) => _inner.InvalidateThumbnail(filePath);
        public (int Width, int Height) GetDimensions(string filePath) => _inner.GetDimensions(filePath);
        public (int Width, int Height) GetDimensionsOrUnknown(string filePath)
        {
            var count = Interlocked.Increment(ref _headerProbeCount);
            if (_gate is not null && count > _gateAfterCount)
                _gate.Wait(TimeSpan.FromSeconds(5));
            return _inner.GetDimensionsOrUnknown(filePath);
        }
        public byte[]? DecodeForHashInput(string filePath, int maxSize = 256) => _inner.DecodeForHashInput(filePath, maxSize);
        public Task<Dictionary<string, (int Width, int Height)>> GetCachedDimensionsAsync(IReadOnlyCollection<string> filePaths, CancellationToken ct = default)
            => _inner.GetCachedDimensionsAsync(filePaths, ct);
    }

    public class RecordingMetaProxy : DispatchProxy
    {
        public IImageMetaRepository Proxy => (IImageMetaRepository)(object)this;
        public ConcurrentDictionary<string, (int Width, int Height)> PersistedDimensions { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public static RecordingMetaProxy Create()
        {
            var proxy = DispatchProxy.Create<IImageMetaRepository, RecordingMetaProxy>();
            return (RecordingMetaProxy)(object)proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IImageMetaReadRepository.GetDimensionsByPathsAsync))
                return Task.FromResult(new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase));

            if (targetMethod?.Name == nameof(IImageMetaWriteRepository.UpdateDimensionsByPathsAsync) &&
                args is [IReadOnlyDictionary<string, (int Width, int Height)> updates])
            {
                foreach (var (path, size) in updates)
                    PersistedDimensions[path] = size;
                return Task.CompletedTask;
            }

            if (targetMethod is null)
                return null;
            if (targetMethod.ReturnType == typeof(Task))
                return Task.CompletedTask;
            if (targetMethod.ReturnType.IsValueType)
                return Activator.CreateInstance(targetMethod.ReturnType);
            return null;
        }
    }

    public class StubVideoProxy : DispatchProxy
    {
        private Dictionary<string, (int Width, int Height)> _sizes = new(StringComparer.OrdinalIgnoreCase);
        private Task? _gate;

        public static IVideoService Create(Dictionary<string, (int Width, int Height)> sizes, Task? gate = null)
        {
            var proxy = DispatchProxy.Create<IVideoService, StubVideoProxy>();
            var instance = (StubVideoProxy)(object)proxy;
            instance._sizes = sizes;
            instance._gate = gate;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IVideoService.TryGetDisplayDimensionsAsync) &&
                args is [string path, ..])
            {
                return ResolveAsync(path);
            }

            if (targetMethod is null)
                return null;
            if (targetMethod.ReturnType == typeof(Task))
                return Task.CompletedTask;
            if (targetMethod.ReturnType.IsValueType)
                return Activator.CreateInstance(targetMethod.ReturnType);
            return null;
        }

        private async Task<(int Width, int Height)?> ResolveAsync(string path)
        {
            if (_gate is not null)
                await _gate.ConfigureAwait(false);
            return _sizes.TryGetValue(path, out var size) ? size : null;
        }
    }
}
