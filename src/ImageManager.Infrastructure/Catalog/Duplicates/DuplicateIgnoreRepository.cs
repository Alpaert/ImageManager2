using Dapper;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Search;

namespace ImageManager.Infrastructure.Catalog.Duplicates;

/// <summary>
/// 基于 SQLite DuplicateIgnoredPair 表的忽略非重复图片对仓储。
/// 全部写入受 MetadataWriteCoordinator 串行保护，规范化存储 ImageIdA &lt; ImageIdB。
/// </summary>
public sealed class DuplicateIgnoreRepository(IDbContextFactory dbFactory) : IDuplicateIgnoreRepository
{
    private const int MaxGroupPairwiseExpand = 32;
    private readonly IDbContextFactory _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));

    public async Task<HashSet<(long ImageIdA, long ImageIdB)>> LoadIgnoredPairSetAsync(CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ImageIdA, ImageIdB FROM DuplicateIgnoredPair";
            using var reader = cmd.ExecuteReader();

            var set = new HashSet<(long, long)>();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var a = reader.GetInt64(0);
                var b = reader.GetInt64(1);
                set.Add(DuplicateClusterGraph.NormalizePair(a, b));
            }

            return set;
        }, ct).ConfigureAwait(false);
    }

    public async Task<int> AddIgnoredGroupAsync(IReadOnlyList<long> imageMetaIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(imageMetaIds);
        var distinct = imageMetaIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToArray();
        if (distinct.Length < 2)
            return 0;

        var pairs = new List<(long Low, long High)>();
        if (distinct.Length <= MaxGroupPairwiseExpand)
        {
            for (var i = 0; i < distinct.Length; i++)
            {
                for (var j = i + 1; j < distinct.Length; j++)
                    pairs.Add((distinct[i], distinct[j]));
            }
        }
        else
        {
            // 超大组时以首元素为星型中心，避免 N² 写入膨胀
            var anchor = distinct[0];
            for (var i = 1; i < distinct.Length; i++)
                pairs.Add((anchor, distinct[i]));
        }

        using var lease = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction(deferred: false);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = txn;
            cmd.CommandText = """
                INSERT OR IGNORE INTO DuplicateIgnoredPair (ImageIdA, ImageIdB)
                SELECT @A, @B
                WHERE EXISTS (SELECT 1 FROM ImageMeta WHERE Id = @A)
                  AND EXISTS (SELECT 1 FROM ImageMeta WHERE Id = @B)
                """;
            var pA = cmd.CreateParameter();
            pA.ParameterName = "@A";
            var pB = cmd.CreateParameter();
            pB.ParameterName = "@B";
            cmd.Parameters.Add(pA);
            cmd.Parameters.Add(pB);
            cmd.Prepare();

            var inserted = 0;
            foreach (var (low, high) in pairs)
            {
                ct.ThrowIfCancellationRequested();
                pA.Value = low;
                pB.Value = high;
                inserted += cmd.ExecuteNonQuery();
            }

            txn.Commit();
            return inserted;
        }, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<DuplicateIgnoredPairInfo>> GetIgnoredPairsAsync(int limit = 500, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 2000);
        return Task.Run<IReadOnlyList<DuplicateIgnoredPairInfo>>(async () =>
        {
            ct.ThrowIfCancellationRequested();
            using var conn = _dbFactory.CreateConnection();
            var rows = await conn.QueryAsync<DuplicateIgnoredPairInfo>(new CommandDefinition(
                """
                SELECT
                    dip.ImageIdA,
                    a.FilePath AS FilePathA,
                    dip.ImageIdB,
                    b.FilePath AS FilePathB,
                    dip.CreatedAt
                FROM DuplicateIgnoredPair dip
                INNER JOIN ImageMeta a ON a.Id = dip.ImageIdA
                INNER JOIN ImageMeta b ON b.Id = dip.ImageIdB
                ORDER BY dip.CreatedAt DESC, dip.ImageIdA DESC, dip.ImageIdB DESC
                LIMIT @Limit
                """,
                new { Limit = safeLimit },
                cancellationToken: ct)).ConfigureAwait(false);

            return rows.AsList();
        }, CancellationToken.None);
    }

    public Task<bool> RemoveIgnoredPairAsync(long imageIdA, long imageIdB, CancellationToken ct = default)
    {
        var (low, high) = DuplicateClusterGraph.NormalizePair(imageIdA, imageIdB);
        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            using var lease = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
            using var conn = _dbFactory.CreateConnection();
            var affected = await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM DuplicateIgnoredPair WHERE ImageIdA = @Low AND ImageIdB = @High",
                new { Low = low, High = high },
                cancellationToken: ct)).ConfigureAwait(false);
            return affected > 0;
        }, CancellationToken.None);
    }

    public Task<int> ClearAllAsync(CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            using var lease = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
            using var conn = _dbFactory.CreateConnection();
            return await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM DuplicateIgnoredPair",
                cancellationToken: ct)).ConfigureAwait(false);
        }, CancellationToken.None);
    }
}
