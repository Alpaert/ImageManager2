using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class RecognitionLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "IM2-RecognitionLib-" + Guid.NewGuid().ToString("N"));
    private readonly DbContextFactory _factory;
    private readonly ImageEmbeddingRepository _embeddingRepo;
    private readonly VirtualFolderRepository _virtualFolders;
    private readonly RecognitionLibraryRepository _recogRepo;

    public RecognitionLibraryTests()
    {
        Directory.CreateDirectory(_root);
        _factory = new DbContextFactory(Path.Combine(_root, "test.db"));
        using var conn = _factory.CreateConnection();
        DatabaseInitializer.Initialize(conn);

        var suppressionRepo = new CharacterTagSuppressionRepository(_factory);
        _embeddingRepo = new ImageEmbeddingRepository(_factory, suppressionRepo);
        _virtualFolders = new VirtualFolderRepository(_factory);
        _recogRepo = new RecognitionLibraryRepository(_factory, _embeddingRepo);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private string CreateDummyImage(string relativePath, byte[]? bytes = null)
    {
        var full = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes ?? [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4]);
        return full;
    }

    private async Task<long> InsertImageMetaAsync(string path, string? fileHash = null)
    {
        var info = new FileInfo(path);
        using var conn = _factory.CreateConnection();
        return await conn.ExecuteScalarAsync<long>("""
            INSERT INTO ImageMeta (FilePath, FileHash, FileSize, LastWriteTicks, SourceRevision)
            VALUES (@Path, @Hash, @Size, @Ticks, 1);
            SELECT last_insert_rowid();
            """,
            new { Path = path, Hash = fileHash, Size = info.Length, Ticks = info.LastWriteTimeUtc.Ticks });
    }

    private static float[] MakeAxisVector(int dim, int axis)
    {
        var v = new float[dim];
        v[axis % dim] = 1f;
        return v;
    }

    private static byte[] ToBytes(float[] v)
    {
        var bytes = new byte[v.Length * sizeof(float)];
        Buffer.BlockCopy(v, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    [Fact]
    public async Task ThreeSourceHybridDeduplication_ResolvesAndDeduplicatesFolderDirectLinkAndCollection()
    {
        var folderDir = Path.Combine(_root, "artist_ref");
        var img1 = CreateDummyImage(Path.Combine("artist_ref", "a1.jpg"));
        var img2 = CreateDummyImage(Path.Combine("artist_ref", "a2.png"));
        var img3 = CreateDummyImage(Path.Combine("gallery", "a3.jpg"));
        var img4 = CreateDummyImage(Path.Combine("gallery", "a4.webp"));

        var entry = await _recogRepo.CreateEntryAsync(LibraryBuildTarget.Artist, "mignon");
        await _recogRepo.BindFolderAsync(entry.Id, folderDir, includeSubdirs: false);

        // img2 overlaps with folder, img3 is new direct link
        await _recogRepo.AddDirectImageLinksAsync(entry.Id, [
            new MediaReference(null, img2),
            new MediaReference(null, img3)
        ]);

        // Collection contains img1 (overlap with folder) + img4 (new)
        var col = await _virtualFolders.CreateAsync(null, "Mignon合集");
        await _virtualFolders.AddMembersAsync(col.Id, [
            new MediaReference(null, img1),
            new MediaReference(null, img4)
        ]);
        await _recogRepo.BindCollectionAsync(entry.Id, col.Id, includeSubdirs: true);

        var detail = await _recogRepo.GetEntryDetailAsync(entry.Id);
        Assert.NotNull(detail);
        Assert.Equal(4, detail!.Summary.DedupSampleCount);
        Assert.Equal(RecognitionEntrySyncState.Pending, detail.Summary.SyncState);

        // Overlapping img2 prioritizes DirectLink so user can see/unlink explicit links
        var img2Sample = detail.ResolvedSamples.Single(s =>
            string.Equals(s.FilePath, Path.GetFullPath(img2), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(RecognitionSampleSourceKind.DirectLink, img2Sample.SourceKind);

        // Deterministic signature across repeat reads
        var detailAgain = await _recogRepo.GetEntryDetailAsync(entry.Id);
        Assert.Equal(detail.Summary.CurrentSignature, detailAgain!.Summary.CurrentSignature);
    }

    [Fact]
    public async Task DynamicCollectionChange_FlipsSyncedEntryToChanged_AndConvertToDirectLinksWorks()
    {
        var img1 = CreateDummyImage(Path.Combine("col_imgs", "c1.jpg"));
        var img2 = CreateDummyImage(Path.Combine("col_imgs", "c2.jpg"));

        var col = await _virtualFolders.CreateAsync(null, "佩丽卡");
        await _virtualFolders.AddMembersAsync(col.Id, [new MediaReference(null, img1)]);

        var entry = await _recogRepo.CreateEntryAsync(LibraryBuildTarget.Character, "佩丽卡（终末地）");
        await _recogRepo.BindCollectionAsync(entry.Id, col.Id, includeSubdirs: true);

        var beforeBuild = (await _recogRepo.GetEntrySummariesAsync(LibraryBuildTarget.Character)).Single();
        await _recogRepo.MarkEntriesBuiltAsync([(entry.Id, beforeBuild.DedupSampleCount, beforeBuild.CurrentSignature, "v0.9")]);

        var synced = (await _recogRepo.GetEntrySummariesAsync(LibraryBuildTarget.Character)).Single();
        Assert.Equal(RecognitionEntrySyncState.Synced, synced.SyncState);

        // Adding img2 to VirtualFolder must flip SyncState -> Changed without touching any build service
        await _virtualFolders.AddMembersAsync(col.Id, [new MediaReference(null, img2)]);
        var changed = (await _recogRepo.GetEntrySummariesAsync(LibraryBuildTarget.Character)).Single();
        Assert.Equal(RecognitionEntrySyncState.Changed, changed.SyncState);
        Assert.Equal(2, changed.DedupSampleCount);

        // Convert collection link into static direct links
        int converted = await _recogRepo.ConvertCollectionToDirectLinksAsync(entry.Id, col.Id, includeSubdirs: true);
        Assert.Equal(2, converted);

        var detail = await _recogRepo.GetEntryDetailAsync(entry.Id);
        Assert.Empty(detail!.Collections);
        Assert.Equal(2, detail.DirectLinks.Count);
        Assert.Equal(2, detail.Summary.DedupSampleCount);
    }

    [Fact]
    public async Task UnlinkAndDeleteEntry_NeverDeletesFilesOnDisk()
    {
        var img1 = CreateDummyImage(Path.Combine("safe", "keep1.jpg"));
        var img2 = CreateDummyImage(Path.Combine("safe", "keep2.jpg"));

        var entry = await _recogRepo.CreateEntryAsync(LibraryBuildTarget.Artist, "SafeArtist");
        await _recogRepo.AddDirectImageLinksAsync(entry.Id, [
            new MediaReference(null, img1),
            new MediaReference(null, img2)
        ]);

        var detail = await _recogRepo.GetEntryDetailAsync(entry.Id);
        var link1 = detail!.DirectLinks.First();
        await _recogRepo.RemoveDirectImageLinkAsync(entry.Id, link1.ImageMetaId);
        await _recogRepo.DeleteEntryAsync(entry.Id);

        Assert.True(File.Exists(img1));
        Assert.True(File.Exists(img2));
        Assert.Empty(await _recogRepo.GetEntrySummariesAsync(LibraryBuildTarget.Artist));
    }

    [Fact]
    public async Task GetReusableEmbeddingsByPathsAsync_HandlesKaloscopeAndLegacyNullablePixai_AndRejectsModifiedFiles()
    {
        var kalPath = CreateDummyImage(Path.Combine("cache", "kal.jpg"), [1, 2, 3, 4, 5]);
        var pixaiPath = CreateDummyImage(Path.Combine("cache", "pix.jpg"), [6, 7, 8, 9, 10, 11]);
        var stalePath = CreateDummyImage(Path.Combine("cache", "stale.jpg"), [12, 13, 14]);

        long kalId = await InsertImageMetaAsync(kalPath, "hash_kal");
        long pixaiId = await InsertImageMetaAsync(pixaiPath, "hash_pix");
        long staleId = await InsertImageMetaAsync(stalePath, "hash_stale");

        var kalInfo = new FileInfo(kalPath);
        var staleInfo = new FileInfo(stalePath);

        using (var conn = _factory.CreateConnection())
        {
            // Kaloscope v1 with explicit SourceFileSize & SourceLastWriteTicks
            await conn.ExecuteAsync("""
                INSERT INTO ImageEmbedding
                    (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob, FileHash, SourceFileSize, SourceLastWriteTicks)
                VALUES (@Id, 'kaloscope3', 'v1', 256, @Blob, 'hash_kal', @Size, @Ticks)
                """,
                new
                {
                    Id = kalId,
                    Blob = ToBytes(MakeAxisVector(256, 3)),
                    Size = kalInfo.Length,
                    Ticks = kalInfo.LastWriteTimeUtc.Ticks
                });

            // Legacy PixAI v0.9 row with NULL SourceFileSize / SourceLastWriteTicks
            await conn.ExecuteAsync("""
                INSERT INTO ImageEmbedding
                    (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob, FileHash, SourceFileSize, SourceLastWriteTicks)
                VALUES (@Id, 'pixai', 'v0.9', 1024, @Blob, NULL, NULL, NULL)
                """,
                new { Id = pixaiId, Blob = ToBytes(MakeAxisVector(1024, 7)) });

            // Stale PixAI row whose file will be modified on disk
            await conn.ExecuteAsync("""
                INSERT INTO ImageEmbedding
                    (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob, FileHash, SourceFileSize, SourceLastWriteTicks)
                VALUES (@Id, 'pixai', 'v0.9', 1024, @Blob, NULL, @Size, @Ticks)
                """,
                new
                {
                    Id = staleId,
                    Blob = ToBytes(MakeAxisVector(1024, 9)),
                    Size = staleInfo.Length,
                    Ticks = staleInfo.LastWriteTimeUtc.Ticks
                });
        }

        // Mutate stalePath on disk
        File.WriteAllBytes(stalePath, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);

        var kalCached = await _embeddingRepo.GetReusableEmbeddingsByPathsAsync("kaloscope3", "v1", [kalPath]);
        Assert.Single(kalCached);
        Assert.Equal(256, kalCached[kalPath].Length);
        Assert.Equal(1f, kalCached[kalPath][3], 4);

        var pixaiCached = await _embeddingRepo.GetReusableEmbeddingsByPathsAsync("pixai", "v0.9", [pixaiPath, stalePath]);
        Assert.Single(pixaiCached);
        Assert.True(pixaiCached.ContainsKey(pixaiPath));
        Assert.False(pixaiCached.ContainsKey(stalePath));
        Assert.Equal(1024, pixaiCached[pixaiPath].Length);
        Assert.Equal(1f, pixaiCached[pixaiPath][7], 4);
    }

    [Fact]
    public async Task BuildEntriesAsync_ReusesCachedVectorsWithoutModelLoad_AndSupportsCheckpointCancel_AndStoreRenameDelete()
    {
        var cacheDir = Path.Combine(_root, "app_cache");
        Directory.CreateDirectory(cacheDir);
        var thumbCache = new StubThumbCache(cacheDir);
        var chineseLib = new ChineseTagLibrary();
        var artistStore = new ArtistEmbeddingStore(KaloscopeArtistConstants.EmbeddingDim);
        var characterStore = new CharacterEmbeddingStore();

        var p1 = CreateDummyImage(Path.Combine("chars", "c1.jpg"), [1, 2, 3]);
        var p2 = CreateDummyImage(Path.Combine("chars", "c2.jpg"), [4, 5, 6]);
        var p3 = CreateDummyImage(Path.Combine("chars", "c3.jpg"), [7, 8, 9]);

        long id1 = await InsertImageMetaAsync(p1);
        long id2 = await InsertImageMetaAsync(p2);
        long id3 = await InsertImageMetaAsync(p3);

        // Seed cached PixAI vectors for all 3 images
        using (var conn = _factory.CreateConnection())
        {
            await conn.ExecuteAsync("""
                INSERT INTO ImageEmbedding (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob)
                VALUES (@Id, 'pixai', 'v0.9', 1024, @Blob)
                """, new { Id = id1, Blob = ToBytes(MakeAxisVector(1024, 0)) });
            await conn.ExecuteAsync("""
                INSERT INTO ImageEmbedding (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob)
                VALUES (@Id, 'pixai', 'v0.9', 1024, @Blob)
                """, new { Id = id2, Blob = ToBytes(MakeAxisVector(1024, 0)) });
            await conn.ExecuteAsync("""
                INSERT INTO ImageEmbedding (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob)
                VALUES (@Id, 'pixai', 'v0.9', 1024, @Blob)
                """, new { Id = id3, Blob = ToBytes(MakeAxisVector(1024, 1)) });
        }

        var entryA = await _recogRepo.CreateEntryAsync(LibraryBuildTarget.Character, "RoleA");
        await _recogRepo.AddDirectImageLinksAsync(entryA.Id, [new MediaReference(id1, p1), new MediaReference(id2, p2)]);

        // Throwing extractor proves BuildEntriesAsync completes with ZERO ONNX load/inference
        var throwingExtractor = new ThrowingOnnxExtractor();
        var builder = new LibraryBuilderService(
            throwingExtractor,
            artistStore,
            characterStore,
            chineseLib,
            thumbCache,
            kaloscopeArtistService: null,
            recognitionLibraryRepo: _recogRepo,
            embeddingRepo: _embeddingRepo);

        var buildRes = await builder.BuildEntriesAsync(
            new HybridLibraryBuildRequest(LibraryBuildTarget.Character, EntryIds: [entryA.Id]));

        Assert.True(buildRes.Completed);
        Assert.Equal(1, buildRes.BuiltCount);
        Assert.Equal(1, characterStore.Count);
        Assert.True(characterStore.Characters.ContainsKey("RoleA"));

        var afterBuild = (await _recogRepo.GetEntrySummariesAsync(LibraryBuildTarget.Character)).Single();
        Assert.Equal(RecognitionEntrySyncState.Synced, afterBuild.SyncState);

        // Rename keeps SyncState == Synced and persists across store reload
        await _recogRepo.RenameEntryAsync(entryA.Id, "RoleA_Renamed");
        await builder.RenameEntryInStoreAsync(LibraryBuildTarget.Character, "RoleA", "RoleA_Renamed");
        var afterRename = (await _recogRepo.GetEntrySummariesAsync(LibraryBuildTarget.Character)).Single();
        Assert.Equal(RecognitionEntrySyncState.Synced, afterRename.SyncState);

        var reloadedCharStore = new CharacterEmbeddingStore();
        reloadedCharStore.LoadVersioned(Path.Combine(cacheDir, "models", "character_store"));
        Assert.True(reloadedCharStore.Characters.ContainsKey("RoleA_Renamed"));
        Assert.False(reloadedCharStore.Characters.ContainsKey("RoleA"));

        // Now test checkpoint cancellation: create RoleB & RoleC with CheckpointInterval = 1 and cancel after first progress report
        var entryB = await _recogRepo.CreateEntryAsync(LibraryBuildTarget.Character, "RoleB");
        await _recogRepo.AddDirectImageLinksAsync(entryB.Id, [new MediaReference(id3, p3)]);
        var entryC = await _recogRepo.CreateEntryAsync(LibraryBuildTarget.Character, "RoleC");
        await _recogRepo.AddDirectImageLinksAsync(entryC.Id, [new MediaReference(id2, p2)]);

        using var cts = new CancellationTokenSource();
        int reportCount = 0;
        var cancelProgress = new Progress<LibraryBuildProgress>(p =>
        {
            if (p.TotalCount > 0 && Interlocked.Increment(ref reportCount) >= 2)
                cts.Cancel();
        });

        // Use Synchronous/inline reporter via custom IProgress so cancellation deterministically fires right after RoleB starts or checkpoints
        var syncCts = new CancellationTokenSource();
        int startedItems = 0;
        var inlineProgress = new InlineProgress<LibraryBuildProgress>(p =>
        {
            if (p.TotalCount == 2 && p.CurrentIndex == 2 && Interlocked.Increment(ref startedItems) == 1)
                syncCts.Cancel();
        });

        var cancelRes = await builder.BuildEntriesAsync(
            new HybridLibraryBuildRequest(
                LibraryBuildTarget.Character,
                EntryIds: null,
                CheckpointInterval: 1,
                CommitProgressOnCancel: true),
            inlineProgress,
            syncCts.Token);

        Assert.True(cancelRes.Cancelled);
        Assert.True(cancelRes.BuiltCount >= 1);

        var listAfterCancel = await _recogRepo.GetEntrySummariesAsync(LibraryBuildTarget.Character);
        Assert.Equal(RecognitionEntrySyncState.Synced, listAfterCancel.Single(x => x.Name == "RoleB").SyncState);
        Assert.Equal(RecognitionEntrySyncState.Pending, listAfterCancel.Single(x => x.Name == "RoleC").SyncState);

        // Delete persists removal across store reload
        await _recogRepo.DeleteEntryAsync(entryB.Id);
        await builder.RemoveEntryFromStoreAsync(LibraryBuildTarget.Character, "RoleB");
        var reloadedAfterDelete = new CharacterEmbeddingStore();
        reloadedAfterDelete.LoadVersioned(Path.Combine(cacheDir, "models", "character_store"));
        Assert.False(reloadedAfterDelete.Characters.ContainsKey("RoleB"));
    }

    [Fact]
    public async Task CharacterMatchingService_GlobalNullFolder_RematchesAllCachedPixaiVectors()
    {
        var pA = CreateDummyImage(Path.Combine("dir_a", "a.jpg"));
        var pB = CreateDummyImage(Path.Combine("dir_b", "b.jpg"));
        long idA = await InsertImageMetaAsync(pA);
        long idB = await InsertImageMetaAsync(pB);

        using (var conn = _factory.CreateConnection())
        {
            await conn.ExecuteAsync("""
                INSERT INTO ImageEmbedding (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob)
                VALUES (@Id, 'pixai', 'v0.9', 1024, @Blob)
                """, new { Id = idA, Blob = ToBytes(MakeAxisVector(1024, 5)) });
            await conn.ExecuteAsync("""
                INSERT INTO ImageEmbedding (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob)
                VALUES (@Id, 'pixai', 'v0.9', 1024, @Blob)
                """, new { Id = idB, Blob = ToBytes(MakeAxisVector(1024, 5)) });
        }

        var charStore = new CharacterEmbeddingStore();
        charStore.Add("佩丽卡", MakeAxisVector(1024, 5), imageCount: 10);

        var metaRepo = new ImageMetaRepository(_factory);
        var matcher = new CharacterMatchingService(metaRepo, _embeddingRepo, charStore);

        var res = await matcher.MatchCharactersAsync(
            new CharacterMatchRequest(FolderPath: null, MatchThreshold: 0.50, MaxMatchesPerImage: 1));

        Assert.True(res.Completed);
        Assert.Equal(2, res.TotalImages);
        Assert.Equal(2, res.MatchedCount);
        Assert.Equal(2, res.WrittenTagsCount);

        var hits = await _embeddingRepo.GetTagHitCountsBySourceAsync(["CharacterEmbedding"]);
        Assert.Equal(2, hits["佩丽卡"]);
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class ThrowingOnnxExtractor : IImageEmbeddingExtractor
    {
        public bool IsModelLoaded => false;

        public Task LoadModelAsync(string modelPath, CancellationToken ct = default)
            => throw new InvalidOperationException("LoadModelAsync should not be called when all embeddings hit cache.");

        public Task<float[]?> GetEmbeddingAsync(string imagePath)
            => throw new InvalidOperationException("GetEmbeddingAsync should not be called when all embeddings hit cache.");

        public Task<List<float[]>> GetEmbeddingsBatchAsync(List<string> imagePaths)
            => throw new InvalidOperationException("GetEmbeddingsBatchAsync should not be called when all embeddings hit cache.");
    }

    private sealed class StubThumbCache(string cacheDir) : IThumbnailCacheService
    {
        public string CacheDirectory { get; set; } = cacheDir;
        public long EstimatedMemoryBytes => 0;
        public Task<(byte[]? Data, int Width, int Height)> GetOrCreateThumbnailAsync(string filePath, int decodeWidth, CancellationToken ct = default)
            => Task.FromResult<(byte[]?, int, int)>((null, 0, 0));
        public Task ClearAsync() => Task.CompletedTask;
        public void Trim(long maxBytes, string? protectedKey = null) { }
        public void MoveDiskCache(string oldPath, string newPath) { }
        public void InvalidateThumbnail(string filePath) { }
        public (int Width, int Height) GetDimensions(string filePath) => (64, 64);
        public (int Width, int Height) GetDimensionsOrUnknown(string filePath) => (64, 64);
        public byte[]? DecodeForHashInput(string filePath, int maxSize = 256) => null;
        public Task<Dictionary<string, (int Width, int Height)>> GetCachedDimensionsAsync(IReadOnlyCollection<string> filePaths, CancellationToken ct = default)
            => Task.FromResult(new Dictionary<string, (int Width, int Height)>());
    }
}
