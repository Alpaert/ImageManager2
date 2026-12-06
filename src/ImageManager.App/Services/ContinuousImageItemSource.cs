using System.Collections;
using System.Collections.Specialized;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;

namespace ImageManager.App.Services;

/// <summary>
/// A fixed result snapshot that lazily materializes UI items for continuous display.
/// This type is intended to be accessed from the UI thread; it does not provide
/// synchronization for concurrent cache updates. It is intentionally index-only:
/// enumerating or copying every entry would defeat virtualization.
/// </summary>
public sealed class ContinuousImageItemSource : IList, INotifyCollectionChanged
{
    private const int BulkResetThreshold = 16;

    private readonly List<string> _paths;
    private readonly List<ImageDisplayItemSize> _sizes;
    private readonly Func<string, List<string>> _getTags;
    private readonly Action<ImageViewItem>? _initializeItem;
    private readonly Dictionary<int, ImageViewItem> _cachedItems = new();
    private Dictionary<string, List<int>>? _pathIndexMap;

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public ContinuousImageItemSource(
        IReadOnlyList<string> paths,
        IReadOnlyList<ImageDisplayItemSize> sizes,
        Func<string, List<string>> getTags,
        Action<ImageViewItem>? initializeItem = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(sizes);
        ArgumentNullException.ThrowIfNull(getTags);

        if (paths.Count != sizes.Count)
        {
            throw new ArgumentException(
                "The path and size snapshots must contain the same number of items.",
                nameof(sizes));
        }

        _paths = paths.ToList();
        _sizes = sizes.ToList();
        _getTags = getTags;
        _initializeItem = initializeItem;
    }

    public int Count => _paths.Count;

    public int CachedItemCount => _cachedItems.Count;

    public bool IsFixedSize => true;

    public bool IsReadOnly => true;

    public bool IsSynchronized => false;

    public object SyncRoot => this;

    public object? this[int index]
    {
        get => GetOrCreateItem(index);
        set => throw new NotSupportedException("The continuous image item source is read-only.");
    }

    public bool TryGetCachedItem(int index, out ImageViewItem? item) =>
        _cachedItems.TryGetValue(index, out item);

    /// <summary>
    /// Returns only view items already materialized by the virtualizing panel
    /// within a half-open source range. This never creates items as a side effect.
    /// </summary>
    public IReadOnlyList<ImageViewItem> GetCachedItems(ImageDisplayRange range)
    {
        var start = Math.Clamp(range.StartIndex, 0, Count);
        var requestedEnd = (long)range.StartIndex + Math.Max(0, range.Count);
        var end = (int)Math.Clamp(requestedEnd, start, Count);
        if (end <= start)
            return Array.Empty<ImageViewItem>();

        var cached = new List<ImageViewItem>(Math.Min(end - start, _cachedItems.Count));
        for (var index = start; index < end; index++)
        {
            if (_cachedItems.TryGetValue(index, out var item))
                cached.Add(item);
        }

        return cached;
    }

    /// <summary>
    /// Materializes only a bounded range for background thumbnail warmup. This
    /// never creates item containers; the virtualizing panel remains solely
    /// responsible for that work.
    /// </summary>
    public IReadOnlyList<ImageViewItem> GetOrCreateItems(ImageDisplayRange range)
    {
        var start = Math.Clamp(range.StartIndex, 0, Count);
        var requestedEnd = (long)range.StartIndex + Math.Max(0, range.Count);
        var end = (int)Math.Clamp(requestedEnd, start, Count);
        if (end <= start)
            return Array.Empty<ImageViewItem>();

        var items = new List<ImageViewItem>(end - start);
        for (var index = start; index < end; index++)
            items.Add(GetOrCreateItem(index));

        return items;
    }

    public IReadOnlyList<ImageViewItem> GetAllCachedItems() => _cachedItems.Values.ToArray();

