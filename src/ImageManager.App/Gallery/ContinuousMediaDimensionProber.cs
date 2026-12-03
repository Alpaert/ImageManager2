using System.Collections.Concurrent;
using System.Diagnostics;
using ImageManager.Core.Services;

namespace ImageManager.App.Gallery;

/// <summary>
/// Per-prepare inline probe budget shared across batches of a single geometry build.
/// Caps both file count and wall-clock time so small batches of new images get exact
/// waterfall aspect ratios on first paint while very large imports or slow disks fall
/// back immediately to background repair.
/// </summary>
internal sealed class InlineImageProbeSession
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private int _probedCount;

    public int RemainingCount(int limit) => Math.Max(0, limit - Volatile.Read(ref _probedCount));

    public bool HasBudget(int limit, int budgetMs)
        => Volatile.Read(ref _probedCount) < limit && _stopwatch.ElapsedMilliseconds < budgetMs;

    public void AddProbed(int count) => Interlocked.Add(ref _probedCount, count);
}

/// <summary>
/// Probes missing image header dimensions (via SKCodec header read, no pixel decode)
/// and video display dimensions for continuous waterfall layout, with inline time/count
/// budgeting and mtime-stamped failed-probe suppression to avoid retry loops on corrupt files.
/// </summary>
internal sealed class ContinuousMediaDimensionProber
{
    public const int DefaultInlineImageProbeLimit = 200;
    public const int DefaultInlineImageProbeBudgetMs = 150;
    public const int DefaultBackgroundBatchSize = 512;

    private const int InlineChunkSize = 32;
    private const int ImageProbeParallelism = 4;
    private const int VideoProbeParallelism = 2;
    private const int MaxFailedProbeEntries = 4096;

    private readonly IThumbnailCacheService _thumbCache;
    private readonly IVideoService? _videoService;
    private readonly int _inlineImageProbeLimit;
    private readonly int _inlineImageProbeBudgetMs;
    private readonly int _backgroundBatchSize;
    private readonly ConcurrentDictionary<string, long> _failedProbeStamps =
        new(StringComparer.OrdinalIgnoreCase);

    public ContinuousMediaDimensionProber(
        IThumbnailCacheService thumbCache,
        IVideoService? videoService,
        int inlineImageProbeLimit = DefaultInlineImageProbeLimit,
        int inlineImageProbeBudgetMs = DefaultInlineImageProbeBudgetMs,
        int backgroundBatchSize = DefaultBackgroundBatchSize)
    {
        _thumbCache = thumbCache;
        _videoService = videoService;
        _inlineImageProbeLimit = Math.Max(0, inlineImageProbeLimit);
        _inlineImageProbeBudgetMs = Math.Max(0, inlineImageProbeBudgetMs);
        _backgroundBatchSize = Math.Max(1, backgroundBatchSize);
    }

    public int BackgroundBatchSize => _backgroundBatchSize;

    public static bool HasUsableDimensions((int Width, int Height) size) => size.Width > 1 && size.Height > 1;

    public bool ShouldSkipFailedProbe(string path)
    {
        if (!_failedProbeStamps.TryGetValue(path, out var recordedTicks))
            return false;

        var currentTicks = ReadFileStampTicks(path);
        if (currentTicks == recordedTicks)
            return true;

        _failedProbeStamps.TryRemove(path, out _);
        return false;
    }

