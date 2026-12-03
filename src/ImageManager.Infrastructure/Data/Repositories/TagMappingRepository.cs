using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Data.Repositories;

public class TagMappingRepository : ITagMappingRepository
{
    private readonly IDbContextFactory _dbFactory;

    public TagMappingRepository(IDbContextFactory dbFactory) => _dbFactory = dbFactory;

    public Task<TagMapping?> GetByEnglishNameAsync(string englishName) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<TagMapping>(
            "SELECT * FROM TagMapping WHERE EnglishName = @Name COLLATE NOCASE",
            new { Name = englishName.Trim() }).ConfigureAwait(false);
    });

    public Task<List<TagMapping>> GetAllAsync() => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        var results = await conn.QueryAsync<TagMapping>(
            "SELECT * FROM TagMapping ORDER BY EnglishName").ConfigureAwait(false);
        return results.ToList();
    });

    public Task UpsertAsync(string englishName, string chineseName) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(@"
            INSERT INTO TagMapping (EnglishName, ChineseName)
            VALUES (@English, @Chinese)
            ON CONFLICT(EnglishName COLLATE NOCASE) DO UPDATE SET
                ChineseName = @Chinese, UpdatedAt = datetime('now')",
            new { English = englishName.Trim(), Chinese = chineseName.Trim() }).ConfigureAwait(false);
    });

    public Task DeleteAsync(string englishName) => Task.Run(async () =>
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "DELETE FROM TagMapping WHERE EnglishName = @Name COLLATE NOCASE",
            new { Name = englishName.Trim() }).ConfigureAwait(false);
    });
}
