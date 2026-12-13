using ImageManager.App.Models;
using ImageManager.App.Recognition;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// Manages per-file tag cache, tag count cache, CRUD/batch mutations, and recognition suppression sync.
/// </summary>
public sealed class ImageTagCatalogCoordinator
{
    private readonly IImageMetaRepository _metaRepo;
    private readonly ITagRepository _tagRepo;
    private readonly ITagSearchEngine _tagSearch;
    private readonly IDispatcher _dispatcher;
    private readonly RecognitionTagSyncService _recognitionSync;

    private readonly Func<IReadOnlyList<ImageViewItem>> _getDisplayedImages;
    private readonly Func<IEnumerable<ImageViewItem>> _getContinuousCachedItems;
    private readonly Func<IEnumerable<string>, IReadOnlyList<ImageViewItem>> _getMaterializedThumbnailItems;
    private readonly Func<string?> _getActiveDetailFilePath;
    private readonly Action<IEnumerable<string>?> _refreshDetailsForFiles;
    private readonly Func<Task> _refreshTypedSuggestionsIfFocusedAsync;
    private readonly Action _invalidateCoTagSuggestionCache;

    public const int DefaultMaxCachedFiles = 2000;
    private const int MaxTagPoolEntries = 32768;

    private List<TagCount>? _cachedTagCounts;
    private DateTime _tagCountsCacheTime = DateTime.MinValue;
    private readonly TimeSpan _tagCountsCacheDuration = TimeSpan.FromMinutes(5);
    private readonly object _tagCountsCacheLock = new();
    private readonly int _maxCachedFiles;
    private readonly Dictionary<string, List<string>> _tagCacheByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LinkedListNode<string>> _tagCacheNodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _tagCacheLru = new();
    private readonly Dictionary<string, string> _tagNamePool = new(StringComparer.Ordinal);
    private readonly object _tagCacheLock = new();

    public ImageTagCatalogCoordinator(
        IImageMetaRepository metaRepo,
        ITagRepository tagRepo,
        ITagSearchEngine tagSearch,
        IDispatcher dispatcher,
        RecognitionTagSyncService recognitionSync,
        Func<IReadOnlyList<ImageViewItem>> getDisplayedImages,
        Func<IEnumerable<ImageViewItem>> getContinuousCachedItems,
        Func<IEnumerable<string>, IReadOnlyList<ImageViewItem>> getMaterializedThumbnailItems,
        Func<string?> getActiveDetailFilePath,
        Action<IEnumerable<string>?> refreshDetailsForFiles,
        Func<Task> refreshTypedSuggestionsIfFocusedAsync,
        Action invalidateCoTagSuggestionCache,
        int maxCachedFiles = DefaultMaxCachedFiles)
    {
        _metaRepo = metaRepo;
        _tagRepo = tagRepo;
        _tagSearch = tagSearch;
        _dispatcher = dispatcher;
        _recognitionSync = recognitionSync;
        _getDisplayedImages = getDisplayedImages;
        _getContinuousCachedItems = getContinuousCachedItems;
        _getMaterializedThumbnailItems = getMaterializedThumbnailItems;
        _getActiveDetailFilePath = getActiveDetailFilePath;
        _refreshDetailsForFiles = refreshDetailsForFiles;
        _refreshTypedSuggestionsIfFocusedAsync = refreshTypedSuggestionsIfFocusedAsync;
        _invalidateCoTagSuggestionCache = invalidateCoTagSuggestionCache;
        _maxCachedFiles = Math.Max(16, maxCachedFiles);
    }

    public int CachedFileCount
    {
        get { lock (_tagCacheLock) return _tagCacheByPath.Count; }
    }

    public void ClearAllTagCache()
    {
        lock (_tagCacheLock)
        {
            _tagCacheByPath.Clear();
            _tagCacheNodes.Clear();
            _tagCacheLru.Clear();
            if (_tagNamePool.Count > MaxTagPoolEntries)
                _tagNamePool.Clear();
        }
    }

    public void TrimForMemoryPressure(int maxEntries = 256)
    {
        var limit = Math.Max(0, maxEntries);
        lock (_tagCacheLock)
        {
            EvictTagCacheUntilLocked(limit);
            if (_tagNamePool.Count > MaxTagPoolEntries)
                _tagNamePool.Clear();
        }
    }

    public void ClearTagCacheForPath(string filePath)
    {
        lock (_tagCacheLock) SetTagCacheLocked(filePath, new List<string>());
    }