    /// <summary>
    /// Probes missing image headers in display order within the shared inline count and time budget.
    /// Resolved dimensions are written directly into <paramref name="resolvedOut"/>,
    /// <paramref name="repairsOut"/>, and <paramref name="sessionCache"/>; any remaining unprobed
    /// images are appended to <paramref name="deferredBackgroundImages"/> in order.
    /// </summary>
    public void ProbeImagesInline(
        IReadOnlyList<string> candidateImagePaths,
        InlineImageProbeSession session,
        Dictionary<string, (int Width, int Height)> resolvedOut,
        ConcurrentDictionary<string, (int Width, int Height)> repairsOut,
        ConcurrentDictionary<string, (int Width, int Height)> sessionCache,
        ConcurrentQueue<string> deferredBackgroundImages,
        CancellationToken token)
    {
        if (candidateImagePaths.Count == 0)
            return;

        var candidates = new List<string>(candidateImagePaths.Count);
        for (var i = 0; i < candidateImagePaths.Count; i++)
        {
            var path = candidateImagePaths[i];
            if (!ShouldSkipFailedProbe(path))
                candidates.Add(path);
        }

        if (candidates.Count == 0)
            return;

        var index = 0;
        while (index < candidates.Count && session.HasBudget(_inlineImageProbeLimit, _inlineImageProbeBudgetMs))
        {
            token.ThrowIfCancellationRequested();
            var remainingBudget = session.RemainingCount(_inlineImageProbeLimit);
            var chunkCount = Math.Min(InlineChunkSize, Math.Min(remainingBudget, candidates.Count - index));
            if (chunkCount <= 0)
                break;

            var chunkResults = new (int Width, int Height)[chunkCount];
            var chunkStart = index;
            if (chunkCount <= 4)
            {
                for (var offset = 0; offset < chunkCount; offset++)
                {
                    token.ThrowIfCancellationRequested();
                    chunkResults[offset] = _thumbCache.GetDimensionsOrUnknown(candidates[chunkStart + offset]);
                }
            }
            else
            {
                Parallel.For(
                    0,
                    chunkCount,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = ImageProbeParallelism,
                        CancellationToken = token
                    },
                    offset =>
                    {
                        chunkResults[offset] = _thumbCache.GetDimensionsOrUnknown(candidates[chunkStart + offset]);
                    });
            }

            for (var offset = 0; offset < chunkCount; offset++)
            {
                var path = candidates[chunkStart + offset];
                var size = chunkResults[offset];
                if (HasUsableDimensions(size))
                {
                    resolvedOut[path] = size;
                    repairsOut[path] = size;
                    sessionCache[path] = size;
                    _failedProbeStamps.TryRemove(path, out _);
                }
                else if (!token.IsCancellationRequested)
                {
                    RecordFailedProbe(path);
                }
            }

            session.AddProbed(chunkCount);
            index += chunkCount;
        }

        for (; index < candidates.Count; index++)
            deferredBackgroundImages.Enqueue(candidates[index]);
    }

    public async Task<Dictionary<string, (int Width, int Height)>> ProbeImagesBackgroundAsync(
        IReadOnlyList<string> imagePaths,
        CancellationToken token)
    {
        var resolved = new ConcurrentDictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
        if (imagePaths.Count == 0)
            return new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);

        await Parallel.ForEachAsync(
            imagePaths,
            new ParallelOptions { MaxDegreeOfParallelism = ImageProbeParallelism, CancellationToken = token },
            (path, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (ShouldSkipFailedProbe(path))
                    return ValueTask.CompletedTask;

                var size = _thumbCache.GetDimensionsOrUnknown(path);
                if (HasUsableDimensions(size))
                {
                    resolved[path] = size;
                    _failedProbeStamps.TryRemove(path, out _);
                }
                else if (!ct.IsCancellationRequested)
                {
                    RecordFailedProbe(path);
                }

                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        return new Dictionary<string, (int Width, int Height)>(resolved, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<Dictionary<string, (int Width, int Height)>> ProbeVideosBackgroundAsync(
        IReadOnlyList<string> videoPaths,
        CancellationToken token)
    {
        var resolved = new ConcurrentDictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
        if (_videoService is null || videoPaths.Count == 0)
            return new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);

        var videoService = _videoService;
        await Parallel.ForEachAsync(
            videoPaths,
            new ParallelOptions { MaxDegreeOfParallelism = VideoProbeParallelism, CancellationToken = token },
            async (path, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                if (ShouldSkipFailedProbe(path))
                    return;

                var size = await videoService.TryGetDisplayDimensionsAsync(path, ct).ConfigureAwait(false);
                if (size is { Width: > 1, Height: > 1 })
                {
                    resolved[path] = size.Value;
                    _failedProbeStamps.TryRemove(path, out _);
                }
                else if (!ct.IsCancellationRequested)
                {
                    RecordFailedProbe(path);
                }
            }).ConfigureAwait(false);

        return new Dictionary<string, (int Width, int Height)>(resolved, StringComparer.OrdinalIgnoreCase);
    }

    private void RecordFailedProbe(string path)
    {
        if (_failedProbeStamps.Count >= MaxFailedProbeEntries)
            _failedProbeStamps.Clear();
        _failedProbeStamps[path] = ReadFileStampTicks(path);
    }

    private static long ReadFileStampTicks(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0L;
        }
        catch
        {
            return 0L;
        }
    }
}
