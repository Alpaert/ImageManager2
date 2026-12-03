using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Audio;
using ImageManager.Infrastructure.Caching;
using SkiaSharp;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class ThumbnailFastPathAndCacheSpeedTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "IM2-fastpath-" + Guid.NewGuid().ToString("N"));

    public ThumbnailFastPathAndCacheSpeedTests() => Directory.CreateDirectory(_root);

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
    public async Task CoverMediaDiskHit_ReadsOnlyTargetWidthWithoutCoverJson_AndPromotesToMemoryLru()
    {
        var videoPath = Path.Combine(_root, "clip.mp4");
        File.WriteAllText(videoPath, "video-bytes");
        var cacheRoot = Path.Combine(_root, "cache");
        var processor = new BlockingStubProcessor(width: 1920, height: 1080);

        using (var initialCache = new ThumbnailCacheService(processor, cacheRoot, 512))
        {
            var generated = await initialCache.GetOrCreateThumbnailWithDiagnosticsAsync(videoPath, 512);
            Assert.Equal(ThumbnailCacheSource.Generated, generated.Source);
            Assert.Equal(1920, generated.Width);
            Assert.Equal(1080, generated.Height);
            Assert.Equal(1, processor.Calls);

            // Second call on the same instance must hit memory LRU directly.
            var memHit = await initialCache.GetOrCreateThumbnailWithDiagnosticsAsync(videoPath, 512);
            Assert.Equal(ThumbnailCacheSource.Memory, memHit.Source);
            Assert.Equal(1920, memHit.Width);
            Assert.Equal(1080, memHit.Height);
            Assert.Equal(1, processor.Calls);
        }

        // Delete cover.json so any hidden attempt to read cover.json would fail or drop source dimensions.
        foreach (var coverFile in Directory.EnumerateFiles(cacheRoot, "cover.json", SearchOption.AllDirectories))
            File.Delete(coverFile);
        Assert.Single(Directory.EnumerateFiles(cacheRoot, "w512.json", SearchOption.AllDirectories));

        using var reopened = new ThumbnailCacheService(processor, cacheRoot, 512);
        var diskHit = await reopened.TryLoadCachedThumbnailWithDiagnosticsAsync(videoPath, 512);
        Assert.NotNull(diskHit);
        Assert.Equal(ThumbnailCacheSource.Disk, diskHit!.Value.Source);
        Assert.Equal(1920, diskHit.Value.Width);
        Assert.Equal(1080, diskHit.Value.Height);
        Assert.Equal(1, processor.Calls);

        // Immediately after disk hit, memory LRU serves subsequent lookups without disk reads.
        var secondMemHit = await reopened.TryLoadCachedThumbnailWithDiagnosticsAsync(videoPath, 512);
        Assert.NotNull(secondMemHit);
        Assert.Equal(ThumbnailCacheSource.Memory, secondMemHit!.Value.Source);
        Assert.Equal(1920, secondMemHit.Value.Width);
        Assert.Equal(1080, secondMemHit.Value.Height);
        Assert.Equal(1, processor.Calls);
    }

    [Fact]
    public async Task CachedCoverFastPath_DoesNotBlockBehindTwoSlowVideoExtractions()
    {
        var slowVideo1 = Path.Combine(_root, "slow1.mp4");
        var slowVideo2 = Path.Combine(_root, "slow2.mp4");
        var cachedVideo = Path.Combine(_root, "cached.mp4");
        var cachedMusic = Path.Combine(_root, "cached.flac");
        File.WriteAllText(slowVideo1, "slow-1");
        File.WriteAllText(slowVideo2, "slow-2");
        File.WriteAllText(cachedVideo, "cached-video");
        File.WriteAllText(cachedMusic, "cached-music");

        var cacheRoot = Path.Combine(_root, "cache-lanes");
        var processor = new BlockingStubProcessor(width: 1280, height: 720);

        using (var warmup = new ThumbnailCacheService(processor, cacheRoot, 512))
        {
            await warmup.GetOrCreateThumbnailWithDiagnosticsAsync(cachedVideo, 512);
            await warmup.GetOrCreateThumbnailWithDiagnosticsAsync(cachedMusic, 512);
        }

        // Now block all new extractions and saturate the 2-slot _previewWork queue with slow videos.
        processor.BlockExtraction = true;
        using var cache = new ThumbnailCacheService(processor, cacheRoot, 512);
        var pending1 = cache.GetOrCreateThumbnailWithDiagnosticsAsync(slowVideo1, 512);
        var pending2 = cache.GetOrCreateThumbnailWithDiagnosticsAsync(slowVideo2, 512);
        await processor.WaitForEnteredCountAsync(2, TimeSpan.FromSeconds(5));

        // Cached video and music must resolve immediately without waiting for _previewWork(2).
        var fastVideo = await cache.TryLoadCachedThumbnailWithDiagnosticsAsync(cachedVideo, 512)
            .WaitAsync(TimeSpan.FromSeconds(2));
        var fastMusic = await cache.GetOrCreateThumbnailWithDiagnosticsAsync(cachedMusic, 512)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotNull(fastVideo);
        Assert.Equal(ThumbnailCacheSource.Disk, fastVideo!.Value.Source);
        Assert.Equal(ThumbnailCacheSource.Disk, fastMusic.Source);

        processor.ReleaseExtraction();
        await Task.WhenAll(pending1, pending2).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WatchedVersionScope_CachesWithinScopeAndInvalidatesImmediatelyOnChange()
    {
        var watchedDir = Directory.CreateDirectory(Path.Combine(_root, "watched")).FullName;
        var imgPath = Path.Combine(watchedDir, "pic.jpg");
        WriteTestJpeg(imgPath, 400, 300);

        var cacheRoot = Path.Combine(_root, "cache-watched");
        var processor = new BlockingStubProcessor(width: 400, height: 300);
        using var cache = new ThumbnailCacheService(processor, cacheRoot, 512);

        cache.ConfigureWatchedScope(watchedDir, includeSubdirectories: true);
        var first = await cache.GetOrCreateThumbnailWithDiagnosticsAsync(imgPath, 512);
        Assert.Equal(ThumbnailCacheSource.Generated, first.Source);
        Assert.Equal(1, processor.Calls);

        // Mutate file without notifying watcher: watched TTL keeps serving memory LRU without statting disk.
        File.AppendAllText(imgPath, "extra-bytes");
        var whileCached = await cache.GetOrCreateThumbnailWithDiagnosticsAsync(imgPath, 512);
        Assert.Equal(ThumbnailCacheSource.Memory, whileCached.Source);
        Assert.Equal(1, processor.Calls);

        // Watcher notification immediately clears the cached version so the change is detected at once.
        cache.InvalidateWatchedVersions(imgPath);
        var afterInvalidation = await cache.GetOrCreateThumbnailWithDiagnosticsAsync(imgPath, 512);
        Assert.Equal(ThumbnailCacheSource.Generated, afterInvalidation.Source);
        Assert.Equal(2, processor.Calls);

        // Disabling watched scope restores strict zero-TTL stat behavior.
        cache.ConfigureWatchedScope(null, includeSubdirectories: false);
        File.AppendAllText(imgPath, "more-bytes");
        var strictCheck = await cache.GetOrCreateThumbnailWithDiagnosticsAsync(imgPath, 512);
        Assert.Equal(ThumbnailCacheSource.Generated, strictCheck.Source);
        Assert.Equal(3, processor.Calls);
    }

    [Fact]
    public void MusicArtworkResolver_SingleScanPreservesExactPriorityOrder()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "album")).FullName;
        var scansDir = Directory.CreateDirectory(Path.Combine(dir, "Scans")).FullName;
        var track = Path.Combine(dir, "01_theme.flac");
        File.WriteAllText(track, "audio");

        // 1. Lowest priority: arbitrary image in album folder.
        var misc = Path.Combine(dir, "zzz_misc.png");
        File.WriteAllBytes(misc, [1, 2, 3]);
        Assert.Equal(misc, MusicArtworkResolver.FindSidecarArtwork(track));

        // 2. Shared keyword beats arbitrary filename.
        var booklet = Path.Combine(dir, "booklet_01.webp");
        File.WriteAllBytes(booklet, [1, 2, 3]);
        Assert.Equal(booklet, MusicArtworkResolver.FindSidecarArtwork(track));

        // 3. Scans/ beats shared album folder images.
        var scanImg = Path.Combine(scansDir, "001.jpg");
        File.WriteAllBytes(scanImg, [1, 2, 3]);
        Assert.Equal(scanImg, MusicArtworkResolver.FindSidecarArtwork(track));

        // 4. Standard cover names (Cover > Folder > ...) beat Scans/.
        var folderCover = Path.Combine(dir, "Folder.png");
        File.WriteAllBytes(folderCover, [1, 2, 3]);
        Assert.Equal(folderCover, MusicArtworkResolver.FindSidecarArtwork(track));

        var coverJpg = Path.Combine(dir, "cover.jpg");
        File.WriteAllBytes(coverJpg, [1, 2, 3]);
        Assert.Equal(coverJpg, MusicArtworkResolver.FindSidecarArtwork(track));

        // 5. Same-stem artwork beats standard cover names.
        var sameStem = Path.Combine(dir, "01_theme.webp");
        File.WriteAllBytes(sameStem, [1, 2, 3]);
        Assert.Equal(sameStem, MusicArtworkResolver.FindSidecarArtwork(track));
    }

    [Fact]
    public async Task TryCreateValidatedVideoThumbnail_HitsExistingWidthCacheInsteadOfRegenerating()
    {
        var videoPath = Path.Combine(_root, "prewarm.mp4");
        File.WriteAllText(videoPath, "video-source");
        var cacheRoot = Path.Combine(_root, "cache-prewarm");
        var processor = new BlockingStubProcessor(width: 1920, height: 1080);

        using var cache = new ThumbnailCacheService(processor, cacheRoot, 512);
        await cache.GetOrCreateThumbnailWithDiagnosticsAsync(videoPath, 512);

        var secondPass = await cache.TryCreateThumbnailFromExistingVideoOriginalFrameAsync(videoPath, string.Empty, 512);
        Assert.Equal(ThumbnailCacheSource.Disk, secondPass.Source);
        Assert.Equal(1920, secondPass.Width);
        Assert.Equal(1080, secondPass.Height);
    }

    private static void WriteTestJpeg(string path, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.SteelBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    private sealed class BlockingStubProcessor(int width, int height) : IMediaProcessor, IMediaProcessorFactory
    {
        private readonly object _gate = new();
        private int _entered;
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _enteredWaiter;
        private int _enteredTarget;

        public int Calls;
        public bool BlockExtraction;

        public IMediaProcessor GetProcessor(string path) => this;
        public bool CanHandle(string extension) => true;
        public (int Width, int Height) GetDimensions(string path) => (width, height);

        public Task WaitForEnteredCountAsync(int target, TimeSpan timeout)
        {
            Task waitTask;
            lock (_gate)
            {
                if (_entered >= target)
                    return Task.CompletedTask;
                _enteredTarget = target;
                _enteredWaiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _enteredWaiter.Task;
            }
            return waitTask.WaitAsync(timeout);
        }

        public void ReleaseExtraction() => _release.TrySetResult();

        public async Task<MediaResult?> ExtractThumbnailAsync(string path, int decodeWidth, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (BlockExtraction)
            {
                lock (_gate)
                {
                    _entered++;
                    if (_enteredWaiter is not null && _entered >= _enteredTarget)
                        _enteredWaiter.TrySetResult();
                }
                await _release.Task.WaitAsync(ct);
            }

            using var bitmap = new SKBitmap(width, height);
            bitmap.Erase(SKColors.DarkOrange);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
            return new MediaResult { Data = data.ToArray(), Width = width, Height = height };
        }
    }
}
