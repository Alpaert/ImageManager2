using System.Text.Json;
using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

internal sealed class CoTagQueryRepository
{
    private readonly IDbContextFactory _dbFactory;

    public CoTagQueryRepository(IDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<List<TagCount>> GetCoOccurringTagsAsync(List<string> filePaths, List<string>? excludeNames = null, string? nameFilter = null)
    {
        if (filePaths == null || filePaths.Count == 0) return new List<TagCount>();

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return new List<TagCount>();

        var distinctExclude = (excludeNames ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var conn = _dbFactory.CreateConnection();
        var scopeTable = $"temp.CoTagScope_{Guid.NewGuid():N}";
        var excTable = distinctExclude.Count > 500 ? $"temp.CoTagExc_{Guid.NewGuid():N}" : null;

        try
        {
            await conn.ExecuteAsync($"CREATE TEMP TABLE {scopeTable.Replace("temp.", "")} (ImageMetaId INTEGER PRIMARY KEY) WITHOUT ROWID;");

            foreach (var chunk in distinctPaths.Chunk(500))
            {
                await conn.ExecuteAsync($@"
                    INSERT OR IGNORE INTO {scopeTable} (ImageMetaId)
                    SELECT Id FROM ImageMeta
                    WHERE FilePath COLLATE NOCASE IN @Paths",
                    new { Paths = chunk });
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

            var sql = $@"
                SELECT t.Name, COUNT(DISTINCT it.ImageMetaId) as Count
                FROM Tag t
                INNER JOIN ImageTag it ON t.Id = it.TagId
                INNER JOIN {scopeTable} scope ON it.ImageMetaId = scope.ImageMetaId";

            var hasExclude = distinctExclude.Count > 0;
            if (hasExclude)
            {
                if (excTable != null)
                    sql += $"\nWHERE t.Name NOT IN (SELECT Name FROM {excTable})";
                else
                    sql += "\nWHERE t.Name NOT IN @ExcludeNames COLLATE NOCASE";
            }

            if (!string.IsNullOrEmpty(nameFilter))
            {
                var prefix = hasExclude ? "AND" : "WHERE";
                sql += $"\n{prefix} t.Name LIKE @NameFilter ESCAPE '\\' COLLATE NOCASE";
            }

            sql += "\nGROUP BY t.Id, t.Name\nORDER BY Count DESC, t.Name COLLATE NOCASE";

            var escapedFilter = !string.IsNullOrEmpty(nameFilter)
                ? SqlPathHelper.EscapeLikePattern(nameFilter.Trim())
                : null;

            var results = await conn.QueryAsync<TagCount>(sql, new
            {
                ExcludeNames = distinctExclude,
                NameFilter = escapedFilter != null ? $"%{escapedFilter}%" : null
            });
            return results.ToList();
        }
        finally
        {
            try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {scopeTable};"); } catch { }
            if (excTable != null)
                try { await conn.ExecuteAsync($"DROP TABLE IF EXISTS {excTable};"); } catch { }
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

                INSERT INTO CoTagSearchScope (ImageMetaId)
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

            return new CoTagQuerySession(connection, excludeNames);
        }
        catch
        {
            await DropCoTagSearchScopeAsync(connection).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class CoTagQuerySession : ICoTagQuerySession
    {
        private readonly SqliteConnection _connection;
        private readonly IReadOnlyCollection<string> _excludeNames;
        private bool _disposed;

        public CoTagQuerySession(
            SqliteConnection connection,
            IReadOnlyCollection<string>? excludeNames)
        {
            _connection = connection;
            _excludeNames = excludeNames?.ToArray() ?? Array.Empty<string>();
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
            var sql = """
                SELECT t.Name, COUNT(*) AS Count
                FROM Tag t
                CROSS JOIN ImageTag it INDEXED BY idx_imagetag_tag
                CROSS JOIN CoTagSearchScope scope
                WHERE t.Name LIKE @ContainsPattern ESCAPE '\' COLLATE NOCASE
                  AND it.TagId = t.Id
                  AND scope.ImageMetaId = it.ImageMetaId
                """;

            if (_excludeNames.Count > 0)
                sql += "\n  AND t.Name NOT IN @ExcludeNames COLLATE NOCASE";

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
                    ExcludeNames = _excludeNames,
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

}