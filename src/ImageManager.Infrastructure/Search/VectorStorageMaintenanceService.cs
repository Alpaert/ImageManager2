using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 侧车向量索引健康巡检与主库瘦身维护服务：
/// 1) 汇总高维向量侧车（PixAI / Qwen3-VL / SSCD）、轻量特征侧车（感知 / 颜色 / 氛围）、Tag 位图缓存与主库体积；
/// 2) 支持一键紧缩高维侧车墓碑碎片；
/// 3) 支持无损清理旧版 Chinese-CLIP 与失效历史向量并执行 SQLite VACUUM 释放主库磁盘空间。
/// </summary>
public sealed class VectorStorageMaintenanceService(
    IDbContextFactory dbFactory,
    ISidecarVectorStore sidecarStore,
    ILightweightFeatureSidecarStore lightweightStore,
    ITagBitmapCache tagBitmapCache) : IVectorStorageMaintenanceService
{
    private readonly IDbContextFactory _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
    private readonly ISidecarVectorStore _sidecarStore = sidecarStore ?? throw new ArgumentNullException(nameof(sidecarStore));
    private readonly ILightweightFeatureSidecarStore _lightweightStore = lightweightStore ?? throw new ArgumentNullException(nameof(lightweightStore));
    private readonly ITagBitmapCache _tagBitmapCache = tagBitmapCache ?? throw new ArgumentNullException(nameof(tagBitmapCache));

    public async Task<VectorStorageHealthReport> GetHealthReportAsync(CancellationToken ct = default)
    {
        var highDimStats = await _sidecarStore.GetModelStatsAsync(ct).ConfigureAwait(false);
        var lightStats = await _lightweightStore.GetStatsAsync(ct).ConfigureAwait(false);

        long dbBytes;
        int perceptualDbCount;
        int legacyRows = 0;
        long legacyBytes = 0;
        int staleRows;
        int totalEmbRows = 0;
        long totalEmbBytes = 0;
        var dbModelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        using (var conn = _dbFactory.CreateConnection())
        {
            dbBytes = MeasureDatabaseBytes(conn.DataSource);

            perceptualDbCount = await conn.ExecuteScalarAsync<int>(
                new CommandDefinition(
                    "SELECT COUNT(*) FROM ImageMeta WHERE HashStatus = 1 AND PerceptualHash IS NOT NULL AND length(PerceptualHash) > 0",
                    cancellationToken: ct)).ConfigureAwait(false);

            var grouped = (await conn.QueryAsync<(string ModelKey, string ModelVersion, int RowCount, long BlobBytes)>(
                new CommandDefinition(
                    """
                    SELECT ModelKey, ModelVersion, COUNT(*) AS RowCount, COALESCE(SUM(length(EmbeddingBlob)), 0) AS BlobBytes
                    FROM ImageEmbedding
                    GROUP BY ModelKey, ModelVersion
                    """,
                    cancellationToken: ct)).ConfigureAwait(false)).AsList();

            foreach (var row in grouped)
            {
                totalEmbRows += row.RowCount;
                totalEmbBytes += row.BlobBytes;
                dbModelCounts[$"{row.ModelKey}/{row.ModelVersion}"] = row.RowCount;

                if (string.Equals(row.ModelKey, Qwen3VlEmbeddingService.LegacyChineseClipModelKey, StringComparison.OrdinalIgnoreCase))
                {
                    legacyRows += row.RowCount;
                    legacyBytes += row.BlobBytes;
                }
            }

            staleRows = await conn.ExecuteScalarAsync<int>(
                new CommandDefinition(
                    """
                    SELECT COUNT(*)
                    FROM ImageEmbedding ie
                    LEFT JOIN ImageMeta im ON im.Id = ie.ImageMetaId
                    WHERE im.Id IS NULL
                       OR (ie.SourceFileSize IS NOT NULL AND ie.SourceFileSize <> im.FileSize)
                       OR (ie.SourceLastWriteTicks IS NOT NULL AND ie.SourceLastWriteTicks <> im.LastWriteTicks)
                    """,
                    cancellationToken: ct)).ConfigureAwait(false);
        }

        var highByKey = highDimStats.ToDictionary(
            s => $"{s.ModelKey}/{s.ModelVersion}", StringComparer.OrdinalIgnoreCase);
        var lightByKey = lightStats.ToDictionary(
            s => s.Key, StringComparer.OrdinalIgnoreCase);

        var items = new List<SidecarIndexHealthItem>();
        var knownKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddKnownHighDim(items, knownKeys, highByKey, dbModelCounts,
            "PixAI 局部/内容向量 (1024维)", "pixai", "v0.9");
        AddKnownHighDim(items, knownKeys, highByKey, dbModelCounts,
            "Qwen3-VL 语义/自然语言 (768维)", Qwen3VlEmbeddingService.DefaultModelKey, Qwen3VlEmbeddingService.DefaultModelVersion);
        AddKnownHighDim(items, knownKeys, highByKey, dbModelCounts,
            "SSCD 找原图向量 (512维)", SscdEmbeddingService.ModelKey, SscdEmbeddingService.ModelVersion);

        // 追加其他可能存在的自定义高维侧车模型
        foreach (var extra in highDimStats)
        {
            var key = $"{extra.ModelKey}/{extra.ModelVersion}";
            if (knownKeys.Add(key))
            {
                items.Add(new SidecarIndexHealthItem(
                    $"{extra.ModelKey} ({extra.Dimension}维)",
                    "高维向量",
                    extra.ModelKey,
                    extra.ModelVersion,
                    extra.ActiveCount,
                    extra.TombstoneCount,
                    extra.TotalDiskBytes,
                    dbModelCounts.GetValueOrDefault(key, 0),
                    SupportsCompaction: true));
            }
        }

        // 轻量特征侧车（感知、颜色、氛围）
        lightByKey.TryGetValue("perceptual", out var percStat);
        items.Add(new SidecarIndexHealthItem(
            "感知相似指纹 (3-Hash + 64维直方图)",
            "轻量特征",
            "perceptual",
            "v1",
            percStat?.ActiveCount ?? 0,
            0,
            percStat?.DiskBytes ?? 0,
            perceptualDbCount,
            SupportsCompaction: false));

        var colorKey = $"{ImageSignatureService.ColorModelKey}/{ImageSignatureService.ModelVersion}";
        lightByKey.TryGetValue(colorKey, out var colorStat);
        items.Add(new SidecarIndexHealthItem(
            "颜色相似签名 (32维)",
            "轻量特征",
            ImageSignatureService.ColorModelKey,
            ImageSignatureService.ModelVersion,
            colorStat?.ActiveCount ?? 0,
            0,
            colorStat?.DiskBytes ?? 0,
            dbModelCounts.GetValueOrDefault(colorKey, 0),
            SupportsCompaction: false));

        var atmoKey = $"{ImageSignatureService.AtmosphereModelKey}/{ImageSignatureService.ModelVersion}";
        lightByKey.TryGetValue(atmoKey, out var atmoStat);
        items.Add(new SidecarIndexHealthItem(
            "氛围相似签名 (51维)",
            "轻量特征",
            ImageSignatureService.AtmosphereModelKey,
            ImageSignatureService.ModelVersion,
            atmoStat?.ActiveCount ?? 0,
            0,
            atmoStat?.DiskBytes ?? 0,
            dbModelCounts.GetValueOrDefault(atmoKey, 0),
            SupportsCompaction: false));

        var sidecarTotalBytes = highDimStats.Sum(s => s.TotalDiskBytes) + lightStats.Sum(s => s.DiskBytes);

        return new VectorStorageHealthReport(
            MainDatabaseBytes: dbBytes,
            SidecarTotalBytes: sidecarTotalBytes,
            TagBitmapCacheBytes: _tagBitmapCache.CurrentMemoryBytes,
            TagBitmapCacheMaxBytes: _tagBitmapCache.MaxMemoryBytes,
            TagBitmapCachedCount: _tagBitmapCache.CachedTagCount,
            LegacyChineseClipRowCount: legacyRows,
            LegacyChineseClipBytes: legacyBytes,
            StaleEmbeddingRowCount: staleRows,
            TotalDatabaseEmbeddingRows: totalEmbRows,
            TotalDatabaseEmbeddingBytes: totalEmbBytes,
            Items: items);
    }

    public async Task<SidecarCompactionResult> CompactSidecarIndexesAsync(CancellationToken ct = default)
    {
        var before = await _sidecarStore.GetModelStatsAsync(ct).ConfigureAwait(false);
        var compactedCount = 0;
        var removedTombstones = 0;
        long bytesBefore = 0;
        long bytesAfter = 0;

        foreach (var stat in before)
        {
            ct.ThrowIfCancellationRequested();
            bytesBefore += stat.TotalDiskBytes;
            if (stat.TombstoneCount <= 0)
            {
                bytesAfter += stat.TotalDiskBytes;
                continue;
            }

            await _sidecarStore.CompactAsync(stat.ModelKey, stat.ModelVersion, ct).ConfigureAwait(false);
            compactedCount++;
            removedTombstones += stat.TombstoneCount;
        }

        if (compactedCount > 0)
        {
            var after = await _sidecarStore.GetModelStatsAsync(ct).ConfigureAwait(false);
            bytesAfter = after.Sum(s => s.TotalDiskBytes);
        }

        var freed = Math.Max(0, bytesBefore - bytesAfter);
        AppLogger.Info($"[VectorMaintenance] Compacted models={compactedCount} removedTombstones={removedTombstones} freedBytes={freed}");
        return new SidecarCompactionResult(compactedCount, removedTombstones, freed);
    }

    public async Task<DatabaseCleanupResult> CleanupLegacyVectorsAndVacuumAsync(CancellationToken ct = default)
    {
        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        var dbPath = conn.DataSource;
        var bytesBefore = MeasureDatabaseBytes(dbPath);

        int deletedLegacy;
        int deletedStale;
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            deletedLegacy = await conn.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM ImageEmbedding WHERE ModelKey = @LegacyKey",
                    new { LegacyKey = Qwen3VlEmbeddingService.LegacyChineseClipModelKey },
                    tx,
                    cancellationToken: ct)).ConfigureAwait(false);

            deletedStale = await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    DELETE FROM ImageEmbedding
                    WHERE rowid IN (
                        SELECT ie.rowid
                        FROM ImageEmbedding ie
                        LEFT JOIN ImageMeta im ON im.Id = ie.ImageMetaId
                        WHERE im.Id IS NULL
                           OR (ie.SourceFileSize IS NOT NULL AND ie.SourceFileSize <> im.FileSize)
                           OR (ie.SourceLastWriteTicks IS NOT NULL AND ie.SourceLastWriteTicks <> im.LastWriteTicks)
                    )
                    """,
                    transaction: tx,
                    cancellationToken: ct)).ConfigureAwait(false);

            tx.Commit();
        }

        // 先合并 WAL，再执行 VACUUM 重建紧凑主库页，最后截断 WAL 确保磁盘体积立即可见。
        await conn.ExecuteAsync(new CommandDefinition("PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken: ct))
            .ConfigureAwait(false);
        await conn.ExecuteAsync(new CommandDefinition("VACUUM;", cancellationToken: ct))
            .ConfigureAwait(false);
        await conn.ExecuteAsync(new CommandDefinition("PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken: ct))
            .ConfigureAwait(false);

        var bytesAfter = MeasureDatabaseBytes(dbPath);
        AppLogger.Info(
            $"[VectorMaintenance] Cleanup+VACUUM deletedLegacy={deletedLegacy} deletedStale={deletedStale} " +
            $"beforeMB={bytesBefore / 1048576.0:F1} afterMB={bytesAfter / 1048576.0:F1}");

        return new DatabaseCleanupResult(deletedLegacy, deletedStale, bytesBefore, bytesAfter);
    }

    private static void AddKnownHighDim(
        List<SidecarIndexHealthItem> items,
        HashSet<string> knownKeys,
        Dictionary<string, SidecarVectorModelStats> highByKey,
        Dictionary<string, int> dbModelCounts,
        string displayName,
        string modelKey,
        string modelVersion)
    {
        var key = $"{modelKey}/{modelVersion}";
        knownKeys.Add(key);
        highByKey.TryGetValue(key, out var stat);
        items.Add(new SidecarIndexHealthItem(
            displayName,
            "高维向量",
            modelKey,
            modelVersion,
            stat?.ActiveCount ?? 0,
            stat?.TombstoneCount ?? 0,
            stat?.TotalDiskBytes ?? 0,
            dbModelCounts.GetValueOrDefault(key, 0),
            SupportsCompaction: true));
    }

    private static long MeasureDatabaseBytes(string? dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            return 0;

        long total = 0;
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = dbPath + suffix;
            try
            {
                if (File.Exists(path))
                    total += new FileInfo(path).Length;
            }
            catch (IOException)
            {
            }
        }
        return total;
    }
}
