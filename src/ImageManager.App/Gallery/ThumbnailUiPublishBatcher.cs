using System.Collections.Concurrent;
using System.Diagnostics;
using ImageManager.App.Services;
using ImageManager.Core.Services;

namespace ImageManager.App.Gallery;

/// <summary>
/// Coalesces background thumbnail publication callbacks into bounded UI-thread slices
/// (capped by both item count and elapsed frame budget) at background dispatcher priority,
/// preventing bursts of 40-70 memory-hit thumbnails from blocking input and rendering frames.
/// </summary>
internal sealed class ThumbnailUiPublishBatcher : IDisposable
{
    public const int DefaultMaxItemsPerSlice = 10;
    public static readonly TimeSpan DefaultSliceTimeBudget = TimeSpan.FromMilliseconds(5);

    private readonly IDispatcher _dispatcher;
    private readonly int _maxItemsPerSlice;
    private readonly TimeSpan _sliceTimeBudget;
    private readonly ConcurrentQueue<WorkItem> _queue = new();
    private readonly Action _drainCallback;
    private int _drainScheduled;
    private volatile bool _disposed;

    public ThumbnailUiPublishBatcher(
        IDispatcher dispatcher,
        int maxItemsPerSlice = DefaultMaxItemsPerSlice,
        TimeSpan? sliceTimeBudget = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItemsPerSlice);
        _dispatcher = dispatcher;
        _maxItemsPerSlice = maxItemsPerSlice;
        _sliceTimeBudget = sliceTimeBudget ?? DefaultSliceTimeBudget;
        _drainCallback = DrainSlice;
    }

    public int PendingCount => _queue.Count;

    public Task<bool> EnqueueAsync(
        Func<bool> publish,
        Func<bool>? isCurrent = null,
        ThumbnailBatchMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (_disposed)
            return Task.FromResult(false);

        var item = new WorkItem(publish, isCurrent, metrics, Stopwatch.GetTimestamp());
        metrics?.RegisterUiPost();
        _queue.Enqueue(item);
        ScheduleDrain();
        return item.Completion.Task;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        while (_queue.TryDequeue(out var item))
        {
            item.CompleteMetrics();
            item.Completion.TrySetResult(false);
        }
    }

    private void ScheduleDrain()
    {
        if (_disposed)
            return;
        if (Interlocked.CompareExchange(ref _drainScheduled, 1, 0) != 0)
            return;

        try
        {
            _dispatcher.PostBackground(_drainCallback);
        }
        catch
        {
            Volatile.Write(ref _drainScheduled, 0);
            while (_queue.TryDequeue(out var item))
            {
                item.CompleteMetrics();
                item.Completion.TrySetResult(false);
            }
        }
    }

    private void DrainSlice()
    {
        int executed = 0;
        long sliceStart = Stopwatch.GetTimestamp();

        try
        {
            while (!_disposed && executed < _maxItemsPerSlice && _queue.TryDequeue(out var item))
            {
                item.CompleteMetrics();

                if (item.IsCurrent is not null && !item.IsCurrent())
                {
                    item.Completion.TrySetResult(false);
                    continue;
                }

                try
                {
                    bool published = item.Publish();
                    item.Completion.TrySetResult(published);
                    if (published)
                        executed++;
                }
                catch (Exception ex)
                {
                    item.Completion.TrySetException(ex);
                    executed++;
                }

                if (executed > 0 && _sliceTimeBudget > TimeSpan.Zero &&
                    Stopwatch.GetElapsedTime(sliceStart) >= _sliceTimeBudget)
                {
                    break;
                }
            }

            if (_disposed)
            {
                while (_queue.TryDequeue(out var leftover))
                {
                    leftover.CompleteMetrics();
                    leftover.Completion.TrySetResult(false);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _drainScheduled, 0);
            if (!_disposed && !_queue.IsEmpty)
                ScheduleDrain();
        }
    }

    private sealed class WorkItem(
        Func<bool> publish,
        Func<bool>? isCurrent,
        ThumbnailBatchMetrics? metrics,
        long queuedAt)
    {
        private ThumbnailBatchMetrics? _metrics = metrics;

        public Func<bool> Publish { get; } = publish;
        public Func<bool>? IsCurrent { get; } = isCurrent;
        public long QueuedAt { get; } = queuedAt;
        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CompleteMetrics()
        {
            var m = Interlocked.Exchange(ref _metrics, null);
            if (m is not null)
                m.CompleteUiPost(Stopwatch.GetElapsedTime(QueuedAt).TotalMilliseconds);
        }
    }
}
