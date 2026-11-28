using Dapper;
using ImageManager.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

internal sealed class TagBooleanQueryExecutor
{
    private readonly IDbContextFactory _dbFactory;

    public TagBooleanQueryExecutor(IDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<List<string>> GetFilePathsByTagAsync(string tagName)
    {
        using var conn = _dbFactory.CreateConnection();
        var results = await conn.QueryAsync<string>(@"
            SELECT DISTINCT im.FilePath
            FROM ImageMeta im
            INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
            INNER JOIN Tag t ON it.TagId = t.Id
            WHERE t.Name = @TagName COLLATE NOCASE",
            new { TagName = tagName });
        return results.ToList();
    }

    public async Task<List<string>> GetFilePathsByTagsAsync(List<string> tagNames, bool requireAll)
    {
        if (tagNames == null || tagNames.Count == 0)
            return [];

        var distinctTags = tagNames
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctTags.Count == 0)
            return [];

        using var conn = _dbFactory.CreateConnection();
        if (distinctTags.Count <= 500)
        {
            if (requireAll)
            {
                // AND: files that have ALL specified tags
                var results = await conn.QueryAsync<string>(@"
                    SELECT im.FilePath
                    FROM ImageMeta im
                    INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
                    INNER JOIN Tag t ON it.TagId = t.Id
                    WHERE t.Name IN @TagNames COLLATE NOCASE
                    GROUP BY im.FilePath
                    HAVING COUNT(DISTINCT t.Name) = @TagCount",
                    new { TagNames = distinctTags, TagCount = distinctTags.Count });
                return results.ToList();
            }
            else
            {
                // OR: files that have ANY of the specified tags
                var results = await conn.QueryAsync<string>(@"
                    SELECT DISTINCT im.FilePath
                    FROM ImageMeta im
                    INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
                    INNER JOIN Tag t ON it.TagId = t.Id
                    WHERE t.Name IN @TagNames COLLATE NOCASE",
                    new { TagNames = distinctTags });
                return results.ToList();
            }
        }
        else
        {
            var tempTable = $"temp.TagInc_{Guid.NewGuid():N}";
            try
            {
                await conn.ExecuteAsync($"CREATE TEMP TABLE {tempTable.Replace("temp.", "")} (Name TEXT COLLATE NOCASE PRIMARY KEY) WITHOUT ROWID;");
                foreach (var chunk in distinctTags.Chunk(500))
                {
                    await conn.ExecuteAsync(
                        $"INSERT OR IGNORE INTO {tempTable} (Name) VALUES (@Name)",
                        chunk.Select(n => new { Name = n }));
                }

                if (requireAll)
                {
                    var results = await conn.QueryAsync<string>($@"
                        SELECT im.FilePath
                        FROM ImageMeta im
                        INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
                        INNER JOIN Tag t ON it.TagId = t.Id
                        INNER JOIN {tempTable} inc ON t.Name = inc.Name COLLATE NOCASE
                        GROUP BY im.FilePath
                        HAVING COUNT(DISTINCT t.Name) = @TagCount",
                        new { TagCount = distinctTags.Count });
                    return results.ToList();
                }
                else
                {
                    var results = await conn.QueryAsync<string>($@"
                        SELECT DISTINCT im.FilePath
                        FROM ImageMeta im
                        INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
                        INNER JOIN Tag t ON it.TagId = t.Id
                        INNER JOIN {tempTable} inc ON t.Name = inc.Name COLLATE NOCASE");
                    return results.ToList();
                }
            }
            finally
            {
                try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {tempTable};"); } catch { }
            }
        }
    }

    public async Task<List<string>> GetFilePathsByTagsExcludingAsync(
        List<string> includeTags, bool requireAll, List<string> excludeTags)
    {
        if (includeTags == null || includeTags.Count == 0)
            return [];

        var distinctInclude = includeTags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctInclude.Count == 0)
            return [];

        var distinctExclude = (excludeTags ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctExclude.Count == 0)
            return await GetFilePathsByTagsAsync(distinctInclude, requireAll);

        using var conn = _dbFactory.CreateConnection();
        if (distinctInclude.Count <= 500 && distinctExclude.Count <= 500)
        {
            if (requireAll)
            {
                var results = await conn.QueryAsync<string>(@"
                    SELECT im.FilePath
                    FROM ImageMeta im
                    INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
                    INNER JOIN Tag t ON it.TagId = t.Id
                    WHERE t.Name IN @IncludeTags COLLATE NOCASE
                      AND im.FilePath NOT IN (
                        SELECT DISTINCT im2.FilePath
                        FROM ImageMeta im2
                        INNER JOIN ImageTag it2 ON im2.Id = it2.ImageMetaId
                        INNER JOIN Tag t2 ON it2.TagId = t2.Id
                        WHERE t2.Name IN @ExcludeTags COLLATE NOCASE
                      )
                    GROUP BY im.FilePath
                    HAVING COUNT(DISTINCT t.Name) = @IncludeCount",
                    new { IncludeTags = distinctInclude, ExcludeTags = distinctExclude, IncludeCount = distinctInclude.Count });
                return results.ToList();
            }
            else
            {
                var results = await conn.QueryAsync<string>(@"
                    SELECT DISTINCT im.FilePath
                    FROM ImageMeta im
                    INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
                    INNER JOIN Tag t ON it.TagId = t.Id
                    WHERE t.Name IN @IncludeTags COLLATE NOCASE
                      AND im.FilePath NOT IN (
                        SELECT DISTINCT im2.FilePath
                        FROM ImageMeta im2
                        INNER JOIN ImageTag it2 ON im2.Id = it2.ImageMetaId
                        INNER JOIN Tag t2 ON it2.TagId = t2.Id
                        WHERE t2.Name IN @ExcludeTags COLLATE NOCASE
                      )",
                    new { IncludeTags = distinctInclude, ExcludeTags = distinctExclude });
                return results.ToList();
            }
        }
        else
        {
            var incTable = distinctInclude.Count > 500 ? $"temp.TagInc_{Guid.NewGuid():N}" : null;
            var excTable = distinctExclude.Count > 500 ? $"temp.TagExc_{Guid.NewGuid():N}" : null;
            try
            {
                if (incTable != null)
                {
                    await conn.ExecuteAsync($"CREATE TEMP TABLE {incTable.Replace("temp.", "")} (Name TEXT COLLATE NOCASE PRIMARY KEY) WITHOUT ROWID;");
                    foreach (var chunk in distinctInclude.Chunk(500))
                    {
                        await conn.ExecuteAsync(
                            $"INSERT OR IGNORE INTO {incTable} (Name) VALUES (@Name)",
                            chunk.Select(n => new { Name = n }));
                    }
                }

                if (excTable != null)
                {
                    await conn.ExecuteAsync($"CREATE TEMP TABLE {excTable.Replace("temp.", "")} (Name TEXT COLLATE NOCASE PRIMARY KEY) WITHOUT ROWID;");
                    foreach (var chunk in distinctExclude.Chunk(500))
                    {
                        await conn.ExecuteAsync(
                            $"INSERT OR IGNORE INTO {excTable} (Name) VALUES (@Name)",
                            chunk.Select(n => new { Name = n }));
                    }
                }

                var incJoin = incTable != null
                    ? $"INNER JOIN {incTable} inc ON t.Name = inc.Name COLLATE NOCASE"
                    : "WHERE t.Name IN @IncludeTags COLLATE NOCASE";
                var excFilter = excTable != null
                    ? $"INNER JOIN {excTable} exc ON t2.Name = exc.Name COLLATE NOCASE"
                    : "WHERE t2.Name IN @ExcludeTags COLLATE NOCASE";

                var incWhereOrAnd = incTable != null ? "WHERE" : "AND";

                var sql = $@"
                    SELECT {(requireAll ? "im.FilePath" : "DISTINCT im.FilePath")}
                    FROM ImageMeta im
                    INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
                    INNER JOIN Tag t ON it.TagId = t.Id
                    {incJoin}
                    {incWhereOrAnd} im.FilePath NOT IN (
                        SELECT DISTINCT im2.FilePath
                        FROM ImageMeta im2
                        INNER JOIN ImageTag it2 ON im2.Id = it2.ImageMetaId
                        INNER JOIN Tag t2 ON it2.TagId = t2.Id
                        {excFilter}
                    )";

                if (requireAll)
                {
                    sql += @"
                    GROUP BY im.FilePath
                    HAVING COUNT(DISTINCT t.Name) = @IncludeCount";
                }

                var results = await conn.QueryAsync<string>(sql, new
                {
                    IncludeTags = distinctInclude,
                    ExcludeTags = distinctExclude,
                    IncludeCount = distinctInclude.Count
                });
                return results.ToList();
            }
            finally
            {
                if (incTable != null)
                    try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {incTable};"); } catch { }
                if (excTable != null)
                    try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {excTable};"); } catch { }
            }
        }
    }

