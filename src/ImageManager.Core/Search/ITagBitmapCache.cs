namespace ImageManager.Core.Search;

/// <summary>
/// 热点 Tag 倒排压缩位图缓存契约（LRU 严格内存上限 32 MB），
/// 供所有标签写入/合并/删除仓储精准失效受影响的 TagId 槽位。
/// </summary>
public interface ITagBitmapCache
{
    long MaxMemoryBytes { get; }

    long CurrentMemoryBytes { get; }

    int CachedTagCount { get; }

    void InvalidateTagIds(IEnumerable<long> tagIds);

    void InvalidateAll();
}