    public void CacheTagsForFile(string filePath, List<string> tagNames)
    {
        lock (_tagCacheLock) SetTagCacheLocked(filePath, InternTagListLocked(tagNames));
    }

    public int SeedMissingTags(IReadOnlyDictionary<string, List<string>> tagMap)
    {
        int loadedCount = 0;
        lock (_tagCacheLock)
        {
            foreach (var kv in tagMap)
            {
                if (kv.Value.Count > 0 && !_tagCacheByPath.ContainsKey(kv.Key))
                {
                    SetTagCacheLocked(kv.Key, InternTagListLocked(kv.Value));
                    loadedCount++;
                }
            }
        }
        return loadedCount;
    }

    public List<string> GetTagsForFile(string filePath)
    {
        lock (_tagCacheLock)
        {
            if (_tagCacheByPath.TryGetValue(filePath, out var tags))
            {
                TouchTagCacheLocked(filePath);
                return new List<string>(tags);
            }
            return new List<string>();
        }
    }

    private string InternTagNameLocked(string tagName)
    {
        if (_tagNamePool.TryGetValue(tagName, out var existing))
            return existing;
        if (_tagNamePool.Count >= MaxTagPoolEntries)
            return tagName;
        _tagNamePool[tagName] = tagName;
        return tagName;
    }

    private List<string> InternTagListLocked(IEnumerable<string> tags)
    {
        var list = tags is ICollection<string> col ? new List<string>(col.Count) : new List<string>();
        foreach (var tag in tags)
            list.Add(InternTagNameLocked(tag));
        return list;
    }

    private void SetTagCacheLocked(string filePath, List<string> tags)
    {
        _tagCacheByPath[filePath] = tags;
        TouchTagCacheLocked(filePath);
        EvictTagCacheUntilLocked(_maxCachedFiles);
    }

    private void TouchTagCacheLocked(string filePath)
    {
        if (_tagCacheNodes.TryGetValue(filePath, out var existing))
        {
            if (existing.List is not null)
                _tagCacheLru.Remove(existing);
            _tagCacheLru.AddFirst(existing);
        }
        else
        {
            var node = _tagCacheLru.AddFirst(filePath);
            _tagCacheNodes[filePath] = node;
        }
    }

    private void EvictTagCacheUntilLocked(int limit)
    {
        while (_tagCacheByPath.Count > limit && _tagCacheLru.Last is { } oldest)
        {
            _tagCacheLru.RemoveLast();
            _tagCacheNodes.Remove(oldest.Value);
            _tagCacheByPath.Remove(oldest.Value);
        }
    }

    public async Task<List<string>> GetTagsForFileAsync(string filePath)
    {
        var meta = await Task.Run(() => _metaRepo.GetByPathAsync(filePath));
        return meta?.Tags.Select(t => t.Name).ToList() ?? new List<string>();
    }

    public async Task<RenameResult> RenameTagAsync(string oldName, string newName)
    {
        return await Task.Run(async () =>
        {
            var result = await _tagRepo.RenameTagAsync(oldName, newName);
            if (result == RenameResult.Conflict) return RenameResult.Conflict;
            await _recognitionSync.RenameArtistSuppressionAsync(oldName, newName);
            await _recognitionSync.RenameCharacterSuppressionAsync(oldName, newName);

            lock (_tagCacheLock)
            {
                foreach (var tags in _tagCacheByPath.Values)
                    for (int i = 0; i < tags.Count; i++)
                        if (string.Equals(tags[i], oldName, StringComparison.OrdinalIgnoreCase))
                            tags[i] = newName;
            }

            InvalidateTagCountsCache();
            await RefreshTagCountsAsync(forceRefresh: true);
            _recognitionSync.SyncArtistName(oldName, newName);
            await RefreshTagsAfterExternalWriteAsync(Array.Empty<string>(), refreshCounts: false);
            return RenameResult.Success;
        });
    }

