using Dapper;
using ImageManager.Core.Models;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class PersonalRatingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ImageManager-rating-" + Guid.NewGuid().ToString("N"));
    private readonly DbContextFactory _factory;
    private readonly ImageMetaRepository _repository;

    public PersonalRatingTests()
    {
        Directory.CreateDirectory(_root);
        _factory = new DbContextFactory(Path.Combine(_root, "test.db"));
        using var connection = _factory.CreateConnection();
        DatabaseInitializer.Initialize(connection);
        _repository = new ImageMetaRepository(_factory);
    }

    private string Media(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        return path;
    }

    [Fact]
    public async Task FreshFilesOfAllTypesPersistClearAndSurviveMetadataRefresh()
    {
        foreach (var name in new[] { "image.png", "video.mp4", "music.mp3" })
        {
            var path = Media(name);
            Assert.Null((await _repository.GetPersonalRatingsByPathsAsync(new[] { path }))[path]);
            await _repository.SetPersonalRatingAsync(path, 5);
            var meta = await _repository.GetByPathAsync(path);
            Assert.Equal(5, meta!.PersonalRating);
            await _repository.UpsertAsync(new ImageMeta { FilePath = path, Width = 10, Height = 20 });
            await _repository.SetSystemRatingByPathAsync(path, 2);
            await _repository.SetTagsAsync(meta.Id, new List<string> { "rating-test" });
            await _repository.BulkUpsertAsync(new List<ImageMeta> { new() { FilePath = path, Width = 20, Height = 30 } });
            Assert.Equal(5, (await _repository.GetByPathAsync(path))!.PersonalRating);
            Assert.Equal(2, (await _repository.GetByPathAsync(path))!.SystemRating);
            Assert.Contains((await _repository.GetByPathAsync(path))!.Tags, tag => tag.Name == "rating-test");
            Assert.Equal(5, (await _repository.GetSortMetadataByPathsAsync(new[] { path })).Single().PersonalRating);
            await _repository.SetPersonalRatingAsync(path, null);
            Assert.Null((await _repository.GetByPathAsync(path))!.PersonalRating);
        }
    }

    [Fact]
    public async Task BatchRejectsRatedAndMissingTargetsWithoutPartialWrites()
    {
        var first = Media("first.png");
        var second = Media("second.png");
        await _repository.SetPersonalRatingAsync(second, 4);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _repository.SetUnratedPersonalRatingsAsync(new[] { first, second }, 5));
        Assert.Null(await _repository.GetByPathAsync(first));
        Assert.Equal(4, (await _repository.GetByPathAsync(second))!.PersonalRating);
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            _repository.SetUnratedPersonalRatingsAsync(new[] { first, Path.Combine(_root, "gone.png") }, 3));
        Assert.Null(await _repository.GetByPathAsync(first));
        await _repository.SetPersonalRatingAsync(second, null);
        await _repository.SetUnratedPersonalRatingsAsync(new[] { first, second, first.ToUpperInvariant() }, 3);
        Assert.All((await _repository.GetPersonalRatingsByPathsAsync(new[] { first, second })).Values,
            value => Assert.Equal(3, value));
    }

    [Fact]
    public async Task ConcurrentBatchesCannotOverwriteEachOther()
    {
        var paths = new[] { Media("a.png"), Media("b.png") };
        async Task<bool> Rate(int rating)
        {
            try { await _repository.SetUnratedPersonalRatingsAsync(paths, rating); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var results = await Task.WhenAll(Rate(2), Rate(5));
        Assert.Single(results, success => success);
        var ratings = await _repository.GetPersonalRatingsByPathsAsync(paths);
        Assert.Equal(ratings[paths[0]], ratings[paths[1]]);
    }

    [Fact]
    public async Task VersionOneDatabaseUpgradesIdempotentlyAndEnforcesRange()
    {
        var path = Media("old.png");
        await _repository.SetPersonalRatingAsync(path, 4);
        using var connection = _factory.CreateConnection();
        await connection.ExecuteAsync("ALTER TABLE ImageMeta DROP COLUMN PersonalRating; PRAGMA user_version=1;");
        DatabaseInitializer.Initialize(connection);
        DatabaseInitializer.Initialize(connection);
        Assert.Null((await _repository.GetByPathAsync(path))!.PersonalRating);
        Assert.Equal(5, await connection.ExecuteScalarAsync<int>("PRAGMA user_version"));
        await Assert.ThrowsAsync<SqliteException>(() => connection.ExecuteAsync("UPDATE ImageMeta SET PersonalRating=0"));
        await Assert.ThrowsAsync<SqliteException>(() => connection.ExecuteAsync("UPDATE ImageMeta SET PersonalRating=2.5"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _repository.SetPersonalRatingAsync(path, 6));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _repository.SetPersonalRatingAsync(path, 5, canceled.Token));
        Assert.Null((await _repository.GetByPathAsync(path))!.PersonalRating);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
