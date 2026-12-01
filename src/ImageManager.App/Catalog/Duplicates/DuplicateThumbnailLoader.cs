using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ImageManager.Common.Helpers;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog.Duplicates;

/// <summary>
/// 查重工作台异步缩略图按需加载器：
/// 1) 优先复用主图库已有磁盘/内存缩略图缓存（w384/w512 等），按目标宽高边界框在后台解码缩图，杜绝重复全图解码和长竖图内存膨胀；
/// 2) 右侧对比卡片采用有界组级 LRU（仅常驻最近查看的 3 组），切换组时自动 Dispose 旧组卡片位图；
/// 3) 左侧虚拟化列表通过视口 ContainerPrepared/ContainerClearing 驱动，LIFO + 短防抖优先加载停留可见项，
///    严格限制后台并发工作线程数（最多 2 个）并以有界 LRU（最多常驻 80 张 96px 封面）自动回收滑出视口的旧封面。
/// </summary>
internal sealed class DuplicateThumbnailLoader(IThumbnailCacheService? thumbCache) : IDisposable
{
    internal const int MaxCoverWorkers = 2;
    internal const int MaxCachedCovers = 80;
    internal const int MaxCachedCardGroups = 3;
    private const int CoverStartDebounceMs = 45;
    private const int CoverPreferredCacheWidth = 160;
    private const int CoverMaxWidth = 96;
    private const int CoverMaxHeight = 256;
    private const int CardPreferredCacheWidth = 384;
    private const int CardMaxWidth = 360;
    private const int CardMaxHeight = 360;

    private readonly IThumbnailCacheService? _thumbCache = thumbCache;
    private readonly object _coverLock = new();
    private readonly HashSet<DuplicateGroupItemViewModel> _visibleGroups = new();
    private readonly HashSet<DuplicateGroupItemViewModel> _queuedOrLoading = new();
    private readonly LinkedList<DuplicateGroupItemViewModel> _pendingStack = new();
    private readonly LinkedList<DuplicateGroupItemViewModel> _coverLru = new();
    private readonly Dictionary<DuplicateGroupItemViewModel, LinkedListNode<DuplicateGroupItemViewModel>> _coverLruNodes = new();
    private readonly LinkedList<DuplicateGroupItemViewModel> _cardGroupLru = new();
    private readonly Dictionary<DuplicateGroupItemViewModel, LinkedListNode<DuplicateGroupItemViewModel>> _cardGroupLruNodes = new();

    private CancellationTokenSource? _groupCts;
    private CancellationTokenSource? _coverSessionCts;
    private int _activeCoverWorkers;
    private bool _disposed;

    internal int VisibleCoverGroupCount { get { lock (_coverLock) return _visibleGroups.Count; } }
    internal int CachedCoverCount { get { lock (_coverLock) return _coverLru.Count; } }
    internal int CachedCardGroupCount => _cardGroupLru.Count;

    public async Task LoadGroupCardsAsync(DuplicateGroupItemViewModel group)
    {
        if (_disposed)
            return;

        // 切组时先维护右侧卡片 LRU 并立即释放超出上限的旧组卡片位图（即便 _thumbCache 为空也保持状态一致）
        var evictedGroups = TouchCardGroupLruAndCollectEvictions(group);
        if (evictedGroups is not null)
        {
            foreach (var oldGroup in evictedGroups)
                oldGroup.DisposeCardThumbnails();
        }

        if (_thumbCache is null)
            return;

        CancelAndDispose(ref _groupCts);
        var cts = new CancellationTokenSource();
        _groupCts = cts;

        try
        {
            foreach (var card in group.Items)
            {
                if (cts.IsCancellationRequested || _disposed || card.Thumbnail is not null)
                    continue;

                var bmp = await DecodeBitmapOffUiThreadAsync(
                    card.FilePath, CardPreferredCacheWidth, CardMaxWidth, CardMaxHeight, cts.Token);
                if (bmp is not null && !cts.IsCancellationRequested && !_disposed)
                    card.SetThumbnail(bmp);
                else
                    bmp?.Dispose();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateThumbLoader] 加载组内缩略图失败: {ex.Message}");
        }
    }

