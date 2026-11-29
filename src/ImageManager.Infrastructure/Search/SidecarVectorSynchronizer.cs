using System.Diagnostics;
using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 负责将 SQLite ImageEmbedding 表中的有效高维向量（PixAI / Qwen3-VL / SSCD）无损分块流式同步至侧车向量库。
/// 每次同步先做轻量聚合指纹校验，命中则零 I/O 跳过；未命中时流式分页写入，全程低托管内存峰值。
/// </summary>
internal sealed class SidecarVectorSynchronizer(IDbContextFactory dbFactory)
{
    private const int StreamBatchSize = 2000;
    private readonly IDbContextFactory _dbFactory = dbFactory;

    public async Task EnsureSyncedLockedAsync(
        SidecarVectorStore store,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        using var conn = _dbFactory.CreateConnection();
        var fingerprint = await ReadFingerprintAsync(conn, modelKey, modelVersion, expectedDimension, ct)
            .ConfigureAwait(false);

        var header = store.ReadHeaderLocked(modelKey, modelVersion);
        if (header is not null &&
            header.Dimension == expectedDimension &&
            fingerprint.Matches(header))
        {
            return;
        }

        if (fingerprint.RowCount == 0)
        {
            store.RebuildFromStreamLocked(modelKey, modelVersion, expectedDimension, _ => { }, fingerprint, ct);
            return;
        }

        // 若已有侧车且数量未减少、仅存在新写入/更新记录，优先执行增量 Upsert 同步（避免全量重写）。
        var canTryIncremental =
            header is not null &&
            header.Dimension == expectedDimension &&
            header.ActiveSlots > 0 &&
            fingerprint.RowCount >= header.ActiveSlots &&
            !string.IsNullOrEmpty(header.SyncedMaxUpdatedAt);

        if (canTryIncremental)
        {
            var deltaItems = await ReadUpdatedRowsAsync(
                conn, modelKey, modelVersion, expectedDimension, header!.SyncedMaxUpdatedAt, ct)
                .ConfigureAwait(false);

            if (deltaItems.Count > 0 && deltaItems.Count <= fingerprint.RowCount / 2)
            {
                store.UpsertBatchLocked(modelKey, modelVersion, expectedDimension, deltaItems, fingerprint, ct);
                var afterHeader = store.ReadHeaderLocked(modelKey, modelVersion);
                if (afterHeader is not null && afterHeader.ActiveSlots == fingerprint.RowCount)
                {
                    AppLogger.Info(
                        $"[SidecarSync] Incremental sync model={modelKey}/{modelVersion} " +
                        $"delta={deltaItems.Count} total={afterHeader.ActiveSlots} ms={watch.ElapsedMilliseconds}");
                    return;
                }
            }
        }

        // 首次迁移、有行删除、或增量后计数未对齐 → 执行一次分页流式重建，保证 100% 与 SQLite 一致。
        var migratedCount = 0;
        store.RebuildFromStreamLocked(
            modelKey,
            modelVersion,
            expectedDimension,
            emit =>
            {
                long lastId = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var batch = ReadNextPage(conn, modelKey, modelVersion, expectedDimension, lastId, StreamBatchSize);
                    if (batch.Count == 0)
                        break;

                    foreach (var row in batch)
                    {
                        lastId = row.ImageMetaId;
                        emit(row);
                        migratedCount++;
                    }
                }
            },
            fingerprint,
            ct);

