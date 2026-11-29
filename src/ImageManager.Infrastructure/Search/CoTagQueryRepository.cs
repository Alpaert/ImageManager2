using System.Text.Json;
using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

internal sealed class CoTagQueryRepository
{
    private const int InlineExcludeLimit = 400;
    private readonly IDbContextFactory _dbFactory;

    public CoTagQueryRepository(IDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<List<TagCount>> GetCoOccurringTagsAsync(
        List<string> filePaths,
        List<string>? excludeNames = null,
        string? nameFilter = null)
    {
        if (filePaths == null || filePaths.Count == 0)
            return new List<TagCount>();

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0)
            return new List<TagCount>();

        var distinctExclude = TagBooleanPlanner.NormalizeDistinctNames(excludeNames);

        using var conn = _dbFactory.CreateConnection();
        var scopeTable = $"temp.CoTagScope_{Guid.NewGuid():N}";
        string? excIdTable = null;

        try
        {
            await PopulateScopeTableFromPathsAsync(conn, scopeTable, distinctPaths);

            var excludeIds = await ResolveExcludeTagIdsAsync(conn, distinctExclude);
            if (excludeIds.Length > InlineExcludeLimit)
            {
                excIdTable = $"temp.CoTagExcId_{Guid.NewGuid():N}";
                await CreateExcludeIdTableAsync(conn, excIdTable, excludeIds);
            }

            // (ImageMetaId, TagId) 是主键且 scope.ImageMetaId 唯一，直接使用 COUNT(*) 免除 DISTINCT 临时 B-Tree 排序。
            var sql = $"""
                SELECT t.Name, COUNT(*) AS Count
                FROM {scopeTable} scope
                INNER JOIN ImageTag it ON it.ImageMetaId = scope.ImageMetaId
                INNER JOIN Tag t ON t.Id = it.TagId
                """;

            var hasWhere = false;
            if (excIdTable != null)
            {
                sql += $"\nWHERE t.Id NOT IN (SELECT TagId FROM {excIdTable})";
                hasWhere = true;
            }
            else if (excludeIds.Length > 0)
            {
                sql += "\nWHERE t.Id NOT IN @ExcludeTagIds";
                hasWhere = true;
            }

            if (!string.IsNullOrEmpty(nameFilter))
            {
                sql += $"\n{(hasWhere ? "AND" : "WHERE")} t.Name LIKE @NameFilter ESCAPE '\\' COLLATE NOCASE";
            }

            sql += "\nGROUP BY t.Id, t.Name\nORDER BY Count DESC, t.Name COLLATE NOCASE";

            var escapedFilter = !string.IsNullOrEmpty(nameFilter)
                ? SqlPathHelper.EscapeLikePattern(nameFilter.Trim())
                : null;

            var results = await conn.QueryAsync<TagCount>(sql, new
            {
                ExcludeTagIds = excludeIds,
                NameFilter = escapedFilter != null ? $"%{escapedFilter}%" : null
            });
            return results.AsList();
        }
        finally
        {
            await DropTempTableQuietlyAsync(conn, scopeTable);
            if (excIdTable != null)
                await DropTempTableQuietlyAsync(conn, excIdTable);
        }
    }