    public async Task MergeTagsAsync(string oldName, string newName)
    {
        await Task.Run(async () =>
        {
            await _tagRepo.MergeTagsAsync(oldName, newName);
            await _recognitionSync.RenameArtistSuppressionAsync(oldName, newName);
            await _recognitionSync.RenameCharacterSuppressionAsync(oldName, newName);

            lock (_tagCacheLock)
            {
                foreach (var tags in _tagCacheByPath.Values)
                {
                    for (int i = tags.Count - 1; i >= 0; i--)
                    {
                        if (!string.Equals(tags[i], oldName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!tags.Contains(newName, StringComparer.OrdinalIgnoreCase)) tags[i] = newName;
                        else tags.RemoveAt(i);
                    }
                }
            }

            InvalidateTagCountsCache();
            await RefreshTagCountsAsync(forceRefresh: true);
            _recognitionSync.SyncArtistName(oldName, newName);
            await RefreshTagsAfterExternalWriteAsync(Array.Empty<string>(), refreshCounts: false);
        });
    }

    public async Task RefreshTagCountsAsync(bool forceRefresh = false)
    {
        lock (_tagCountsCacheLock)
        {
            if (!forceRefresh && _cachedTagCounts != null &&
                DateTime.Now - _tagCountsCacheTime < _tagCountsCacheDuration)
            {
                _tagSearch.AllTagCounts = _cachedTagCounts;
                return;
            }
        }

        var counts = await Task.Run(() => _tagRepo.GetAllTagCountsAsync());
        lock (_tagCountsCacheLock)
        {
            _cachedTagCounts = counts;
            _tagCountsCacheTime = DateTime.Now;
        }
        _tagSearch.AllTagCounts = counts;
        await _refreshTypedSuggestionsIfFocusedAsync();
    }

    public async Task RefreshTagsAfterExternalWriteAsync(IEnumerable<string> affectedPaths, bool refreshCounts = true)
    {
        var paths = affectedPaths.Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (paths.Count == 0)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                var detailPath = _getActiveDetailFilePath();
                paths.AddRange(_getDisplayedImages().Concat(_getContinuousCachedItems())
                    .Select(item => item.FilePath)
                    .Concat(detailPath != null ? [detailPath] : [])
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
            });
        }

        if (paths.Count > 0)
        {
            var tagMap = await Task.Run(async () =>
            {
                var loaded = await _metaRepo.GetTagMapByPathsAsync(paths).ConfigureAwait(false);
                lock (_tagCacheLock)
                {
                    foreach (var path in paths)
                        SetTagCacheLocked(path, loaded.TryGetValue(path, out var tags) ? InternTagListLocked(tags) : new List<string>());
                }
                return loaded;
            });
            await _dispatcher.InvokeAsync(() =>
            {
                foreach (var item in _getMaterializedThumbnailItems(paths))
                {
                    item.Tags = tagMap.TryGetValue(item.FilePath, out var tags) ? new List<string>(tags) : new List<string>();
                    item.NotifyAll();
                }
            });
        }

        _refreshDetailsForFiles(paths.Count == 0 ? null : paths);
        if (refreshCounts)
        {
            InvalidateTagCountsCache();
            await RefreshTagCountsAsync(forceRefresh: true);
        }

