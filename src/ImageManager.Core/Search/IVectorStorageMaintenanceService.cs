namespace ImageManager.Core.Search;

public sealed record SidecarIndexHealthItem(
    string DisplayName,
    string Category,
    string ModelKey,
    string ModelVersion,
    int ActiveCount,
    int TombstoneCount,
    long DiskBytes,
    int DatabaseRowCount,
    bool SupportsCompaction)
{
    public double FragmentationRatio =>
        ActiveCount + TombstoneCount <= 0
            ? 0
            : (double)TombstoneCount / (ActiveCount + TombstoneCount);

    public bool IsSynced =>
        DatabaseRowCount == 0
            ? ActiveCount == 0
            : ActiveCount > 0 && ActiveCount == DatabaseRowCount;
}

public sealed record VectorStorageHealthReport(
    long MainDatabaseBytes,
    long SidecarTotalBytes,
    long TagBitmapCacheBytes,
    long TagBitmapCacheMaxBytes,
    int TagBitmapCachedCount,
    int LegacyChineseClipRowCount,
    long LegacyChineseClipBytes,
    int StaleEmbeddingRowCount,
    int TotalDatabaseEmbeddingRows,
    long TotalDatabaseEmbeddingBytes,
    IReadOnlyList<SidecarIndexHealthItem> Items);

public sealed record SidecarCompactionResult(
    int CompactedModels,
    int RemovedTombstones,
    long FreedBytes);

public sealed record DatabaseCleanupResult(
    int DeletedLegacyRows,
    int DeletedStaleRows,
    long DatabaseBytesBefore,
    long DatabaseBytesAfter)
{
    public long FreedBytes => Math.Max(0, DatabaseBytesBefore - DatabaseBytesAfter);
}

/// <summary>
/// 侧车向量索引健康巡检与存储维护契约（供设置中心「存储与缓存」页展示与一键运维）。
/// </summary>
public interface IVectorStorageMaintenanceService
{
    Task<VectorStorageHealthReport> GetHealthReportAsync(CancellationToken ct = default);

    Task<SidecarCompactionResult> CompactSidecarIndexesAsync(CancellationToken ct = default);

    Task<DatabaseCleanupResult> CleanupLegacyVectorsAndVacuumAsync(CancellationToken ct = default);
}
