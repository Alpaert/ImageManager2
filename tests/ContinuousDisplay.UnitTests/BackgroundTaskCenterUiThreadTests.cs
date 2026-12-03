using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.AutoTag;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class BackgroundTaskCenterUiThreadTests
{
    [Fact]
    public async Task PrewarmVideoOriginalFramesAsync_MarshalsAllStatusUpdatesToUiThread_AndRunsExistsOffUiThread()
    {
        using var uiDispatcher = new StrictUiThreadDispatcher();
        var existsThreads = new ConcurrentBag<int>();
        var fakeCache = new FakeVideoOriginalFrameCacheService(
            existingFiles: ["v1.mp4"],
            onExists: () => existsThreads.Add(Environment.CurrentManagedThreadId));

        var vm = new BackgroundTaskCenterViewModel(
            new WeakReferenceMessenger(),
            uiDispatcher,
            videoOriginalFrameCacheService: fakeCache);

        string lastStatus = string.Empty;
        string lastBackground = string.Empty;
        vm.AttachHost(
            () => new AppSettings(),
            () => 512,
            text =>
            {
                uiDispatcher.AssertOnUiThread();
                lastStatus = text;
            },
            text =>
            {
                uiDispatcher.AssertOnUiThread();
                lastBackground = text;
            },
            (_, _) => Task.CompletedTask);

        // Start from the dedicated UI thread to mirror real Avalonia click dispatch.
        await uiDispatcher.InvokeAsync(() =>
            vm.PrewarmVideoOriginalFramesAsync(["v1.mp4", "v2.mp4", "v3.mp4"], CancellationToken.None));

        Assert.Equal(3, existsThreads.Count);
        Assert.DoesNotContain(uiDispatcher.UiThreadId, existsThreads);
        Assert.Equal(2, fakeCache.EnsuredCount);
        Assert.Contains("总数 3, 已有 1, 新增 2, 失败 0", lastStatus);
        Assert.Equal(string.Empty, lastBackground);
    }

    private sealed class FakeVideoOriginalFrameCacheService(
        IReadOnlyCollection<string> existingFiles,
        Action onExists) : IVideoOriginalFrameCacheService
    {
        private readonly HashSet<string> _existing = new(existingFiles, StringComparer.OrdinalIgnoreCase);
        public int EnsuredCount;
        public string? ReadOnlyFallbackCacheDirectory { get; set; }

        public string GetOriginalFramePath(string filePath) => filePath + ".jpg";

        public bool Exists(string filePath)
        {
            onExists();
            return _existing.Contains(filePath);
        }

        public async Task<VideoOriginalFrameResult> EnsureAsync(
            string filePath,
            CancellationToken ct = default,
            bool cancelExtractionOnCancellation = false)
        {
            // Force continuation onto a ThreadPool thread, mirroring real async FFmpeg extraction.
            await Task.Run(() => Thread.Sleep(5), ct).ConfigureAwait(false);
            Interlocked.Increment(ref EnsuredCount);
            return new VideoOriginalFrameResult(true, false, filePath + ".jpg", null);
        }
    }

    private sealed class StrictUiThreadDispatcher : IDispatcher, IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;

        public int UiThreadId => _thread.ManagedThreadId;

        public StrictUiThreadDispatcher()
        {
            _thread = new Thread(RunLoop) { IsBackground = true, Name = "StrictTestUiThread" };
            _thread.Start();
        }

        private void RunLoop()
        {
            foreach (var action in _queue.GetConsumingEnumerable())
                action();
        }

        public void AssertOnUiThread()
        {
            if (!CheckAccess())
                throw new InvalidOperationException("The calling thread cannot access this object because a different thread owns it.");
        }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

        public void Post(Action action) => _queue.Add(action);

        public Task InvokeAsync(Action action)
        {
            if (CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() =>
            {
                try { action(); tcs.SetResult(); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            return tcs.Task;
        }

        public Task<T> InvokeAsync<T>(Func<T> func)
        {
            if (CheckAccess())
                return Task.FromResult(func());
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(() =>
            {
                try { tcs.SetResult(func()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            return tcs.Task;
        }

        public Task InvokeAsync(Func<Task> func)
        {
            if (CheckAccess())
                return func();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(async () =>
            {
                try { await func(); tcs.SetResult(); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            return tcs.Task;
        }

        public Task<T> InvokeAsync<T>(Func<Task<T>> func)
        {
            if (CheckAccess())
                return func();
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(async () =>
            {
                try { tcs.SetResult(await func()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            return tcs.Task;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(3));
            _queue.Dispose();
        }
    }
}
