using System.Text;
using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 高性能 ID-First 标签布尔查询执行器：
/// 先将标签名解析为整型 TagId 与频次，再由最稀有必含标签走覆盖索引驱动，其余条件走整型 EXISTS/NOT EXISTS，
/// 最后仅对最终命中的 ImageMetaId 回表一次取 FilePath，彻底避免长路径字符串分组与多级子查询临时 B-Tree。
/// </summary>
internal sealed class TagBooleanQueryExecutor
{
    private const int InlineParameterThreshold = 400;
    private const int MaxDirectExistsGroups = 12;

    private readonly IDbContextFactory _dbFactory;
    private readonly TagBitmapQueryEvaluator? _bitmapEvaluator;

    public TagBooleanQueryExecutor(IDbContextFactory dbFactory, TagInvertedBitmapCache? bitmapCache = null)
    {
        _dbFactory = dbFactory;
        _bitmapEvaluator = bitmapCache is not null ? new TagBitmapQueryEvaluator(bitmapCache) : null;
    }

    public Task<List<string>> GetFilePathsByTagAsync(string tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName))
            return Task.FromResult(new List<string>());

        return ExecuteBooleanQueryAsync([tagName], [], []);
    }

    public Task<List<string>> GetFilePathsByTagsAsync(List<string> tagNames, bool requireAll)
    {
        if (tagNames == null || tagNames.Count == 0)
            return Task.FromResult(new List<string>());

        return requireAll
            ? ExecuteBooleanQueryAsync(tagNames, [], [])
            : ExecuteBooleanQueryAsync([], tagNames, []);
    }

    public Task<List<string>> GetFilePathsByTagsExcludingAsync(
        List<string> includeTags,
        bool requireAll,
        List<string> excludeTags)
    {
        if (includeTags == null || includeTags.Count == 0)
            return Task.FromResult(new List<string>());

        return requireAll
            ? ExecuteBooleanQueryAsync(includeTags, [], excludeTags ?? [])
            : ExecuteBooleanQueryAsync([], includeTags, excludeTags ?? []);
    }

    public Task<List<string>> GetFilePathsByTagAndEachAsync(
        List<string> baseTags,
        bool requireAllBase,
        List<string> eachTags,
        List<string>? excludeTags = null)
    {
        if (baseTags == null || baseTags.Count == 0 || eachTags == null || eachTags.Count == 0)
            return Task.FromResult(new List<string>());

        if (requireAllBase)
            return ExecuteBooleanQueryAsync(baseTags, eachTags, excludeTags ?? []);

        return ExecuteOrAndEachQueryAsync(baseTags, eachTags, excludeTags ?? []);
    }

    public async Task<List<string>> GetFilePathsExcludingTagsAsync(List<string> excludeTags, bool requireAll)
    {
        var distinctExclude = TagBooleanPlanner.NormalizeDistinctNames(excludeTags);
        using var conn = _dbFactory.CreateConnection();
        if (distinctExclude.Count == 0)
        {
            var all = await conn.QueryAsync<string>("SELECT FilePath FROM ImageMeta ORDER BY FilePath");
            return all.AsList();
        }

        if (!requireAll)
        {
            var lookup = await ResolveTagGroupsAsync(conn, distinctExclude, countTagsForOrdering: false);
            var plan = TagBooleanPlanner.BuildPlan([], [], distinctExclude, lookup);
            return await ExecutePlanAsync(conn, plan);
        }

        // 排除同时拥有全部指定标签的文件（NOT (T1 AND T2 AND ...)）
        var resolved = await ResolveTagGroupsAsync(conn, distinctExclude, countTagsForOrdering: distinctExclude.Count >= 2);
        var excludePlan = TagBooleanPlanner.BuildPlan(distinctExclude, [], [], resolved);
        if (excludePlan.Kind == TagBooleanPlanKind.Empty)
        {
            // 至少有一个排除标签不存在于库中 → 没有文件同时拥有全部排除标签 → 返回全部文件
            var all = await conn.QueryAsync<string>("SELECT FilePath FROM ImageMeta");
            return all.AsList();
        }

        return await ExecuteExcludeAllOfPlanAsync(conn, excludePlan);
    }

    public async Task<List<string>> GetFilePathsWithNoTagsAsync()
    {
        using var conn = _dbFactory.CreateConnection();
        var sql = """
            SELECT im.FilePath
            FROM ImageMeta im
            WHERE NOT EXISTS (
                SELECT 1
                FROM ImageTag it
                WHERE it.ImageMetaId = im.Id
            )
            ORDER BY im.FilePath
            """;
        var result = await conn.QueryAsync<string>(sql);
        return result.AsList();
    }

    /// <summary>
    /// 直接在整型 SearchIdScope 范围内执行强类型 TagSearchQuery：
    /// 优先通过 TagInvertedBitmapCache + CompressedIdBitmap.And 毫秒级求交集，仅对最终命中 ID 回表取路径。
    /// </summary>
    public async Task<List<string>> ExecuteScopedTagQueryAsync(
        TagSearchQuery query,
        SearchIdScope scope,
        CancellationToken ct = default)
    {
        if (query is null || query.IsEmpty || scope is null || scope.IsEmpty)
            return [];

        using var conn = _dbFactory.CreateConnection();
        if (query.OnlyUntagged)
        {
            const string untaggedSql = """
                SELECT im.Id, im.FilePath
                FROM ImageMeta im
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM ImageTag it
                    WHERE it.ImageMetaId = im.Id
                )
                """;
            var rows = await conn.QueryAsync<(long Id, string FilePath)>(
                new CommandDefinition(untaggedSql, cancellationToken: ct)).ConfigureAwait(false);
            var matched = new List<string>();
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (scope.Contains(row.Id))
                    matched.Add(row.FilePath);
            }
            return matched;
        }

        var includeAll = TagBooleanPlanner.NormalizeDistinctNames(query.IncludeAllTags);
        var includeAny = TagBooleanPlanner.NormalizeDistinctNames(query.IncludeAnyTags);
        var exclude = TagBooleanPlanner.NormalizeDistinctNames(query.ExcludeTags);
        if (includeAll.Count == 0 && includeAny.Count == 0 && exclude.Count == 0)
            return [];

        var allNames = TagBooleanPlanner.NormalizeDistinctNames(
            includeAll.Concat(includeAny).Concat(exclude));

        var preferBitmap = _bitmapEvaluator is not null && allNames.Count <= 32 &&
            (includeAll.Count > 0 || includeAny.Count > 0 || (!scope.IsUnrestricted && scope.AllowedBitmap is not null));
        var lookup = await ResolveTagGroupsAsync(
            conn,
            allNames,
            countTagsForOrdering: !preferBitmap && includeAll.Count >= 2,
            namesToCount: includeAll);

        var plan = TagBooleanPlanner.BuildPlan(includeAll, includeAny, exclude, lookup);
        if (plan.Kind == TagBooleanPlanKind.Empty)
            return [];

        if (_bitmapEvaluator is not null && TagBitmapQueryEvaluator.CanEvaluatePlan(plan, scope))
            return await _bitmapEvaluator.ExecutePlanAsync(conn, plan, scope, ct).ConfigureAwait(false);

        if (scope.IsUnrestricted)
            return await ExecutePlanAsync(conn, plan).ConfigureAwait(false);

        return await ExecutePlanScopedSqlAsync(conn, plan, scope, ct).ConfigureAwait(false);
    }

    private async Task<List<string>> ExecuteBooleanQueryAsync(
        IEnumerable<string> includeAllTags,
        IEnumerable<string> includeAnyTags,
        IEnumerable<string> excludeTags)
    {
        var includeAll = TagBooleanPlanner.NormalizeDistinctNames(includeAllTags);
        var includeAny = TagBooleanPlanner.NormalizeDistinctNames(includeAnyTags);
        var exclude = TagBooleanPlanner.NormalizeDistinctNames(excludeTags);

        if (includeAll.Count == 0 && includeAny.Count == 0 && exclude.Count == 0)
            return [];

        var allNames = TagBooleanPlanner.NormalizeDistinctNames(
            includeAll.Concat(includeAny).Concat(exclude));

        using var conn = _dbFactory.CreateConnection();
        var preferBitmap = _bitmapEvaluator is not null && allNames.Count <= 32 && (includeAll.Count > 0 || includeAny.Count > 0);
        var lookup = await ResolveTagGroupsAsync(
            conn,
            allNames,
            countTagsForOrdering: !preferBitmap && includeAll.Count >= 2,
            namesToCount: includeAll);

        var plan = TagBooleanPlanner.BuildPlan(includeAll, includeAny, exclude, lookup);
        if (_bitmapEvaluator is not null && TagBitmapQueryEvaluator.CanEvaluatePlan(plan))
            return await _bitmapEvaluator.ExecutePlanAsync(conn, plan);

        return await ExecutePlanAsync(conn, plan);
    }

    /// <summary>
    /// 兼容 requireAllBase=false 的 (baseTags 任一) AND (eachTags 任一) AND NOT (excludeTags 任一) 场景。
    /// </summary>
    private async Task<List<string>> ExecuteOrAndEachQueryAsync(
        IEnumerable<string> baseTags,
        IEnumerable<string> eachTags,
        IEnumerable<string> excludeTags)
    {
        var baseNames = TagBooleanPlanner.NormalizeDistinctNames(baseTags);
        var eachNames = TagBooleanPlanner.NormalizeDistinctNames(eachTags);
        var excludeNames = TagBooleanPlanner.NormalizeDistinctNames(excludeTags);
        if (baseNames.Count == 0 || eachNames.Count == 0)
            return [];

        var allNames = TagBooleanPlanner.NormalizeDistinctNames(baseNames.Concat(eachNames).Concat(excludeNames));
        using var conn = _dbFactory.CreateConnection();
        var lookup = await ResolveTagGroupsAsync(conn, allNames, countTagsForOrdering: false);

        var basePlan = TagBooleanPlanner.BuildPlan([], baseNames, excludeNames, lookup);
        var eachPlan = TagBooleanPlanner.BuildPlan([], eachNames, excludeNames, lookup);
        if (basePlan.Kind == TagBooleanPlanKind.Empty || eachPlan.Kind == TagBooleanPlanKind.Empty)
            return [];

        var baseIds = basePlan.IncludeAnyTagIds;
        var eachIds = eachPlan.IncludeAnyTagIds;
        var excIds = basePlan.ExcludeTagIds;

        if (_bitmapEvaluator is not null &&
            baseIds.Count + eachIds.Count + excIds.Count <= TagBitmapQueryEvaluator.MaxBitmapDistinctTagIds)
        {
            return await _bitmapEvaluator.ExecuteOrAndEachAsync(conn, baseIds, eachIds, excIds);
        }

        // 选择 TagId 数量更少的一侧作为驱动，另一侧走 EXISTS 覆盖索引点查。
        var (driverIds, filterIds) = baseIds.Count <= eachIds.Count ? (baseIds, eachIds) : (eachIds, baseIds);
        var tempTables = new List<string>();
        try
        {
            var parameters = new DynamicParameters();
            var sql = new StringBuilder();
            await AppendIdSetDriverAsync(conn, sql, parameters, driverIds, "Drv", tempTables);
            sql.AppendLine("INNER JOIN ImageMeta im ON im.Id = d.ImageMetaId");
            sql.AppendLine("WHERE 1=1");
            await AppendExistsAnyClauseAsync(conn, sql, parameters, "d.ImageMetaId", filterIds, "Ech", negate: false, tempTables);
            if (excIds.Count > 0)
                await AppendExistsAnyClauseAsync(conn, sql, parameters, "d.ImageMetaId", excIds, "Exc", negate: true, tempTables);

            var rows = await conn.QueryAsync<string>(sql.ToString(), parameters);
            return rows.AsList();
        }
        finally
        {
            await DropTempTablesAsync(conn, tempTables);
        }
    }

    private static async Task<List<string>> ExecutePlanAsync(SqliteConnection conn, TagBooleanExecutionPlan plan)
        => await ExecutePlanCoreAsync(conn, plan, scope: null, CancellationToken.None);

    private static async Task<List<string>> ExecutePlanScopedSqlAsync(
        SqliteConnection conn,
        TagBooleanExecutionPlan plan,
        SearchIdScope scope,
        CancellationToken ct)
        => await ExecutePlanCoreAsync(conn, plan, scope, ct);

    private static async Task<List<string>> ExecutePlanCoreAsync(
        SqliteConnection conn,
        TagBooleanExecutionPlan plan,
        SearchIdScope? scope,
        CancellationToken ct)
    {
        if (plan.Kind == TagBooleanPlanKind.Empty)
            return [];

        var tempTables = new List<string>();
        try
        {
            var parameters = new DynamicParameters();
            var sql = new StringBuilder();
            var includeId = scope is { IsUnrestricted: false };

            switch (plan.Kind)
            {
                case TagBooleanPlanKind.DriveByIncludeAll:
                {
                    var driverIds = plan.DriverGroup!.TagIds;
                    await AppendIdSetDriverAsync(conn, sql, parameters, driverIds, "Drv", tempTables, includeId);
                    sql.AppendLine("INNER JOIN ImageMeta im ON im.Id = d.ImageMetaId");
                    sql.AppendLine("WHERE 1=1");

                    await AppendAdditionalIncludeAllClausesAsync(
                        conn, sql, parameters, "d.ImageMetaId", plan.AdditionalIncludeAllGroups, tempTables);

                    if (plan.IncludeAnyTagIds.Count > 0)
                    {
                        await AppendExistsAnyClauseAsync(
                            conn, sql, parameters, "d.ImageMetaId", plan.IncludeAnyTagIds, "Any", negate: false, tempTables);
                    }

                    if (plan.ExcludeTagIds.Count > 0)
                    {
                        await AppendExistsAnyClauseAsync(
                            conn, sql, parameters, "d.ImageMetaId", plan.ExcludeTagIds, "Exc", negate: true, tempTables);
                    }
                    break;
                }

                case TagBooleanPlanKind.DriveByIncludeAny:
                {
                    await AppendIdSetDriverAsync(conn, sql, parameters, plan.IncludeAnyTagIds, "Any", tempTables, includeId);
                    sql.AppendLine("INNER JOIN ImageMeta im ON im.Id = d.ImageMetaId");
                    if (plan.ExcludeTagIds.Count > 0)
                    {
                        sql.AppendLine("WHERE 1=1");
                        await AppendExistsAnyClauseAsync(
                            conn, sql, parameters, "d.ImageMetaId", plan.ExcludeTagIds, "Exc", negate: true, tempTables);
                    }
                    break;
                }

                case TagBooleanPlanKind.ExcludeOnly:
                {
                    sql.AppendLine(includeId ? "SELECT im.Id, im.FilePath FROM ImageMeta im" : "SELECT im.FilePath FROM ImageMeta im");
                    if (plan.ExcludeTagIds.Count > 0)
                    {
                        sql.AppendLine("WHERE 1=1");
                        await AppendExistsAnyClauseAsync(
                            conn, sql, parameters, "im.Id", plan.ExcludeTagIds, "Exc", negate: true, tempTables);
                    }
                    break;
                }
            }

            if (!includeId)
            {
                var rows = await conn.QueryAsync<string>(new CommandDefinition(sql.ToString(), parameters, cancellationToken: ct));
                return rows.AsList();
            }

            var idRows = await conn.QueryAsync<(long Id, string FilePath)>(
                new CommandDefinition(sql.ToString(), parameters, cancellationToken: ct));
            var filtered = new List<string>();
            foreach (var row in idRows)
            {
                ct.ThrowIfCancellationRequested();
                if (scope!.Contains(row.Id))
                    filtered.Add(row.FilePath);
            }
            return filtered;
        }
        finally
        {
            await DropTempTablesAsync(conn, tempTables);
        }
    }

    private static async Task<List<string>> ExecuteExcludeAllOfPlanAsync(
        SqliteConnection conn,
        TagBooleanExecutionPlan excludeMatchPlan)
    {
        var tempTables = new List<string>();
        try
        {
            var parameters = new DynamicParameters();
            var sql = new StringBuilder();
            sql.AppendLine("SELECT im.FilePath FROM ImageMeta im");
            sql.AppendLine("WHERE NOT (");

            var groups = new List<ResolvedTagGroup>(1 + excludeMatchPlan.AdditionalIncludeAllGroups.Count)
            {
                excludeMatchPlan.DriverGroup!
            };
            groups.AddRange(excludeMatchPlan.AdditionalIncludeAllGroups);

            if (groups.Count <= MaxDirectExistsGroups)
            {
                for (var i = 0; i < groups.Count; i++)
                {
                    if (i > 0)
                        sql.AppendLine("  AND");

                    var ids = groups[i].TagIds;
                    if (ids.Count == 1)
                    {
                        var paramName = $"ExAll_{i}";
                        parameters.Add(paramName, ids[0]);
                        sql.AppendLine($"  EXISTS (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = im.Id AND it.TagId = @{paramName})");
                    }
                    else
                    {
                        var paramName = $"ExAll_{i}";
                        parameters.Add(paramName, ids.ToArray());
                        sql.AppendLine($"  EXISTS (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = im.Id AND it.TagId IN @{paramName})");
                    }
                }
            }
            else
            {
                var tableName = await CreateGroupTempTableAsync(conn, groups, "ExAllGrp", tempTables);
                parameters.Add("ExAllGroupCount", groups.Count);
                sql.AppendLine($"""
                      (SELECT COUNT(DISTINCT g.GroupIndex)
                       FROM ImageTag it
                       INNER JOIN {tableName} g ON g.TagId = it.TagId
                       WHERE it.ImageMetaId = im.Id) = @ExAllGroupCount
                    """);
            }

            sql.AppendLine(")");
            var rows = await conn.QueryAsync<string>(sql.ToString(), parameters);
            return rows.AsList();
        }
        finally
        {
            await DropTempTablesAsync(conn, tempTables);
        }
    }

    private static async Task AppendIdSetDriverAsync(
        SqliteConnection conn,
        StringBuilder sql,
        DynamicParameters parameters,
        IReadOnlyList<long> tagIds,
        string prefix,
        List<string> tempTables,
        bool includeId = false)
    {
        var selectClause = includeId ? "SELECT im.Id, im.FilePath" : "SELECT im.FilePath";
        if (tagIds.Count == 1)
        {
            var paramName = $"{prefix}_Single";
            parameters.Add(paramName, tagIds[0]);
            sql.AppendLine(selectClause);
            sql.AppendLine($"FROM (SELECT ImageMetaId FROM ImageTag WHERE TagId = @{paramName}) d");
            return;
        }

        if (tagIds.Count <= InlineParameterThreshold)
        {
            var paramName = $"{prefix}_Ids";
            parameters.Add(paramName, tagIds.ToArray());
            sql.AppendLine(selectClause);
            sql.AppendLine($"FROM (SELECT DISTINCT ImageMetaId FROM ImageTag WHERE TagId IN @{paramName}) d");
            return;
        }

        var tableName = await CreateIntIdTempTableAsync(conn, tagIds, prefix, tempTables);
        sql.AppendLine(selectClause);
        sql.AppendLine($"FROM (SELECT DISTINCT it.ImageMetaId FROM {tableName} k INNER JOIN ImageTag it ON it.TagId = k.TagId) d");
    }

    private static async Task AppendAdditionalIncludeAllClausesAsync(
        SqliteConnection conn,
        StringBuilder sql,
        DynamicParameters parameters,
        string imageIdExpr,
        IReadOnlyList<ResolvedTagGroup> groups,
        List<string> tempTables)
    {
        if (groups.Count == 0)
            return;

        if (groups.Count <= MaxDirectExistsGroups)
        {
            for (var i = 0; i < groups.Count; i++)
            {
                var ids = groups[i].TagIds;
                var paramName = $"Inc_{i}";
                if (ids.Count == 1)
                {
                    parameters.Add(paramName, ids[0]);
                    sql.AppendLine($"  AND EXISTS (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = {imageIdExpr} AND it.TagId = @{paramName})");
                }
                else
                {
                    parameters.Add(paramName, ids.ToArray());
                    sql.AppendLine($"  AND EXISTS (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = {imageIdExpr} AND it.TagId IN @{paramName})");
                }
            }
            return;
        }

        var tableName = await CreateGroupTempTableAsync(conn, groups, "IncGrp", tempTables);
        parameters.Add("AdditionalIncGroupCount", groups.Count);
        sql.AppendLine($"""
              AND (SELECT COUNT(DISTINCT g.GroupIndex)
                   FROM ImageTag it
                   INNER JOIN {tableName} g ON g.TagId = it.TagId
                   WHERE it.ImageMetaId = {imageIdExpr}) = @AdditionalIncGroupCount
            """);
    }

    private static async Task AppendExistsAnyClauseAsync(
        SqliteConnection conn,
        StringBuilder sql,
        DynamicParameters parameters,
        string imageIdExpr,
        IReadOnlyList<long> tagIds,
        string prefix,
        bool negate,
        List<string> tempTables)
    {
        var op = negate ? "NOT EXISTS" : "EXISTS";
        if (tagIds.Count == 1)
        {
            var paramName = $"{prefix}_Single";
            parameters.Add(paramName, tagIds[0]);
            sql.AppendLine($"  AND {op} (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = {imageIdExpr} AND it.TagId = @{paramName})");
            return;
        }

        if (tagIds.Count <= InlineParameterThreshold)
        {
            var paramName = $"{prefix}_Ids";
            parameters.Add(paramName, tagIds.ToArray());
            sql.AppendLine($"  AND {op} (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = {imageIdExpr} AND it.TagId IN @{paramName})");
            return;
        }

        var tableName = await CreateIntIdTempTableAsync(conn, tagIds, prefix, tempTables);
        sql.AppendLine($"  AND {op} (SELECT 1 FROM ImageTag it INNER JOIN {tableName} k ON k.TagId = it.TagId WHERE it.ImageMetaId = {imageIdExpr})");
    }

    private static async Task<Dictionary<string, ResolvedTagGroup>> ResolveTagGroupsAsync(
        SqliteConnection conn,
        IReadOnlyList<string> normalizedNames,
        bool countTagsForOrdering,
        IReadOnlyList<string>? namesToCount = null)
    {
        var lookup = new Dictionary<string, ResolvedTagGroup>(StringComparer.OrdinalIgnoreCase);
        if (normalizedNames.Count == 0)
            return lookup;

        var idMap = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        if (normalizedNames.Count <= InlineParameterThreshold)
        {
            var rows = await conn.QueryAsync<(long Id, string Name)>(
                "SELECT Id, Name FROM Tag WHERE Name COLLATE NOCASE IN @Names",
                new { Names = normalizedNames });
            AccumulateTagRows(rows, idMap);
        }
        else
        {
            var tempTables = new List<string>();
            try
            {
                var tableName = await CreateNameTempTableAsync(conn, normalizedNames, "TagNames", tempTables);
                var rows = await conn.QueryAsync<(long Id, string Name)>(
                    $"SELECT t.Id, t.Name FROM Tag t INNER JOIN {tableName} n ON t.Name = n.Name COLLATE NOCASE");
                AccumulateTagRows(rows, idMap);
            }
            finally
            {
                await DropTempTablesAsync(conn, tempTables);
            }
        }

        var countsByTagId = new Dictionary<long, long>();
        if (countTagsForOrdering && idMap.Count >= 2)
        {
            var countTargets = new List<long>();
            var sourceNames = namesToCount ?? normalizedNames;
            foreach (var name in sourceNames)
            {
                if (idMap.TryGetValue(name, out var ids))
                    countTargets.AddRange(ids);
            }

            if (countTargets.Count >= 2)
            {
                var distinctTargets = countTargets.Distinct().ToArray();
                if (distinctTargets.Length <= InlineParameterThreshold)
                {
                    var countRows = await conn.QueryAsync<(long TagId, long Cnt)>(
                        "SELECT TagId, COUNT(*) AS Cnt FROM ImageTag WHERE TagId IN @TagIds GROUP BY TagId",
                        new { TagIds = distinctTargets });
                    foreach (var row in countRows)
                        countsByTagId[row.TagId] = row.Cnt;
                }
                else
                {
                    var tempTables = new List<string>();
                    try
                    {
                        var tableName = await CreateIntIdTempTableAsync(conn, distinctTargets, "CntIds", tempTables);
                        var countRows = await conn.QueryAsync<(long TagId, long Cnt)>(
                            $"SELECT it.TagId, COUNT(*) AS Cnt FROM {tableName} k INNER JOIN ImageTag it ON it.TagId = k.TagId GROUP BY it.TagId");
                        foreach (var row in countRows)
                            countsByTagId[row.TagId] = row.Cnt;
                    }
                    finally
                    {
                        await DropTempTablesAsync(conn, tempTables);
                    }
                }
            }
        }

        foreach (var pair in idMap)
        {
            pair.Value.Sort();
            long estimated = 0;
            foreach (var id in pair.Value)
                estimated += countsByTagId.GetValueOrDefault(id, 0);
            lookup[pair.Key] = new ResolvedTagGroup(pair.Key, pair.Value, estimated);
        }

        return lookup;
    }

    private static void AccumulateTagRows(
        IEnumerable<(long Id, string Name)> rows,
        Dictionary<string, List<long>> idMap)
    {
        foreach (var row in rows)
        {
            if (!idMap.TryGetValue(row.Name, out var list))
            {
                list = new List<long>(1);
                idMap[row.Name] = list;
            }

            if (!list.Contains(row.Id))
                list.Add(row.Id);
        }
    }

    private static async Task<string> CreateNameTempTableAsync(
        SqliteConnection conn,
        IReadOnlyList<string> names,
        string prefix,
        List<string> tempTables)
    {
        var shortName = $"{prefix}_{Guid.NewGuid():N}";
        var fullName = $"temp.{shortName}";
        tempTables.Add(fullName);
        await conn.ExecuteAsync($"CREATE TEMP TABLE {shortName} (Name TEXT COLLATE NOCASE PRIMARY KEY) WITHOUT ROWID;");
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT OR IGNORE INTO {fullName} (Name) VALUES ($name);";
        var param = cmd.CreateParameter();
        param.ParameterName = "$name";
        cmd.Parameters.Add(param);
        foreach (var name in names)
        {
            param.Value = name;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return fullName;
    }

    private static async Task<string> CreateIntIdTempTableAsync(
        SqliteConnection conn,
        IReadOnlyList<long> ids,
        string prefix,
        List<string> tempTables)
    {
        var shortName = $"{prefix}_{Guid.NewGuid():N}";
        var fullName = $"temp.{shortName}";
        tempTables.Add(fullName);
        await conn.ExecuteAsync($"CREATE TEMP TABLE {shortName} (TagId INTEGER PRIMARY KEY) WITHOUT ROWID;");
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT OR IGNORE INTO {fullName} (TagId) VALUES ($id);";
        var param = cmd.CreateParameter();
        param.ParameterName = "$id";
        cmd.Parameters.Add(param);
        foreach (var id in ids)
        {
            param.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return fullName;
    }

    private static async Task<string> CreateGroupTempTableAsync(
        SqliteConnection conn,
        IReadOnlyList<ResolvedTagGroup> groups,
        string prefix,
        List<string> tempTables)
    {
        var shortName = $"{prefix}_{Guid.NewGuid():N}";
        var fullName = $"temp.{shortName}";
        tempTables.Add(fullName);
        await conn.ExecuteAsync(
            $"CREATE TEMP TABLE {shortName} (TagId INTEGER NOT NULL, GroupIndex INTEGER NOT NULL, PRIMARY KEY (TagId, GroupIndex)) WITHOUT ROWID;");
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT OR IGNORE INTO {fullName} (TagId, GroupIndex) VALUES ($tagId, $grp);";
        var pTag = cmd.CreateParameter();
        pTag.ParameterName = "$tagId";
        var pGrp = cmd.CreateParameter();
        pGrp.ParameterName = "$grp";
        cmd.Parameters.Add(pTag);
        cmd.Parameters.Add(pGrp);
        for (var i = 0; i < groups.Count; i++)
        {
            pGrp.Value = i;
            foreach (var tagId in groups[i].TagIds)
            {
                pTag.Value = tagId;
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return fullName;
    }

    private static async Task DropTempTablesAsync(SqliteConnection conn, List<string> tempTables)
    {
        foreach (var table in tempTables)
        {
            try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {table};"); }
            catch (Exception ex) { AppLogger.Warn($"[TagBooleanQuery] 清理临时表失败 ({table}): {ex.Message}"); }
        }
    }
}
