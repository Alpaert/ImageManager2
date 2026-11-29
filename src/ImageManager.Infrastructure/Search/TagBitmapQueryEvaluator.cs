using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Search;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 基于 TagInvertedBitmapCache 的多标签布尔位图求值器：
/// 直接在内存中用 Roaring 分块位图执行 AND / OR / ANDNOT，最后仅对命中的最终整型 ImageMetaId 回表取 FilePath。
/// </summary>
internal sealed class TagBitmapQueryEvaluator(TagInvertedBitmapCache cache)
{
    public const int MaxBitmapDistinctTagIds = 64;
    private const int InlineHydrationChunkSize = 500;
    private const int TempTableHydrationThreshold = 4000;

    private readonly TagInvertedBitmapCache _cache = cache ?? throw new ArgumentNullException(nameof(cache));

    public static bool CanEvaluatePlan(TagBooleanExecutionPlan plan, SearchIdScope? scope = null)
    {
        if (plan.Kind == TagBooleanPlanKind.ExcludeOnly)
        {
            return scope is { IsUnrestricted: false, AllowedBitmap: not null } &&
                   plan.ExcludeTagIds.Count > 0 &&
                   plan.ExcludeTagIds.Count <= MaxBitmapDistinctTagIds;
        }

        if (plan.Kind is not (TagBooleanPlanKind.DriveByIncludeAll or TagBooleanPlanKind.DriveByIncludeAny))
            return false;

        var totalTagIds = 0;
        if (plan.DriverGroup is not null)
            totalTagIds += plan.DriverGroup.TagIds.Count;
        foreach (var group in plan.AdditionalIncludeAllGroups)
            totalTagIds += group.TagIds.Count;
        totalTagIds += plan.IncludeAnyTagIds.Count;
        totalTagIds += plan.ExcludeTagIds.Count;

        return totalTagIds > 0 && totalTagIds <= MaxBitmapDistinctTagIds;
    }

    public async Task<List<string>> ExecutePlanAsync(
        SqliteConnection conn,
        TagBooleanExecutionPlan plan,
        SearchIdScope? scope = null,
        CancellationToken ct = default)
    {
        if (plan.Kind == TagBooleanPlanKind.Empty || scope is { IsEmpty: true })
            return [];

        await _cache.EnsureFreshAsync(conn, ct).ConfigureAwait(false);

        CompressedIdBitmap result;
        if (plan.Kind == TagBooleanPlanKind.ExcludeOnly)
        {
            result = scope?.AllowedBitmap ?? CompressedIdBitmap.Empty;
            if (result.IsEmpty)
                return [];
        }
        else if (plan.Kind == TagBooleanPlanKind.DriveByIncludeAll)
        {
            var groups = new List<ResolvedTagGroup>(1 + plan.AdditionalIncludeAllGroups.Count)
            {
                plan.DriverGroup!
            };
            groups.AddRange(plan.AdditionalIncludeAllGroups);

            var groupBitmaps = new List<CompressedIdBitmap>(groups.Count);
            foreach (var group in groups)
            {
                var bmp = await LoadGroupUnionAsync(conn, group.TagIds, ct).ConfigureAwait(false);
                if (bmp.IsEmpty)
                    return [];
                groupBitmaps.Add(bmp);
            }

            // 按真实位图基数升序交集：最稀有标签先定基，大幅缩小后续 AND 计算量。
            groupBitmaps.Sort(static (left, right) => left.Count.CompareTo(right.Count));
            result = groupBitmaps[0];
            for (var i = 1; i < groupBitmaps.Count; i++)
            {
                result = result.And(groupBitmaps[i]);
                if (result.IsEmpty)
                    return [];
            }

            if (plan.IncludeAnyTagIds.Count > 0)
            {
                var anyBitmap = await LoadGroupUnionAsync(conn, plan.IncludeAnyTagIds, ct).ConfigureAwait(false);
                result = result.And(anyBitmap);
                if (result.IsEmpty)
                    return [];
            }
        }
        else
        {
            result = await LoadGroupUnionAsync(conn, plan.IncludeAnyTagIds, ct).ConfigureAwait(false);
            if (result.IsEmpty)
                return [];
        }

        // 若有界搜索范围自带压缩位图，先与范围求交再做排除与回表，大幅减少中间集合。
        if (scope is { IsUnrestricted: false } && plan.Kind != TagBooleanPlanKind.ExcludeOnly)
        {
            if (scope.AllowedBitmap is not null)
            {
                result = result.And(scope.AllowedBitmap);
                if (result.IsEmpty)
                    return [];
            }
            else if (scope.AllowedImageMetaIds is not null)
            {
                var filtered = new List<long>();
                foreach (var id in result.EnumerateIds())
                {
                    if (scope.AllowedImageMetaIds.Contains(id))
                        filtered.Add(id);
                }
                if (filtered.Count == 0)
                    return [];
                result = CompressedIdBitmap.FromSortedIds(filtered);
            }
        }

        if (plan.ExcludeTagIds.Count > 0)
        {
            foreach (var excludeTagId in plan.ExcludeTagIds)
            {
                var excBitmap = await _cache.GetOrLoadBitmapAsync(conn, excludeTagId, ct).ConfigureAwait(false);
                if (!excBitmap.IsEmpty)
                {
                    result = result.AndNot(excBitmap);
                    if (result.IsEmpty)
                        return [];
                }
            }
        }

        return await HydrateFilePathsAsync(conn, result, ct).ConfigureAwait(false);
    }

