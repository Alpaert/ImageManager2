using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Catalog;

public sealed class ImageMetaReadRepository : IImageMetaReadRepository
{
    private readonly IDbContextFactory _dbFactory;

    public ImageMetaReadRepository(IDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public Task<Dictionary<string, int?>> GetPersonalRatingsByPathsAsync(
        IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            var result = filePaths.Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(path => path, _ => (int?)null, StringComparer.OrdinalIgnoreCase);
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = _dbFactory.CreateConnection();
            foreach (var batch in result.Keys.ToArray().Chunk(400))
            {
                var rows = await connection.QueryAsync<(string FilePath, int? PersonalRating)>(
                    new CommandDefinition("SELECT FilePath, PersonalRating FROM ImageMeta WHERE FilePath COLLATE NOCASE IN @Paths",
                        new { Paths = batch }, cancellationToken: cancellationToken));
                foreach (var row in rows) result[row.FilePath] = row.PersonalRating;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }, cancellationToken);

    public async Task<ImageMeta?> GetByIdAsync(long id)
    {
        using var conn = _dbFactory.CreateConnection();
        var meta = await conn.QuerySingleOrDefaultAsync<ImageMeta>(
            "SELECT * FROM ImageMeta WHERE Id = @Id", new { Id = id });
        if (meta != null)
            meta.Tags = await GetTagsForMetaAsync(conn, meta.Id);
        return meta;
    }

    public async Task<ImageMeta?> GetByPathAsync(string filePath)
    {
        using var conn = _dbFactory.CreateConnection();
        var meta = await conn.QuerySingleOrDefaultAsync<ImageMeta>(
            "SELECT * FROM ImageMeta WHERE FilePath = @FilePath COLLATE NOCASE",
            new { FilePath = filePath });
        if (meta != null)
            meta.Tags = await GetTagsForMetaAsync(conn, meta.Id);
        return meta;
    }

    public Task<ImageMeta?> GetByPathAsync(string filePath, CancellationToken cancellationToken)
        => Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Preview reads must not inherit the 30-second writer busy timeout.
            using var conn = _dbFactory.CreateConnection(commandTimeout: 2);
            var meta = await conn.QuerySingleOrDefaultAsync<ImageMeta>(new CommandDefinition(
                "SELECT * FROM ImageMeta WHERE FilePath = @FilePath COLLATE NOCASE",
                new { FilePath = filePath }, commandTimeout: 2, cancellationToken: cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (meta != null)
                meta.Tags = (await conn.QueryAsync<TagCount>(new CommandDefinition(
                    "SELECT t.Name, 0 as Count FROM Tag t INNER JOIN ImageTag it ON t.Id = it.TagId " +
                    "WHERE it.ImageMetaId = @MetaId ORDER BY t.Name", new { MetaId = meta.Id },
                    commandTimeout: 2, cancellationToken: cancellationToken))).ToList();
            cancellationToken.ThrowIfCancellationRequested();
            return meta;
        }, cancellationToken);

    public async Task<List<ImageMeta>> GetByFolderAsync(string folderPath, bool recursive = true)
    {
        using var conn = _dbFactory.CreateConnection();
        var (predicate, paramObj) = SqlPathHelper.CreateFolderPredicate("FilePath", folderPath, recursive);
        var metas = (await conn.QueryAsync<ImageMeta>(
            $"SELECT * FROM ImageMeta WHERE {predicate}",
            paramObj)).ToList();

        if (metas.Count == 0) return metas;

        var metaIds = metas.Select(m => m.Id).ToList();
        var allTags = await GetTagMapAsync(conn, metaIds);
        foreach (var meta in metas)
        {
            if (allTags.TryGetValue(meta.Id, out var tags))
                meta.Tags = tags;
            else
                meta.Tags = new List<TagCount>();
        }

        return metas;
    }

    public Task<IReadOnlyList<ImageSortMetadata>> GetSortMetadataByFolderAsync(
        string folderPath,
        bool recursive,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folderPath);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run<IReadOnlyList<ImageSortMetadata>>(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalized = PathHelper.NormalizeFolderPath(folderPath);
            var relativePath = "substr(FilePath, length(@Prefix) + 1)";
            var directFilesPredicate = recursive
                ? string.Empty
                : $" AND instr({relativePath}, @DirectorySeparator) = 0"
                    + $" AND instr({relativePath}, @AlternateDirectorySeparator) = 0";

            using var conn = _dbFactory.CreateConnection();
            var command = new CommandDefinition($@"
                SELECT FilePath, FileSize, LastWriteTicks, Width, Height, PersonalRating
                FROM ImageMeta
                WHERE substr(FilePath, 1, length(@Prefix)) COLLATE NOCASE = @Prefix
                  {directFilesPredicate}",
                new
                {
                    Prefix = normalized,
                    DirectorySeparator = Path.DirectorySeparatorChar.ToString(),
                    AlternateDirectorySeparator = Path.AltDirectorySeparatorChar.ToString()
                },
                cancellationToken: cancellationToken);

            var rows = await conn.QueryAsync<ImageSortMetadata>(command).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return rows.AsList();
        }, CancellationToken.None);
    }

    public Task<IReadOnlyList<ImageSortMetadata>> GetSortMetadataByPathsAsync(
        IReadOnlyCollection<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        cancellationToken.ThrowIfCancellationRequested();
        if (filePaths.Count == 0)
            return Task.FromResult<IReadOnlyList<ImageSortMetadata>>([]);

        var pathSnapshot = filePaths is string[] array ? array : filePaths.ToArray();
        return Task.Run<IReadOnlyList<ImageSortMetadata>>(async () =>
        {
            var distinctPaths = pathSnapshot
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctPaths.Count == 0)
                return [];

            using var conn = _dbFactory.CreateConnection();
            var result = new List<ImageSortMetadata>();
            foreach (var chunk in distinctPaths.Chunk(500))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var command = new CommandDefinition(@"
                    SELECT FilePath, FileSize, LastWriteTicks, Width, Height, PersonalRating
                    FROM ImageMeta
                    WHERE FilePath COLLATE NOCASE IN @Paths",
                    new { Paths = chunk },
                    cancellationToken: cancellationToken);
                var rows = await conn.QueryAsync<ImageSortMetadata>(command).ConfigureAwait(false);
                result.AddRange(rows);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }, CancellationToken.None);
    }

    public Task<IReadOnlyList<string>> GetFilePathsByFolderIdAsync(long folderId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run<IReadOnlyList<string>>(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var conn = _dbFactory.CreateConnection();
            var command = new CommandDefinition(
                "SELECT FilePath FROM ImageMeta WHERE FolderId = @FolderId",
                new { FolderId = folderId }, cancellationToken: cancellationToken);
            var paths = await conn.QueryAsync<string>(command).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return paths.AsList();
        }, CancellationToken.None);
    }

    public async Task<List<ImageMeta>> GetByFolderIdAsync(long folderId)
    {
        using var conn = _dbFactory.CreateConnection();
        var metas = (await conn.QueryAsync<ImageMeta>(
            "SELECT * FROM ImageMeta WHERE FolderId = @FolderId",
            new { FolderId = folderId })).ToList();

        var metaIds = metas.Select(m => m.Id).ToList();
        var allTags = await GetTagMapAsync(conn, metaIds);
        foreach (var meta in metas)
        {
            if (allTags.TryGetValue(meta.Id, out var tags))
                meta.Tags = tags;
            else
                meta.Tags = new List<TagCount>();
        }

        return metas;
    }


    public async Task<int> CountByFolderIdAsync(long folderId)
    {
        using var conn = _dbFactory.CreateConnection();
        return await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM ImageMeta WHERE FolderId = @FolderId",
            new { FolderId = folderId });
    }


    public async Task<List<ImageMeta>> GetAllAsync()
    {
        using var conn = _dbFactory.CreateConnection();
        var metas = (await conn.QueryAsync<ImageMeta>("SELECT * FROM ImageMeta")).ToList();

        // Load tags for all metas (could be optimized but fine for typical usage)
        var allTags = await GetTagMapAsync(conn);
        foreach (var meta in metas)
        {
            if (allTags.TryGetValue(meta.Id, out var tags))
                meta.Tags = tags;
            else
                meta.Tags = new List<TagCount>();
        }

        return metas;
    }


    public async Task<Dictionary<string, (int Width, int Height)>> GetDimensionsByPathsAsync(List<string> filePaths)
    {
        var result = new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
        if (filePaths == null || filePaths.Count == 0) return result;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return result;

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            var rows = await conn.QueryAsync<(string FilePath, int Width, int Height)>(@"
                SELECT FilePath, Width, Height FROM ImageMeta
                WHERE FilePath COLLATE NOCASE IN @Paths AND Width > 0 AND Height > 0",
                new { Paths = chunk });
            foreach (var (path, w, h) in rows)
                result[path] = (w, h);
        }
        return result;
    }


    public async Task<Dictionary<string, int>> GetSystemRatingsByPathsAsync(List<string> filePaths)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (filePaths == null || filePaths.Count == 0) return result;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return result;

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            var rows = await conn.QueryAsync<(string FilePath, int SystemRating)>(@"
                SELECT im.FilePath,
                    CASE
                        WHEN im.SystemRating BETWEEN 0 AND 3 THEN im.SystemRating
                        WHEN EXISTS (
                            SELECT 1 FROM ImageTag it INNER JOIN Tag t ON t.Id = it.TagId
                            WHERE it.ImageMetaId = im.Id AND t.Name COLLATE NOCASE IN ('general', '全年龄')
                        ) THEN 0
                        WHEN EXISTS (
                            SELECT 1 FROM ImageTag it INNER JOIN Tag t ON t.Id = it.TagId
                            WHERE it.ImageMetaId = im.Id AND t.Name COLLATE NOCASE IN ('sensitive', '敏感')
                        ) THEN 1
                        WHEN EXISTS (
                            SELECT 1 FROM ImageTag it INNER JOIN Tag t ON t.Id = it.TagId
                            WHERE it.ImageMetaId = im.Id AND t.Name COLLATE NOCASE IN ('questionable', '大尺度')
                        ) THEN 2
                        WHEN EXISTS (
                            SELECT 1 FROM ImageTag it INNER JOIN Tag t ON t.Id = it.TagId
                            WHERE it.ImageMetaId = im.Id AND t.Name COLLATE NOCASE IN ('explicit', 'r18', 'r-18')
                        ) THEN 3
                        ELSE -1
                    END AS SystemRating
                FROM ImageMeta im WHERE im.FilePath COLLATE NOCASE IN @Paths",
                new { Paths = chunk });
            foreach (var (path, rating) in rows)
                result[path] = rating;
        }
        return result;
    }


    public async Task<Dictionary<string, (long Id, int Status)>> GetStatusMapByPathsAsync(List<string> filePaths,
        CancellationToken cancellationToken = default, Action<int>? progress = null)
    {
        var result = new Dictionary<string, (long, int)>(StringComparer.OrdinalIgnoreCase);
        cancellationToken.ThrowIfCancellationRequested();
        if (filePaths == null || filePaths.Count == 0) return result;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return result;

        using var conn = _dbFactory.CreateConnection();
        var completed = 0;
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<(long Id, string FilePath, int Status)>(new CommandDefinition(
                "SELECT Id, FilePath, AutoTagStatus AS Status FROM ImageMeta WHERE FilePath COLLATE NOCASE IN @Paths",
                new { Paths = chunk }, cancellationToken: cancellationToken));
            foreach (var row in rows)
                result[row.FilePath] = (row.Id, row.Status);
            completed += chunk.Length;
            progress?.Invoke(completed);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }


    public async Task<List<ImageMeta>> GetAllUnlinkedAsync()
    {
        using var conn = _dbFactory.CreateConnection();
        return (await conn.QueryAsync<ImageMeta>(
            "SELECT * FROM ImageMeta WHERE FolderId IS NULL OR FolderId = 0")).ToList();
    }


    public Task<Dictionary<string, long>> GetIdsByPathsAsync(List<string> filePaths)
    {
        if (filePaths == null || filePaths.Count == 0)
            return Task.FromResult(new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase));

        var pathSnapshot = filePaths.ToArray();
        return Task.Run(async () =>
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var distinctPaths = pathSnapshot
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctPaths.Count == 0) return result;

            using var conn = _dbFactory.CreateConnection();
            foreach (var chunk in distinctPaths.Chunk(500))
            {
                var rows = await conn.QueryAsync<(string FilePath, long Id)>(
                    "SELECT FilePath, Id FROM ImageMeta WHERE FilePath COLLATE NOCASE IN @Paths",
                    new { Paths = chunk }).ConfigureAwait(false);
                foreach (var (path, id) in rows)
                    result[path] = id;
            }
            return result;
        });
    }


    internal static async Task<List<TagCount>> GetTagsForMetaAsync(SqliteConnection conn, long metaId)
    {
        var tags = await conn.QueryAsync<TagCount>(@"
            SELECT t.Name, 0 as Count
            FROM Tag t
            INNER JOIN ImageTag it ON t.Id = it.TagId
            WHERE it.ImageMetaId = @MetaId
            ORDER BY t.Name", new { MetaId = metaId });
        return tags.ToList();
    }

    internal static async Task<Dictionary<long, List<TagCount>>> GetTagMapAsync(SqliteConnection conn, List<long>? imageIds = null)
    {
        var map = new Dictionary<long, List<TagCount>>();
        if (imageIds != null)
        {
            if (imageIds.Count == 0)
                return map;

            var distinctIds = imageIds.Distinct().ToList();
            foreach (var chunk in distinctIds.Chunk(500))
            {
                var rows = await conn.QueryAsync<(long ImageMetaId, string Name)>(@"
                    SELECT it.ImageMetaId, t.Name
                    FROM Tag t INNER JOIN ImageTag it ON t.Id = it.TagId
                    WHERE it.ImageMetaId IN @Ids ORDER BY t.Name",
                    new { Ids = chunk });

                foreach (var (metaId, name) in rows)
                {
                    if (!map.TryGetValue(metaId, out var list))
                    {
                        list = new List<TagCount>();
                        map[metaId] = list;
                    }
                    list.Add(new TagCount { Name = name });
                }
            }
            return map;
        }

        // imageIds == null: query all tags for full database
        var allRows = await conn.QueryAsync<(long ImageMetaId, string Name)>(@"
            SELECT it.ImageMetaId, t.Name
            FROM Tag t INNER JOIN ImageTag it ON t.Id = it.TagId
            ORDER BY t.Name");

        foreach (var (metaId, name) in allRows)
        {
            if (!map.TryGetValue(metaId, out var list))
            {
                list = new List<TagCount>();
                map[metaId] = list;
            }
            list.Add(new TagCount { Name = name });
        }
        return map;
    }

}