    public void ResetCoverState()
    {
        CancellationTokenSource? oldCts;
        lock (_coverLock)
        {
            oldCts = _coverSessionCts;
            _coverSessionCts = null;
            _visibleGroups.Clear();
            _queuedOrLoading.Clear();
            _pendingStack.Clear();
            _coverLru.Clear();
            _coverLruNodes.Clear();
        }

        _cardGroupLru.Clear();
        _cardGroupLruNodes.Clear();

        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            oldCts.Dispose();
        }
    }

    /// <summary>
    /// 当某个组已被清理或忽略移出列表时，将其从封面/卡片 LRU 与可见集合中摘除并释放位图。
    /// </summary>
    public void EvictGroup(DuplicateGroupItemViewModel group)
    {
        lock (_coverLock)
        {
            _visibleGroups.Remove(group);
            _queuedOrLoading.Remove(group);
            if (_coverLruNodes.Remove(group, out var coverNode))
                _coverLru.Remove(coverNode);
        }

        if (_cardGroupLruNodes.Remove(group, out var cardNode))
            _cardGroupLru.Remove(cardNode);

        group.DisposeThumbnails();
    }

    public void OnGroupVisible(DuplicateGroupItemViewModel group)
    {
        if (_thumbCache is null || _disposed)
            return;

        var startWorker = false;
        CancellationToken token;

        lock (_coverLock)
        {
            if (_disposed)
                return;

            _visibleGroups.Add(group);
            if (group.CoverThumbnail is not null)
            {
                TouchCoverLruLocked(group);
                return;
            }

            if (!_queuedOrLoading.Add(group))
                return;

            _coverSessionCts ??= new CancellationTokenSource();
            token = _coverSessionCts.Token;

            // LIFO 入栈：快速拖滚动条时优先解码最新滑入视口的封面
            _pendingStack.AddFirst(group);
            if (_activeCoverWorkers < MaxCoverWorkers)
            {
                _activeCoverWorkers++;
                startWorker = true;
            }
        }

        if (startWorker)
            StartCoverWorker(token);
    }

    public void OnGroupHidden(DuplicateGroupItemViewModel group)
    {
        List<DuplicateGroupItemViewModel>? toEvict = null;
        lock (_coverLock)
        {
            _visibleGroups.Remove(group);
            if (_coverLru.Count > MaxCachedCovers)
                toEvict = CollectEvictionsLocked();
        }

        if (toEvict is not null)
        {
            foreach (var old in toEvict)
                old.SetCoverThumbnail(null);
        }
    }

    internal List<DuplicateGroupItemViewModel>? TouchCardGroupLruAndCollectEvictions(DuplicateGroupItemViewModel group)
    {
        if (_cardGroupLruNodes.TryGetValue(group, out var existing))
        {
            _cardGroupLru.Remove(existing);
            _cardGroupLru.AddFirst(existing);
        }
        else
        {
            var node = _cardGroupLru.AddFirst(group);
            _cardGroupLruNodes[group] = node;
        }

        if (_cardGroupLru.Count <= MaxCachedCardGroups)
            return null;

        List<DuplicateGroupItemViewModel>? evicted = null;
        while (_cardGroupLru.Count > MaxCachedCardGroups && _cardGroupLru.Last is { } tail)
        {
            if (ReferenceEquals(tail.Value, group))
                break;
            _cardGroupLru.RemoveLast();
            _cardGroupLruNodes.Remove(tail.Value);
            evicted ??= [];
            evicted.Add(tail.Value);
        }

        return evicted;
    }

    private void StartCoverWorker(CancellationToken token)
    {
        // 不向 Task.Run 传 token，确保每个已计数的 worker 必然进入 RunCoverWorkerAsync 的 finally 完成计数回收
        _ = Task.Run(() => RunCoverWorkerAsync(token));
    }

    private async Task RunCoverWorkerAsync(CancellationToken token)
    {
        try
        {
            // 短防抖：高速拖滚动条时让滑过的中间行先触发 OnGroupHidden，在锁内 O(1) 丢弃免做无效解码
            await Task.Delay(CoverStartDebounceMs, token).ConfigureAwait(false);

            while (!token.IsCancellationRequested && !_disposed)
            {
                DuplicateGroupItemViewModel? next = null;
                lock (_coverLock)
                {
                    while (_pendingStack.First is { } node)
                    {
                        _pendingStack.RemoveFirst();
                        var candidate = node.Value;
                        if (_visibleGroups.Contains(candidate) && candidate.CoverThumbnail is null)
                        {
                            next = candidate;
                            break;
                        }
                        // 已滑出视口或已有封面，直接丢弃免做无用解码
                        _queuedOrLoading.Remove(candidate);
                    }

                    if (next is null)
                        break;
                }

                var firstItem = next.Items.FirstOrDefault();
                Bitmap? decoded = null;
                try
                {
                    if (firstItem is not null)
                    {
                        decoded = await DecodeBitmapOnBackgroundAsync(
                            firstItem.FilePath, CoverPreferredCacheWidth, CoverMaxWidth, CoverMaxHeight, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    decoded?.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    decoded?.Dispose();
                    decoded = null;
                    AppLogger.Warn($"[DuplicateThumbLoader] 视口封面解码失败: {ex.Message}");
                }

                var target = next;
                var bitmap = decoded;
                Dispatcher.UIThread.Post(
                    () => ApplyDecodedCoverOnUiThread(target, bitmap, token),
                    DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            var respawn = false;
            lock (_coverLock)
            {
                if (_activeCoverWorkers > 0)
                    _activeCoverWorkers--;

                // 若在退出窗口期内有新项入栈且当前会话仍有效，补启一个 worker 避免末尾项遗漏
                if (!_disposed &&
                    !token.IsCancellationRequested &&
                    _coverSessionCts is { IsCancellationRequested: false } activeCts &&
                    activeCts.Token == token &&
                    _pendingStack.Count > 0 &&
                    _activeCoverWorkers < MaxCoverWorkers)
                {
                    _activeCoverWorkers++;
                    respawn = true;
                }
            }

            if (respawn)
                StartCoverWorker(token);
        }
    }

    private void ApplyDecodedCoverOnUiThread(
        DuplicateGroupItemViewModel group,
        Bitmap? bitmap,
        CancellationToken token)
    {
        List<DuplicateGroupItemViewModel>? toEvict = null;
        var shouldAssign = false;

        lock (_coverLock)
        {
            _queuedOrLoading.Remove(group);
            if (!_disposed && !token.IsCancellationRequested && bitmap is not null && _visibleGroups.Contains(group))
            {
                shouldAssign = true;
                TouchCoverLruLocked(group);
                toEvict = CollectEvictionsLocked();
            }
        }

        if (shouldAssign)
            group.SetCoverThumbnail(bitmap);
        else
            bitmap?.Dispose();

        if (toEvict is not null)
        {
            foreach (var old in toEvict)
                old.SetCoverThumbnail(null);
        }
    }

    private void TouchCoverLruLocked(DuplicateGroupItemViewModel group)
    {
        if (_coverLruNodes.TryGetValue(group, out var existing))
        {
            _coverLru.Remove(existing);
            _coverLru.AddFirst(existing);
            return;
        }

        var node = _coverLru.AddFirst(group);
        _coverLruNodes[group] = node;
    }

    private List<DuplicateGroupItemViewModel>? CollectEvictionsLocked()
    {
        if (_coverLru.Count <= MaxCachedCovers)
            return null;

        List<DuplicateGroupItemViewModel>? evicted = null;
        var cur = _coverLru.Last;
        while (cur is not null && _coverLru.Count > MaxCachedCovers)
        {
            var prev = cur.Previous;
            var candidate = cur.Value;
            if (!_visibleGroups.Contains(candidate))
            {
                _coverLru.Remove(cur);
                _coverLruNodes.Remove(candidate);
                evicted ??= [];
                evicted.Add(candidate);
            }
            cur = prev;
        }

        return evicted;
    }

    internal static (bool DecodeByHeight, int TargetPixels) ResolveDecodeTarget(
        int srcWidth,
        int srcHeight,
        int maxWidth,
        int maxHeight)
    {
        if (srcWidth > 0 && srcHeight > 0)
        {
            var projectedHeight = (long)srcHeight * maxWidth / srcWidth;
            if (projectedHeight > maxHeight)
                return (true, maxHeight);
        }

        return (false, maxWidth);
    }

    private Task<Bitmap?> DecodeBitmapOffUiThreadAsync(
        string filePath,
        int preferredCacheWidth,
        int maxBitmapWidth,
        int maxBitmapHeight,
        CancellationToken ct)
    {
        return Task.Run(
            () => DecodeBitmapOnBackgroundAsync(filePath, preferredCacheWidth, maxBitmapWidth, maxBitmapHeight, ct),
            ct);
    }

    private async Task<Bitmap?> DecodeBitmapOnBackgroundAsync(
        string filePath,
        int preferredCacheWidth,
        int maxBitmapWidth,
        int maxBitmapHeight,
        CancellationToken ct)
    {
        if (_thumbCache is null)
            return null;

        try
        {
            var (data, srcWidth, srcHeight) = await _thumbCache
                .GetBestAvailableThumbnailAsync(filePath, preferredCacheWidth, ct)
                .ConfigureAwait(false);
            if (data is null || data.Length == 0 || ct.IsCancellationRequested)
                return null;
            using var ms = new MemoryStream(data, writable: false);
            var (decodeByHeight, targetPixels) = ResolveDecodeTarget(srcWidth, srcHeight, maxBitmapWidth, maxBitmapHeight);
            return decodeByHeight
                ? Bitmap.DecodeToHeight(ms, targetPixels)
                : Bitmap.DecodeToWidth(ms, targetPixels);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateThumbLoader] 解码缩略图失败 ({filePath}): {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelAndDispose(ref _groupCts);
        ResetCoverState();
    }

    private static void CancelAndDispose(ref CancellationTokenSource? field)
    {
        var old = field;
        field = null;
        if (old is null) return;
        try { old.Cancel(); } catch (ObjectDisposedException) { }
        old.Dispose();
    }
}
