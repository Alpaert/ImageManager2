using System.Reflection;
using ImageManager.App.Helpers;
using ImageManager.App.Media;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class CoalescingProgressAndPrecomputeTests
{
    [Fact]
    public void CoalescingProgress_StructBurst_CoalescesIntoSingleUiPostAndPreservesLatest()
    {
        var previous = SynchronizationContext.Current;
        var context = new ManualSyncContext();
        var observed = new List<MediaThumbnailPrewarmProgress>();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var progress = new CoalescingProgress<MediaThumbnailPrewarmProgress>(p => observed.Add(p));

            for (int i = 1; i <= 500; i++)
            {
                progress.Report(new MediaThumbnailPrewarmProgress(
                    Total: 500, Completed: i, Cached: i, Generated: 0, NoPreview: 0, SkippedVideos: 0, Failed: 0,
                    CurrentFileName: $"img_{i}.png"));
            }

            Assert.Equal(1, context.PendingCount);
            context.DrainAll();

            Assert.Single(observed);
            Assert.Equal(500, observed[0].Completed);
            Assert.Equal("img_500.png", observed[0].CurrentFileName);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void CoalescingProgress_FlushAndStop_And_Stop_BlockLateReports()
    {
        var previous = SynchronizationContext.Current;
        var context = new ManualSyncContext();
        var observed = new List<string>();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);

            var flushProgress = new CoalescingProgress<string>(observed.Add);
            flushProgress.Report("first");
            flushProgress.Report("final");
            flushProgress.FlushAndStop();
            flushProgress.Report("late");
            context.DrainAll();

            Assert.Single(observed);
            Assert.Equal("final", observed[0]);

            observed.Clear();
            var stopProgress = new CoalescingProgress<string>(observed.Add);
            stopProgress.Report("pending");
            stopProgress.Stop();
            stopProgress.Report("late");
            context.DrainAll();

            Assert.Empty(observed);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task HashPrecomputeCoordinator_PrecomputeManualAsync_OffloadsPreparationOffCallingThread()
    {
        using var releaseWorker = new ManualResetEventSlim(false);
        var workerEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerReturned = new TaskCompletionSource<(int CallerThreadId, Task PendingTask)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var metaRepo = DispatchProxy.Create<IImageMetaRepository, TestMetaProxy>();
        var proxy = (TestMetaProxy)(object)metaRepo;
        proxy.CustomHandler = (method, _) =>
        {
            if (method.Name == nameof(IImageMetaRepository.GetHashedPathsAsync))
            {
                workerEntered.TrySetResult(Environment.CurrentManagedThreadId);
                releaseWorker.Wait(TimeSpan.FromSeconds(5));
                return Task.FromResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\test\img1.png" });
            }
            return null;
        };

        using var ctx = new MainWindowTestContext();
        CancellationTokenSource? currentCts = null;
        var coordinator = new HashPrecomputeCoordinator(
            metaRepo: metaRepo,
            thumbCache: ctx.CacheService,
            hashService: null,
            dispatcher: ctx.Dispatcher,
            notifyAutomaticMaintenanceInteraction: () => { },
            exchangeManualHashCts: next => Interlocked.Exchange(ref currentCts, next),
            getAllFiles: () => [@"C:\test\img1.png"],
            setBackgroundStatusText: _ => { },
            runBackgroundSafe: (_, _, _) => { });

        var caller = new Thread(() =>
        {
            var callerId = Environment.CurrentManagedThreadId;
            try
            {
                callerReturned.TrySetResult((callerId, coordinator.PrecomputeManualAsync(CancellationToken.None)));
            }
            catch (Exception ex)
            {
                callerReturned.TrySetException(ex);
            }
        }) { IsBackground = true };

        caller.Start();
        Task? pending = null;
        try
        {
            var (callerId, task) = await callerReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));
            pending = task;
            Assert.False(pending.IsCompleted);

            var workerId = await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(callerId, workerId);
        }
        finally
        {
            releaseWorker.Set();
            if (pending is not null)
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
            currentCts?.Dispose();
        }
    }

    private sealed class ManualSyncContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        public int PendingCount => _queue.Count;

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public void DrainAll()
        {
            while (_queue.Count > 0)
            {
                var (cb, state) = _queue.Dequeue();
                cb(state);
            }
        }
    }
}
