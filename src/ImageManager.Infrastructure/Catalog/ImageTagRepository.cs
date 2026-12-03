using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;
using ImageManager.Infrastructure.Search;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Catalog;

public sealed class ImageTagRepository : IImageTagRepository
{
    private readonly IDbContextFactory _dbFactory;
    private readonly ITagBitmapCache? _tagBitmapCache;
    private readonly TagBooleanQueryExecutor _booleanQueries;
    private readonly CoTagQueryRepository _coTagQueries;

    public ImageTagRepository(IDbContextFactory dbFactory, ITagBitmapCache? tagBitmapCache = null)
    {
        _dbFactory = dbFactory;
        _tagBitmapCache = tagBitmapCache;
        _booleanQueries = new TagBooleanQueryExecutor(dbFactory, tagBitmapCache as TagInvertedBitmapCache);
        _coTagQueries = new CoTagQueryRepository(dbFactory);
    }

    public async Task SetTagsAsync(long imageId, List<string> tags)
    {
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();

        List<long>? affectedTagIds = _tagBitmapCache is not null
            ? (await conn.QueryAsync<long>("SELECT TagId FROM ImageTag WHERE ImageMetaId = @ImageId", new { ImageId = imageId }, txn)).AsList()
            : null;

        // Clear existing tags
        await conn.ExecuteAsync("DELETE FROM ImageTag WHERE ImageMetaId = @ImageId",
            new { ImageId = imageId }, txn);

        // Insert new tags
        foreach (var tagName in tags)
        {
            if (string.IsNullOrWhiteSpace(tagName)) continue;
            var trimmed = tagName.Trim();

            var tagId = await conn.ExecuteScalarAsync<long?>(@"
                INSERT OR IGNORE INTO Tag (Name) VALUES (@Name);
                SELECT Id FROM Tag WHERE Name = @Name;",
                new { Name = trimmed }, txn);

            if (tagId.HasValue)
            {
                await conn.ExecuteAsync(
                    "INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId) VALUES (@ImageId, @TagId)",
                    new { ImageId = imageId, TagId = tagId.Value }, txn);
                affectedTagIds?.Add(tagId.Value);
            }
        }

        txn.Commit();
        if (affectedTagIds is { Count: > 0 })
            _tagBitmapCache!.InvalidateTagIds(affectedTagIds);
    }

    public async Task AddAutoTagsAsync(long imageId, List<string> tagNames)
    {
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();
        List<long>? addedTagIds = _tagBitmapCache is not null ? new List<long>(tagNames.Count) : null;

        foreach (var tagName in tagNames)
        {
            if (string.IsNullOrWhiteSpace(tagName)) continue;
            var trimmed = tagName.Trim();

            var tagId = await conn.ExecuteScalarAsync<long?>(@"
                INSERT OR IGNORE INTO Tag (Name) VALUES (@Name);
                SELECT Id FROM Tag WHERE Name = @Name;",
                new { Name = trimmed }, txn);

            if (tagId.HasValue)
            {
                await conn.ExecuteAsync(@"
                    INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source)
                    VALUES (@ImageId, @TagId, 'AutoTag')",
                    new { ImageId = imageId, TagId = tagId.Value }, txn);
                addedTagIds?.Add(tagId.Value);
            }
        }