    /// <summary>
    /// Updates stored dimensions in place for paths resolved asynchronously after initial publish,
    /// also updating any already-materialized items whose dimensions were still unknown.
    /// </summary>
    public bool UpdateSizes(IReadOnlyDictionary<string, (int Width, int Height)> resolvedDimensions)
    {
        ArgumentNullException.ThrowIfNull(resolvedDimensions);
        if (resolvedDimensions.Count == 0)
            return false;

        var indexMap = EnsurePathIndexMap();
        var changed = false;
        foreach (var pair in resolvedDimensions)
        {
            var size = pair.Value;
            if (size.Width <= 1 || size.Height <= 1 || !indexMap.TryGetValue(pair.Key, out var indices))
                continue;

            for (var k = 0; k < indices.Count; k++)
            {
                var i = indices[k];
                var current = _sizes[i];
                if (Math.Abs(current.Width - size.Width) >= 1 || Math.Abs(current.Height - size.Height) >= 1)
                {
                    _sizes[i] = new ImageDisplayItemSize(size.Width, size.Height);
                    changed = true;
                }

                if (_cachedItems.TryGetValue(i, out var item) && (item.Width <= 1 || item.Height <= 1))
                {
                    item.Width = size.Width;
                    item.Height = size.Height;
                }
            }
        }

        return changed;
    }

    private Dictionary<string, List<int>> EnsurePathIndexMap()
    {
        if (_pathIndexMap is not null)
            return _pathIndexMap;

        var map = new Dictionary<string, List<int>>(_paths.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _paths.Count; i++)
        {
            var path = _paths[i];
            if (!map.TryGetValue(path, out var list))
            {
                list = new List<int>(1);
                map[path] = list;
            }
            list.Add(i);
        }

        _pathIndexMap = map;
        return map;
    }

    /// <summary>
    /// Keeps only items in the supplied half-open source range. Discarded items
    /// explicitly release thumbnail bytes before their view models are unreferenced.
    /// </summary>
    public void UpdateRetainedRange(ImageDisplayRange retainedRange)
    {
        var start = Math.Clamp(retainedRange.StartIndex, 0, Count);
        var requestedEnd = (long)retainedRange.StartIndex + Math.Max(0, retainedRange.Count);
        var end = (int)Math.Clamp(requestedEnd, start, Count);

        foreach (var pair in _cachedItems.Where(pair => pair.Key < start || pair.Key >= end).ToArray())
        {
            pair.Value.ThumbnailData = null;
            _cachedItems.Remove(pair.Key);
        }
    }

    /// <summary>Releases every lazily created view item without mutating the snapshot.</summary>
    public void ClearCache()
    {
        foreach (var item in _cachedItems.Values)
            item.ThumbnailData = null;

        _cachedItems.Clear();
    }

    public int Add(object? value) => throw new NotSupportedException("The continuous image item source is read-only.");

    void IList.Clear() => throw new NotSupportedException("The continuous image item source is read-only.");

    public bool Contains(object? value) => value is ImageViewItem item && _cachedItems.Values.Contains(item);

    public int IndexOf(object? value)
    {
        if (value is not ImageViewItem item)
            return -1;

        foreach (var pair in _cachedItems)
        {
            if (ReferenceEquals(pair.Value, item))
                return pair.Key;
        }

        return -1;
    }

    public void Insert(int index, object? value) => throw new NotSupportedException("The continuous image item source is read-only.");

    public void Remove(object? value) => throw new NotSupportedException("The continuous image item source is read-only.");

