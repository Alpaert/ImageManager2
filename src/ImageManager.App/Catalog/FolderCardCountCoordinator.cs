using System.Collections.Concurrent;
using System.IO;
using ImageManager.App.Models;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// 文件夹卡片媒体计数后台工作线程池、视口优先调度与防抖UI合批协作者。
/// </summary>
public sealed class FolderCardCountCoordinator
{
    private readonly IDispatcher _dispatcher;
    private readonly Func<IVirtualFolderRepository?> _getVirtualFolderRepository;
    private readonly Func<int> _getCurrentRequestVersion;
    private readonly Func<ImageDisplayRange> _getViewportRange;

    private WorkState? _activeWork;

    public FolderCardCountCoordinator(
        IDispatcher dispatcher,
        Func<IVirtualFolderRepository?> getVirtualFolderRepository,
        Func<int> getCurrentRequestVersion,
        Func<ImageDisplayRange> getViewportRange)
    {
        _dispatcher = dispatcher;
        _getVirtualFolderRepository = getVirtualFolderRepository;
        _getCurrentRequestVersion = getCurrentRequestVersion;
        _getViewportRange = getViewportRange;
    }

    public void Cancel() => _activeWork = null;

    public void StartWorkers(
        int requestVersion,
        IReadOnlyList<FolderViewItem> items,
        bool isVirtual,
        CancellationToken token,
        bool skipLoaded = false)
    {
        if (items.Count == 0 || token.IsCancellationRequested)
            return;

        var state = new WorkState(requestVersion, items, isVirtual, token, skipLoaded);
        if (state.RemainingCount <= 0)
        {
            _activeWork = null;
            return;
        }

        _activeWork = state;
        PrioritizeRange(state, _getViewportRange());

        var workerCount = Math.Min(4, state.RemainingCount);
        for (var w = 0; w < workerCount; w++)
            _ = Task.Run(async () => await RunWorkerAsync(state).ConfigureAwait(false), CancellationToken.None);
    }

    public void PrioritizeVisibleRange(int currentRequestVersion, ImageDisplayRange range)
    {
        if (_activeWork is { } work && work.RequestVersion == currentRequestVersion)
            PrioritizeRange(work, range);
    }

    public static int CountDirectMediaFiles(string folder, CancellationToken ct)
    {
        try
        {
            var count = 0;
            foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                if (FileTypeConstants.IsMediaFile(file))
                    count++;
            }

            return count;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Count direct media files failed: {folder} | {ex.Message}");
            return 0;
        }
    }

    private static void PrioritizeRange(WorkState state, ImageDisplayRange range)
    {
        if (range.IsEmpty)
            return;

        var start = Math.Clamp(range.StartIndex, 0, state.Items.Count);
        var end = Math.Clamp(range.EndExclusive, start, state.Items.Count);
        lock (state.Gate)
        {
            for (var i = start; i < end; i++)
            {
                if (!state.Claimed[i] && !state.QueuedPriority[i])
                {
                    state.QueuedPriority[i] = true;
                    state.PriorityQueue.Enqueue(i);
                }
            }
        }
    }

    private static int TryTakeNextIndex(WorkState state)
    {
        lock (state.Gate)
        {
            while (state.PriorityQueue.Count > 0)
            {
                var idx = state.PriorityQueue.Dequeue();
                if (!state.Claimed[idx])
                {
                    state.Claimed[idx] = true;
                    return idx;
                }
            }

            while (state.NextBackgroundIndex < state.Items.Count)
            {
                var idx = state.NextBackgroundIndex++;
                if (!state.Claimed[idx])
                {
                    state.Claimed[idx] = true;
                    return idx;
                }
            }

            return -1;
        }
    }

    private async Task RunWorkerAsync(WorkState state)
    {
        try
        {
            while (!state.Token.IsCancellationRequested &&
                   state.RequestVersion == _getCurrentRequestVersion())
            {
                var idx = TryTakeNextIndex(state);
                if (idx < 0)
                    break;

                var item = state.Items[idx];
                int count;
                if (state.IsVirtual)
                {
                    if (_getVirtualFolderRepository() is not { } repository || item.VirtualFolderId is not { } id)
                        continue;

                    var members = await repository.GetMembersAsync(id, false, state.Token).ConfigureAwait(false);
                    count = members.Count;
                }
                else
                {
                    count = CountDirectMediaFiles(item.FolderPath, state.Token);
                }

                if (state.Token.IsCancellationRequested ||
                    state.RequestVersion != _getCurrentRequestVersion())
                    break;

                state.PendingResults.Enqueue((idx, count));
                SchedulePendingFlush(state);
            }
        }
        catch (OperationCanceledException) when (state.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Folder card count worker failed: {ex.Message}");
        }
    }

    private void SchedulePendingFlush(WorkState state)
    {
        if (Interlocked.CompareExchange(ref state.FlushScheduled, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(35, state.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref state.FlushScheduled, 0);
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                Interlocked.Exchange(ref state.FlushScheduled, 0);
                if (state.Token.IsCancellationRequested ||
                    state.RequestVersion != _getCurrentRequestVersion())
                    return;

                var applied = 0;
                while (state.PendingResults.TryDequeue(out var update))
                {
                    if ((uint)update.Index < (uint)state.Items.Count)
                        state.Items[update.Index].SetMediaCount(update.Count);

                    applied++;
                    if (applied >= 250 && !state.PendingResults.IsEmpty)
                    {
                        SchedulePendingFlush(state);
                        break;
                    }
                }
            });
        }, CancellationToken.None);
    }

    private sealed class WorkState
    {
        public readonly int RequestVersion;
        public readonly IReadOnlyList<FolderViewItem> Items;
        public readonly bool IsVirtual;
        public readonly CancellationToken Token;
        public readonly object Gate = new();
        public readonly bool[] Claimed;
        public readonly bool[] QueuedPriority;
        public readonly Queue<int> PriorityQueue = new();
        public readonly ConcurrentQueue<(int Index, int Count)> PendingResults = new();
        public int NextBackgroundIndex;
        public int FlushScheduled;
        public int RemainingCount;

        public WorkState(int requestVersion, IReadOnlyList<FolderViewItem> items, bool isVirtual, CancellationToken token, bool skipLoaded)
        {
            RequestVersion = requestVersion;
            Items = items;
            IsVirtual = isVirtual;
            Token = token;
            Claimed = new bool[items.Count];
            QueuedPriority = new bool[items.Count];
            var remaining = 0;
            for (var i = 0; i < items.Count; i++)
            {
                if (skipLoaded && items[i].IsMediaCountLoaded)
                    Claimed[i] = true;
                else
                    remaining++;
            }
            RemainingCount = remaining;
        }
    }
}