        txn.Commit();
        if (addedTagIds is { Count: > 0 })
            _tagBitmapCache!.InvalidateTagIds(addedTagIds);
    }

    public async Task AddAutoTagsBatchAsync(IReadOnlyList<(long ImageId, IReadOnlyList<string> TagNames)> items)
    {
        if (items == null || items.Count == 0) return;

        var allTagNames = items
            .SelectMany(x => x.TagNames)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (allTagNames.Count == 0) return;

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();

        using (var insertTagCmd = conn.CreateCommand())
        {
            insertTagCmd.Transaction = txn;
            insertTagCmd.CommandText = "INSERT OR IGNORE INTO Tag (Name) VALUES (@Name)";
            var pName = insertTagCmd.CreateParameter();
            pName.ParameterName = "@Name";
            insertTagCmd.Parameters.Add(pName);
            insertTagCmd.Prepare();

            foreach (var name in allTagNames)
            {
                pName.Value = name;
                insertTagCmd.ExecuteNonQuery();
            }
        }

        var tagMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in allTagNames.Chunk(500))
        {
            var rows = await conn.QueryAsync<(long Id, string Name)>(
                "SELECT Id, Name FROM Tag WHERE Name IN @Names",
                new { Names = chunk }, txn);
            foreach (var (id, name) in rows)
            {
                tagMap[name] = id;
            }
        }

        var imageTagLinks = new List<(long ImageId, long TagId)>();
        foreach (var (imageId, tagNames) in items)
        {
            foreach (var name in tagNames)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (tagMap.TryGetValue(name.Trim(), out var tagId))
                {
                    imageTagLinks.Add((imageId, tagId));
                }
            }
        }

        var distinctLinks = imageTagLinks.Distinct().ToList();
        using (var insertLinkCmd = conn.CreateCommand())
        {
            insertLinkCmd.Transaction = txn;
            insertLinkCmd.CommandText = "INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source) VALUES (@ImageId, @TagId, 'AutoTag')";
            var pImageId = insertLinkCmd.CreateParameter();
            pImageId.ParameterName = "@ImageId";
            insertLinkCmd.Parameters.Add(pImageId);

            var pTagId = insertLinkCmd.CreateParameter();
            pTagId.ParameterName = "@TagId";
            insertLinkCmd.Parameters.Add(pTagId);
            insertLinkCmd.Prepare();

            foreach (var link in distinctLinks)
            {
                pImageId.Value = link.ImageId;
                pTagId.Value = link.TagId;
                insertLinkCmd.ExecuteNonQuery();
            }
        }

        txn.Commit();
        if (tagMap.Count > 0)
            _tagBitmapCache?.InvalidateTagIds(tagMap.Values);
    }

    public async Task ReplaceAutoTagAsync(long imageId, string englishTagName, long chineseTagId)
    {
        using var conn = _dbFactory.CreateConnection();
        List<long>? affectedIds = null;
        if (_tagBitmapCache is not null)
        {
            affectedIds = (await conn.QueryAsync<long>(
                "SELECT Id FROM Tag WHERE Name = @EnglishName COLLATE NOCASE",
                new { EnglishName = englishTagName.Trim() })).AsList();
            affectedIds.Add(chineseTagId);
        }

        // Step 1: Upsert Chinese tag — UPDATE handles same-name, INSERT handles different-name
        await conn.ExecuteAsync(@"
            UPDATE ImageTag SET Source = 'AutoTagConfirmed'
            WHERE ImageMetaId = @ImageId AND TagId = @ChineseId",
            new { ImageId = imageId, ChineseId = chineseTagId });

        await conn.ExecuteAsync(@"
            INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source)
            VALUES (@ImageId, @ChineseId, 'AutoTagConfirmed')",
            new { ImageId = imageId, ChineseId = chineseTagId });

        // Step 2: Remove old English AutoTag (skip if same TagId as Chinese to avoid deleting the upsert)
        await conn.ExecuteAsync(@"
            DELETE FROM ImageTag
            WHERE ImageMetaId = @ImageId
              AND TagId IN (SELECT Id FROM Tag WHERE Name = @EnglishName COLLATE NOCASE)
              AND Source = 'AutoTag'
              AND TagId != @ChineseId",
            new { ImageId = imageId, EnglishName = englishTagName.Trim(), ChineseId = chineseTagId });

        if (affectedIds is { Count: > 0 })
            _tagBitmapCache!.InvalidateTagIds(affectedIds);
    }

    public async Task ReplaceAutoTagsBatchAsync(List<(long ImageId, string EnglishName, long ChineseId)> replacements)
    {
        if (replacements.Count == 0) return;
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();
        foreach (var (imageId, englishName, chineseId) in replacements)
        {
            var name = englishName.Trim();
            await conn.ExecuteAsync(@"
                UPDATE ImageTag SET Source = 'AutoTagConfirmed'
                WHERE ImageMetaId = @ImageId AND TagId = @ChineseId",
                new { ImageId = imageId, ChineseId = chineseId }, txn);

            await conn.ExecuteAsync(@"
                INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source)
                VALUES (@ImageId, @ChineseId, 'AutoTagConfirmed')",
                new { ImageId = imageId, ChineseId = chineseId }, txn);

            await conn.ExecuteAsync(@"
                DELETE FROM ImageTag
                WHERE ImageMetaId = @ImageId
                  AND TagId IN (SELECT Id FROM Tag WHERE Name = @EnglishName COLLATE NOCASE)
                  AND Source = 'AutoTag'
                  AND TagId != @ChineseId",
                new { ImageId = imageId, EnglishName = name, ChineseId = chineseId }, txn);
        }
        txn.Commit();
        _tagBitmapCache?.InvalidateAll();
    }

    public async Task DeleteAutoTagFromImageAsync(long imageId, string tagName)
    {
        using var conn = _dbFactory.CreateConnection();
        var trimmed = tagName.Trim();
        List<long>? affectedIds = _tagBitmapCache is not null
            ? (await conn.QueryAsync<long>("SELECT Id FROM Tag WHERE Name = @TagName COLLATE NOCASE", new { TagName = trimmed })).AsList()
            : null;

        await conn.ExecuteAsync(@"
            DELETE FROM ImageTag
            WHERE ImageMetaId = @ImageId
              AND TagId IN (SELECT Id FROM Tag WHERE Name = @TagName COLLATE NOCASE)
              AND Source = 'AutoTag'",
            new { ImageId = imageId, TagName = trimmed });

        if (affectedIds is { Count: > 0 })
            _tagBitmapCache!.InvalidateTagIds(affectedIds);
    }

    /// <summary>删除文件夹下所有自动标签（Source IN ('AutoTag','AutoTagConfirmed')），一条 SQL，批量高效</summary>
    public async Task<int> DeleteAllAutoTagsByFolderAsync(string folderPath, bool recursive = true)
    {
        using var conn = _dbFactory.CreateConnection();
        var (predicate, paramObj) = SqlPathHelper.CreateFolderPredicate("FilePath", folderPath, recursive);
        var deleted = await conn.ExecuteAsync($@"
            DELETE FROM ImageTag
            WHERE ImageMetaId IN (SELECT Id FROM ImageMeta WHERE {predicate})
              AND Source IN ('AutoTag', 'AutoTagConfirmed')",
            paramObj);
        if (deleted > 0)
            _tagBitmapCache?.InvalidateAll();
        return deleted;
    }

    public async Task<List<TagCount>> GetTagCountsAsync()
    {
        using var conn = _dbFactory.CreateConnection();
        var results = await conn.QueryAsync<TagCount>(@"
            SELECT t.Name, c.Count
            FROM (
                SELECT TagId, COUNT(*) AS Count
                FROM ImageTag
                GROUP BY TagId
            ) c
            INNER JOIN Tag t ON t.Id = c.TagId
            ORDER BY c.Count DESC, t.Name");
        return results.ToList();
    }

    public async Task<Dictionary<string, List<string>>> GetTagMapByFolderAsync(string folderPath, bool recursive = true)
    {
        using var conn = _dbFactory.CreateConnection();
        var (predicate, paramObj) = SqlPathHelper.CreateFolderPredicate("im.FilePath", folderPath, recursive);
        var rows = await conn.QueryAsync<(string FilePath, string TagName)>($@"
            SELECT im.FilePath, t.Name
            FROM ImageMeta im
            LEFT JOIN ImageTag it ON im.Id = it.ImageMetaId
            LEFT JOIN Tag t ON it.TagId = t.Id
            WHERE {predicate}",
            paramObj);

        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (filePath, tagName) in rows)
        {
            if (!result.TryGetValue(filePath, out var tags))
            {
                tags = new List<string>();
                result[filePath] = tags;
            }
            if (tagName != null)
                tags.Add(tagName);
        }
        return result;
    }

    public Task<Dictionary<string, List<string>>> GetTagMapByPathsAsync(List<string> filePaths)
    {
        if (filePaths == null || filePaths.Count == 0)
            return Task.FromResult(new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase));

        var pathSnapshot = filePaths.ToArray();
        return Task.Run(async () =>
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var distinctPaths = pathSnapshot
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctPaths.Count == 0) return result;

            using var conn = _dbFactory.CreateConnection();
            // Process in chunks to avoid overly large IN clauses
            foreach (var chunk in distinctPaths.Chunk(500))
            {
                var rows = await conn.QueryAsync<(string FilePath, string TagName)>(@"
                    SELECT im.FilePath, t.Name
                    FROM ImageMeta im
                    LEFT JOIN ImageTag it ON im.Id = it.ImageMetaId
                    LEFT JOIN Tag t ON it.TagId = t.Id
                    WHERE im.FilePath COLLATE NOCASE IN @Paths",
                    new { Paths = chunk }).ConfigureAwait(false);

                foreach (var (filePath, tagName) in rows)
                {
                    if (!result.TryGetValue(filePath, out var tags))
                    {
                        tags = new List<string>();
                        result[filePath] = tags;
                    }
                    if (tagName != null)
                        tags.Add(tagName);
                }
            }
            return result;
        });
    }


    public bool SupportsScopedTagQuery => true;

    public Task<List<string>> ExecuteScopedTagQueryAsync(
        TagSearchQuery query,
        SearchIdScope scope,
        CancellationToken ct = default)
        => _booleanQueries.ExecuteScopedTagQueryAsync(query, scope, ct);

    public Task<List<string>> GetFilePathsByTagAsync(string tagName)
        => _booleanQueries.GetFilePathsByTagAsync(tagName);

    public Task<List<string>> GetFilePathsByTagsAsync(List<string> tagNames, bool requireAll)
        => _booleanQueries.GetFilePathsByTagsAsync(tagNames, requireAll);

    public Task<List<string>> GetFilePathsByTagsExcludingAsync(
        List<string> includeTags, bool requireAll, List<string> excludeTags)
        => _booleanQueries.GetFilePathsByTagsExcludingAsync(includeTags, requireAll, excludeTags);

    public Task<List<string>> GetFilePathsByTagAndEachAsync(
        List<string> baseTags, bool requireAllBase, List<string> eachTags, List<string>? excludeTags = null)
        => _booleanQueries.GetFilePathsByTagAndEachAsync(baseTags, requireAllBase, eachTags, excludeTags);

    public Task<List<string>> GetFilePathsExcludingTagsAsync(List<string> excludeTags, bool requireAll)
        => _booleanQueries.GetFilePathsExcludingTagsAsync(excludeTags, requireAll);

    public Task<List<string>> GetFilePathsWithNoTagsAsync()
        => _booleanQueries.GetFilePathsWithNoTagsAsync();

    public Task<List<TagCount>> GetCoOccurringTagsAsync(
        List<string> filePaths, List<string>? excludeNames = null, string? nameFilter = null)
        => _coTagQueries.GetCoOccurringTagsAsync(filePaths, excludeNames, nameFilter);

    public Task<ICoTagQuerySession> CreateCoTagQuerySessionAsync(
        IReadOnlyCollection<string> filePaths,
        IReadOnlyCollection<string>? excludeNames = null,
        CancellationToken cancellationToken = default)
        => _coTagQueries.CreateCoTagQuerySessionAsync(filePaths, excludeNames, cancellationToken);

    public Task AddTagToImagesAsync(List<long> imageIds, string tag)
    {
        if (imageIds == null || imageIds.Count == 0 || string.IsNullOrWhiteSpace(tag))
            return Task.CompletedTask;

        var distinctIds = imageIds.Distinct().ToArray();
        if (distinctIds.Length == 0) return Task.CompletedTask;
        var trimmed = tag.Trim();

        return Task.Run(async () =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction();

            var tagId = await conn.ExecuteScalarAsync<long>(@"
                INSERT OR IGNORE INTO Tag (Name) VALUES (@Name);
                SELECT Id FROM Tag WHERE Name = @Name;",
                new { Name = trimmed }, txn).ConfigureAwait(false);

            foreach (var chunk in distinctIds.Chunk(500))
            {
                foreach (var imageId in chunk)
                {
                    await conn.ExecuteAsync(
                        "INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId) VALUES (@ImageId, @TagId)",
                        new { ImageId = imageId, TagId = tagId }, txn).ConfigureAwait(false);
                }
            }

            txn.Commit();
            _tagBitmapCache?.InvalidateTagIds([tagId]);
        });
    }

    public Task RemoveTagFromImagesAsync(List<long> imageIds, string tag)
    {
        if (imageIds == null || imageIds.Count == 0 || string.IsNullOrWhiteSpace(tag))
            return Task.CompletedTask;

        var distinctIds = imageIds.Distinct().ToArray();
        if (distinctIds.Length == 0) return Task.CompletedTask;
        var trimmed = tag.Trim();

        return Task.Run(async () =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction();

            var tagId = await conn.ExecuteScalarAsync<long?>(
                "SELECT Id FROM Tag WHERE Name = @TagName COLLATE NOCASE",
                new { TagName = trimmed }, txn).ConfigureAwait(false);

            if (tagId.HasValue)
            {
                foreach (var chunk in distinctIds.Chunk(500))
                {
                    await conn.ExecuteAsync(@"
                        DELETE FROM ImageTag
                        WHERE ImageMetaId IN @Ids AND TagId = @TagId",
                        new { Ids = chunk, TagId = tagId.Value }, txn).ConfigureAwait(false);
                }
            }

            txn.Commit();
            if (tagId.HasValue)
                _tagBitmapCache?.InvalidateTagIds([tagId.Value]);
        });
    }

    public async Task ClearTagsAndStatusBatchAsync(List<string> filePaths)
    {
        if (filePaths == null || filePaths.Count == 0) return;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0) return;

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);
        var now = DateTime.UtcNow;

        foreach (var chunk in distinctPaths.Chunk(500))
        {
            var ids = (await conn.QueryAsync<long>(
                "SELECT Id FROM ImageMeta WHERE FilePath COLLATE NOCASE IN @Paths",
                new { Paths = chunk }, txn)).AsList();
            if (ids.Count == 0)
                continue;

            await conn.ExecuteAsync(
                "DELETE FROM ImageTag WHERE ImageMetaId IN @Ids",
                new { Ids = ids }, txn);
            await conn.ExecuteAsync(
                "DELETE FROM SuppressedCharacterTag WHERE ImageMetaId IN @Ids",
                new { Ids = ids }, txn);
            await conn.ExecuteAsync(
                "DELETE FROM SuppressedArtistTag WHERE ImageMetaId IN @Ids",
                new { Ids = ids }, txn);
            await conn.ExecuteAsync(
                "UPDATE ImageMeta SET AutoTagStatus = 0, SystemRating = -1, UpdatedAt = @Now WHERE Id IN @Ids",
                new { Ids = ids, Now = now }, txn);
        }

        txn.Commit();
        _tagBitmapCache?.InvalidateAll();
    }

    public async Task ClearTagsFromImagesAsync(List<long> imageIds)
    {
        if (imageIds == null || imageIds.Count == 0) return;
        var distinctIds = imageIds.Distinct().ToList();
        if (distinctIds.Count == 0) return;

        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();
        foreach (var chunk in distinctIds.Chunk(500))
        {
            await conn.ExecuteAsync(
                "DELETE FROM ImageTag WHERE ImageMetaId IN @Ids",
                new { Ids = chunk }, txn);
        }
        txn.Commit();
        _tagBitmapCache?.InvalidateAll();
    }
}