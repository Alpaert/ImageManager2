using System.Reflection;
using ImageManager.App;
using ImageManager.App.Gallery;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class ContinuousDeletionGeometryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "ImageManager-DeletionGeometryTests-" + Guid.NewGuid().ToString("N"));

    public ContinuousDeletionGeometryTests()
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
        catch
        {
            // Ignore temp directory cleanup failures in tests.
        }
    }

    [Fact]
    public async Task ReflowAsync_UpdatesSnapshotGeometryAndReusesFrozenCollections()
    {
        var files = CreateFileList(8);
        var dimensions = files.ToDictionary(p => p, _ => (1200, 800), StringComparer.OrdinalIgnoreCase);
        using var thumbCache = CreateThumbCache("reflow-sync");
        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? source = null;

        var coordinator = CreateCoordinator(
            dimensions,
            thumbCache,
            videoService: null,
            new ImmediateDispatcher(),
            () => files,
            () => "Horizontal",
            () => 160,
            () => 1.0,
            () => snapshot,
            next => snapshot = next,
            () => geometry,
            next => geometry = next,
            () => source,
            next => source = next);

        Assert.True(await coordinator.PrepareAsync(614));
        var initialSnapshot = snapshot!;
        Assert.Equal(614, initialSnapshot.GeometryIndex.Options.ContainerWidth);

        Assert.True(await coordinator.ReflowAsync(1334));

        Assert.NotNull(snapshot);
        Assert.NotSame(initialSnapshot, snapshot);
        Assert.True(snapshot!.HasSameData(initialSnapshot));
        Assert.Same(initialSnapshot.Paths, snapshot.Paths);
        Assert.Same(initialSnapshot.Sizes, snapshot.Sizes);
        Assert.Same(geometry, snapshot.GeometryIndex);
        Assert.Equal(1334, snapshot.GeometryIndex.Options.ContainerWidth);
        Assert.Equal(1334, geometry!.Options.ContainerWidth);
    }

    [Fact]
    public async Task ApplyDeletionAsync_AfterReflowAndZoom_PreservesLatestWidthAndZoomAcrossRepeatedDeletions()
    {
        var files = CreateFileList(30);
        var dimensions = files.ToDictionary(p => p, _ => (900, 1200), StringComparer.OrdinalIgnoreCase);
        using var thumbCache = CreateThumbCache("delete-repeat");
        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? source = null;
        double baseWidth = 160;
        double gridAspect = 1.0;

        var coordinator = CreateCoordinator(
            dimensions,
            thumbCache,
            videoService: null,
            new ImmediateDispatcher(),
            () => files,
            () => "Horizontal",
            () => baseWidth,
            () => gridAspect,
            () => snapshot,
            next => snapshot = next,
            () => geometry,
            next => geometry = next,
            () => source,
            next => source = next);

        // Initial build at narrow startup width (like default 1200 window before maximize/StartupWidth).
        Assert.True(await coordinator.PrepareAsync(614));
        var initialSource = source!;

        // Resize to wide viewport and adjust thumbnail zoom.
        baseWidth = 210;
        gridAspect = 1.25;
        Assert.True(await coordinator.ReflowAsync(1334));

        // First single-file deletion must keep 1334 width and 210 base width.
        var delete1 = new HashSet<string>([files[0]], StringComparer.OrdinalIgnoreCase);
        files = files.Where(p => !delete1.Contains(p)).ToList();
        Assert.True(await coordinator.ApplyDeletionAsync(source!, snapshot!, delete1));
        Assert.Same(initialSource, source);
        Assert.Equal(29, source!.Count);
        Assert.Equal(1334, geometry!.Options.ContainerWidth);
        Assert.Equal(1334, snapshot!.GeometryIndex.Options.ContainerWidth);
        Assert.Equal(210, geometry.Options.ThumbnailBaseWidth);
        Assert.Equal(1.25, geometry.Options.GridAspectRatio);

        // Adjust zoom without explicit reflow yet, then delete a second file.
        baseWidth = 185;
        var delete2 = new HashSet<string>([files[0]], StringComparer.OrdinalIgnoreCase);
        files = files.Where(p => !delete2.Contains(p)).ToList();
        Assert.True(await coordinator.ApplyDeletionAsync(source!, snapshot!, delete2));
        Assert.Equal(28, source!.Count);
        Assert.Equal(1334, geometry!.Options.ContainerWidth);
        Assert.Equal(185, geometry.Options.ThumbnailBaseWidth);
        Assert.Equal(185, snapshot!.GeometryIndex.Options.ThumbnailBaseWidth);

        // Bulk deletion (> 16 items triggers Reset compaction path) also keeps latest width & zoom.
        var bulkDelete = files.Take(18).ToHashSet(StringComparer.OrdinalIgnoreCase);
        files = files.Where(p => !bulkDelete.Contains(p)).ToList();
        Assert.True(await coordinator.ApplyDeletionAsync(source!, snapshot!, bulkDelete));
        Assert.Equal(10, source!.Count);
        Assert.Equal(1334, geometry!.Options.ContainerWidth);
        Assert.Equal(1334, snapshot!.GeometryIndex.Options.ContainerWidth);
        Assert.Equal(185, geometry.Options.ThumbnailBaseWidth);
    }

    [Fact]
    public async Task ApplyDeletionAsync_ConcurrentReflowDuringBuild_RetriesAndCommitsLatestWidth()
    {
        var files = CreateFileList(6);
        var dimensions = files.ToDictionary(p => p, _ => (1600, 900), StringComparer.OrdinalIgnoreCase);
        using var thumbCache = CreateThumbCache("delete-concurrent-reflow");
        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? source = null;
        var injectReflowOnFirstCheck = false;
        var geometryReads = 0;

        ContinuousDisplayGeometryCoordinator? coordinator = null;
        coordinator = CreateCoordinator(
            dimensions,
            thumbCache,
            videoService: null,
            new ImmediateDispatcher(),
            () => files,
            () => "Horizontal",
            () => 160,
            () => 1.0,
            () => snapshot,
            next => snapshot = next,
            () =>
            {
                var current = geometry;
                // Simulate a ReflowAsync landing right between the first option read and post-Task.Run check.
                if (injectReflowOnFirstCheck && Interlocked.Increment(ref geometryReads) == 2 && snapshot is not null)
                {
                    var resizedOptions = current!.Options with { ContainerWidth = 1480 };
                    var resizedGeometry = ImageDisplayGeometryIndex.Build(snapshot.Sizes, resizedOptions);
                    snapshot = snapshot.WithUpdatedGeometry(resizedGeometry);
                    geometry = resizedGeometry;
                    return resizedGeometry;
                }
                return current;
            },
            next => geometry = next,
            () => source,
            next => source = next);

        Assert.True(await coordinator.PrepareAsync(614));
        var staleSnapshotCapturedBeforeReflow = snapshot!;
        var originalSource = source!;

        // Simulate a reflow happening right after caller captured the snapshot.
        Assert.True(await coordinator.ReflowAsync(1200));

        // Now delete while another concurrent resize to 1480 lands mid-Task.Run.
        injectReflowOnFirstCheck = true;
        var deleted = new HashSet<string>([files[1]], StringComparer.OrdinalIgnoreCase);
        files = files.Where(p => !deleted.Contains(p)).ToList();

        var applied = await coordinator.ApplyDeletionAsync(originalSource, staleSnapshotCapturedBeforeReflow, deleted);

        Assert.True(applied);
        Assert.Same(originalSource, source);
        Assert.Equal(5, source!.Count);
        Assert.Equal(1480, geometry!.Options.ContainerWidth);
        Assert.Equal(1480, snapshot!.GeometryIndex.Options.ContainerWidth);
    }

    [Fact]
    public async Task PublishRepairedDimensionsAsync_ConcurrentReflow_DoesNotDropRepairedSizes()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "video-concurrent")).FullName;
        var videoFile = Path.Combine(dir, "clip.mp4");
        File.WriteAllBytes(videoFile, [0x01, 0x02, 0x03]);
        var files = new List<string> { videoFile };
        using var thumbCache = CreateThumbCache("repair-concurrent-reflow");
        var videoGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var videoService = StubVideoProxy.Create(
            new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase)
            {
                [videoFile] = (1920, 1080)
            },
            videoGate.Task);

        ContinuousDisplayGeometrySnapshot? snapshot = null;
        ImageDisplayGeometryIndex? geometry = null;
        ContinuousImageItemSource? source = null;
        var injected = false;
        var dispatcher = new HookedDispatcher();

        var coordinator = CreateCoordinator(
            new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase),
            thumbCache,
            videoService,
            dispatcher,
            () => files,
            () => "Horizontal",
            () => 160,
            () => 1.0,
            () => snapshot,
            next => snapshot = next,
            () => geometry,
            next => geometry = next,
            () => source,
            next => source = next);

        Assert.True(await coordinator.PrepareAsync(614));
        var repairTask = coordinator.ActiveDimensionRepairTask;
        Assert.NotNull(repairTask);

        // Once repair tries to commit the first attempt, inject a concurrent reflow to 1334.
        dispatcher.BeforeBoolInvoke = () =>
        {
            if (!injected && snapshot is not null && geometry is not null && geometry.Options.ContainerWidth == 614)
            {
                injected = true;
                var resized = ImageDisplayGeometryIndex.Build(
                    snapshot.Sizes,
                    geometry.Options with { ContainerWidth = 1334 });
                snapshot = snapshot.WithUpdatedGeometry(resized);
                geometry = resized;
            }
        };

        videoGate.TrySetResult();
        await repairTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(injected);
        Assert.Equal(1, snapshot!.DimensionHitCount);
        Assert.Equal(new ImageDisplayItemSize(1920, 1080), snapshot.Sizes[0]);
        Assert.Equal(1334, geometry!.Options.ContainerWidth);
        Assert.Equal(1334, snapshot.GeometryIndex.Options.ContainerWidth);
    }

    [Theory]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(1600, 0, 1600, 700)]
    [InlineData(0, 900, 1200, 900)]
    [InlineData(0, 0, 1200, 700)]
    [InlineData(-400, -200, 1200, 700)]
    [InlineData(double.NaN, double.PositiveInfinity, 1200, 700)]
    public void ResolveStartupWindowSize_AppliesFinitePositiveValuesAndKeepsDefaultsOtherwise(
        double savedWidth, double savedHeight, double expectedWidth, double expectedHeight)
    {
        var settings = new AppSettings
        {
            StartupWidth = savedWidth,
            StartupHeight = savedHeight
        };

        var (width, height) = App.ResolveStartupWindowSize(1200, 700, settings);

        Assert.Equal(expectedWidth, width);
        Assert.Equal(expectedHeight, height);
    }

    private List<string> CreateFileList(int count) =>
        Enumerable.Range(0, count)
            .Select(i => Path.Combine(_root, $"img-{i:D3}.jpg"))
            .ToList();

    private ThumbnailCacheService CreateThumbCache(string name)
    {
        var cacheDir = Path.Combine(_root, name);
        Directory.CreateDirectory(cacheDir);
        return new ThumbnailCacheService(new MediaProcessorFactory(null!), cacheDir);
    }

    private static ContinuousDisplayGeometryCoordinator CreateCoordinator(
        Dictionary<string, (int Width, int Height)> dimensions,
        IThumbnailCacheService thumbCache,
        IVideoService? videoService,
        IDispatcher dispatcher,
        Func<IReadOnlyList<string>> getFiles,
        Func<string> getWaterfallMode,
        Func<double> getBaseWidth,
        Func<double> getGridAspect,
        Func<ContinuousDisplayGeometrySnapshot?> getSnapshot,
        Action<ContinuousDisplayGeometrySnapshot?> setSnapshot,
        Func<ImageDisplayGeometryIndex?> getGeometry,
        Action<ImageDisplayGeometryIndex?> setGeometry,
        Func<ContinuousImageItemSource?> getItemSource,
        Action<ContinuousImageItemSource?> setItemSource)
    {
        return new ContinuousDisplayGeometryCoordinator(
            StubMetaProxy.Create(dimensions),
            thumbCache,
            videoService,
            dispatcher,
            getFiles,
            _ => new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase),
            () => 1,
            getWaterfallMode,
            getBaseWidth,
            getGridAspect,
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
            getGeometryIndex: getGeometry);
    }

    private sealed class ImmediateDispatcher : IDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task<T> InvokeAsync<T>(Func<T> func) => Task.FromResult(func());
        public Task InvokeAsync(Func<Task> func) => func();
        public Task<T> InvokeAsync<T>(Func<Task<T>> func) => func();
    }

    private sealed class HookedDispatcher : IDispatcher
    {
        public Action? BeforeBoolInvoke { get; set; }
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task<T> InvokeAsync<T>(Func<T> func)
        {
            if (typeof(T) == typeof(bool))
                BeforeBoolInvoke?.Invoke();
            return Task.FromResult(func());
        }
        public Task InvokeAsync(Func<Task> func) => func();
        public Task<T> InvokeAsync<T>(Func<Task<T>> func) => func();
    }

    public class StubMetaProxy : DispatchProxy
    {
        private Dictionary<string, (int Width, int Height)> _dimensions = new(StringComparer.OrdinalIgnoreCase);

        public static IImageMetaRepository Create(Dictionary<string, (int Width, int Height)> dimensions)
        {
            var proxy = Create<IImageMetaRepository, StubMetaProxy>();
            ((StubMetaProxy)(object)proxy)._dimensions = dimensions;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IImageMetaReadRepository.GetDimensionsByPathsAsync) => Task.FromResult(
                ((List<string>)args![0]!)
                    .Where(p => _dimensions.ContainsKey(p))
                    .ToDictionary(p => p, p => _dimensions[p], StringComparer.OrdinalIgnoreCase)),
            nameof(IImageMetaWriteRepository.UpdateDimensionsByPathsAsync) => Task.CompletedTask,
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    public class StubVideoProxy : DispatchProxy
    {
        private Dictionary<string, (int Width, int Height)> _dimensions = new(StringComparer.OrdinalIgnoreCase);
        private Task _gate = Task.CompletedTask;

        public static IVideoService Create(Dictionary<string, (int Width, int Height)> dimensions, Task gate)
        {
            var proxy = Create<IVideoService, StubVideoProxy>();
            var impl = (StubVideoProxy)(object)proxy;
            impl._dimensions = dimensions;
            impl._gate = gate;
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
            await _gate.ConfigureAwait(false);
            return _dimensions.TryGetValue(path, out var size) ? size : null;
        }
    }
}
