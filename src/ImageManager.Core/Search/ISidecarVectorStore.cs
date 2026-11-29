namespace ImageManager.Core.Search;

/// <summary>
/// 侧车向量检索单条命中结果（含用于后置文件状态校验的轻量快照元数据）。
/// </summary>
public readonly record struct SidecarVectorMatch(
    long ImageMetaId,
    float Score,
    long SourceFileSize,
    long SourceLastWriteTicks);

/// <summary>
/// 侧车向量库检索统计与命中集合。
/// </summary>
public sealed record SidecarVectorSearchResult(
    IReadOnlyList<SidecarVectorMatch> Matches,
    int EvaluatedCount,
    bool UsedTwoStageBq1);

/// <summary>
/// 写入侧车向量库的单条记录。
/// </summary>
public sealed record SidecarVectorWriteItem(
    long ImageMetaId,
    float[] Embedding,
    long SourceFileSize,
    long SourceLastWriteTicks);

/// <summary>
/// 侧车向量库健康状态摘要（供 Phase 4 设置中心统计与维护使用）。
/// </summary>
public sealed record SidecarVectorModelStats(
    string ModelKey,
    string ModelVersion,
    int Dimension,
    int ActiveCount,
    int TombstoneCount,
    long TotalDiskBytes);

/// <summary>
/// 面向百万级图库的统一高维向量侧车存储与两阶段 SIMD 检索引擎契约。
/// </summary>
public interface ISidecarVectorStore : IDisposable
{
    /// <summary>
    /// 确保指定模型的侧车文件已与 SQLite 主库增量同步至最新状态。
    /// </summary>
    Task EnsureSyncedFromDatabaseAsync(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        CancellationToken ct = default);

    /// <summary>
    /// 在指定模型侧车库中执行低内存 mmap 检索（候选规模大时自动走 BQ1 粗排 → SQ8 精排）。
    /// </summary>
    Task<SidecarVectorSearchResult> SearchTopKAsync(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        ReadOnlyMemory<float> queryEmbedding,
        IReadOnlySet<long>? allowedImageMetaIds,
        int limit,
        CancellationToken ct = default);

    /// <summary>
    /// 批量增量写入或更新侧车向量（新打标/新索引热同步）。
    /// </summary>
    Task UpsertBatchAsync(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        IReadOnlyList<SidecarVectorWriteItem> items,
        CancellationToken ct = default);

    /// <summary>
    /// 删除整个模型的侧车向量文件（例如全量重建索引时）。
    /// </summary>
    Task DeleteModelAsync(string modelKey, string modelVersion, CancellationToken ct = default);

    /// <summary>
    /// 按需紧缩清除墓碑槽位。
    /// </summary>
    Task CompactAsync(string modelKey, string modelVersion, CancellationToken ct = default);

    /// <summary>
    /// 获取当前所有已构建侧车模型的磁盘占用与碎片率统计。
    /// </summary>
    Task<IReadOnlyList<SidecarVectorModelStats>> GetModelStatsAsync(CancellationToken ct = default);
}