        if (_tagSearch.IsSuggestionCoTagMode)
        {
            _invalidateCoTagSuggestionCache();
            await _tagSearch.RefreshCurrentCoTagSuggestionsAsync();
        }
    }

    public List<TagCount> GetAllTagCounts()
    {
        lock (_tagCountsCacheLock)
            if (_cachedTagCounts != null && DateTime.Now - _tagCountsCacheTime < _tagCountsCacheDuration)
                return _cachedTagCounts;
        return _tagSearch.AllTagCounts;
    }

    public List<TagCount> GetAllTagCountsSnapshot()
    {
        var counts = GetAllTagCounts();
        if (counts.Count == 0) _ = RefreshTagCountsAsync();
        return counts;
    }

    private void InvalidateTagCountsCache()
    {
        lock (_tagCountsCacheLock)
        {
            _cachedTagCounts = null;
            _tagCountsCacheTime = DateTime.MinValue;
        }
    }

    public async Task DeleteTagFromAllImagesAsync(string tagName)
    {
        await Task.Run(async () =>
        {
            await _tagRepo.DeleteTagAsync(tagName).ConfigureAwait(false);
            lock (_tagCacheLock)
                foreach (var kv in _tagCacheByPath)
                    kv.Value.RemoveAll(t => string.Equals(t, tagName, StringComparison.OrdinalIgnoreCase));
        });
        _refreshDetailsForFiles(null);

        foreach (var img in _getDisplayedImages())
        {
            img.Tags.RemoveAll(t => string.Equals(t, tagName, StringComparison.OrdinalIgnoreCase));
            img.NotifyAll();
        }

        InvalidateTagCountsCache();
        await RefreshTagCountsAsync(forceRefresh: true);
        if (_tagSearch.IsSuggestionCoTagMode)
        {
            _invalidateCoTagSuggestionCache();
            await _tagSearch.RefreshCurrentCoTagSuggestionsAsync();
        }
    }

    public async Task RefreshImageTagsAsync(string filePath)
    {
        var meta = await Task.Run(() => _metaRepo.GetByPathAsync(filePath));
        _refreshDetailsForFiles(new[] { filePath });
        if (meta == null) return;

        var tags = meta.Tags.Select(t => t.Name).ToList();
        lock (_tagCacheLock) SetTagCacheLocked(filePath, InternTagListLocked(tags));
        var imgItem = _getDisplayedImages().FirstOrDefault(i => string.Equals(i.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (imgItem != null)
        {
            imgItem.Tags = tags;
            imgItem.NotifyAll();
        }
    }

    public async Task SetImageTagsAsync(string filePath, List<string> tags, bool resetAutoTagAndSuppressions = false)
    {
        var normalizedTags = tags.Select(t => t.Trim()).Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        await Task.Run(async () =>
        {
            if (resetAutoTagAndSuppressions)
            {
                await _metaRepo.ClearTagsAndStatusBatchAsync([filePath]);
                if (normalizedTags.Count > 0)
                {
                    var resetMeta = await _metaRepo.GetByPathAsync(filePath);
                    if (resetMeta != null)
                        await _metaRepo.SetTagsAsync(resetMeta.Id, normalizedTags);
                }
                return;
            }

            var meta = await _metaRepo.GetByPathAsync(filePath);
            if (meta != null)
            {
                var oldTags = meta.Tags.Select(t => t.Name).ToList();
                await _recognitionSync.UpdateSingleImageSuppressionsAsync(meta.Id, oldTags, normalizedTags);
                await _metaRepo.SetTagsAsync(meta.Id, normalizedTags);
                if (oldTags.Count > 0 && normalizedTags.Count == 0)
                    await _metaRepo.SetAutoTagStatusByPathAsync(filePath, 0);
            }
        });

        lock (_tagCacheLock) SetTagCacheLocked(filePath, InternTagListLocked(normalizedTags));
        await _dispatcher.InvokeAsync(() =>
        {
            foreach (var item in _getDisplayedImages().Concat(_getContinuousCachedItems())
                         .Where(item => string.Equals(item.FilePath, filePath, StringComparison.OrdinalIgnoreCase)))
            {
                item.Tags = normalizedTags.ToList();
                item.NotifyAll();
            }
        });
        _refreshDetailsForFiles(new[] { filePath });
    }

    public async Task AddTagToImageAsync(string filePath, string tag)
    {
        List<string> tags;
        lock (_tagCacheLock) tags = _tagCacheByPath.GetValueOrDefault(filePath) ?? new List<string>();
        if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
        {
            tags.Add(tag);
            await SetImageTagsAsync(filePath, tags);
        }
    }

    public async Task RemoveTagFromImageAsync(string filePath, string tag)
    {
        List<string>? tags;
        lock (_tagCacheLock) tags = _tagCacheByPath.GetValueOrDefault(filePath);
        if (tags != null && tags.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)) > 0)
            await SetImageTagsAsync(filePath, tags);
    }

    public async Task AddTagToImagesBatchAsync(List<string> filePaths, string tag)
    {
        lock (_tagCacheLock)
        {
            var internedTag = InternTagNameLocked(tag);
            foreach (var path in filePaths)
            {
                if (_tagCacheByPath.TryGetValue(path, out var tags))
                {
                    if (!tags.Contains(internedTag, StringComparer.OrdinalIgnoreCase))
                        tags.Add(internedTag);
                    TouchTagCacheLocked(path);
                }
                else
                {
                    SetTagCacheLocked(path, new List<string> { internedTag });
                }
            }
        }

        var pathSnapshot = filePaths.ToList();
        await Task.Run(async () =>
        {
            var pathToId = await _metaRepo.GetIdsByPathsAsync(pathSnapshot).ConfigureAwait(false);
            if (pathToId.Count > 0)
            {
                await _recognitionSync.UnsuppressBatchForAddedTagAsync(pathToId.Values, tag).ConfigureAwait(false);
                await _metaRepo.AddTagToImagesAsync(pathToId.Values.ToList(), tag).ConfigureAwait(false);
            }
        });

        _refreshDetailsForFiles(filePaths);
        InvalidateTagCountsCache();
        await RefreshTagCountsAsync(forceRefresh: true);
    }

    public async Task RemoveTagFromImagesBatchAsync(List<string> filePaths, string tag)
    {
        lock (_tagCacheLock)
        {
            foreach (var path in filePaths)
                if (_tagCacheByPath.TryGetValue(path, out var tags))
                    tags.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
        }

        var pathSnapshot = filePaths.ToList();
        await Task.Run(async () =>
        {
            var pathToId = await _metaRepo.GetIdsByPathsAsync(pathSnapshot).ConfigureAwait(false);
            if (pathToId.Count > 0)
            {
                var artistSuppressions = await _recognitionSync.CaptureArtistSuppressionsBeforeBatchRemoveAsync(pathToId.Values, tag).ConfigureAwait(false);
                await _metaRepo.RemoveTagFromImagesAsync(pathToId.Values.ToList(), tag).ConfigureAwait(false);
                await _recognitionSync.SuppressBatchAfterRemoveAsync(pathToId.Values, tag, artistSuppressions).ConfigureAwait(false);
            }
        });

        _refreshDetailsForFiles(filePaths);
        InvalidateTagCountsCache();
        await RefreshTagCountsAsync(forceRefresh: true);
    }

    public async Task ClearTagsFromImagesBatchAsync(List<string> filePaths)
    {
        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0)
            return;

        lock (_tagCacheLock)
            foreach (var path in distinctPaths)
                SetTagCacheLocked(path, new List<string>());

        await Task.Run(() => _metaRepo.ClearTagsAndStatusBatchAsync(distinctPaths));

        var clearedSet = distinctPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        await _dispatcher.InvokeAsync(() =>
        {
            foreach (var item in _getDisplayedImages().Concat(_getContinuousCachedItems())
                         .Where(item => clearedSet.Contains(item.FilePath)))
            {
                item.Tags = new List<string>();
                item.NotifyAll();
            }
        });

        _refreshDetailsForFiles(distinctPaths);
        InvalidateTagCountsCache();
        await RefreshTagCountsAsync(forceRefresh: true);
        if (_tagSearch.IsSuggestionCoTagMode)
        {
            _invalidateCoTagSuggestionCache();
            await _tagSearch.RefreshCurrentCoTagSuggestionsAsync();
        }
    }

    public async Task PreloadTagsForFilesAsync(List<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0 || ct.IsCancellationRequested) return;
        List<string> missing;
        lock (_tagCacheLock) missing = paths.Where(p => !_tagCacheByPath.ContainsKey(p)).ToList();
        if (missing.Count == 0) return;

        var loadedPaths = missing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                var tagMap = await _metaRepo.GetTagMapByPathsAsync(missing);
                if (ct.IsCancellationRequested) return;
                lock (_tagCacheLock)
                    foreach (var path in missing)
                        if (!_tagCacheByPath.ContainsKey(path))
                            SetTagCacheLocked(path, tagMap.TryGetValue(path, out var found) ? InternTagListLocked(found) : new List<string>());
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        if (ct.IsCancellationRequested) return;
        await _dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested) return;
            foreach (var item in _getDisplayedImages().Concat(_getContinuousCachedItems()))
            {
                if (loadedPaths.Contains(item.FilePath))
                {
                    item.Tags = GetTagsForFile(item.FilePath);
                    item.NotifyTagsChanged();
                }
            }
        });
    }

    public async Task<Dictionary<string, List<string>>> EnsureTagsLoadedAsync(List<string> filePaths)
    {
        List<string> missingPaths;
        lock (_tagCacheLock) missingPaths = filePaths.Where(path => !_tagCacheByPath.ContainsKey(path)).ToList();

        if (missingPaths.Count > 0)
        {
            try
            {
                await Task.Run(async () =>
                {
                    var tagMap = await _metaRepo.GetTagMapByPathsAsync(missingPaths).ConfigureAwait(false);
                    lock (_tagCacheLock)
                        foreach (var path in missingPaths)
                            if (!_tagCacheByPath.ContainsKey(path))
                                SetTagCacheLocked(path, tagMap.TryGetValue(path, out var found) ? InternTagListLocked(found) : new List<string>());
                });
            }
            catch (Exception ex)
            {
                AppLogger.Error($"EnsureTagsLoadedAsync failed: {ex.Message}");
            }
        }

        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        lock (_tagCacheLock)
            foreach (var path in filePaths)
                if (_tagCacheByPath.TryGetValue(path, out var tags))
                    result[path] = new List<string>(tags);
        return result;
    }
}
