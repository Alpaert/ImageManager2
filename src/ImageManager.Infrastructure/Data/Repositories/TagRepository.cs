using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Data.Repositories;

public class TagRepository : ITagRepository
{
    private readonly IDbContextFactory _dbFactory;
    private readonly ITagBitmapCache? _tagBitmapCache;

    public TagRepository(IDbContextFactory dbFactory, ITagBitmapCache? tagBitmapCache = null)
    {
        _dbFactory = dbFactory;
        _tagBitmapCache = tagBitmapCache;
    }

    public async Task<long> GetOrCreateTagIdAsync(string name)
    {
        using var conn = _dbFactory.CreateConnection();
        var id = await conn.ExecuteScalarAsync<long?>(@"
            INSERT OR IGNORE INTO Tag (Name) VALUES (@Name);
            SELECT Id FROM Tag WHERE Name = @Name;",
            new { Name = name.Trim() });
        return id ?? 0;
    }

    public async Task<List<TagCount>> GetAllTagCountsAsync()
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

    public async Task AddFavoriteAsync(string name)
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT OR IGNORE INTO FavoriteTag (Name) VALUES (@Name)",
            new { Name = name.Trim() });
    }

    public async Task RemoveFavoriteAsync(string name)
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "DELETE FROM FavoriteTag WHERE Name = @Name",
            new { Name = name.Trim() });
    }

    public async Task<RenameResult> RenameTagAsync(string oldName, string newName)
    {
        using var conn = _dbFactory.CreateConnection();
        try
        {
            var affected = await conn.ExecuteAsync(
                "UPDATE Tag SET Name = @NewName WHERE Name = @OldName",
                new { OldName = oldName.Trim(), NewName = newName.Trim() });
            if (affected > 0)
            {
                await conn.ExecuteAsync(
                    "UPDATE FavoriteTag SET Name = @NewName WHERE Name = @OldName",
                    new { OldName = oldName.Trim(), NewName = newName.Trim() });
                return RenameResult.Success;
            }
            return RenameResult.Success; // no rows affected means tag didn't exist, but that's fine
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
        {
            return RenameResult.Conflict;
        }
    }

    public async Task MergeTagsAsync(string oldName, string newName)
    {
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();
        var oldId = await conn.ExecuteScalarAsync<long?>(
            "SELECT Id FROM Tag WHERE Name = @Name", new { Name = oldName.Trim() }, txn);
        var newId = await conn.ExecuteScalarAsync<long?>(
            "SELECT Id FROM Tag WHERE Name = @Name", new { Name = newName.Trim() }, txn);
        if (oldId == null || newId == null) return;

        await conn.ExecuteAsync(
            "UPDATE OR IGNORE ImageTag SET TagId = @NewId WHERE TagId = @OldId",
            new { OldId = oldId, NewId = newId }, txn);
        await conn.ExecuteAsync(
            "DELETE FROM ImageTag WHERE TagId = @OldId",
            new { OldId = oldId }, txn);
        await conn.ExecuteAsync(
            "DELETE FROM Tag WHERE Id = @OldId",
            new { OldId = oldId }, txn);
        await conn.ExecuteAsync(
            "DELETE FROM FavoriteTag WHERE Name = @OldName",
            new { OldName = oldName.Trim() }, txn);
        txn.Commit();
        _tagBitmapCache?.InvalidateTagIds([oldId.Value, newId.Value]);
    }

    public Task<List<string>> GetFavoritesAsync()
    {
        return Task.Run(async () =>
        {
            using var conn = _dbFactory.CreateConnection();
            var results = await conn.QueryAsync<string>(
                "SELECT Name FROM FavoriteTag ORDER BY Name").ConfigureAwait(false);
            return results.ToList();
        });
    }

    public Task DeleteTagAsync(string tagName)
    {
        var trimmed = tagName.Trim();
        return Task.Run(async () =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction();
            var tagId = await conn.ExecuteScalarAsync<long?>(
                "SELECT Id FROM Tag WHERE Name = @Name COLLATE NOCASE",
                new { Name = trimmed }, txn).ConfigureAwait(false);
            if (tagId == null) return;

            await conn.ExecuteAsync(
                "DELETE FROM ImageTag WHERE TagId = @Id", new { Id = tagId.Value }, txn).ConfigureAwait(false);
            await conn.ExecuteAsync(
                "DELETE FROM Tag WHERE Id = @Id", new { Id = tagId.Value }, txn).ConfigureAwait(false);
            txn.Commit();
            _tagBitmapCache?.InvalidateTagIds([tagId.Value]);
        });
    }

    public Task<List<string>> SearchTagsAsync(string keyword, int limit = 50)
    {
        return Task.Run(async () =>
        {
            using var conn = _dbFactory.CreateConnection();
            var results = await conn.QueryAsync<string>(@"
                SELECT Name FROM Tag
                WHERE Name LIKE @Keyword
                ORDER BY Name
                LIMIT @Limit",
                new { Keyword = $"%{keyword}%", Limit = limit }).ConfigureAwait(false);
            return results.ToList();
        });
    }
}
