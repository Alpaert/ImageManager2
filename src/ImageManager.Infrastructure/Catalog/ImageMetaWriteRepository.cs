using Dapper;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Catalog;

public sealed class ImageMetaWriteRepository : IImageMetaWriteRepository
{
    private readonly IDbContextFactory _dbFactory;
    private readonly IHashDataVersionTracker? _versionTracker;
    private readonly ITagBitmapCache? _tagBitmapCache;

    public ImageMetaWriteRepository(
        IDbContextFactory dbFactory,
        IHashDataVersionTracker? versionTracker = null,
        ITagBitmapCache? tagBitmapCache = null)
    {
        _dbFactory = dbFactory;
        _versionTracker = versionTracker;
        _tagBitmapCache = tagBitmapCache;
    }

    public async Task<int> PublishAutoTagResultsAsync(IReadOnlyList<AutoTagPublication> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0) return 0;
        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, cancellationToken);
        using var connection = _dbFactory.CreateConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var published = 0;
        HashSet<long>? affectedTagIds = _tagBitmapCache is not null ? new HashSet<long>() : null;
        var hasConfirmedTranslations = false;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.SystemRating is < 0 or > 3)
                throw new ArgumentOutOfRangeException(nameof(items), "System rating must be between 0 and 3.");
            // The guarded write and all tag mutations share a write transaction: relink cannot
            // change the source between validation and publication, including same-path relink.
            var matched = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE ImageMeta SET SystemRating=COALESCE(@SystemRating,SystemRating),
                    AutoTagStatus=COALESCE(@AutoTagStatus,AutoTagStatus), UpdatedAt=@Now
                WHERE Id=@ImageMetaId AND SourceRevision=@SourceRevision
                """, new { item.SystemRating, item.AutoTagStatus, item.ImageMetaId,
                    item.SourceRevision, Now = DateTime.UtcNow }, transaction, cancellationToken: cancellationToken));
            if (matched == 0) continue;

            foreach (var tagName in item.TagNames.Where(name => !string.IsNullOrWhiteSpace(name))
                         .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var tagId = await GetPublicationTagIdAsync(connection, transaction, tagName, cancellationToken);
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT OR IGNORE INTO ImageTag(ImageMetaId,TagId,Source)
                    VALUES(@ImageMetaId,@tagId,'AutoTag')
                    """, new { item.ImageMetaId, tagId }, transaction, cancellationToken: cancellationToken));
                affectedTagIds?.Add(tagId);
            }

            foreach (var translation in item.ConfirmedTranslations ?? [])
            {
                if (string.IsNullOrWhiteSpace(translation.TagName)) continue;
                hasConfirmedTranslations = true;
                var tagId = await GetPublicationTagIdAsync(connection, transaction, translation.TagName.Trim(), cancellationToken);
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE ImageTag SET Source='AutoTagConfirmed' WHERE ImageMetaId=@ImageMetaId AND TagId=@tagId;
                    INSERT OR IGNORE INTO ImageTag(ImageMetaId,TagId,Source) VALUES(@ImageMetaId,@tagId,'AutoTagConfirmed');
                    DELETE FROM ImageTag WHERE ImageMetaId=@ImageMetaId AND Source='AutoTag' AND TagId<>@tagId
                        AND TagId IN (SELECT Id FROM Tag WHERE Name=@EnglishName COLLATE NOCASE);
                    """, new { item.ImageMetaId, tagId, EnglishName = translation.EnglishName.Trim() },
                    transaction, cancellationToken: cancellationToken));
                affectedTagIds?.Add(tagId);
            }
            published++;
        }
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        if (published > 0 && _tagBitmapCache is not null)
        {
            if (hasConfirmedTranslations)
                _tagBitmapCache.InvalidateAll();
            else if (affectedTagIds is { Count: > 0 })
                _tagBitmapCache.InvalidateTagIds(affectedTagIds);
        }
        return published;
    }

    private static async Task<long> GetPublicationTagIdAsync(SqliteConnection connection,
        SqliteTransaction transaction, string name, CancellationToken cancellationToken)
        => await connection.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT OR IGNORE INTO Tag(Name) VALUES(@name);
            SELECT Id FROM Tag WHERE Name=@name;
            """, new { name }, transaction, cancellationToken: cancellationToken));

    public Task SetPersonalRatingAsync(string filePath, int? rating, CancellationToken cancellationToken = default)
        => WritePersonalRatingsAsync(new[] { filePath }, rating, onlyUnrated: false, cancellationToken);

    public Task SetUnratedPersonalRatingsAsync(IReadOnlyCollection<string> filePaths, int rating,
        CancellationToken cancellationToken = default)
        => WritePersonalRatingsAsync(filePaths, rating, onlyUnrated: true, cancellationToken);

    private Task WritePersonalRatingsAsync(IReadOnlyCollection<string> filePaths, int? rating,
        bool onlyUnrated, CancellationToken cancellationToken)
        => Task.Run(async () =>
        {
            if (rating is < 1 or > 5 || (onlyUnrated && rating is null))
                throw new ArgumentOutOfRangeException(nameof(rating), "评分应为 1～5 分。");
            var paths = filePaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (paths.Length == 0) throw new ArgumentException("请选择要评分的媒体。", nameof(filePaths));
            using var connection = _dbFactory.CreateConnection();
            // BeginTransaction acquires the SQLite write reservation before checking the batch.
            using var transaction = connection.BeginTransaction(deferred: false);
            var managedFolders = await ManagedFolderResolver.LoadFoldersAsync(connection, transaction, cancellationToken);
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = new FileInfo(path);
                if (!file.Exists || FileTypeConstants.GetFileType(path) is null)
                    throw new FileNotFoundException("评分目标已失效，请重新选择媒体。", path);
                var resolvedFolderId = ManagedFolderResolver.Resolve(path, managedFolders);
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ImageMeta (FilePath, FileSize, LastWriteTicks, FolderId)
                    SELECT @Path, @Size, @Ticks, @FolderId
                    WHERE NOT EXISTS (SELECT 1 FROM ImageMeta WHERE FilePath = @Path COLLATE NOCASE)
                    """, new { Path = path, Size = file.Length, Ticks = file.LastWriteTimeUtc.Ticks,
                        FolderId = resolvedFolderId }, transaction, cancellationToken: cancellationToken));
                var count = await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE ImageMeta SET PersonalRating = @Rating, UpdatedAt = @UpdatedAt
                    WHERE FilePath = @Path COLLATE NOCASE AND (@OnlyUnrated = 0 OR PersonalRating IS NULL)
                    """, new { Path = path, Rating = rating, OnlyUnrated = onlyUnrated ? 1 : 0,
                        UpdatedAt = DateTime.UtcNow }, transaction, cancellationToken: cancellationToken));
                if (count != 1)
                    throw new InvalidOperationException("所选媒体已有评分或记录已失效，本次批量评分未保存。请重新选择。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }, cancellationToken);

    public async Task SetFolderIdAsync(string filePath, long folderId)
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE ImageMeta SET FolderId = @FolderId WHERE FilePath = @FilePath COLLATE NOCASE",
            new { FolderId = folderId, FilePath = filePath });
    }

    public Task<int> UnlinkFolderIdAsync(long folderId) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        return await conn.ExecuteAsync(
            "UPDATE ImageMeta SET FolderId = 0 WHERE FolderId = @FolderId",
            new { FolderId = folderId }).ConfigureAwait(false);
    });

    public async Task<int> UnlinkOrphanFolderIdsAsync()
    {
        using var conn = _dbFactory.CreateConnection();
        return await conn.ExecuteAsync(@"
            UPDATE ImageMeta
            SET FolderId = 0
            WHERE FolderId IS NOT NULL
              AND FolderId != 0
              AND NOT EXISTS (
                  SELECT 1 FROM Folder f WHERE f.Id = ImageMeta.FolderId
              )");
    }


    public async Task<long> UpsertAsync(ImageMeta meta)
    {
        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();

        var existing = await conn.QuerySingleOrDefaultAsync<(long Id, long? FolderId, long? ExistingFolderId)>(@"
            SELECT im.Id, im.FolderId, f.Id AS ExistingFolderId
            FROM ImageMeta im
            LEFT JOIN Folder f ON f.Id = im.FolderId
            WHERE im.FilePath = @FilePath COLLATE NOCASE",
            new { meta.FilePath }, txn);

        if (existing != default)
        {
            if (meta.Id > 0 && meta.Id != existing.Id) return meta.Id;
            meta.Id = existing.Id;
            meta.UpdatedAt = DateTime.UtcNow;
            // Preserve existing non-null FolderId (for subfolder files in "全展示" mode)
            if (existing.FolderId.HasValue && existing.FolderId.Value != 0 && existing.ExistingFolderId.HasValue)
                meta.FolderId = existing.FolderId.Value;
            else if (meta.FolderId is null)
                meta.FolderId = ManagedFolderResolver.Resolve(
                    meta.FilePath, await ManagedFolderResolver.LoadFoldersAsync(conn, txn));
            await conn.ExecuteAsync(@"
                UPDATE ImageMeta SET
                    FileHash = @FileHash, PerceptualHash = @PerceptualHash,
                    Width = @Width, Height = @Height,
                    FileSize = @FileSize, LastWriteTicks = @LastWriteTicks,
                    FolderId = @FolderId, UpdatedAt = @UpdatedAt, HashStatus = @HashStatus
                WHERE Id = @Id AND SourceRevision = @SourceRevision", meta, txn);
        }
        else if (meta.Id > 0 && await conn.QuerySingleOrDefaultAsync<(long Id, string FilePath, long? FolderId, long LastWriteTicks, long FileSize, DateTime? UpdatedAt)>(
            "SELECT Id, FilePath, FolderId, LastWriteTicks, FileSize, UpdatedAt FROM ImageMeta WHERE Id = @Id", new { meta.Id }, txn) is var byId && byId != default)
        {
            // Record was concurrently moved/renamed (its FilePath in DB is now byId.FilePath)
            meta.Id = byId.Id;
            bool isStale = (byId.LastWriteTicks > meta.LastWriteTicks)
                || (byId.LastWriteTicks == meta.LastWriteTicks && byId.FileSize != meta.FileSize && byId.FileSize > 0);

            if (!isStale)
            {
                meta.UpdatedAt = DateTime.UtcNow;
                if (byId.FolderId.HasValue)
                    meta.FolderId = byId.FolderId.Value;
                await conn.ExecuteAsync(@"
                    UPDATE ImageMeta SET
                        FileHash = @FileHash, PerceptualHash = @PerceptualHash,
                        Width = @Width, Height = @Height,
                        FileSize = @FileSize, LastWriteTicks = @LastWriteTicks,
                        FolderId = @FolderId, UpdatedAt = @UpdatedAt, HashStatus = @HashStatus
                    WHERE Id = @Id AND SourceRevision = @SourceRevision", meta, txn);
            }
        }
        else
        {
            // A completed scan of a deleted identity must never recreate it.
            if (meta.Id > 0 || meta.SourceRevision != 0) return meta.Id;
            if (meta.FolderId is null)
                meta.FolderId = ManagedFolderResolver.Resolve(
                    meta.FilePath, await ManagedFolderResolver.LoadFoldersAsync(conn, txn));
            meta.CreatedAt = DateTime.UtcNow;
            meta.UpdatedAt = DateTime.UtcNow;
            meta.Id = await conn.ExecuteScalarAsync<long>(@"
                INSERT INTO ImageMeta (FilePath, FileHash, PerceptualHash, Width, Height,
                    FileSize, LastWriteTicks, FolderId, CreatedAt, UpdatedAt, HashStatus)
                VALUES (@FilePath, @FileHash, @PerceptualHash, @Width, @Height,
                    @FileSize, @LastWriteTicks, @FolderId, @CreatedAt, @UpdatedAt, @HashStatus);
                SELECT last_insert_rowid();", meta, txn);
        }

        txn.Commit();
        _versionTracker?.IncrementVersion();
        return meta.Id;
    }

    public async Task BulkUpsertAsync(List<ImageMeta> metas)
    {
        if (metas.Count == 0) return;

        // Keep background batches bounded, including the final drain of a hash job.
        if (metas.Count > 100)
        {
            foreach (var batch in metas.Chunk(100))
                await BulkUpsertAsync(batch.ToList());
            return;
        }

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var conn = _dbFactory.CreateConnection();
                using var txn = conn.BeginTransaction();

                // Single query to find existing paths. Preserve FolderId only if it still points at a Folder row.
                var paths = metas.Select(m => m.FilePath).Distinct().ToList();
                var existing = await conn.QueryAsync<(string FilePath, long Id, long? FolderId, long? ExistingFolderId)>(@"
                    SELECT im.FilePath, im.Id, im.FolderId, f.Id AS ExistingFolderId
                    FROM ImageMeta im
                    LEFT JOIN Folder f ON f.Id = im.FolderId
                    WHERE im.FilePath COLLATE NOCASE IN @Paths",
                    new { Paths = paths }, txn);

                var existingMap = new Dictionary<string, (long Id, long? FolderId, bool FolderExists)>(StringComparer.OrdinalIgnoreCase);
                foreach (var (fp, id, folderId, existingFolderId) in existing)
                    existingMap[fp] = (id, folderId, existingFolderId.HasValue);

                var unmatchedMetasWithId = metas
                    .Where(m => !existingMap.ContainsKey(m.FilePath) && m.Id > 0)
                    .Select(m => m.Id)
                    .Distinct()
                    .ToList();

                var existingByIdMap = new Dictionary<long, (string FilePath, long? FolderId, long LastWriteTicks, long FileSize, DateTime? UpdatedAt)>();
                if (unmatchedMetasWithId.Count > 0)
                {
                    var existingById = await conn.QueryAsync<(long Id, string FilePath, long? FolderId, long LastWriteTicks, long FileSize, DateTime? UpdatedAt)>(@"
                        SELECT Id, FilePath, FolderId, LastWriteTicks, FileSize, UpdatedAt FROM ImageMeta WHERE Id IN @Ids",
                        new { Ids = unmatchedMetasWithId }, txn);
                    foreach (var row in existingById)
                        existingByIdMap[row.Id] = (row.FilePath, row.FolderId, row.LastWriteTicks, row.FileSize, row.UpdatedAt);
                }

                var managedFolders = metas.Any(m => m.FolderId is null)
                    ? await ManagedFolderResolver.LoadFoldersAsync(conn, txn)
                    : null;

                var now = DateTime.UtcNow;
                foreach (var meta in metas)
                {
                    if (existingMap.TryGetValue(meta.FilePath, out var existingData))
                    {
                        if (meta.Id > 0 && meta.Id != existingData.Id) continue;
                        meta.Id = existingData.Id;
                        meta.UpdatedAt = now;
                        // Preserve existing non-null FolderId (for subfolder files in "全展示" mode)
                        if (existingData.FolderId.HasValue && existingData.FolderId.Value != 0 && existingData.FolderExists)
                            meta.FolderId = existingData.FolderId.Value;
                        else if (meta.FolderId is null && managedFolders != null)
                            meta.FolderId = ManagedFolderResolver.Resolve(meta.FilePath, managedFolders);
                        await conn.ExecuteAsync(@"
                            UPDATE ImageMeta SET
                                FileHash = @FileHash, PerceptualHash = @PerceptualHash,
                                Width = @Width, Height = @Height,
                                FileSize = @FileSize, LastWriteTicks = @LastWriteTicks,
                                FolderId = @FolderId, UpdatedAt = @UpdatedAt, HashStatus = @HashStatus
                            WHERE Id = @Id AND SourceRevision = @SourceRevision", meta, txn);
                        existingByIdMap[meta.Id] = (meta.FilePath, meta.FolderId, meta.LastWriteTicks, meta.FileSize, now);
                    }
                    else if (meta.Id > 0 && existingByIdMap.TryGetValue(meta.Id, out var byId))
                    {
                        // Concurrently moved/renamed: update existing record by Id, preserving its new FilePath unless incoming data is stale
                        meta.Id = meta.Id;
                        bool isStale = (byId.LastWriteTicks > meta.LastWriteTicks)
                            || (byId.LastWriteTicks == meta.LastWriteTicks && byId.FileSize != meta.FileSize && byId.FileSize > 0);

                        if (!isStale)
                        {
                            meta.UpdatedAt = now;
                            if (byId.FolderId.HasValue)
                                meta.FolderId = byId.FolderId.Value;
                            await conn.ExecuteAsync(@"
                                UPDATE ImageMeta SET
                                    FileHash = @FileHash, PerceptualHash = @PerceptualHash,
                                    Width = @Width, Height = @Height,
                                    FileSize = @FileSize, LastWriteTicks = @LastWriteTicks,
                                    FolderId = @FolderId, UpdatedAt = @UpdatedAt, HashStatus = @HashStatus
                                WHERE Id = @Id AND SourceRevision = @SourceRevision", meta, txn);
                            existingByIdMap[meta.Id] = (byId.FilePath, byId.FolderId, meta.LastWriteTicks, meta.FileSize, now);
                        existingMap[byId.FilePath] = (meta.Id, byId.FolderId, true);
                        }
                    }
                    else
                    {
                        if (meta.Id > 0 || meta.SourceRevision != 0) continue;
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
                        existingMap[meta.FilePath] = (meta.Id, meta.FolderId, meta.FolderId.HasValue);
                        existingByIdMap[meta.Id] = (meta.FilePath, meta.FolderId, meta.LastWriteTicks, meta.FileSize, now);
                    }
                }

                txn.Commit();
                _versionTracker?.IncrementVersion();
                return; // success
            }
            catch (SqliteException ex) when (ex.Message.Contains("busy") || ex.Message.Contains("locked"))
            {
                if (attempt >= 3) throw;
                AppLogger.Warn($"BulkUpsert 失败 ({attempt}/3): {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(100 * Math.Pow(2, attempt - 1)));
            }
        }
    }

    public async Task<int> DeleteAsync(long id)
    {
        using var conn = _dbFactory.CreateConnection();
        var affected = await conn.ExecuteAsync("DELETE FROM ImageMeta WHERE Id = @Id AND NOT EXISTS (SELECT 1 FROM VirtualFolderMember m WHERE m.ImageMetaId=ImageMeta.Id)", new { Id = id });
        if (affected > 0)
        {
            _versionTracker?.IncrementVersion();
            _tagBitmapCache?.InvalidateAll();
        }
        return affected;
    }

    public async Task<int> DeleteByPathAsync(string filePath)
    {
        using var conn = _dbFactory.CreateConnection();
        var affected = await conn.ExecuteAsync(
            "DELETE FROM ImageMeta WHERE FilePath = @FilePath COLLATE NOCASE AND NOT EXISTS (SELECT 1 FROM VirtualFolderMember m WHERE m.ImageMetaId=ImageMeta.Id)",
            new { FilePath = filePath });
        if (affected > 0)
        {
            _versionTracker?.IncrementVersion();
            _tagBitmapCache?.InvalidateAll();
        }
        return affected;
    }

    public async Task<int> DeleteByFolderAsync(string folderPath, bool recursive = true)
    {
        using var conn = _dbFactory.CreateConnection();
        var (predicate, paramObj) = SqlPathHelper.CreateFolderPredicate("FilePath", folderPath, recursive);
        var affected = await conn.ExecuteAsync(
            $"DELETE FROM ImageMeta WHERE ({predicate}) AND NOT EXISTS (SELECT 1 FROM VirtualFolderMember m WHERE m.ImageMetaId=ImageMeta.Id)",
            paramObj);
        if (affected > 0)
        {
            _versionTracker?.IncrementVersion();
            _tagBitmapCache?.InvalidateAll();
        }
        return affected;
    }


    public async Task UpdateDimensionsByPathsAsync(IReadOnlyDictionary<string, (int Width, int Height)> dimensions)
    {
        ArgumentNullException.ThrowIfNull(dimensions);
        var valid = dimensions
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key)
                && entry.Value.Width > 0 && entry.Value.Height > 0)
            .ToArray();
        if (valid.Length == 0) return;

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);
        using var conn = _dbFactory.CreateConnection();
        using var transaction = conn.BeginTransaction();
        foreach (var entry in valid)
        {
            await conn.ExecuteAsync(@"
                UPDATE ImageMeta
                SET Width = @Width, Height = @Height, UpdatedAt = @UpdatedAt
                WHERE FilePath = @FilePath COLLATE NOCASE",
                new
                {
                    FilePath = entry.Key,
                    entry.Value.Width,
                    entry.Value.Height,
                    UpdatedAt = DateTime.UtcNow
                }, transaction);
        }
        transaction.Commit();
    }


    public async Task SetSystemRatingByPathAsync(string filePath, int rating)
    {
        if (rating is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(rating));

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(@"
            UPDATE ImageMeta
            SET SystemRating = @Rating, UpdatedAt = @UpdatedAt
            WHERE FilePath COLLATE NOCASE = @FilePath",
            new { FilePath = filePath, Rating = rating, UpdatedAt = DateTime.UtcNow });
    }

    public async Task SetSystemRatingBatchAsync(IReadOnlyList<(long ImageId, int Rating)> items)
    {
        if (items == null || items.Count == 0) return;

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();

        var now = DateTime.UtcNow;
        using (var updateRatingCmd = conn.CreateCommand())
        {
            updateRatingCmd.Transaction = txn;
            updateRatingCmd.CommandText = "UPDATE ImageMeta SET SystemRating = @Rating, UpdatedAt = @UpdatedAt WHERE Id = @Id";
            var pId = updateRatingCmd.CreateParameter();
            pId.ParameterName = "@Id";
            updateRatingCmd.Parameters.Add(pId);

            var pRating = updateRatingCmd.CreateParameter();
            pRating.ParameterName = "@Rating";
            updateRatingCmd.Parameters.Add(pRating);

            var pUpdated = updateRatingCmd.CreateParameter();
            pUpdated.ParameterName = "@UpdatedAt";
            pUpdated.Value = now;
            updateRatingCmd.Parameters.Add(pUpdated);
            updateRatingCmd.Prepare();

            foreach (var (imageId, rating) in items)
            {
                if (rating is < 0 or > 3) continue;
                pId.Value = imageId;
                pRating.Value = rating;
                updateRatingCmd.ExecuteNonQuery();
            }
        }

        txn.Commit();
    }


    public async Task UpdateFilePathAsync(long id, string newPath, long newFolderId)
    {
        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(@"
            UPDATE ImageMeta SET FilePath = @Path, FolderId = @FolderId, UpdatedAt = @Now
            WHERE Id = @Id",
            new { Path = newPath, FolderId = newFolderId, Now = DateTime.UtcNow, Id = id });
        _versionTracker?.IncrementVersion();
    }


    public async Task<Dictionary<string, (long Id, int Status)>> RegisterAutoTagFilesAsync(
        IReadOnlyList<AutoTagFileRegistration> files, CancellationToken cancellationToken = default)
    {
        if (files.Count > 100) throw new ArgumentOutOfRangeException(nameof(files), "Registration batches must not exceed 100 files.");
        cancellationToken.ThrowIfCancellationRequested();
        if (files.Count == 0) return new(StringComparer.OrdinalIgnoreCase);
        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Bound both connection setup and transaction lock waits.
                using var conn = _dbFactory.CreateConnection(commandTimeout: 1);
                using var txn = conn.BeginTransaction();
                var managedFolders = files.Any(f => f.Metadata.FolderId is null)
                    ? await ManagedFolderResolver.LoadFoldersAsync(conn, txn, cancellationToken)
                    : null;
                var result = new Dictionary<string, (long Id, int Status)>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var meta = file.Metadata;
                    if (meta.FolderId is null && managedFolders != null)
                        meta.FolderId = ManagedFolderResolver.Resolve(meta.FilePath, managedFolders);
                    var existing = await conn.QueryFirstOrDefaultAsync<(long Id, int Status)>(new CommandDefinition(
                        "SELECT Id, AutoTagStatus FROM ImageMeta WHERE FilePath = @FilePath COLLATE NOCASE ORDER BY Id LIMIT 1",
                        new { meta.FilePath }, txn, cancellationToken: cancellationToken));
                    if (existing.Id > 0)
                    {
                        result[meta.FilePath] = existing;
                        continue; // A folder scan may have registered this file while it was being hashed.
                    }

                    if (file.MovedImageId.HasValue && file.PreviousPath != null)
                    {
                        var moved = await conn.ExecuteAsync(new CommandDefinition(@"
                            UPDATE ImageMeta SET FilePath = @FilePath, FolderId = @FolderId, UpdatedAt = @Now
                            WHERE Id = @Id AND FilePath = @PreviousPath AND FileHash = @FileHash",
                            new { meta.FilePath, meta.FolderId, meta.FileHash, Id = file.MovedImageId.Value,
                                file.PreviousPath, Now = DateTime.UtcNow }, txn, cancellationToken: cancellationToken));
                        if (moved > 0)
                        {
                            var status = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                                "SELECT AutoTagStatus FROM ImageMeta WHERE Id = @Id",
                                new { Id = file.MovedImageId.Value }, txn, cancellationToken: cancellationToken));
                            result[meta.FilePath] = (file.MovedImageId.Value, status);
                            continue;
                        }
                    }

                    var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition(@"
                        INSERT INTO ImageMeta (FilePath, FileHash, FileSize, LastWriteTicks, FolderId, HashStatus)
                        VALUES (@FilePath, @FileHash, @FileSize, @LastWriteTicks, @FolderId, 0);
                        SELECT last_insert_rowid();", meta, txn, cancellationToken: cancellationToken));
                    result[meta.FilePath] = (id, 0);
                }
                cancellationToken.ThrowIfCancellationRequested();
                txn.Commit();
                return result;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 3)
            {
                AppLogger.Warn($"AutoTag.Register locked attempt={attempt}/3 files={files.Count}");
                await Task.Delay(100 * attempt, cancellationToken);
            }
        }
    }

    public async Task SetAutoTagStatusByPathAsync(string filePath, int status)
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE ImageMeta SET AutoTagStatus = @Status WHERE FilePath = @Path COLLATE NOCASE",
            new { Status = status, Path = filePath });
    }

    public async Task SetAutoTagStatusBatchAsync(List<string> filePaths, int status)
    {
        if (filePaths == null || filePaths.Count == 0) return;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return;

        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            await conn.ExecuteAsync(
                "UPDATE ImageMeta SET AutoTagStatus = @Status WHERE FilePath COLLATE NOCASE IN @Paths",
                new { Status = status, Paths = chunk }, txn);
        }
        txn.Commit();
    }

}