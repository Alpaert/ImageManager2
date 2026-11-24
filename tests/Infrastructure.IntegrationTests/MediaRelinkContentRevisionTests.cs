using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class MediaRelinkContentRevisionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "IM2-ContentRevision-" + Guid.NewGuid().ToString("N"));
    private readonly DbContextFactory _factory;
    private readonly ImageMetaRepository _media;
    private readonly ImageEmbeddingRepository _embeddings;
    private readonly MediaRelinkService _relink;

    public MediaRelinkContentRevisionTests()
    {
        Directory.CreateDirectory(_root);
        _factory = new(Path.Combine(_root, "test.db"));
        using var connection = _factory.CreateConnection();
        DatabaseInitializer.Initialize(connection);
        _media = new(_factory);
        _embeddings = new(_factory, new CharacterTagSuppressionRepository(_factory));
        _relink = new(_factory);
    }

    private async Task<ImageMeta> RegisterAsync(string name = "source.png")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var info = new FileInfo(path);
        var meta = new ImageMeta
        {
            FilePath = path, FileSize = info.Length, LastWriteTicks = info.LastWriteTimeUtc.Ticks,
            FileHash = "old-hash", PerceptualHash = "old-perceptual", Width = 42, Height = 24, HashStatus = 1
        };
        meta.Id = await _media.UpsertAsync(meta);
        return meta;
    }

    private Task<long> EmbeddingCountAsync(long id)
    {
        using var connection = _factory.CreateConnection();
        return Task.FromResult(connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM ImageEmbedding WHERE ImageMetaId=@id", new { id }));
    }

    private static ImageHashUpdateItem HashWrite(ImageMeta source, string hash) => new(
        source.Id, source.FilePath, source.LastWriteTicks, source.FileSize,
        hash, "new-perceptual", 20, 10, 1, source.SourceRevision);

    [Fact]
    public async Task RelinkRejectsStaleSingleAndBulkMetadataWithoutLosingPersonalData()
    {
        var captured = await RegisterAsync();
        await _media.SetPersonalRatingAsync(captured.FilePath, 5);
        await _media.SetTagsAsync(captured.Id, ["keep"]);
        var folder = await new VirtualFolderRepository(_factory).CreateAsync(null, "keep");
        await new VirtualFolderRepository(_factory).AddMembersAsync(folder.Id, [new(captured.Id, captured.FilePath)]);
        var replacement = Path.Combine(_root, "replacement.png");
        File.WriteAllBytes(replacement, [4, 5, 6]);
        File.SetLastWriteTimeUtc(replacement, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.Delete(captured.FilePath);
        await _relink.RelinkAsync(new(captured.Id, captured.FilePath, replacement));

        await _media.UpsertAsync(captured);
        await _media.BulkUpsertAsync([captured]);
        var current = (await _media.GetByIdAsync(captured.Id))!;
        Assert.Equal(replacement, current.FilePath);
        Assert.Equal(1, current.SourceRevision);
        Assert.Null(current.FileHash);
        Assert.Null(current.PerceptualHash);
        Assert.Equal(0, current.Width);
        Assert.Equal(5, current.PersonalRating);
        Assert.Contains(current.Tags, tag => tag.Name == "keep");
        Assert.Single(await new VirtualFolderRepository(_factory).GetMembersAsync(folder.Id, false));

        // A new scan captures revision 1 and can publish normally after the relink.
        var fresh = Assert.Single(await _media.GetHashMetadataByPathsAsync([replacement]));
        Assert.Equal(1, fresh.SourceRevision);
        fresh.FileHash = "fresh";
        fresh.PerceptualHash = "fresh-perceptual";
        fresh.Width = 60;
        await _media.BulkUpsertAsync([fresh]);
        Assert.Equal("fresh", (await _media.GetByIdAsync(captured.Id))!.FileHash);
        fresh.FileHash = "fresh-single";
        await _media.UpsertAsync(fresh);
        Assert.Equal("fresh-single", (await _media.GetByIdAsync(captured.Id))!.FileHash);
    }

    [Fact]
    public async Task SamePathRelinkFencesHashesEvenWhenFileStampsAreUnchanged()
    {
        var captured = await RegisterAsync();
        await _relink.RelinkAsync(new(captured.Id, captured.FilePath, captured.FilePath));
        await _media.UpsertAsync(captured);
        await _media.BulkUpsertAsync([captured]);
        var stale = await _media.UpdateHashBatchAsync([HashWrite(captured, "stale")]);
        Assert.Equal(1, stale.StaleCount);
        Assert.Null((await _media.GetByIdAsync(captured.Id))!.FileHash);
        var fresh = Assert.Single(await _media.GetHashMetadataByPathsAsync([captured.FilePath]));
        var accepted = await _media.UpdateHashBatchAsync([HashWrite(fresh, "fresh")]);
        Assert.Equal(1, accepted.UpdatedCount);
        Assert.Equal("fresh", (await _media.GetByIdAsync(captured.Id))!.FileHash);
    }

    [Fact]
    public async Task SearchAndPixaiWritesUseTheCapturedRevisionAndNewCandidatesCarryIt()
    {
        var captured = await RegisterAsync();
        var candidate = Assert.Single(await _embeddings.GetSearchIndexCandidatesAsync(VectorIndexScope.All));
        Assert.Equal(0, candidate.SourceRevision);
        await _embeddings.UpsertAsync(captured.Id, null, [1, 0], "pixai", "v1", captured.SourceRevision);
        await _relink.RelinkAsync(new(captured.Id, captured.FilePath, captured.FilePath));
        Assert.Equal(0, await EmbeddingCountAsync(captured.Id));

        await _embeddings.UpsertAsync(captured.Id, null, [1, 0], "pixai", "v1", captured.SourceRevision);
        await _embeddings.UpsertBatchAsync([new(captured.Id, null, [1, 0], captured.SourceRevision)], "pixai-batch", "v1");
        await _embeddings.UpsertSearchBatchAsync([
            new(candidate.ImageMetaId, candidate.FileSize, candidate.LastWriteTicks, [1, 0], candidate.SourceRevision)
        ], "semantic", "v1");
        Assert.Equal(0, await EmbeddingCountAsync(captured.Id));

        var fresh = Assert.Single(await _embeddings.GetSearchIndexCandidatesAsync(VectorIndexScope.All));
        Assert.Equal(1, fresh.SourceRevision);
        await _embeddings.UpsertAsync(fresh.ImageMetaId, null, [1, 0], "pixai", "v1", fresh.SourceRevision);
        await _embeddings.UpsertBatchAsync([new(fresh.ImageMetaId, null, [1, 0], fresh.SourceRevision)], "pixai-batch", "v1");
        await _embeddings.UpsertSearchBatchAsync([
            new(fresh.ImageMetaId, fresh.FileSize, fresh.LastWriteTicks, [1, 0], fresh.SourceRevision)
        ], "semantic", "v1");
        Assert.Equal(3, await EmbeddingCountAsync(captured.Id));
        Assert.Single(await _embeddings.GetValidSearchEmbeddingsByPathsAsync("semantic", "v1", [captured.FilePath]));
    }

    [Fact]
    public async Task SscdRejectsSamePathOldRevisionAndAcceptsFreshSource()
    {
        var captured = await RegisterAsync();
        // Equal null hashes and file stamps would pass the original SSCD predicates.
        using (var connection = _factory.CreateConnection())
            connection.Execute("UPDATE ImageMeta SET FileHash=NULL WHERE Id=@Id", new { captured.Id });
        var writer = new SscdIndexWriter(_factory);
        var vector = new float[SscdEmbeddingService.Dimension];
        vector[0] = 1;
        var stale = new SscdIndexWrite(captured.Id, captured.FilePath, captured.FileSize,
            captured.LastWriteTicks, vector, null, captured.SourceRevision);
        await _relink.RelinkAsync(new(captured.Id, captured.FilePath, captured.FilePath));
        Assert.Equal(0, await writer.WriteAsync([stale]));
        Assert.Equal(1, await writer.WriteAsync([stale with { SourceRevision = 1 }]));
    }

    [Fact]
    public async Task NormalMoveKeepsRevisionAndAllowsExistingWorkToFinish()
    {
        var captured = await RegisterAsync();
        var destination = Path.Combine(_root, "moved.png");
        File.Move(captured.FilePath, destination);
        await _media.UpdateFilePathAsync(captured.Id, destination, 0);
        captured.FileHash = "completed-before-move";
        await _media.UpsertAsync(captured);
        captured.PerceptualHash = "batch-completed-before-move";
        await _media.BulkUpsertAsync([captured]);
        var current = (await _media.GetByIdAsync(captured.Id))!;
        Assert.Equal(destination, current.FilePath);
        Assert.Equal(0, current.SourceRevision);
        Assert.Equal(captured.FileHash, current.FileHash);
        Assert.Equal(captured.PerceptualHash, current.PerceptualHash);
        await _embeddings.UpsertSearchBatchAsync([
            new(captured.Id, captured.FileSize, captured.LastWriteTicks, [1, 0], captured.SourceRevision)
        ], "semantic", "v1");
        Assert.Equal(1, await EmbeddingCountAsync(captured.Id));
    }

    [Fact]
    public async Task AutomaticTagsRatingsStatusAndTranslationsPublishOnlyForCapturedContent()
    {
        var captured = await RegisterAsync();
        await _media.SetPersonalRatingAsync(captured.FilePath, 4);
        await _media.SetTagsAsync(captured.Id, ["manual-keep"]);
        await _media.AddAutoTagsAsync(captured.Id, ["english"]);
        var completion = new AutoTagPublication(captured.Id, captured.SourceRevision, ["inferred"], 3, 1,
            [new("english", "translated")]);
        await _relink.RelinkAsync(new(captured.Id, captured.FilePath, captured.FilePath));
        Assert.Equal(0, await _media.PublishAutoTagResultsAsync([completion]));
        var afterStale = (await _media.GetByIdAsync(captured.Id))!;
        Assert.Equal(-1, afterStale.SystemRating);
        Assert.Equal(0, afterStale.AutoTagStatus);
        Assert.Equal(4, afterStale.PersonalRating);
        Assert.Contains(afterStale.Tags, tag => tag.Name == "manual-keep");
        Assert.Contains(afterStale.Tags, tag => tag.Name == "english");
        Assert.DoesNotContain(afterStale.Tags, tag => tag.Name is "inferred" or "translated");

        Assert.Equal(1, await _media.PublishAutoTagResultsAsync([completion with { SourceRevision = 1 }]));
        var afterFresh = (await _media.GetByIdAsync(captured.Id))!;
        Assert.Equal(3, afterFresh.SystemRating);
        Assert.Equal(1, afterFresh.AutoTagStatus);
        Assert.Equal(4, afterFresh.PersonalRating);
        Assert.Contains(afterFresh.Tags, tag => tag.Name == "manual-keep");
        Assert.Contains(afterFresh.Tags, tag => tag.Name == "translated");
        Assert.DoesNotContain(afterFresh.Tags, tag => tag.Name == "english");
        using var connection = _factory.CreateConnection();
        Assert.Equal("AutoTagConfirmed", connection.ExecuteScalar<string>(
            "SELECT Source FROM ImageTag JOIN Tag ON Tag.Id=ImageTag.TagId WHERE ImageMetaId=@Id AND Name='translated'",
            new { captured.Id }));
    }

    [Fact]
    public async Task CharacterTagResultsCarryTheEmbeddingSourceRevision()
    {
        var captured = await RegisterAsync();
        await _embeddings.UpsertAsync(captured.Id, null, [1, 0], "pixai", "v0.9", captured.SourceRevision);
        var oldEmbedding = Assert.Single(await _embeddings.GetByFolderPrefixAsync(_root, "pixai", "v0.9"));
        await _relink.RelinkAsync(new(captured.Id, captured.FilePath, captured.FilePath));
        Assert.Equal(0, await _embeddings.AddCharacterEmbeddingTagsAsync(
            [(oldEmbedding.ImageMetaId, "stale-character", oldEmbedding.SourceRevision)], "CharacterEmbedding"));
        await _embeddings.UpsertAsync(captured.Id, null, [1, 0], "pixai", "v0.9", 1);
        var freshEmbedding = Assert.Single(await _embeddings.GetByFolderPrefixAsync(_root, "pixai", "v0.9"));
        Assert.Equal(1, freshEmbedding.SourceRevision);
        Assert.Equal(1, await _embeddings.AddCharacterEmbeddingTagsAsync(
            [(freshEmbedding.ImageMetaId, "fresh-character", freshEmbedding.SourceRevision)], "CharacterEmbedding"));
        var result = (await _media.GetByIdAsync(captured.Id))!;
        Assert.DoesNotContain(result.Tags, tag => tag.Name == "stale-character");
        Assert.Contains(result.Tags, tag => tag.Name == "fresh-character");
    }

    [Fact]
    public async Task SchemaTwoMigrationAddsRevisionWithoutChangingExistingIdentity()
    {
        var original = await RegisterAsync();
        using var connection = _factory.CreateConnection();
        connection.Execute("ALTER TABLE ImageMeta DROP COLUMN SourceRevision; PRAGMA user_version=2;");
        DatabaseInitializer.Initialize(connection);
        DatabaseInitializer.Initialize(connection);
        var current = (await _media.GetByIdAsync(original.Id))!;
        Assert.Equal(original.FileHash, current.FileHash);
        Assert.Equal(0, current.SourceRevision);
        Assert.Equal(5, connection.ExecuteScalar<int>("PRAGMA user_version"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
