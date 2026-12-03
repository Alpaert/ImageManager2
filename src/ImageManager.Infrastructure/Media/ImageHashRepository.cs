using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Media;

public sealed class ImageHashRepository : IImageHashRepository
{
    private readonly IDbContextFactory _dbFactory;
    private readonly IHashDataVersionTracker? _versionTracker;

    public ImageHashRepository(IDbContextFactory dbFactory, IHashDataVersionTracker? versionTracker = null)
    {
        _dbFactory = dbFactory;
        _versionTracker = versionTracker;
    }

    public async Task<List<ImageMeta>> GetHashMetadataByPathsAsync(IReadOnlyCollection<string> filePaths)
    {
        if (filePaths.Count == 0) return [];

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return [];

        using var conn = _dbFactory.CreateConnection();
        var result = new List<ImageMeta>();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            var rows = await conn.QueryAsync<ImageMeta>(@"
                SELECT Id, SourceRevision, FilePath, FileHash, PerceptualHash, Width, Height,
                       FileSize, LastWriteTicks, FolderId, HashStatus
                FROM ImageMeta
                WHERE FilePath COLLATE NOCASE IN @Paths", new { Paths = chunk });
            result.AddRange(rows);
        }
        return result;
    }


    public async Task<Dictionary<string, string>> GetPerceptualHashesByPathsAsync(List<string> filePaths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (filePaths == null || filePaths.Count == 0) return result;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return result;

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            var rows = await conn.QueryAsync<(string FilePath, string PerceptualHash)>(@"
                SELECT FilePath, PerceptualHash FROM ImageMeta
                WHERE FilePath COLLATE NOCASE IN @Paths
                  AND HashStatus = 1",
                new { Paths = chunk });

            foreach (var (path, hash) in rows)
                if (!string.IsNullOrEmpty(hash))
                    result[path] = hash;
        }
        return result;
    }


    public async Task<Dictionary<string, string>> GetFileHashesByPathsAsync(List<string> filePaths)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (filePaths == null || filePaths.Count == 0) return result;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return result;

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            var rows = await conn.QueryAsync<(string FilePath, string FileHash)>(@"
                SELECT FilePath, FileHash FROM ImageMeta WHERE FilePath COLLATE NOCASE IN @Paths AND FileHash IS NOT NULL",
                new { Paths = chunk });
            foreach (var (path, hash) in rows)
            {
                if (!string.IsNullOrEmpty(hash))
                    result[path] = hash;
            }
        }
        return result;
    }

    public async Task<HashSet<string>> GetHashedPathsAsync(List<string> filePaths)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (filePaths == null || filePaths.Count == 0) return result;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return result;

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            var rows = await conn.QueryAsync<string>(@"
                SELECT FilePath FROM ImageMeta
                WHERE FilePath COLLATE NOCASE IN @Paths
                  AND HashStatus = 1
                  AND PerceptualHash IS NOT NULL
                  AND length(PerceptualHash) = 642",
                new { Paths = chunk });
            foreach (var path in rows)
                result.Add(path);
        }
        return result;
    }

    public async Task ResetHashStatusAsync()
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync("UPDATE ImageMeta SET HashStatus = 0");
        _versionTracker?.IncrementVersion();
    }

    public Task<List<string>> ResetFailedHashStatusByFolderAsync(string folderPath, bool recursive = true)
    {
        return Task.Run(async () =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction();
            var (predicate, paramObj) = SqlPathHelper.CreateFolderPredicate("FilePath", folderPath, recursive);
            var paths = (await conn.QueryAsync<string>($@"
                SELECT FilePath FROM ImageMeta
                WHERE HashStatus = -1
                  AND {predicate}",
                paramObj, txn).ConfigureAwait(false)).ToList();

            if (paths.Count > 0)
            {
                var now = DateTime.UtcNow;
                foreach (var chunk in paths.Chunk(500))
                {
                    await conn.ExecuteAsync(@"
                        UPDATE ImageMeta
                        SET HashStatus = 0,
                            FileHash = NULL,
                            PerceptualHash = NULL,
                            UpdatedAt = @Now
                        WHERE HashStatus = -1
                          AND FilePath COLLATE NOCASE IN @Paths",
                        new { Paths = chunk, Now = now }, txn).ConfigureAwait(false);
                }
            }

            txn.Commit();
            if (paths.Count > 0)
                _versionTracker?.IncrementVersion();
            return paths;
        });
    }

    public async Task<ImageMeta?> GetByFileHashAsync(string fileHash)
    {
        if (string.IsNullOrEmpty(fileHash)) return null;
        using var conn = _dbFactory.CreateConnection();
        var meta = await conn.QueryFirstOrDefaultAsync<ImageMeta>(@"
            SELECT * FROM ImageMeta WHERE FileHash = @Hash LIMIT 1",
            new { Hash = fileHash });
        if (meta != null)
            meta.Tags = await ImageMetaReadRepository.GetTagsForMetaAsync(conn, meta.Id);
        return meta;
    }

    public async Task<ImageHashUpdateBatchResult> UpdateHashBatchAsync(IReadOnlyList<ImageHashUpdateItem> items)
    {
        if (items.Count == 0)
            return new ImageHashUpdateBatchResult(0, 0, Array.Empty<long>());

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var conn = _dbFactory.CreateConnection();
                using var txn = conn.BeginTransaction();
                var now = DateTime.UtcNow;

                int updatedCount = 0;
                var staleIds = new List<long>();

                foreach (var item in items)
                {
                    int affected = await conn.ExecuteAsync(@"
                        UPDATE ImageMeta SET
                            FileHash = COALESCE(@FileHash, FileHash),
                            PerceptualHash = @PerceptualHash,
                            Width = COALESCE(@Width, Width),
                            Height = COALESCE(@Height, Height),
                            HashStatus = @HashStatus,
                            UpdatedAt = @Now
                        WHERE Id = @Id
                          AND FilePath = @ExpectedPath COLLATE NOCASE
                          AND LastWriteTicks = @ExpectedLastWriteTicks
                          AND FileSize = @ExpectedFileSize
                          AND SourceRevision = @ExpectedSourceRevision",
                        new
                        {
                            Id = item.Id,
                            ExpectedPath = item.ExpectedPath,
                            ExpectedLastWriteTicks = item.ExpectedLastWriteTicks,
                            ExpectedFileSize = item.ExpectedFileSize,
                            ExpectedSourceRevision = item.ExpectedSourceRevision,
                            FileHash = item.FileHash,
                            PerceptualHash = item.PerceptualHash,
                            Width = item.Width,
                            Height = item.Height,
                            HashStatus = item.HashStatus,
                            Now = now
                        }, txn);

                    if (affected > 0)
                    {
                        updatedCount++;
                    }
                    else
                    {
                        staleIds.Add(item.Id);
                    }
                }

                txn.Commit();
                if (updatedCount > 0)
                    _versionTracker?.IncrementVersion();

                return new ImageHashUpdateBatchResult(updatedCount, staleIds.Count, staleIds);
            }
            catch (SqliteException ex) when (ex.Message.Contains("busy") || ex.Message.Contains("locked"))
            {
                if (attempt >= 3) throw;
                AppLogger.Warn($"UpdateHashBatchAsync locked/busy attempt {attempt}/3: {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(100 * Math.Pow(2, attempt - 1)));
            }
        }
    }

    public async Task<int> RegisterNewFilesBatchAsync(IReadOnlyList<ImageMeta> newFiles)
    {
        if (newFiles.Count == 0) return 0;

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var conn = _dbFactory.CreateConnection();
                using var txn = conn.BeginTransaction();
                var managedFolders = newFiles.Any(m => m.FolderId is null)
                    ? await ManagedFolderResolver.LoadFoldersAsync(conn, txn)
                    : null;
                var now = DateTime.UtcNow;
                int registered = 0;

                foreach (var meta in newFiles)
                {
                    // Check file still exists on disk before registering
                    if (!File.Exists(meta.FilePath))
                        continue;

                    // Ensure record doesn't already exist under this path
                    var exists = await conn.ExecuteScalarAsync<int>(
                        "SELECT COUNT(1) FROM ImageMeta WHERE FilePath = @FilePath COLLATE NOCASE",
                        new { FilePath = meta.FilePath }, txn);

                    if (exists == 0)
                    {
                        if (meta.FolderId is null && managedFolders != null)
                            meta.FolderId = ManagedFolderResolver.Resolve(meta.FilePath, managedFolders);
                        meta.CreatedAt = now;
                        meta.UpdatedAt = now;
                        meta.Id = await conn.ExecuteScalarAsync<long>(@"
                            INSERT INTO ImageMeta (FilePath, FileHash, PerceptualHash, Width, Height,
                                FileSize, LastWriteTicks, FolderId, CreatedAt, UpdatedAt, HashStatus)
                            VALUES (@FilePath, @FileHash, @PerceptualHash, @Width, @Height,
                                @FileSize, @LastWriteTicks, @FolderId, @CreatedAt, @UpdatedAt, @HashStatus);
                            SELECT last_insert_rowid();", meta, txn);
                        registered++;
                    }
                }

                txn.Commit();
                if (registered > 0)
                    _versionTracker?.IncrementVersion();

                return registered;
            }
            catch (SqliteException ex) when (ex.Message.Contains("busy") || ex.Message.Contains("locked"))
            {
                if (attempt >= 3) throw;
                AppLogger.Warn($"RegisterNewFilesBatchAsync locked/busy attempt {attempt}/3: {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(100 * Math.Pow(2, attempt - 1)));
            }
        }
    }

}