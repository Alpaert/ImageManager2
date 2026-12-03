using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data.Helpers;

namespace ImageManager.Infrastructure.Data.Repositories;

public class FolderRepository : IFolderRepository
{
    private readonly IDbContextFactory _dbFactory;
    private readonly IHashDataVersionTracker? _versionTracker;

    public FolderRepository(IDbContextFactory dbFactory, IHashDataVersionTracker? versionTracker = null)
    {
        _dbFactory = dbFactory;
        _versionTracker = versionTracker;
    }

    public Task<List<FolderInfo>> GetAllAsync() => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        var results = await conn.QueryAsync<FolderInfo>(
            "SELECT * FROM Folder ORDER BY SortOrder, Id").ConfigureAwait(false);
        return results.ToList();
    });

    public Task<FolderInfo?> GetByPathAsync(string path) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<FolderInfo>(
            "SELECT * FROM Folder WHERE Path = @Path COLLATE NOCASE", new { Path = path }).ConfigureAwait(false);
    });

    public Task AddAsync(string path) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT OR IGNORE INTO Folder (Path) VALUES (@Path)", new { Path = path }).ConfigureAwait(false);
    });

    public Task UpdateAliasAsync(string path, string? alias) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE Folder SET Alias = @Alias WHERE Path = @Path COLLATE NOCASE",
            new { Path = path, Alias = alias }).ConfigureAwait(false);
    });

    public Task RemoveAsync(string path) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "DELETE FROM Folder WHERE Path = @Path COLLATE NOCASE", new { Path = path }).ConfigureAwait(false);
    });

    public Task SetLastPageIndexAsync(string path, int pageIndex) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE Folder SET LastPageIndex = @PageIndex WHERE Path = @Path COLLATE NOCASE",
            new { Path = path, PageIndex = pageIndex }).ConfigureAwait(false);
    });

    public Task<int?> GetLastPageIndexAsync(string path) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<int?>(
            "SELECT LastPageIndex FROM Folder WHERE Path = @Path COLLATE NOCASE",
            new { Path = path }).ConfigureAwait(false);
    });

    public Task SetArchivedAsync(long folderId, bool archived) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE Folder SET IsArchived = @IsArchived WHERE Id = @Id",
            new { Id = folderId, IsArchived = archived ? 1 : 0 }).ConfigureAwait(false);
    });

    public Task RelocateFolderAsync(long folderId, string newFolderPath) => Task.Run(async () =>
    {
        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();

        // Get old path
        var oldPath = await conn.QuerySingleOrDefaultAsync<string>(
            "SELECT Path FROM Folder WHERE Id = @Id", new { Id = folderId }, txn).ConfigureAwait(false);
        if (string.IsNullOrEmpty(oldPath)) return;

        var oldPrefix = Common.Helpers.PathHelper.NormalizeFolderPath(oldPath);
        var newPrefix = Common.Helpers.PathHelper.NormalizeFolderPath(newFolderPath);
        var oldLike = SqlPathHelper.GetFolderLikePattern(oldPrefix);

        // Update Folder
        await conn.ExecuteAsync(
            "UPDATE Folder SET Path = @Path WHERE Id = @Id",
            new { Path = newFolderPath, Id = folderId }, txn).ConfigureAwait(false);

        // Batch update all ImageMeta paths
        // SQLite REPLACE in UPDATE is applied per-row, so we use LIKE to match old prefix safely
        await conn.ExecuteAsync(
            "UPDATE ImageMeta SET FilePath = @NewPrefix || SUBSTR(FilePath, length(@OldPrefix) + 1) WHERE FolderId = @FolderId AND FilePath LIKE @OldLike ESCAPE '\\' COLLATE NOCASE",
            new { NewPrefix = newPrefix, OldPrefix = oldPrefix, FolderId = folderId, OldLike = oldLike }, txn).ConfigureAwait(false);

        txn.Commit();
        _versionTracker?.IncrementVersion();
    });
}