    /// <summary>
    /// Removes result entries in descending source order while preserving cached
    /// item instances for entries that merely shift one index to the left.
    /// </summary>
    public IReadOnlyList<int> RemovePaths(ISet<string> deletedPaths)
    {
        ArgumentNullException.ThrowIfNull(deletedPaths);
        if (deletedPaths.Count == 0 || _paths.Count == 0)
            return Array.Empty<int>();

        var removedAscending = new List<int>();
        for (var i = 0; i < _paths.Count; i++)
        {
            if (deletedPaths.Contains(_paths[i]))
                removedAscending.Add(i);
        }

        if (removedAscending.Count == 0)
            return Array.Empty<int>();

        var descending = new int[removedAscending.Count];
        for (var i = 0; i < removedAscending.Count; i++)
            descending[i] = removedAscending[removedAscending.Count - 1 - i];

        if (descending.Length <= BulkResetThreshold)
        {
            foreach (var index in descending)
                RemoveAt(index);
            return descending;
        }

        // Single-pass O(N) compaction for large bulk deletions, followed by one Reset notification.
        var remappedCache = new Dictionary<int, ImageViewItem>(_cachedItems.Count);
        var writeIndex = 0;
        var removeCursor = 0;
        for (var readIndex = 0; readIndex < _paths.Count; readIndex++)
        {
            if (removeCursor < removedAscending.Count && removedAscending[removeCursor] == readIndex)
            {
                removeCursor++;
                if (_cachedItems.TryGetValue(readIndex, out var removedItem))
                    removedItem.ThumbnailData = null;
                continue;
            }

            if (writeIndex != readIndex)
            {
                _paths[writeIndex] = _paths[readIndex];
                _sizes[writeIndex] = _sizes[readIndex];
            }

            if (_cachedItems.TryGetValue(readIndex, out var survivingItem))
                remappedCache[writeIndex] = survivingItem;
            writeIndex++;
        }

        _paths.RemoveRange(writeIndex, _paths.Count - writeIndex);
        _sizes.RemoveRange(writeIndex, _sizes.Count - writeIndex);
        _cachedItems.Clear();
        foreach (var pair in remappedCache)
            _cachedItems[pair.Key] = pair.Value;
        _pathIndexMap = null;

        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        return descending;
    }

    public void RemoveAt(int index)
    {
        if ((uint)index >= (uint)_paths.Count)
            throw new ArgumentOutOfRangeException(nameof(index));

        var oldPath = _paths[index];
        _paths.RemoveAt(index);
        _sizes.RemoveAt(index);
        _pathIndexMap = null;

        if (_cachedItems.Remove(index, out var removed))
            removed.ThumbnailData = null;

        foreach (var pair in _cachedItems
                     .Where(pair => pair.Key > index)
                     .OrderBy(pair => pair.Key)
                     .ToArray())
        {
            _cachedItems.Remove(pair.Key);
            _cachedItems[pair.Key - 1] = pair.Value;
        }

        object oldItem = removed is not null ? removed : oldPath;
        CollectionChanged?.Invoke(this,
            new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove,
                oldItem,
                index));
    }

    public void CopyTo(Array array, int index)
    {
        throw new NotSupportedException(
            "Continuous display items must be accessed by index through the virtualizing panel.");
    }

    public IEnumerator GetEnumerator() => throw new NotSupportedException(
        "Continuous display items must be accessed by index through the virtualizing panel.");

    private ImageViewItem GetOrCreateItem(int index)
    {
        if ((uint)index >= (uint)Count)
            throw new ArgumentOutOfRangeException(nameof(index));

        if (_cachedItems.TryGetValue(index, out var item))
            return item;

        var path = _paths[index];
        var size = _sizes[index];
        item = new ImageViewItem
        {
            FilePath = path,
            FileName = Path.GetFileName(path),
            Tags = _getTags(path) ?? new List<string>(),
            Width = ToImageDimension(size.Width),
            Height = ToImageDimension(size.Height),
            IsLoading = true,
            IsLoaded = false
        };
        _initializeItem?.Invoke(item);

        _cachedItems.Add(index, item);
        return item;
    }

    private static int ToImageDimension(double value) =>
        double.IsFinite(value) && value > 0 && value <= int.MaxValue
            ? Math.Max(1, (int)Math.Round(value))
            : 1;
}
