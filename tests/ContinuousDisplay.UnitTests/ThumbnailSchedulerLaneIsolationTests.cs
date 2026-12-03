using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using SkiaSharp;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class ThumbnailSchedulerLaneIsolationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "IM2-scheduler-lanes-" + Guid.NewGuid().ToString("N"));

    public ThumbnailSchedulerLaneIsolationTests() => Directory.CreateDirectory(_root);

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
    public async Task LoadThumbnailAsync_CachedVideosBypassTwoSlotVideoExtractionLane()
    {
        var uncached1 = Path.Combine(_root, "uncached1.mp4");
        var uncached2 = Path.Combine(_root, "uncached2.mp4");
        var cached1 = Path.Combine(_root, "cached1.mp4");
        var cached2 = Path.Combine(_root, "cached2.mp4");
        var cached3 = Path.Combine(_root, "cached3.mp4");
        foreach (var f in new[] { uncached1, uncached2, cached1, cached2, cached3 })
            File.WriteAllText(f, Path.GetFileName(f));

        var cacheRoot = Path.Combine(_root, "cache");
        var processor = new BlockingVideoProcessor();

        using (var warmup = new ThumbnailCacheService(processor, cacheRoot, 512))
        {
            await warmup.GetOrCreateThumbnailWithDiagnosticsAsync(cached1, 512);
            await warmup.GetOrCreateThumbnailWithDiagnosticsAsync(cached2, 512);
            await warmup.GetOrCreateThumbnailWithDiagnosticsAsync(cached3, 512);
        }

        processor.Block = true;
        using var cache = new ThumbnailCacheService(processor, cacheRoot, 512);
        using var scheduler = new ThumbnailScheduler();

        // Saturate both slow video extraction slots in ThumbnailScheduler.
        var slow1 = scheduler.LoadThumbnailAsync(
            ThumbnailLoadSource.Viewport, uncached1, 512, false, _ => MediaAvailability.Available, cache, null, CancellationToken.None);
        var slow2 = scheduler.LoadThumbnailAsync(
            ThumbnailLoadSource.Viewport, uncached2, 512, false, _ => MediaAvailability.Available, cache, null, CancellationToken.None);

        await processor.WaitForBlockedCountAsync(2, TimeSpan.FromSeconds(5));

        // All 3 cached videos must complete immediately on the 6-slot fast cache lane.
        var fastTasks = new[]
        {
            scheduler.LoadThumbnailAsync(ThumbnailLoadSource.Viewport, cached1, 512, false, _ => MediaAvailability.Available, cache, null, CancellationToken.None),
            scheduler.LoadThumbnailAsync(ThumbnailLoadSource.Viewport, cached2, 512, false, _ => MediaAvailability.Available, cache, null, CancellationToken.None),
            scheduler.LoadThumbnailAsync(ThumbnailLoadSource.Viewport, cached3, 512, false, _ => MediaAvailability.Available, cache, null, CancellationToken.None)
        };

        var results = await Task.WhenAll(fastTasks).WaitAsync(TimeSpan.FromSeconds(2));
        foreach (var (result, _) in results)
        {
            Assert.NotNull(result);
            Assert.Equal(ThumbnailCacheSource.Disk, result!.Value.Source);
            Assert.NotNull(result.Value.Data);
        }

        processor.Release();
        await Task.WhenAll(slow1, slow2).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class BlockingVideoProcessor : IMediaProcessor, IMediaProcessorFactory
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _waiter;
        private int _blocked;
        private int _target;

        public bool Block;

        public IMediaProcessor GetProcessor(string path) => this;
        public bool CanHandle(string extension) => true;
        public (int Width, int Height) GetDimensions(string path) => (1280, 720);

        public Task WaitForBlockedCountAsync(int target, TimeSpan timeout)
        {
            Task task;
            lock (_gate)
            {
                if (_blocked >= target) return Task.CompletedTask;
                _target = target;
                _waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                task = _waiter.Task;
            }
            return task.WaitAsync(timeout);
        }

        public void Release() => _release.TrySetResult();

        public async Task<MediaResult?> ExtractThumbnailAsync(string path, int decodeWidth, CancellationToken ct)
        {
            if (Block)
            {
                lock (_gate)
                {
                    _blocked++;
                    if (_waiter is not null && _blocked >= _target)
                        _waiter.TrySetResult();
                }
                await _release.Task.WaitAsync(ct);
            }

            using var bitmap = new SKBitmap(1280, 720);
            bitmap.Erase(SKColors.MediumSeaGreen);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
            return new MediaResult { Data = data.ToArray(), Width = 1280, Height = 720 };
        }
    }
}
