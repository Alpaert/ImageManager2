using System.IO;
using ImageManager.App.Catalog;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Core.Catalog;
using ImageManager.Core.Services;

namespace ImageManager.App.Media;

/// <summary>
/// 当前目录媒体/封面文件外部变更防抖失效与预览刷新协作者。
/// </summary>
internal sealed class PreviewFileChangeCoordinator
{
    internal const int MaxQueuedPaths = 256;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IDispatcher _dispatcher;
    private readonly PageManager _pageManager;
    private readonly Func<IFolderDetailsService?> _getFolderDetailsService;
    private readonly Func<bool> _getIsDisposed;
    private readonly Func<string> _getCurrentFolder;
    private readonly Func<CancellationToken> _getCurrentFolderWorkToken;
    private readonly Func<IEnumerable<ImageViewItem>> _getImages;
    private readonly Func<ContinuousImageItemSource?> _getContinuousImageItemSource;
    private readonly Func<bool> _getDetailsIsFolder;
    private readonly Func<string?> _getDetailsCurrentPath;
    private readonly Func<IReadOnlySet<string>, IEnumerable<ImageViewItem>> _getMaterializedThumbnailItems;
    private readonly Action<string, bool> _refreshFolderDetails;
    private readonly Action<IEnumerable<string>, bool> _refreshDetailsForFiles;
    private readonly Func<ImageDisplayRange> _getEffectiveFolderViewportRange;
    private readonly Func<IReadOnlyList<FolderViewItem>> _getFolderItems;
    private readonly Func<int> _getFolderThumbnailRequestVersion;
    private readonly Func<int> _getFolderThumbnailDecodeWidth;
    private readonly Func<FolderViewItem, string, int, int, CancellationToken, Task> _loadFolderCardThumbnailAsync;
    private readonly Func<Task> _refreshKnownFolderCoversAsync;
    private readonly Action<string, CancellationToken, Func<CancellationToken, Task>> _runBackgroundSafe;

    private readonly object _gate = new();
    private readonly HashSet<string> _changedPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private bool _overflow;

    public PreviewFileChangeCoordinator(
        IThumbnailCacheService thumbCache,
        IDispatcher dispatcher,
        PageManager pageManager,
        Func<IFolderDetailsService?> getFolderDetailsService,
        Func<bool> getIsDisposed,
        Func<string> getCurrentFolder,
        Func<CancellationToken> getCurrentFolderWorkToken,
        Func<IEnumerable<ImageViewItem>> getImages,
        Func<ContinuousImageItemSource?> getContinuousImageItemSource,
        Func<bool> getDetailsIsFolder,
        Func<string?> getDetailsCurrentPath,
        Func<IReadOnlySet<string>, IEnumerable<ImageViewItem>> getMaterializedThumbnailItems,
        Action<string, bool> refreshFolderDetails,
        Action<IEnumerable<string>, bool> refreshDetailsForFiles,
        Func<ImageDisplayRange> getEffectiveFolderViewportRange,
        Func<IReadOnlyList<FolderViewItem>> getFolderItems,
        Func<int> getFolderThumbnailRequestVersion,
        Func<int> getFolderThumbnailDecodeWidth,
        Func<FolderViewItem, string, int, int, CancellationToken, Task> loadFolderCardThumbnailAsync,
        Func<Task> refreshKnownFolderCoversAsync,
        Action<string, CancellationToken, Func<CancellationToken, Task>> runBackgroundSafe)
    {
        _thumbCache = thumbCache;
        _dispatcher = dispatcher;
        _pageManager = pageManager;
        _getFolderDetailsService = getFolderDetailsService;
        _getIsDisposed = getIsDisposed;
        _getCurrentFolder = getCurrentFolder;
        _getCurrentFolderWorkToken = getCurrentFolderWorkToken;
        _getImages = getImages;
        _getContinuousImageItemSource = getContinuousImageItemSource;
        _getDetailsIsFolder = getDetailsIsFolder;
        _getDetailsCurrentPath = getDetailsCurrentPath;
        _getMaterializedThumbnailItems = getMaterializedThumbnailItems;
        _refreshFolderDetails = refreshFolderDetails;
        _refreshDetailsForFiles = refreshDetailsForFiles;
        _getEffectiveFolderViewportRange = getEffectiveFolderViewportRange;
        _getFolderItems = getFolderItems;
        _getFolderThumbnailRequestVersion = getFolderThumbnailRequestVersion;
        _getFolderThumbnailDecodeWidth = getFolderThumbnailDecodeWidth;
        _loadFolderCardThumbnailAsync = loadFolderCardThumbnailAsync;
        _refreshKnownFolderCoversAsync = refreshKnownFolderCoversAsync;
        _runBackgroundSafe = runBackgroundSafe;
    }