    public async Task<ICoTagQuerySession> CreateCoTagQuerySessionAsync(
        IReadOnlyCollection<string> filePaths,
        IReadOnlyCollection<string>? excludeNames = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        var connection = _dbFactory.CreateConnection();
        try
        {
            const string createScopeSql = """
                DROP TABLE IF EXISTS temp.CoTagSearchScope;

                CREATE TEMP TABLE CoTagSearchScope (
                    ImageMetaId INTEGER PRIMARY KEY
                ) WITHOUT ROWID;

                INSERT OR IGNORE INTO CoTagSearchScope (ImageMetaId)
                SELECT im.Id
                FROM ImageMeta im
                INNER JOIN json_each(@FilePathsJson) requested
                    ON im.FilePath = requested.value COLLATE NOCASE;
                """;

            var filePathsJson = JsonSerializer.Serialize(filePaths);
            await connection.ExecuteAsync(new CommandDefinition(
                createScopeSql,
                new { FilePathsJson = filePathsJson },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            var excludeIds = await ResolveExcludeTagIdsAsync(
                connection,
                TagBooleanPlanner.NormalizeDistinctNames(excludeNames),
                cancellationToken).ConfigureAwait(false);
            var tagIndexHint = await ResolvePreferredTagIndexHintAsync(connection, cancellationToken).ConfigureAwait(false);

            return new CoTagQuerySession(connection, excludeIds, tagIndexHint);
        }
        catch
        {
            await DropCoTagSearchScopeAsync(connection).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 直接基于整型 ImageMetaId 构建共现查询会话（跳过路径 JSON 序列化与 FilePath 索引反查，供 ID 化链路复用）。
    /// </summary>
    public async Task<ICoTagQuerySession> CreateCoTagQuerySessionByIdsAsync(
        IReadOnlyCollection<long> imageMetaIds,
        IReadOnlyCollection<string>? excludeNames = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imageMetaIds);

        var connection = _dbFactory.CreateConnection();
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                DROP TABLE IF EXISTS temp.CoTagSearchScope;
                CREATE TEMP TABLE CoTagSearchScope (
                    ImageMetaId INTEGER PRIMARY KEY
                ) WITHOUT ROWID;
                """, cancellationToken: cancellationToken)).ConfigureAwait(false);

            using (var tx = connection.BeginTransaction())
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO temp.CoTagSearchScope (ImageMetaId) VALUES ($id);";
                var param = cmd.CreateParameter();
                param.ParameterName = "$id";
                cmd.Parameters.Add(param);
                foreach (var id in imageMetaIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    param.Value = id;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }

            var excludeIds = await ResolveExcludeTagIdsAsync(
                connection,
                TagBooleanPlanner.NormalizeDistinctNames(excludeNames),
                cancellationToken).ConfigureAwait(false);
            var tagIndexHint = await ResolvePreferredTagIndexHintAsync(connection, cancellationToken).ConfigureAwait(false);

            return new CoTagQuerySession(connection, excludeIds, tagIndexHint);
        }
        catch
        {
            await DropCoTagSearchScopeAsync(connection).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task PopulateScopeTableFromPathsAsync(
        SqliteConnection conn,
        string scopeTable,
        List<string> distinctPaths)
    {
        var shortName = scopeTable.Replace("temp.", "", StringComparison.Ordinal);
        await conn.ExecuteAsync($"CREATE TEMP TABLE {shortName} (ImageMetaId INTEGER PRIMARY KEY) WITHOUT ROWID;");

        // 单次事务批量填充作用域表，避免每 500 条触发一次隐式事务提交。
        using var tx = conn.BeginTransaction();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            await conn.ExecuteAsync($"""
                INSERT OR IGNORE INTO {scopeTable} (ImageMetaId)
                SELECT Id FROM ImageMeta
                WHERE FilePath COLLATE NOCASE IN @Paths
                """, new { Paths = chunk }, transaction: tx);
        }
        tx.Commit();
    }

    private static async Task<long[]> ResolveExcludeTagIdsAsync(
        SqliteConnection conn,
        IReadOnlyList<string> distinctExclude,
        CancellationToken ct = default)
    {
        if (distinctExclude.Count == 0)
            return [];

        if (distinctExclude.Count <= InlineExcludeLimit)
        {
            var ids = await conn.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM Tag WHERE Name COLLATE NOCASE IN @Names",
                new { Names = distinctExclude },
                cancellationToken: ct)).ConfigureAwait(false);
            return ids.Distinct().ToArray();
        }

        var result = new HashSet<long>();
        foreach (var chunk in distinctExclude.Chunk(InlineExcludeLimit))
        {
            var ids = await conn.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM Tag WHERE Name COLLATE NOCASE IN @Names",
                new { Names = chunk },
                cancellationToken: ct)).ConfigureAwait(false);
            foreach (var id in ids)
                result.Add(id);
        }
        return result.ToArray();
    }

    private static async Task CreateExcludeIdTableAsync(SqliteConnection conn, string tableName, long[] excludeIds)
    {
        var shortName = tableName.Replace("temp.", "", StringComparison.Ordinal);
        await conn.ExecuteAsync($"CREATE TEMP TABLE {shortName} (TagId INTEGER PRIMARY KEY) WITHOUT ROWID;");
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT OR IGNORE INTO {tableName} (TagId) VALUES ($id);";
        var param = cmd.CreateParameter();
        param.ParameterName = "$id";
        cmd.Parameters.Add(param);
        foreach (var id in excludeIds)
        {
            param.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static async Task<string> ResolvePreferredTagIndexHintAsync(SqliteConnection conn, CancellationToken ct)
    {
        var indexes = (await conn.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'ImageTag'",
            cancellationToken: ct)).ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (indexes.Contains("idx_imagetag_tag_image"))
            return "INDEXED BY idx_imagetag_tag_image";
        if (indexes.Contains("idx_imagetag_tag"))
            return "INDEXED BY idx_imagetag_tag";
        return string.Empty;
    }

    private sealed class CoTagQuerySession : ICoTagQuerySession
    {
        private readonly SqliteConnection _connection;
        private readonly long[] _excludeTagIds;
        private readonly string _tagIndexHint;
        private bool _disposed;

        public CoTagQuerySession(
            SqliteConnection connection,
            long[] excludeTagIds,
            string tagIndexHint)
        {
            _connection = connection;
            _excludeTagIds = excludeTagIds;
            _tagIndexHint = tagIndexHint;
        }

        public async Task<IReadOnlyList<TagCount>> QueryAsync(
            string nameFilter,
            int limit = 300,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(nameFilter) || limit <= 0)
                return Array.Empty<TagCount>();

            var escapedFilter = EscapeLikePattern(nameFilter.Trim());
            var indexClause = string.IsNullOrEmpty(_tagIndexHint) ? string.Empty : $" {_tagIndexHint}";
            var sql = $"""
                SELECT t.Name, COUNT(*) AS Count
                FROM Tag t
                CROSS JOIN ImageTag it{indexClause}
                CROSS JOIN CoTagSearchScope scope
                WHERE t.Name LIKE @ContainsPattern ESCAPE '\' COLLATE NOCASE
                  AND it.TagId = t.Id
                  AND scope.ImageMetaId = it.ImageMetaId
                """;

            if (_excludeTagIds.Length > 0)
                sql += "\n  AND t.Id NOT IN @ExcludeTagIds";

            sql += """

                GROUP BY t.Id, t.Name
                ORDER BY
                    CASE WHEN t.Name LIKE @PrefixPattern ESCAPE '\' COLLATE NOCASE THEN 0 ELSE 1 END,
                    Count DESC,
                    t.Name COLLATE NOCASE
                LIMIT @Limit
                """;

            var command = new CommandDefinition(
                sql,
                new
                {
                    ContainsPattern = $"%{escapedFilter}%",
                    PrefixPattern = $"{escapedFilter}%",
                    ExcludeTagIds = _excludeTagIds,
                    Limit = limit
                },
                cancellationToken: cancellationToken);
            var results = await _connection.QueryAsync<TagCount>(command).ConfigureAwait(false);
            return results.AsList();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                await DropCoTagSearchScopeAsync(_connection).ConfigureAwait(false);
            }
            finally
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
        }

        private static string EscapeLikePattern(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
    }

    private static async Task DropCoTagSearchScopeAsync(SqliteConnection connection)
    {
        try
        {
            await connection.ExecuteAsync("DROP TABLE IF EXISTS temp.CoTagSearchScope;")
                .ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            // Disposing the connection remains the final cleanup path when an
            // interrupted command leaves it unusable.
        }
    }

    private static async Task DropTempTableQuietlyAsync(SqliteConnection conn, string tableName)
    {
        try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {tableName};"); }
        catch (Exception ex) { AppLogger.Warn($"[CoTag] 清理临时表失败 ({tableName}): {ex.Message}"); }
    }
}