    public async Task<List<string>> GetFilePathsByTagAndEachAsync(List<string> baseTags, bool requireAllBase, List<string> eachTags, List<string>? excludeTags = null)
    {
        if (baseTags == null || baseTags.Count == 0 || eachTags == null || eachTags.Count == 0)
            return [];

        var distinctBase = baseTags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var distinctEach = eachTags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var distinctExclude = (excludeTags ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctBase.Count == 0 || distinctEach.Count == 0)
            return [];

        using var conn = _dbFactory.CreateConnection();
        var baseTable = distinctBase.Count > 500 ? $"temp.TagBase_{Guid.NewGuid():N}" : null;
        var eachTable = distinctEach.Count > 500 ? $"temp.TagEach_{Guid.NewGuid():N}" : null;
        var excTable = distinctExclude.Count > 500 ? $"temp.TagExc_{Guid.NewGuid():N}" : null;

        try
        {
            if (baseTable != null)
            {
                await conn.ExecuteAsync($"CREATE TEMP TABLE {baseTable.Replace("temp.", "")} (Name TEXT COLLATE NOCASE PRIMARY KEY) WITHOUT ROWID;");
                foreach (var chunk in distinctBase.Chunk(500))
                    await conn.ExecuteAsync($"INSERT OR IGNORE INTO {baseTable} (Name) VALUES (@Name)", chunk.Select(n => new { Name = n }));
            }
            if (eachTable != null)
            {
                await conn.ExecuteAsync($"CREATE TEMP TABLE {eachTable.Replace("temp.", "")} (Name TEXT COLLATE NOCASE PRIMARY KEY) WITHOUT ROWID;");
                foreach (var chunk in distinctEach.Chunk(500))
                    await conn.ExecuteAsync($"INSERT OR IGNORE INTO {eachTable} (Name) VALUES (@Name)", chunk.Select(n => new { Name = n }));
            }
            if (excTable != null)
            {
                await conn.ExecuteAsync($"CREATE TEMP TABLE {excTable.Replace("temp.", "")} (Name TEXT COLLATE NOCASE PRIMARY KEY) WITHOUT ROWID;");
                foreach (var chunk in distinctExclude.Chunk(500))
                    await conn.ExecuteAsync($"INSERT OR IGNORE INTO {excTable} (Name) VALUES (@Name)", chunk.Select(n => new { Name = n }));
            }

            var baseJoin = baseTable != null
                ? $"INNER JOIN {baseTable} b ON t.Name = b.Name COLLATE NOCASE"
                : "WHERE t.Name IN @BaseTags COLLATE NOCASE";
            var eachFilter = eachTable != null
                ? $"INNER JOIN {eachTable} e ON t2.Name = e.Name COLLATE NOCASE"
                : "WHERE t2.Name IN @EachTags COLLATE NOCASE";
            var excFilter = excTable != null
                ? $"INNER JOIN {excTable} ex ON t3.Name = ex.Name COLLATE NOCASE"
                : "WHERE t3.Name IN @ExcludeTags COLLATE NOCASE";

            var baseWhereOrAnd = baseTable != null ? "WHERE" : "AND";

            var sql = $@"
                SELECT {(requireAllBase ? "im.FilePath" : "DISTINCT im.FilePath")}
                FROM ImageMeta im
                INNER JOIN ImageTag it ON im.Id = it.ImageMetaId
                INNER JOIN Tag t ON it.TagId = t.Id
                {baseJoin}
                {baseWhereOrAnd} im.FilePath IN (
                    SELECT DISTINCT im2.FilePath
                    FROM ImageMeta im2
                    INNER JOIN ImageTag it2 ON im2.Id = it2.ImageMetaId
                    INNER JOIN Tag t2 ON it2.TagId = t2.Id
                    {eachFilter}
                )";

            if (distinctExclude.Count > 0)
            {
                sql += $@"
                  AND im.FilePath NOT IN (
                    SELECT DISTINCT im3.FilePath
                    FROM ImageMeta im3
                    INNER JOIN ImageTag it3 ON im3.Id = it3.ImageMetaId
                    INNER JOIN Tag t3 ON it3.TagId = t3.Id
                    {excFilter}
                  )";
            }

            if (requireAllBase)
                sql += "\nGROUP BY im.FilePath\nHAVING COUNT(DISTINCT t.Name) = @BaseCount";

            var results = await conn.QueryAsync<string>(sql, new
            {
                BaseTags = distinctBase,
                EachTags = distinctEach,
                ExcludeTags = distinctExclude,
                BaseCount = distinctBase.Count
            });
            return results.ToList();
        }
        finally
        {
            if (baseTable != null)
                try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {baseTable};"); } catch { }
            if (eachTable != null)
                try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {eachTable};"); } catch { }
            if (excTable != null)
                try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {excTable};"); } catch { }
        }
    }

