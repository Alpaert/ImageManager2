using Dapper;
using ImageManager.Core.Search;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 热点 Tag 倒排压缩位图缓存（严格 LRU 内存上限默认 32 MB）：
/// - 按需从覆盖索引 idx_imagetag_tag_image(TagId, ImageMetaId) 零排序流式构建 CompressedIdBitmap；
/// - 结合写入点精准 InvalidateTagIds(...) 与 O(log N) MAX(rowid) 漂移检测，保证零脏读且避免全量雪崩失效。
/// </summary>
public sealed class TagInvertedBitmapCache : ITagBitmapCache
{
    public const long DefaultMaxMemoryBytes = 32L * 1024 * 1024;

    private readonly object _lock = new();
    private readonly Dictionary<long, LinkedListNode<CacheEntry>> _entries = new();
    private readonly LinkedList<CacheEntry> _lru = new();
    private long _currentBytes;
    private long _knownMaxRowId = -1;
    private long _generation;

    public TagInvertedBitmapCache(long maxMemoryBytes = DefaultMaxMemoryBytes)
    {
        if (maxMemoryBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxMemoryBytes), "Max memory budget must be positive.");
        MaxMemoryBytes = maxMemoryBytes;
    }

    public long MaxMemoryBytes { get; }

    public long CurrentMemoryBytes
    {
        get
        {
            lock (_lock)
                return _currentBytes;
        }
    }

    public int CachedTagCount
    {
        get
        {
            lock (_lock)
                return _entries.Count;
        }
    }

    /// <summary>
    /// 供测试或监控统计的缓存命中/未命中次数。
    /// </summary>
    internal long CacheHits => Volatile.Read(ref _cacheHits);
    internal long CacheMisses => Volatile.Read(ref _cacheMisses);
    internal long EvictionCount => Volatile.Read(ref _evictionCount);

    private long _cacheHits;
    private long _cacheMisses;
    private long _evictionCount;

    public void InvalidateTagIds(IEnumerable<long> tagIds)
    {
        if (tagIds is null)
            return;

        lock (_lock)
        {
            foreach (var tagId in tagIds)
            {
                if (_entries.Remove(tagId, out var node))
                {
                    _lru.Remove(node);
                    _currentBytes -= node.Value.MemoryBytes;
                }
            }

            if (_currentBytes < 0)
                _currentBytes = 0;

            // 标记本次变更为已知的精准失效：下一次查询重新锚定 MAX(rowid)，不误伤未变更的热点标签位图。
            _knownMaxRowId = -1;
            _generation++;
        }
    }

    public void InvalidateAll()
    {
        lock (_lock)
        {
            _entries.Clear();
            _lru.Clear();
            _currentBytes = 0;
            _knownMaxRowId = -1;
            _generation++;
        }
    }

    /// <summary>
    /// 使用 O(log N) 的 MAX(rowid) 探针（~0.02 ms）防御性检测绕过仓储的外部写入；
    /// 若检测到未登记的新增行则整体清空缓存，确保零脏读。
    /// </summary>
    internal async Task EnsureFreshAsync(SqliteConnection conn, CancellationToken ct = default)
    {
        var currentMaxRowId = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT COALESCE(MAX(rowid), 0) FROM ImageTag", cancellationToken: ct))
            .ConfigureAwait(false);

        lock (_lock)
        {
            if (_knownMaxRowId >= 0 && currentMaxRowId != _knownMaxRowId)
            {
                _entries.Clear();
                _lru.Clear();
                _currentBytes = 0;
                _generation++;
            }

            _knownMaxRowId = currentMaxRowId;
        }
    }

    internal async Task<CompressedIdBitmap> GetOrLoadBitmapAsync(
        SqliteConnection conn,
        long tagId,
        CancellationToken ct = default)
    {
        long observedGeneration;
        lock (_lock)
        {
            if (_entries.TryGetValue(tagId, out var hitNode))
            {
                if (!ReferenceEquals(_lru.First, hitNode))
                {
                    _lru.Remove(hitNode);
                    _lru.AddFirst(hitNode);
                }
                Interlocked.Increment(ref _cacheHits);
                return hitNode.Value.Bitmap;
            }

            observedGeneration = _generation;
        }

        Interlocked.Increment(ref _cacheMisses);
        var bitmap = await LoadFromDatabaseAsync(conn, tagId, ct).ConfigureAwait(false);
        TryStore(tagId, bitmap, observedGeneration);
        return bitmap;
    }

    internal async Task<Dictionary<long, CompressedIdBitmap>> GetOrLoadBitmapsAsync(
        SqliteConnection conn,
        IReadOnlyCollection<long> tagIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<long, CompressedIdBitmap>(tagIds.Count);
        foreach (var tagId in tagIds)
        {
            if (result.ContainsKey(tagId))
                continue;
            result[tagId] = await GetOrLoadBitmapAsync(conn, tagId, ct).ConfigureAwait(false);
        }
        return result;
    }

    private void TryStore(long tagId, CompressedIdBitmap bitmap, long observedGeneration)
    {
        var entryBytes = bitmap.EstimatedMemoryBytes + 64L; // 含字典与链表节点开销估算
        if (entryBytes > MaxMemoryBytes)
            return;

        lock (_lock)
        {
            // 若在数据库加载期间发生了写入失效，放弃入缓存（避免发布旧快照），当前查询仍可返回已读取结果。
            if (_generation != observedGeneration)
                return;

            if (_entries.TryGetValue(tagId, out var existing))
            {
                _lru.Remove(existing);
                _currentBytes -= existing.Value.MemoryBytes;
                _entries.Remove(tagId);
            }

            while (_currentBytes + entryBytes > MaxMemoryBytes && _lru.Last is not null)
            {
                var victim = _lru.Last;
                _lru.RemoveLast();
                _entries.Remove(victim.Value.TagId);
                _currentBytes -= victim.Value.MemoryBytes;
                Interlocked.Increment(ref _evictionCount);
            }

            if (_currentBytes < 0)
                _currentBytes = 0;

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(tagId, bitmap, entryBytes));
            _lru.AddFirst(node);
            _entries[tagId] = node;
            _currentBytes += entryBytes;
        }
    }

    private static async Task<CompressedIdBitmap> LoadFromDatabaseAsync(
        SqliteConnection conn,
        long tagId,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ImageMetaId FROM ImageTag WHERE TagId = $tagId ORDER BY ImageMetaId";
        var param = cmd.CreateParameter();
        param.ParameterName = "$tagId";
        param.Value = tagId;
        cmd.Parameters.Add(param);

        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return CompressedIdBitmap.FromSortedIds(ReadSortedIds(reader, ct));
    }

    private static IEnumerable<long> ReadSortedIds(SqliteDataReader reader, CancellationToken ct)
    {
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return reader.GetInt64(0);
        }
    }

    private readonly record struct CacheEntry(long TagId, CompressedIdBitmap Bitmap, long MemoryBytes);
}
