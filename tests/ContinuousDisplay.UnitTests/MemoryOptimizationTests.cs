using ImageManager.App.Catalog;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Infrastructure.Services.Inference;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class MemoryOptimizationTests
{
    [Fact]
    public void TagCatalog_LruEvictsOldestEntriesAndInternsTagStrings()
    {
        var coordinator = new ImageTagCatalogCoordinator(
            metaRepo: null!,
            tagRepo: null!,
            tagSearch: null!,
            dispatcher: null!,
            recognitionSync: null!,
            getDisplayedImages: () => Array.Empty<ImageViewItem>(),
            getContinuousCachedItems: () => Array.Empty<ImageViewItem>(),
            getMaterializedThumbnailItems: _ => Array.Empty<ImageViewItem>(),
            getActiveDetailFilePath: () => null,
            refreshDetailsForFiles: _ => { },
            refreshTypedSuggestionsIfFocusedAsync: () => Task.CompletedTask,
            invalidateCoTagSuggestionCache: () => { },
            maxCachedFiles: 16);

        for (int i = 0; i < 20; i++)
        {
            var path = $@"C:\images\lru_{i:D2}.png";
            // Allocate fresh distinct string instances to verify interning pool deduplication.
            var tag1 = new string(new[] { '1', 'g', 'i', 'r', 'l' });
            var tag2 = new string(new[] { 's', 'o', 'l', 'o' });
            coordinator.CacheTagsForFile(path, new List<string> { tag1, tag2 });

            // Touch entry #0 halfway through so it becomes MRU and survives eviction.
            if (i == 10)
                _ = coordinator.GetTagsForFile(@"C:\images\lru_00.png");
        }

        Assert.Equal(16, coordinator.CachedFileCount);
        var keptZero = coordinator.GetTagsForFile(@"C:\images\lru_00.png");
        var evictedOne = coordinator.GetTagsForFile(@"C:\images\lru_01.png");
        var evictedTwo = coordinator.GetTagsForFile(@"C:\images\lru_02.png");
        var latest = coordinator.GetTagsForFile(@"C:\images\lru_19.png");

        Assert.Equal(2, keptZero.Count);
        Assert.Empty(evictedOne);
        Assert.Empty(evictedTwo);
        Assert.Equal(2, latest.Count);

        Assert.Same(keptZero[0], latest[0]);
        Assert.Same(keptZero[1], latest[1]);

        coordinator.TrimForMemoryPressure(maxEntries: 5);
        Assert.Equal(5, coordinator.CachedFileCount);
    }

    [Theory]
    [InlineData(200, 384)]
    [InlineData(384, 384)]
    [InlineData(385, 512)]
    [InlineData(512, 512)]
    [InlineData(520, 768)]
    [InlineData(768, 768)]
    [InlineData(800, 1024)]
    [InlineData(1024, 1024)]
    [InlineData(1500, 1024)]
    public void PageManager_SnapDecodeWidth_StandardBuckets_NeverDowngradesBelowRequest(
        int requestedWidth, int expectedBucket)
    {
        int snapped = PageManager.SnapDecodeWidth(requestedWidth, [384, 512, 768, 1024]);
        Assert.Equal(expectedBucket, snapped);
    }

    [Theory]
    [InlineData(300, 512)]
    [InlineData(512, 512)]
    [InlineData(640, 768)]
    [InlineData(900, 1024)]
    [InlineData(1100, 1280)]
    [InlineData(1600, 1280)]
    public void PageManager_SnapDecodeWidth_HorizontalBuckets_NeverDowngradesBelowRequest(
        int requestedWidth, int expectedBucket)
    {
        int snapped = PageManager.SnapDecodeWidth(requestedWidth, [512, 768, 1024, 1280]);
        Assert.Equal(expectedBucket, snapped);
    }

    [Fact]
    public void MemoryPressureMonitor_Thresholds_AreRecalibratedForEverydayBrowsing()
    {
        Assert.Equal(1100, MemoryPressureMonitor.MediumCommitMB);
        Assert.Equal(1600, MemoryPressureMonitor.HighCommitMB);
        Assert.Equal(2400, MemoryPressureMonitor.CriticalCommitMB);
    }

    [Fact]
    public async Task OnnxWorkerClient_RealAppExecutable_PingIdleExitAndShutdown()
    {
        var (exePath, baseArgs) = ResolveAppHostExecutable();
        var tempModels = Path.Combine(Path.GetTempPath(), "IM2-OnnxWorkerTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempModels);

        try
        {
            using var client = new OnnxWorkerClient(
                tempModels,
                workerExecutablePath: exePath,
                workerBaseArgs: baseArgs,
                idleTimeout: TimeSpan.FromMilliseconds(500),
                keepAliveIdleTimeout: TimeSpan.FromSeconds(5));

            Assert.False(client.IsWorkerRunning);

            using (var keepAlive = client.BeginKeepAliveSession())
            {
                bool ok = await client.PingAsync();
                Assert.True(ok);
                Assert.True(client.IsWorkerRunning);
                long gen = client.ActiveGeneration;
                Assert.True(client.IsRunningGeneration(gen));

                // Keep-alive extends idle timeout past the normal 500ms limit.
                await Task.Delay(750);
                Assert.True(client.IsWorkerRunning);
            }

            // Once keep-alive lease is released, idle monitor shuts down the worker process.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (client.IsWorkerRunning && DateTime.UtcNow < deadline)
                await Task.Delay(100);
            Assert.False(client.IsWorkerRunning);

            // Next request cleanly relaunches a fresh worker generation and explicit shutdown stops it.
            Assert.True(await client.PingAsync());
            Assert.True(client.IsWorkerRunning);
            client.ShutdownWorker("test verification");
            Assert.False(client.IsWorkerRunning);
        }
        finally
        {
            try { Directory.Delete(tempModels, recursive: true); } catch { }
        }
    }

    private static (string ExePath, IReadOnlyList<string> BaseArgs) ResolveAppHostExecutable()
    {
        var baseDir = AppContext.BaseDirectory;

        // Walk up to locate the real ImageManager.App output directory containing ImageManager.App.runtimeconfig.json.
        var dir = new DirectoryInfo(baseDir);
        while (dir != null)
        {
            var candidateDir = Path.Combine(dir.FullName, "src", "ImageManager.App", "bin", "Debug", "net8.0");
            var candidateExe = Path.Combine(candidateDir, "ImageManager.App.exe");
            var candidateConfig = Path.Combine(candidateDir, "ImageManager.App.runtimeconfig.json");
            if (File.Exists(candidateExe) && File.Exists(candidateConfig))
                return (candidateExe, Array.Empty<string>());

            var releaseDir = Path.Combine(dir.FullName, "src", "ImageManager.App", "bin", "Release", "net8.0");
            var releaseExe = Path.Combine(releaseDir, "ImageManager.App.exe");
            var releaseConfig = Path.Combine(releaseDir, "ImageManager.App.runtimeconfig.json");
            if (File.Exists(releaseExe) && File.Exists(releaseConfig))
                return (releaseExe, Array.Empty<string>());

            dir = dir.Parent;
        }

        var localExe = Path.Combine(baseDir, "ImageManager.App.exe");
        var localConfig = Path.Combine(baseDir, "ImageManager.App.runtimeconfig.json");
        if (File.Exists(localExe) && File.Exists(localConfig))
            return (localExe, Array.Empty<string>());

        throw new FileNotFoundException($"Could not locate ImageManager.App.exe with runtimeconfig.json from {baseDir}");
    }
}