        AppLogger.Info(
            $"[SidecarSync] Full stream build model={modelKey}/{modelVersion} " +
            $"dim={expectedDimension} rows={migratedCount} ms={watch.ElapsedMilliseconds}");
    }

    private static async Task<SidecarSyncFingerprint> ReadFingerprintAsync(
        SqliteConnection conn,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        CancellationToken ct)
    {
        var predicate = BuildValidRowWhereClause(modelKey);
        var sql = $"""
            SELECT
                COUNT(*) AS RowCount,
                COALESCE(MAX(ie.ImageMetaId), 0) AS MaxImageMetaId,
                COALESCE(MAX(ie.UpdatedAt), '') AS MaxUpdatedAt,
                COALESCE(SUM(ie.ImageMetaId % 1000003), 0) AS IdChecksum,
                COALESCE(SUM((COALESCE(im.FileSize, 0) + COALESCE(im.LastWriteTicks, 0)) % 1000003), 0) AS StateChecksum
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            WHERE {predicate}
            """;

        var row = await conn.QuerySingleAsync<(long RowCount, long MaxId, string MaxUpdatedAt, long IdSum, long StateSum)>(
            new CommandDefinition(
                sql,
                new
                {
                    ModelKey = modelKey,
                    ModelVersion = modelVersion,
                    Dim = expectedDimension,
                    BlobBytes = expectedDimension * sizeof(float)
                },
                cancellationToken: ct)).ConfigureAwait(false);

        return new SidecarSyncFingerprint(row.RowCount, row.MaxId, row.MaxUpdatedAt ?? string.Empty, row.IdSum, row.StateSum);
    }

    private static async Task<List<SidecarVectorWriteItem>> ReadUpdatedRowsAsync(
        SqliteConnection conn,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        string sinceUpdatedAt,
        CancellationToken ct)
    {
        var predicate = BuildValidRowWhereClause(modelKey);
        var sql = $"""
            SELECT ie.ImageMetaId, ie.EmbeddingBlob, im.FileSize, im.LastWriteTicks
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            WHERE {predicate}
              AND ie.UpdatedAt >= @SinceUpdatedAt
            ORDER BY ie.ImageMetaId
            """;

        var rows = await conn.QueryAsync<(long ImageMetaId, byte[] Blob, long FileSize, long LastWriteTicks)>(
            new CommandDefinition(
                sql,
                new
                {
                    ModelKey = modelKey,
                    ModelVersion = modelVersion,
                    Dim = expectedDimension,
                    BlobBytes = expectedDimension * sizeof(float),
                    SinceUpdatedAt = sinceUpdatedAt
                },
                cancellationToken: ct)).ConfigureAwait(false);

        var items = new List<SidecarVectorWriteItem>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var floats = BytesToFloats(row.Blob, expectedDimension);
            if (floats.Length == expectedDimension)
                items.Add(new SidecarVectorWriteItem(row.ImageMetaId, floats, row.FileSize, row.LastWriteTicks));
        }

        return items;
    }

    private static List<SidecarVectorWriteItem> ReadNextPage(
        SqliteConnection conn,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        long afterImageMetaId,
        int pageSize)
    {
        var predicate = BuildValidRowWhereClause(modelKey);
        var sql = $"""
            SELECT ie.ImageMetaId, ie.EmbeddingBlob, im.FileSize, im.LastWriteTicks
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            WHERE {predicate}
              AND ie.ImageMetaId > @AfterId
            ORDER BY ie.ImageMetaId
            LIMIT @Limit
            """;

        var rows = conn.Query<(long ImageMetaId, byte[] Blob, long FileSize, long LastWriteTicks)>(
            sql,
            new
            {
                ModelKey = modelKey,
                ModelVersion = modelVersion,
                Dim = expectedDimension,
                BlobBytes = expectedDimension * sizeof(float),
                AfterId = afterImageMetaId,
                Limit = pageSize
            });

        var items = new List<SidecarVectorWriteItem>(pageSize);
        foreach (var row in rows)
        {
            var floats = BytesToFloats(row.Blob, expectedDimension);
            if (floats.Length == expectedDimension)
                items.Add(new SidecarVectorWriteItem(row.ImageMetaId, floats, row.FileSize, row.LastWriteTicks));
        }

        return items;
    }

    private static string BuildValidRowWhereClause(string modelKey)
    {
        if (string.Equals(modelKey, "pixai", StringComparison.OrdinalIgnoreCase))
        {
            return """
                ie.ModelKey = @ModelKey
                AND ie.ModelVersion = @ModelVersion
                AND ie.EmbeddingDim = @Dim
                AND length(ie.EmbeddingBlob) = @BlobBytes
                AND (ie.FileHash IS NULL OR ie.FileHash = im.FileHash COLLATE NOCASE)
                AND ((ie.SourceFileSize IS NULL AND ie.SourceLastWriteTicks IS NULL)
                     OR (ie.SourceFileSize = im.FileSize AND ie.SourceLastWriteTicks = im.LastWriteTicks))
                """;
        }

        return """
            ie.ModelKey = @ModelKey
            AND ie.ModelVersion = @ModelVersion
            AND ie.EmbeddingDim = @Dim
            AND length(ie.EmbeddingBlob) = @BlobBytes
            AND ie.SourceFileSize = im.FileSize
            AND ie.SourceLastWriteTicks = im.LastWriteTicks
            AND (@ModelKey <> 'sscd' OR ie.FileHash IS im.FileHash COLLATE NOCASE)
            """;
    }

    private static float[] BytesToFloats(byte[]? blob, int expectedDim)
    {
        if (blob is null || blob.Length != expectedDim * sizeof(float))
            return [];

        var floats = new float[expectedDim];
        Buffer.BlockCopy(blob, 0, floats, 0, blob.Length);
        return floats;
    }
}