    public async Task<List<string>> GetFilePathsExcludingTagsAsync(List<string> excludeTags, bool requireAll)
    {
        var distinctExclude = (excludeTags ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var conn = _dbFactory.CreateConnection();
        if (distinctExclude.Count == 0)
        {
            var rows = await conn.QueryAsync<string>("SELECT FilePath FROM ImageMeta ORDER BY FilePath");
            return rows.AsList();
        }

        if (distinctExclude.Count <= 500)
        {
            if (requireAll)
            {
                // Exclude files that have ALL specified tags
                var sql = @"
                    SELECT im.FilePath
                    FROM ImageMeta im
                    WHERE im.FilePath NOT IN (
                        SELECT im2.FilePath
                        FROM ImageMeta im2
                        INNER JOIN ImageTag it2 ON im2.Id = it2.ImageMetaId
                        INNER JOIN Tag t2 ON it2.TagId = t2.Id
                        WHERE t2.Name IN @ExcludeTags COLLATE NOCASE
                        GROUP BY im2.FilePath
                        HAVING COUNT(DISTINCT t2.Name) = @TagCount
                    )";
                var result = await conn.QueryAsync<string>(sql,
                    new { ExcludeTags = distinctExclude, TagCount = distinctExclude.Count });
                return result.AsList();
            }
            else
            {
                // Exclude files that have ANY of the specified tags
                var sql = @"
                    SELECT im.FilePath
                    FROM ImageMeta im
                    WHERE im.FilePath NOT IN (
                        SELECT DISTINCT im2.FilePath
                        FROM ImageMeta im2
                        INNER JOIN ImageTag it2 ON im2.Id = it2.ImageMetaId
                        INNER JOIN Tag t2 ON it2.TagId = t2.Id
                        WHERE t2.Name IN @ExcludeTags COLLATE NOCASE
                    )";
                var result = await conn.QueryAsync<string>(sql,
                    new { ExcludeTags = distinctExclude });
                return result.AsList();
            }
        }
        else
        {
            var excTable = $"temp.TagExc_{Guid.NewGuid():N}";
            try
            {
                await conn.ExecuteAsync($"CREATE TEMP TABLE {excTable.Replace("temp.", "")} (Name TEXT COLLATE NOCASE PRIMARY KEY) WITHOUT ROWID;");
                foreach (var chunk in distinctExclude.Chunk(500))
                    await conn.ExecuteAsync($"INSERT OR IGNORE INTO {excTable} (Name) VALUES (@Name)", chunk.Select(n => new { Name = n }));

                if (requireAll)
                {
                    var sql = $@"
                        SELECT im.FilePath
                        FROM ImageMeta im
                        WHERE im.FilePath NOT IN (
                            SELECT im2.FilePath
                            FROM ImageMeta im2
                            INNER JOIN ImageTag it2 ON im2.Id = it2.ImageMetaId
                            INNER JOIN Tag t2 ON it2.TagId = t2.Id
                            INNER JOIN {excTable} exc ON t2.Name = exc.Name COLLATE NOCASE
                            GROUP BY im2.FilePath
                            HAVING COUNT(DISTINCT t2.Name) = @TagCount
                        )";
                    var result = await conn.QueryAsync<string>(sql, new { TagCount = distinctExclude.Count });
                    return result.AsList();
                }
                else
                {
                    var sql = $@"
                        SELECT im.FilePath
                        FROM ImageMeta im
                        WHERE im.FilePath NOT IN (
                            SELECT DISTINCT im2.FilePath
                            FROM ImageMeta im2
                            INNER JOIN ImageTag it2 ON im2.Id = it2.ImageMetaId
                            INNER JOIN Tag t2 ON it2.TagId = t2.Id
                            INNER JOIN {excTable} exc ON t2.Name = exc.Name COLLATE NOCASE
                        )";
                    var result = await conn.QueryAsync<string>(sql);
                    return result.AsList();
                }
            }
            finally
            {
                try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {excTable};"); } catch { }
            }
        }
    }

    public async Task<List<string>> GetFilePathsWithNoTagsAsync()
    {
        using var conn = _dbFactory.CreateConnection();
        var sql = @"
            SELECT im.FilePath
            FROM ImageMeta im
            WHERE im.Id NOT IN (SELECT DISTINCT ImageMetaId FROM ImageTag)
            ORDER BY im.FilePath";
        var result = await conn.QueryAsync<string>(sql);
        return result.AsList();
    }

}