    public async Task<List<string>> ExecuteOrAndEachAsync(
        SqliteConnection conn,
        IReadOnlyList<long> baseIds,
        IReadOnlyList<long> eachIds,
        IReadOnlyList<long> excludeIds,
        CancellationToken ct = default)
    {
        await _cache.EnsureFreshAsync(conn, ct).ConfigureAwait(false);

        var baseBitmap = await LoadGroupUnionAsync(conn, baseIds, ct).ConfigureAwait(false);
        if (baseBitmap.IsEmpty)
            return [];

        var eachBitmap = await LoadGroupUnionAsync(conn, eachIds, ct).ConfigureAwait(false);
        if (eachBitmap.IsEmpty)
            return [];

        var result = baseBitmap.Count <= eachBitmap.Count
            ? baseBitmap.And(eachBitmap)
            : eachBitmap.And(baseBitmap);
        if (result.IsEmpty)
            return [];

        foreach (var excludeId in excludeIds)
        {
            var excBitmap = await _cache.GetOrLoadBitmapAsync(conn, excludeId, ct).ConfigureAwait(false);
            if (!excBitmap.IsEmpty)
            {
                result = result.AndNot(excBitmap);
                if (result.IsEmpty)
                    return [];
            }
        }

        return await HydrateFilePathsAsync(conn, result, ct).ConfigureAwait(false);
    }

    private async Task<CompressedIdBitmap> LoadGroupUnionAsync(
        SqliteConnection conn,
        IReadOnlyList<long> tagIds,
        CancellationToken ct)
    {
        if (tagIds.Count == 0)
            return CompressedIdBitmap.Empty;
        if (tagIds.Count == 1)
            return await _cache.GetOrLoadBitmapAsync(conn, tagIds[0], ct).ConfigureAwait(false);

        var bitmaps = new List<CompressedIdBitmap>(tagIds.Count);
        for (var i = 0; i < tagIds.Count; i++)
        {
            var bmp = await _cache.GetOrLoadBitmapAsync(conn, tagIds[i], ct).ConfigureAwait(false);
            if (!bmp.IsEmpty)
                bitmaps.Add(bmp);
        }

        return CompressedIdBitmap.OrMany(bitmaps);
    }

    private static async Task<List<string>> HydrateFilePathsAsync(
        SqliteConnection conn,
        CompressedIdBitmap matchedIds,
        CancellationToken ct)
    {
        if (matchedIds.IsEmpty)
            return [];

        var ids = matchedIds.ToList();
        if (ids.Count <= InlineHydrationChunkSize)
        {
            var rows = await conn.QueryAsync<string>(
                new CommandDefinition(
                    "SELECT FilePath FROM ImageMeta WHERE Id IN @Ids",
                    new { Ids = ids },
                    cancellationToken: ct)).ConfigureAwait(false);
            return rows.AsList();
        }

        if (ids.Count <= TempTableHydrationThreshold)
        {
            var paths = new List<string>(ids.Count);
            foreach (var chunk in ids.Chunk(InlineHydrationChunkSize))
            {
                ct.ThrowIfCancellationRequested();
                var rows = await conn.QueryAsync<string>(
                    new CommandDefinition(
                        "SELECT FilePath FROM ImageMeta WHERE Id IN @Ids",
                        new { Ids = chunk },
                        cancellationToken: ct)).ConfigureAwait(false);
                paths.AddRange(rows);
            }
            return paths;
        }

        var shortName = $"BmpHit_{Guid.NewGuid():N}";
        var fullName = $"temp.{shortName}";
        try
        {
            await conn.ExecuteAsync(
                new CommandDefinition(
                    $"CREATE TEMP TABLE {shortName} (Id INTEGER PRIMARY KEY) WITHOUT ROWID;",
                    cancellationToken: ct)).ConfigureAwait(false);

            using (var tx = conn.BeginTransaction())
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"INSERT INTO {fullName} (Id) VALUES ($id);";
                var param = cmd.CreateParameter();
                param.ParameterName = "$id";
                cmd.Parameters.Add(param);
                cmd.Prepare();

                foreach (var id in ids)
                {
                    ct.ThrowIfCancellationRequested();
                    param.Value = id;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }

            var rows = await conn.QueryAsync<string>(
                new CommandDefinition(
                    $"SELECT im.FilePath FROM {fullName} h INNER JOIN ImageMeta im ON im.Id = h.Id",
                    cancellationToken: ct)).ConfigureAwait(false);
            return rows.AsList();
        }
        finally
        {
            try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {fullName};").ConfigureAwait(false); }
            catch (Exception ex) { AppLogger.Warn($"[TagBitmapQuery] 清理临时表失败 ({fullName}): {ex.Message}"); }
        }
    }
}