    public void QueueInvalidation(string path) => QueueInvalidation(path, debounceMs: 500);

    internal void QueueInvalidation(string path, int debounceMs)
    {
        if (FolderItemsReconciler.IsTemporaryDownloadFile(path))
            return;

        _getFolderDetailsService()?.Invalidate(path);
        CancellationToken token;
        lock (_gate)
        {
            if (_getIsDisposed()) return;
            if (_changedPaths.Count < MaxQueuedPaths) _changedPaths.Add(path);
            else _overflow = true;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new();
            token = _cts.Token;
        }

        _runBackgroundSafe("preview-content-change", token, async ct =>
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, ct);
            string[] changed;
            bool overflow;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                changed = _changedPaths.ToArray();
                overflow = _overflow;
                _changedPaths.Clear();
                _overflow = false;
            }

            ct = _getCurrentFolderWorkToken();

            var targets = overflow
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(changed.Where(FileTypeConstants.IsMediaFile), StringComparer.OrdinalIgnoreCase);
            var directories = changed.Select(Path.GetDirectoryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var overflowCandidates = new List<(string Path, string? Version)>();
            string? overflowDetailsCandidate = null;
            await _dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || _getIsDisposed()) return;
                var materialized = _getImages().Concat(_getContinuousImageItemSource()?.GetAllCachedItems() ?? []);
                foreach (var item in materialized)
                {
                    if (item.IsMusic && directories.Contains(Path.GetDirectoryName(item.FilePath)))
                        targets.Add(item.FilePath);
                    else if (overflow && !targets.Contains(item.FilePath))
                        overflowCandidates.Add((item.FilePath, item.ThumbnailVersion));
                }
                if (!_getDetailsIsFolder() && _getDetailsCurrentPath() is { } current)
                {
                    if (FileTypeConstants.IsMusicFile(current) && directories.Contains(Path.GetDirectoryName(current)))
                        targets.Add(current);
                    else if (overflow && !targets.Contains(current))
                        overflowDetailsCandidate = current;
                }
            });

            if (overflow && (overflowCandidates.Count > 0 || overflowDetailsCandidate is not null))
            {
                var staleTargets = await Task.Run(() =>
                {
                    var stale = new List<string>();
                    foreach (var candidate in overflowCandidates)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!string.IsNullOrEmpty(candidate.Version) &&
                            !FolderCoverSession.IsSourceCurrent(_thumbCache, candidate.Path, candidate.Version))
                            stale.Add(candidate.Path);
                    }
                    if (overflowDetailsCandidate is not null)
                        stale.Add(overflowDetailsCandidate);
                    return stale;
                }, ct);
                foreach (var stalePath in staleTargets)
                    targets.Add(stalePath);
            }

            if (targets.Count > 0)
            {
                await Task.Run(() =>
                {
                    foreach (var target in targets)
                    {
                        ct.ThrowIfCancellationRequested();
                        _thumbCache.InvalidateThumbnail(target);
                    }
                }, ct);
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || _getIsDisposed()) return;
                var items = targets.Count > 0 ? _getMaterializedThumbnailItems(targets).ToList() : new List<ImageViewItem>();
                foreach (var item in items)
                {
                    item.ThumbnailVersion = null;
                    item.HasNoPreview = false;
                    if (item.ThumbnailData is { Length: > 0 })
                    {
                        item.IsRefreshingThumbnail = true;
                        item.IsLoading = false;
                    }
                    else
                    {
                        item.IsLoaded = false;
                    }
                }

                if (_getDetailsIsFolder() && _getDetailsCurrentPath() is { } folder)
                    _refreshFolderDetails(folder, false);
                else if (targets.Count > 0)
                    _refreshDetailsForFiles(targets, true);

                if (items.Count > 0)
                    _pageManager.LoadThumbnailsForItems(items);
                if (targets.Count > 0)
                {
                    var range = _getEffectiveFolderViewportRange();
                    var folderItems = _getFolderItems();
                    var currentFolder = _getCurrentFolder();
                    var requestVersion = _getFolderThumbnailRequestVersion();
                    var decodeWidth = _getFolderThumbnailDecodeWidth();
                    var workToken = _getCurrentFolderWorkToken();
                    for (var i = range.StartIndex; i < range.EndExclusive && i < folderItems.Count; i++)
                    {
                        var card = folderItems[i];
                        if (card.CoverMediaPath is not { } cover || !targets.Contains(cover)) continue;
                        _ = _loadFolderCardThumbnailAsync(card, currentFolder, requestVersion, decodeWidth, workToken);
                    }
                }

                _ = _refreshKnownFolderCoversAsync();
            });
        });
    }

    public void Stop()
    {
        lock (_gate)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _changedPaths.Clear();
            _overflow = false;
        }
    }
}
