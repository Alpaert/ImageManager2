using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Services.Inference;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class KaloscopeArtistTests : IDisposable
{
    private const string RealModelsRoot = @"G:\ImageManagerCarche\models";
    private readonly string _testRoot;

    public KaloscopeArtistTests()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            "ImageManager2-KaloscopeArtistTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup race conditions on Windows.
        }
    }

    [Fact]
    public void KaloscopeImagePreprocessor_HandlesAlphaAndExifAndDimensions()
    {
        // 1. Fully transparent RGBA PNG should composite cleanly onto white -> ImageNet normalized (1 - mean) / std.
        var transparentPngPath = Path.Combine(_testRoot, "transparent.png");
        using (var bmp = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            bmp.Erase(new SKColor(12, 34, 56, 0));
            SaveBitmap(bmp, transparentPngPath, SKEncodedImageFormat.Png, 100);
        }

        var transparentTensor = KaloscopeImagePreprocessor.PreprocessSingle(transparentPngPath);
        Assert.NotNull(transparentTensor);
        Assert.Equal(new[] { 1, 3, 512, 512 }, transparentTensor!.Dimensions.ToArray());

        float expectedWhiteR = (1f - 0.485f) / 0.229f;
        float expectedWhiteG = (1f - 0.456f) / 0.224f;
        float expectedWhiteB = (1f - 0.406f) / 0.225f;

        var span = transparentTensor.Buffer.Span;
        int plane = 512 * 512;
        for (int i = 0; i < span.Length; i++)
            Assert.True(float.IsFinite(span[i]));

        Assert.InRange(span[0], expectedWhiteR - 1e-4f, expectedWhiteR + 1e-4f);
        Assert.InRange(span[plane], expectedWhiteG - 1e-4f, expectedWhiteG + 1e-4f);
        Assert.InRange(span[2 * plane], expectedWhiteB - 1e-4f, expectedWhiteB + 1e-4f);
        Assert.InRange(span[plane / 2], expectedWhiteR - 1e-4f, expectedWhiteR + 1e-4f);

        // 2. Large rectangular JPEG exercises native JPEG 2x scaling + Resize(512) + CenterCrop(512).
        var rectJpgPath = Path.Combine(_testRoot, "rect_large.jpg");
        using (var bmp = new SKBitmap(2048, 1024, SKColorType.Rgba8888, SKAlphaType.Opaque))
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(40, 120, 200));
            SaveBitmap(bmp, rectJpgPath, SKEncodedImageFormat.Jpeg, 92);
        }

        var rectBuf = new float[KaloscopeImagePreprocessor.TensorFloatLength];
        Assert.True(KaloscopeImagePreprocessor.TryPreprocessToBuffer(rectJpgPath, rectBuf));
        Assert.All(rectBuf, v => Assert.True(float.IsFinite(v)));

        // 3. Direct bitmap path: BGRA Premul + EXIF RightTop (90 deg CW) and LeftTop (transpose)
        // Top half pure red, bottom half pure blue -> after 90 deg CW, left half is blue and right half is red.
        using (var orientBmp = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul)))
        using (var canvas = new SKCanvas(orientBmp))
        {
            canvas.DrawRect(0, 0, 64, 32, new SKPaint { Color = new SKColor(255, 0, 0, 255) });
            canvas.DrawRect(0, 32, 64, 32, new SKPaint { Color = new SKColor(0, 0, 255, 255) });

            var rotBuf = new float[KaloscopeImagePreprocessor.TensorFloatLength];
            Assert.True(KaloscopeImagePreprocessor.TryPreprocessBitmapToBuffer(orientBmp, SKEncodedOrigin.RightTop, rotBuf));

            // Right center pixel (x=450, y=256) should be red (high R, low B).
            int rightIdx = 256 * 512 + 450;
            Assert.True(rotBuf[rightIdx] > 1.5f);
            Assert.True(rotBuf[2 * plane + rightIdx] < -1.0f);

            // Left center pixel (x=60, y=256) should be blue (low R, high B).
            int leftIdx = 256 * 512 + 60;
            Assert.True(rotBuf[leftIdx] < -1.5f);
            Assert.True(rotBuf[2 * plane + leftIdx] > 1.5f);

            // LeftTop (transpose): top half (y<32) becomes left half (x<32) -> left red, right blue.
            var transBuf = new float[KaloscopeImagePreprocessor.TensorFloatLength];
            Assert.True(KaloscopeImagePreprocessor.TryPreprocessBitmapToBuffer(orientBmp, SKEncodedOrigin.LeftTop, transBuf));
            Assert.True(transBuf[leftIdx] > 1.5f);
            Assert.True(transBuf[2 * plane + rightIdx] > 1.5f);
        }
    }

    [Fact]
    public void ArtistEmbeddingStore_SearchWithMargin_AndLegacy1024MismatchGuard()
    {
        var store = new ArtistEmbeddingStore(); // Default 256d
        Assert.Equal(KaloscopeArtistConstants.EmbeddingDim, store.ExpectedEmbeddingDim);
        Assert.True(store.IsDimensionCompatible);
        Assert.False(store.IsLegacyDimensionMismatch);

        var vecA = MakeAxisVector(256, 0);
        var vecB = MakeAxisVector(256, 1);

        // Single-artist store should pass margin guard even with strict minMargin.
        store.Add("ArtistA", vecA, imageCount: 3);
        var singleMatch = store.SearchWithMargin(vecA, minSimilarity: 0.80, minMargin: 0.20);
        Assert.NotNull(singleMatch);
        Assert.Equal("ArtistA", singleMatch!.ArtistName);
        Assert.InRange(singleMatch.Top1Similarity, 0.999, 1.001);
        Assert.Equal(0.0, singleMatch.Top2Similarity);
        Assert.InRange(singleMatch.Margin, 0.999, 1.001);

        // Add second artist and test Top1+Margin pass vs Margin reject vs Similarity reject.
        store.Add("ArtistB", vecB, imageCount: 4);

        var queryClear = CombineAndNormalize(vecA, 0.95f, vecB, 0.312f); // simA ~ 0.95, simB ~ 0.312, margin ~ 0.64
        var clearMatch = store.SearchWithMargin(queryClear, minSimilarity: 0.62, minMargin: 0.05);
        Assert.NotNull(clearMatch);
        Assert.Equal("ArtistA", clearMatch!.ArtistName);
        Assert.True(clearMatch.Margin >= 0.50);

        var queryAmbiguous = CombineAndNormalize(vecA, 0.72f, vecB, 0.694f); // simA ~ 0.72, simB ~ 0.694, margin ~ 0.026
        var rejectedByMargin = store.SearchWithMargin(queryAmbiguous, minSimilarity: 0.62, minMargin: 0.05);
        Assert.Null(rejectedByMargin);

        var queryLowSim = MakeAxisVector(256, 2); // Orthogonal to both A and B (sim = 0)
        Assert.Null(store.SearchWithMargin(queryLowSim, minSimilarity: 0.62, minMargin: 0.05));

        // Legacy 1024d snapshot saved & loaded -> sets IsLegacyDimensionMismatch and safely returns null on search.
        var legacyDir = Path.Combine(_testRoot, "legacy_artist_store");
        var legacyVersionDir = Path.Combine(legacyDir, "v_legacy_1024");
        Directory.CreateDirectory(legacyVersionDir);
        var legacySnap = new ArtistStoreSnapshot(
            "v_legacy_1024",
            new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["LegacyArtist"] = MakeAxisVector(1024, 0)
            },
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["LegacyArtist"] = 10
            },
            embeddingDim: 1024);

        var legacyBin = Path.Combine(legacyVersionDir, "artist_embeddings.bin");
        ArtistEmbeddingStore.SaveSnapshotToFile(legacySnap, legacyBin);
        File.WriteAllText(Path.Combine(legacyDir, "current.version"), "v_legacy_1024");

        store.LoadVersioned(legacyDir);

        Assert.Equal(1, store.Count);
        Assert.Equal(256, store.ExpectedEmbeddingDim);
        Assert.Equal(1024, store.LoadedEmbeddingDim);
        Assert.False(store.IsDimensionCompatible);
        Assert.True(store.IsLegacyDimensionMismatch);

        // Both 256d and 1024d queries must return null without throwing.
        Assert.Null(store.Search(MakeAxisVector(256, 0), minSimilarity: 0.1));
        Assert.Null(store.Search(MakeAxisVector(1024, 0), minSimilarity: 0.1));
        Assert.Null(store.SearchWithMargin(MakeAxisVector(256, 0), minSimilarity: 0.1, minMargin: 0.0));
        Assert.Null(store.SearchWithMargin(MakeAxisVector(1024, 0), minSimilarity: 0.1, minMargin: 0.0));
    }

    [Fact]
    public async Task LibraryBuilderService_ArtistTarget_UsesKaloscope256_L2BeforeMean_AndRebuildsLegacy1024()
    {
        var cacheDir = Path.Combine(_testRoot, "cache_lib");
        var refDir = Path.Combine(_testRoot, "artist_refs");
        var artistDir = Path.Combine(refDir, "ArtistNormTest");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(artistDir);

        var img1 = CreateSolidImageFile(artistDir, "img1.jpg", SKColors.CornflowerBlue);
        var img2 = CreateSolidImageFile(artistDir, "img2.jpg", SKColors.MediumSeaGreen);

        var artistStore = new ArtistEmbeddingStore(); // Expected 256d
        var characterStore = new CharacterEmbeddingStore();
        var chineseLib = new ChineseTagLibrary();
        var thumbCache = new StubThumbnailCacheService(cacheDir);
        var dummyPixai = new StubPixaiExtractor();

        // Pre-populate legacy 1024d snapshot with SAME artist name & SAME image count (2).
        // Builder must NOT skip it because snapshot dim (1024) != Kaloscope target dim (256).
        artistStore.SwapSnapshot(new ArtistStoreSnapshot(
            "v_old_1024",
            new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["ArtistNormTest"] = MakeAxisVector(1024, 0)
            },
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["ArtistNormTest"] = 2
            },
            embeddingDim: 1024));
        Assert.True(artistStore.IsLegacyDimensionMismatch);

        // Unequal-norm vectors: [10, 0, ...] and [0, 1, ...].
        // With L2-before-mean: [1, 0, ...] + [0, 1, ...] -> mean [0.5, 0.5, ...] -> normalized [0.7071, 0.7071, ...].
        var vec1 = new float[256];
        vec1[0] = 10f;
        var vec2 = new float[256];
        vec2[1] = 1f;

        var fakeKaloscope = new FakeKaloscopeArtistService(
            isAvailable: true,
            inferFunc: path =>
            {
                if (path.EndsWith("img1.jpg", StringComparison.OrdinalIgnoreCase))
                    return new KaloscopeInferenceResult(vec1, 10, 0.9f, "artist_10");
                return new KaloscopeInferenceResult(vec2, 10, 0.8f, "artist_10");
            });

        var builder = new LibraryBuilderService(
            dummyPixai,
            artistStore,
            characterStore,
            chineseLib,
            thumbCache,
            fakeKaloscope);

        var result = await builder.BuildLibraryAsync(
            new LibraryBuildRequest(refDir, LibraryBuildTarget.Artist, BatchSize: 4));

        Assert.True(result.Completed);
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.BuiltCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(1, artistStore.Count);
        Assert.Equal(256, artistStore.LoadedEmbeddingDim);
        Assert.True(artistStore.IsDimensionCompatible);
        Assert.False(artistStore.IsLegacyDimensionMismatch);
        Assert.Equal(2, artistStore.GetImageCount("ArtistNormTest"));
        Assert.Equal(0, dummyPixai.LoadCalls);

        var centroid = artistStore.Artists["ArtistNormTest"];
        Assert.Equal(256, centroid.Length);
        float invSqrt2 = 1f / MathF.Sqrt(2f);
        Assert.InRange(centroid[0], invSqrt2 - 1e-4f, invSqrt2 + 1e-4f);
        Assert.InRange(centroid[1], invSqrt2 - 1e-4f, invSqrt2 + 1e-4f);

        // Verify manifest.json metadata
        var storeDir = Path.Combine(cacheDir, "models", "artist_store");
        var activeVersion = File.ReadAllText(Path.Combine(storeDir, "current.version")).Trim();
        var manifestJson = File.ReadAllText(Path.Combine(storeDir, activeVersion, "manifest.json"));
        using var doc = JsonDocument.Parse(manifestJson);
        Assert.Equal(256, doc.RootElement.GetProperty("EmbeddingDim").GetInt32());
        Assert.Equal(KaloscopeArtistConstants.ModelKey, doc.RootElement.GetProperty("ModelKey").GetString());
        Assert.Equal(KaloscopeArtistConstants.ModelVersion, doc.RootElement.GetProperty("ModelVersion").GetString());
    }

    [Fact]
    public async Task ImageEmbeddingRepository_PredictionUpsertAndTagSourceIsolation()
    {
        var dbPath = Path.Combine(_testRoot, "repo_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var suppressionRepo = new CharacterTagSuppressionRepository(dbFactory);
        var embeddingRepo = new ImageEmbeddingRepository(dbFactory, suppressionRepo);

        var folderActive = Path.Combine(_testRoot, "active_folder");
        var folderSub = Path.Combine(folderActive, "sub");
        var folderArchived = Path.Combine(_testRoot, "archived_folder");
        Directory.CreateDirectory(folderSub);
        Directory.CreateDirectory(folderArchived);

        var img1Path = CreateSolidImageFile(folderActive, "a.jpg", SKColors.Crimson);
        var img2Path = CreateSolidImageFile(folderSub, "b.jpg", SKColors.DodgerBlue);
        var imgArchPath = CreateSolidImageFile(folderArchived, "c.jpg", SKColors.Gold);

        var info1 = new FileInfo(img1Path);
        var info2 = new FileInfo(img2Path);
        var infoArch = new FileInfo(imgArchPath);

        long activeFolderId, archivedFolderId;
        using (var conn = dbFactory.CreateConnection())
        {
            activeFolderId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO Folder (Path, IsArchived) VALUES (@Path, 0); SELECT last_insert_rowid();",
                new { Path = folderActive });
            archivedFolderId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO Folder (Path, IsArchived) VALUES (@Path, 1); SELECT last_insert_rowid();",
                new { Path = folderArchived });
        }

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, img1Path, info1.Length, info1.LastWriteTimeUtc.Ticks, activeFolderId, sourceRevision: 2);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, img2Path, info2.Length, info2.LastWriteTimeUtc.Ticks, activeFolderId, sourceRevision: 1);
        var idArch = await InsertMetaAsync(metaRepo, dbFactory, imgArchPath, infoArch.Length, infoArch.LastWriteTimeUtc.Ticks, archivedFolderId, sourceRevision: 1);

        // Seed Manual & AutoTag on id1
        await InsertTagAsync(dbFactory, id1, "my_manual_tag", "Manual");
        await InsertTagAsync(dbFactory, id1, "1girl", "AutoTag");

        // Upsert valid embedding + prediction for id1
        var emb1 = MakeAxisVector(256, 3);
        await embeddingRepo.UpsertSearchBatchAsync(
            new[] { new SearchEmbeddingWrite(id1, info1.Length, info1.LastWriteTimeUtc.Ticks, emb1, SourceRevision: 2) },
            KaloscopeArtistConstants.ModelKey,
            KaloscopeArtistConstants.ModelVersion);

        await embeddingRepo.UpsertArtistPredictionBatchAsync(
            new[] { new ArtistPredictionWrite(id1, Top1ClassId: 42, Top1Prob: 0.87f, FileHash: "h1", info1.Length, info1.LastWriteTimeUtc.Ticks, SourceRevision: 2) },
            KaloscopeArtistConstants.ModelVersion);

        // Stale revision prediction must be ignored
        await embeddingRepo.UpsertArtistPredictionBatchAsync(
            new[] { new ArtistPredictionWrite(id1, Top1ClassId: 99, Top1Prob: 0.11f, FileHash: "h1", info1.Length, info1.LastWriteTimeUtc.Ticks, SourceRevision: 999) },
            KaloscopeArtistConstants.ModelVersion);

        var validIds = await embeddingRepo.GetValidKaloscopeImageIdsAsync(
            new[] { id1, id2, idArch },
            KaloscopeArtistConstants.ModelVersion);
        Assert.Single(validIds);
        Assert.Contains(id1, validIds);

        // Candidates: null folder excludes archived folder
        var allActive = await embeddingRepo.GetKaloscopeCandidatesAsync(null, recursive: true, KaloscopeArtistConstants.ModelVersion);
        Assert.Equal(2, allActive.Count);
        Assert.DoesNotContain(allActive, c => c.ImageMetaId == idArch);

        var c1 = Assert.Single(allActive, c => c.ImageMetaId == id1);
        Assert.True(c1.HasValidEmbedding);
        Assert.True(c1.HasValidPrediction);
        Assert.Equal(42, c1.CachedTop1ClassId);
        Assert.InRange(c1.CachedTop1Prob!.Value, 0.869f, 0.871f);
        Assert.Equal(256, c1.CachedEmbedding!.Length);

        // Non-recursive folder query excludes subfolder image
        var nonRec = await embeddingRepo.GetKaloscopeCandidatesAsync(folderActive, recursive: false, KaloscopeArtistConstants.ModelVersion);
        Assert.Single(nonRec);
        Assert.Equal(id1, nonRec[0].ImageMetaId);

        // Tag replacement: KaloscopeArtist added, Manual & AutoTag preserved
        int written1 = await embeddingRepo.ReplaceKaloscopeArtistTagsAsync(new[]
        {
            new KaloscopeTagReplacement(id1, SourceRevision: 2, TagName: "ArtistSelf", TagSource: KaloscopeArtistConstants.SelfTrainedTagSource)
        });
        Assert.Equal(1, written1);
        var tagsAfter1 = await GetImageTagsAsync(dbFactory, id1);
        Assert.Contains(("my_manual_tag", "Manual"), tagsAfter1);
        Assert.Contains(("1girl", "AutoTag"), tagsAfter1);
        Assert.Contains(("ArtistSelf", KaloscopeArtistConstants.SelfTrainedTagSource), tagsAfter1);

        // Stale SourceRevision must be rejected without deleting or modifying existing Kaloscope tag
        int writtenStale = await embeddingRepo.ReplaceKaloscopeArtistTagsAsync(new[]
        {
            new KaloscopeTagReplacement(id1, SourceRevision: 999, TagName: "ShouldNotWrite", TagSource: KaloscopeArtistConstants.BuiltInTagSource)
        });
        Assert.Equal(0, writtenStale);
        var tagsAfterStale = await GetImageTagsAsync(dbFactory, id1);
        Assert.Contains(("ArtistSelf", KaloscopeArtistConstants.SelfTrainedTagSource), tagsAfterStale);
        Assert.DoesNotContain(tagsAfterStale, t => t.Name == "ShouldNotWrite");

        // Replace with KaloscopeBuiltInArtist -> removes KaloscopeArtist, keeps Manual & AutoTag
        int written2 = await embeddingRepo.ReplaceKaloscopeArtistTagsAsync(new[]
        {
            new KaloscopeTagReplacement(id1, SourceRevision: 2, TagName: "BuiltInArt", TagSource: KaloscopeArtistConstants.BuiltInTagSource)
        });
        Assert.Equal(1, written2);
        var tagsAfter2 = await GetImageTagsAsync(dbFactory, id1);
        Assert.Contains(("my_manual_tag", "Manual"), tagsAfter2);
        Assert.Contains(("1girl", "AutoTag"), tagsAfter2);
        Assert.DoesNotContain(tagsAfter2, t => t.Name == "ArtistSelf");
        Assert.Contains(("BuiltInArt", KaloscopeArtistConstants.BuiltInTagSource), tagsAfter2);

        // Clear Kaloscope tag (null TagName) -> Manual & AutoTag still survive
        int writtenClear = await embeddingRepo.ReplaceKaloscopeArtistTagsAsync(new[]
        {
            new KaloscopeTagReplacement(id1, SourceRevision: 2, TagName: null, TagSource: null)
        });
        Assert.Equal(0, writtenClear);
        var tagsAfterClear = await GetImageTagsAsync(dbFactory, id1);
        Assert.Equal(2, tagsAfterClear.Count);
        Assert.Contains(("my_manual_tag", "Manual"), tagsAfterClear);
        Assert.Contains(("1girl", "AutoTag"), tagsAfterClear);

        // Mutating FileSize invalidates GetValidKaloscopeImageIdsAsync
        using (var conn = dbFactory.CreateConnection())
        {
            await conn.ExecuteAsync("UPDATE ImageMeta SET FileSize = FileSize + 1 WHERE Id = @Id", new { Id = id1 });
        }
        var validAfterResize = await embeddingRepo.GetValidKaloscopeImageIdsAsync(new[] { id1 }, KaloscopeArtistConstants.ModelVersion);
        Assert.Empty(validAfterResize);
    }

    [Fact]
    public async Task ArtistMatchingService_AllThreeModes_AndCancellation()
    {
        var dbPath = Path.Combine(_testRoot, "matching_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var embeddingRepo = new ImageEmbeddingRepository(dbFactory, new CharacterTagSuppressionRepository(dbFactory));
        var artistStore = new ArtistEmbeddingStore();
        var chineseLib = new ChineseTagLibrary();

        var vecSelfA = MakeAxisVector(256, 0);
        var vecSelfB = MakeAxisVector(256, 1);
        var vecOther = MakeAxisVector(256, 5);
        artistStore.Add("SelfArtistA", vecSelfA, 5);
        artistStore.Add("SelfArtistB", vecSelfB, 5);

        var folder = Path.Combine(_testRoot, "match_folder");
        Directory.CreateDirectory(folder);
        var path1 = CreateSolidImageFile(folder, "img1.jpg", SKColors.Red);
        var path2 = CreateSolidImageFile(folder, "img2.jpg", SKColors.Green);
        var path3 = CreateSolidImageFile(folder, "img3.jpg", SKColors.Blue);

        var fi1 = new FileInfo(path1);
        var fi2 = new FileInfo(path2);
        var fi3 = new FileInfo(path3);

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, path1, fi1.Length, fi1.LastWriteTimeUtc.Ticks, folderId: null, sourceRevision: 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, path2, fi2.Length, fi2.LastWriteTimeUtc.Ticks, folderId: null, sourceRevision: 1);

        var fakeKaloscope = new FakeKaloscopeArtistService(
            isAvailable: true,
            builtInNames: new Dictionary<int, string>
            {
                [100] = "builtin_artist_100",
                [200] = "builtin_artist_200"
            },
            inferFunc: path =>
            {
                if (path.EndsWith("img1.jpg", StringComparison.OrdinalIgnoreCase))
                {
                    // Strongly matches SelfArtistA (sim ~ 0.90 vs SelfArtistB ~ 0.43)
                    return new KaloscopeInferenceResult(
                        CombineAndNormalize(vecSelfA, 0.90f, vecSelfB, 0.436f),
                        Top1ClassId: 100,
                        Top1Prob: 0.70f,
                        Top1ArtistName: "builtin_artist_100");
                }
                // Orthogonal to self-trained store, high built-in prob
                return new KaloscopeInferenceResult(
                    vecOther,
                    Top1ClassId: 200,
                    Top1Prob: 0.82f,
                    Top1ArtistName: "builtin_artist_200");
            });

        var service = new ArtistMatchingService(embeddingRepo, fakeKaloscope, artistStore, chineseLib);

        // Mode 1: ComputeMissingAndMatch -> computes id1 & id2, persists cache, writes tags, releases session.
        var res1 = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.ComputeMissingAndMatch,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: true,
            BuiltInProbThreshold: 0.50,
            BatchSize: 2,
            GpuMemLimitMb: 1536,
            AutoReleaseSessionAfterRun: true));

        Assert.True(res1.Completed);
        Assert.False(res1.Cancelled);
        Assert.Equal(2, res1.TotalImages);
        Assert.Equal(2, res1.ComputedCount);
        Assert.Equal(0, res1.CachedHitCount);
        Assert.Equal(1, res1.MatchedSelfTrainedCount);
        Assert.Equal(1, res1.MatchedBuiltInCount);
        Assert.Equal(2, res1.WrittenTagsCount);
        Assert.Equal(1, fakeKaloscope.InferBatchCallCount);
        Assert.Equal(1, fakeKaloscope.ReleaseSessionCallCount);
        Assert.Equal(1536, fakeKaloscope.LastConfiguredGpuMemLimitMb);

        Assert.Contains(("SelfArtistA", KaloscopeArtistConstants.SelfTrainedTagSource), await GetImageTagsAsync(dbFactory, id1));
        Assert.Contains(("builtin_artist_200", KaloscopeArtistConstants.BuiltInTagSource), await GetImageTagsAsync(dbFactory, id2));

        // Add an uncached 3rd image to test RematchCachedOnly missingCacheCount + zero GPU calls.
        var id3 = await InsertMetaAsync(metaRepo, dbFactory, path3, fi3.Length, fi3.LastWriteTimeUtc.Ticks, folderId: null, sourceRevision: 1);
        fakeKaloscope.ResetCounters();

        // Mode 2: RematchCachedOnly with higher SimilarityThreshold (0.95) and BuiltInProbThreshold (0.90)
        // -> 0 GPU calls; id1 no longer matches SelfArtistA (0.90 < 0.95) AND doesn't match built-in (0.70 < 0.90) -> tag cleared!
        // -> id2 doesn't match built-in (0.82 < 0.90) -> tag cleared!
        // -> id3 has no cache -> MissingCacheCount == 1.
        var res2 = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.RematchCachedOnly,
            SimilarityThreshold: 0.95,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: true,
            BuiltInProbThreshold: 0.90,
            AutoReleaseSessionAfterRun: true));

        Assert.True(res2.Completed);
        Assert.Equal(3, res2.TotalImages);
        Assert.Equal(0, res2.ComputedCount);
        Assert.Equal(2, res2.CachedHitCount);
        Assert.Equal(1, res2.MissingCacheCount);
        Assert.Equal(0, res2.MatchedSelfTrainedCount);
        Assert.Equal(0, res2.MatchedBuiltInCount);
        Assert.Equal(0, fakeKaloscope.EnsureLoadedCallCount);
        Assert.Equal(0, fakeKaloscope.InferBatchCallCount);
        Assert.Equal(0, fakeKaloscope.ReleaseSessionCallCount);
        Assert.Empty(await GetImageTagsAsync(dbFactory, id1));
        Assert.Empty(await GetImageTagsAsync(dbFactory, id2));
        Assert.Empty(await GetImageTagsAsync(dbFactory, id3));

        // Mode 3: RecomputeAllAndMatch -> recomputes all 3 images even though id1 & id2 are cached.
        fakeKaloscope.ResetCounters();
        var res3 = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.RecomputeAllAndMatch,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: true,
            BuiltInProbThreshold: 0.50,
            BatchSize: 2,
            AutoReleaseSessionAfterRun: true));

        Assert.True(res3.Completed);
        Assert.Equal(3, res3.ComputedCount);
        Assert.Equal(0, res3.CachedHitCount);
        Assert.Equal(2, fakeKaloscope.InferBatchCallCount); // 2 + 1
        Assert.Equal(1, fakeKaloscope.ReleaseSessionCallCount);

        // Mode 4: Cancellation mid-flight returns Cancelled=true gracefully and still releases session.
        fakeKaloscope.ResetCounters();
        using var cts = new CancellationTokenSource();
        fakeKaloscope.OnInferBatch = () => cts.Cancel();

        var resCancel = await service.MatchArtistsAsync(
            new ArtistMatchRequest(
                FolderPath: folder,
                Recursive: true,
                ComputeMode: ArtistMatchComputeMode.RecomputeAllAndMatch,
                BatchSize: 1,
                AutoReleaseSessionAfterRun: true),
            cancellationToken: cts.Token);

        Assert.True(resCancel.Cancelled);
        Assert.False(resCancel.Completed);
        Assert.Equal(1, fakeKaloscope.ReleaseSessionCallCount);
    }

    [Fact]
    public async Task ArtistMatchingService_MidFlightCancel_FlushesPartialBufferAndResumesIncrementally()
    {
        var dbPath = Path.Combine(_testRoot, "resume_matching_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var embeddingRepo = new ImageEmbeddingRepository(dbFactory, new CharacterTagSuppressionRepository(dbFactory));
        var artistStore = new ArtistEmbeddingStore();
        var chineseLib = new ChineseTagLibrary();

        var folder = Path.Combine(_testRoot, "resume_match_folder");
        Directory.CreateDirectory(folder);
        var path1 = CreateSolidImageFile(folder, "r1.jpg", SKColors.Red);
        var path2 = CreateSolidImageFile(folder, "r2.jpg", SKColors.Green);
        var path3 = CreateSolidImageFile(folder, "r3.jpg", SKColors.Blue);

        var fi1 = new FileInfo(path1);
        var fi2 = new FileInfo(path2);
        var fi3 = new FileInfo(path3);

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, path1, fi1.Length, fi1.LastWriteTimeUtc.Ticks, folderId: null, sourceRevision: 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, path2, fi2.Length, fi2.LastWriteTimeUtc.Ticks, folderId: null, sourceRevision: 1);
        var id3 = await InsertMetaAsync(metaRepo, dbFactory, path3, fi3.Length, fi3.LastWriteTimeUtc.Ticks, folderId: null, sourceRevision: 1);

        var vec = MakeAxisVector(256, 4);
        using var cts = new CancellationTokenSource();
        var fakeKaloscope = new FakeKaloscopeArtistService(
            isAvailable: true,
            builtInNames: new Dictionary<int, string>
            {
                [10] = "resume_artist_10"
            },
            inferFunc: _ => new KaloscopeInferenceResult(vec, Top1ClassId: 10, Top1Prob: 0.90f, Top1ArtistName: "resume_artist_10"));

        fakeKaloscope.OnInferBatch = () =>
        {
            if (fakeKaloscope.InferBatchCallCount >= 2)
                cts.Cancel();
        };

        var service = new ArtistMatchingService(embeddingRepo, fakeKaloscope, artistStore, chineseLib);

        // Cancel after 2 batches of size 1 -> buffer has 2 items (< 32 flush size), must still flush before returning!
        var resCancel = await service.MatchArtistsAsync(
            new ArtistMatchRequest(
                FolderPath: folder,
                Recursive: true,
                ComputeMode: ArtistMatchComputeMode.ComputeMissingAndMatch,
                BatchSize: 1,
                AutoReleaseSessionAfterRun: true),
            cancellationToken: cts.Token);

        Assert.True(resCancel.Cancelled);
        Assert.False(resCancel.Completed);
        Assert.Equal(2, resCancel.ComputedCount);
        Assert.Equal(2, resCancel.WrittenTagsCount);

        var validIdsAfterCancel = await embeddingRepo.GetValidKaloscopeImageIdsAsync(
            new[] { id1, id2, id3 },
            KaloscopeArtistConstants.ModelVersion);
        Assert.Equal(2, validIdsAfterCancel.Count);
        Assert.Contains(id1, validIdsAfterCancel);
        Assert.Contains(id2, validIdsAfterCancel);
        Assert.Contains(("resume_artist_10", KaloscopeArtistConstants.BuiltInTagSource), await GetImageTagsAsync(dbFactory, id1));
        Assert.Contains(("resume_artist_10", KaloscopeArtistConstants.BuiltInTagSource), await GetImageTagsAsync(dbFactory, id2));
        Assert.Empty(await GetImageTagsAsync(dbFactory, id3));

        // Resume with ComputeMissingAndMatch -> skips the 2 flushed images and only computes id3 on GPU.
        fakeKaloscope.ResetCounters();
        var resResume = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.ComputeMissingAndMatch,
            BatchSize: 2,
            AutoReleaseSessionAfterRun: true));

        Assert.True(resResume.Completed);
        Assert.False(resResume.Cancelled);
        Assert.Equal(3, resResume.TotalImages);
        Assert.Equal(2, resResume.CachedHitCount);
        Assert.Equal(1, resResume.ComputedCount);
        Assert.Equal(1, fakeKaloscope.InferBatchCallCount);
        Assert.Contains(("resume_artist_10", KaloscopeArtistConstants.BuiltInTagSource), await GetImageTagsAsync(dbFactory, id3));
    }

    [Fact]
    public async Task LibraryBuilderService_ArtistCheckpointAndCommitOnCancel_SavesPartialProgressAndResumes()
    {
        var cacheDir = Path.Combine(_testRoot, "cache_checkpoint");
        var refDir = Path.Combine(_testRoot, "artist_checkpoint_refs");
        for (int i = 1; i <= 4; i++)
        {
            CreateSolidImageFile(Path.Combine(refDir, $"Artist_{i:D2}"), "ref.jpg", SKColors.CadetBlue);
        }

        var store = new ArtistEmbeddingStore();
        var chineseLib = new ChineseTagLibrary();
        var thumbCache = new StubThumbnailCacheService(cacheDir);
        using var cts = new CancellationTokenSource();

        var fakeKaloscope = new FakeKaloscopeArtistService(
            isAvailable: true,
            inferFunc: path =>
            {
                int axis = path.Contains("Artist_01") ? 0
                    : path.Contains("Artist_02") ? 1
                    : path.Contains("Artist_03") ? 2 : 3;
                return new KaloscopeInferenceResult(MakeAxisVector(256, axis), 0, 0.9f, "a");
            });

        // Cancel during 3rd artist finish -> 3rd completes in memory, then 4th checks cancellation -> CommitProgressOnCancel publishes all 3!
        fakeKaloscope.OnInferBatch = () =>
        {
            if (fakeKaloscope.InferBatchCallCount >= 3)
                cts.Cancel();
        };

        var builder = new LibraryBuilderService(
            new StubPixaiExtractor(),
            store,
            new CharacterEmbeddingStore(),
            chineseLib,
            thumbCache,
            fakeKaloscope);

        var res1 = await builder.BuildLibraryAsync(
            new LibraryBuildRequest(
                refDir,
                LibraryBuildTarget.Artist,
                BatchSize: 1,
                CheckpointInterval: 2,
                CommitProgressOnCancel: true),
            cancellationToken: cts.Token);

        Assert.True(res1.Cancelled);
        Assert.False(res1.Completed);
        Assert.Equal(3, res1.BuiltCount);
        Assert.Equal(3, res1.TotalInStore);
        Assert.Equal(3, store.Count);

        // Reload into fresh store from disk checkpoint and resume -> skips 3 built artists, only builds Artist_04.
        var reloadedStore = new ArtistEmbeddingStore();
        reloadedStore.LoadVersioned(Path.Combine(cacheDir, "models", "artist_store"));
        Assert.Equal(3, reloadedStore.Count);

        fakeKaloscope.ResetCounters();
        var builderResume = new LibraryBuilderService(
            new StubPixaiExtractor(),
            reloadedStore,
            new CharacterEmbeddingStore(),
            new ChineseTagLibrary(),
            thumbCache,
            fakeKaloscope);

        var res2 = await builderResume.BuildLibraryAsync(
            new LibraryBuildRequest(
                refDir,
                LibraryBuildTarget.Artist,
                BatchSize: 1,
                CheckpointInterval: 2,
                CommitProgressOnCancel: true));

        Assert.True(res2.Completed);
        Assert.False(res2.Cancelled);
        Assert.Equal(3, res2.SkippedCount);
        Assert.Equal(1, res2.BuiltCount);
        Assert.Equal(4, res2.TotalInStore);
        Assert.Equal(1, fakeKaloscope.InferBatchCallCount);
    }

    [Fact]
    public async Task KaloscopeArtistService_RealFp16Onnx_GpuSmokeTest()
    {
        var realOnnxPath = Path.Combine(
            RealModelsRoot,
            KaloscopeArtistConstants.ModelKey,
            KaloscopeArtistConstants.ModelFileName);

        if (!File.Exists(realOnnxPath))
            return; // Skip cleanly on machines without the real FP16 model file.

        using var service = new KaloscopeArtistService(RealModelsRoot);

        Assert.True(service.IsAvailable);
        Assert.False(service.IsModelLoaded);
        Assert.Equal(44129, service.BuiltInClassCount);
        Assert.False(string.IsNullOrWhiteSpace(service.GetBuiltInClassName(0)));

        var tempImgPath = Path.Combine(_testRoot, "smoke_input.png");
        using (var bmp = new SKBitmap(640, 480, SKColorType.Rgba8888, SKAlphaType.Opaque))
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(235, 220, 240));
            canvas.DrawCircle(320, 240, 140, new SKPaint { Color = new SKColor(90, 120, 210), IsAntialias = true });
            canvas.DrawRect(180, 120, 280, 200, new SKPaint { Color = new SKColor(220, 90, 110), Style = SKPaintStyle.Stroke, StrokeWidth = 8 });
            SaveBitmap(bmp, tempImgPath, SKEncodedImageFormat.Png, 100);
        }

        service.ConfigureGpuMemLimitMb(2048);
        await service.EnsureLoadedAsync();
        Assert.True(service.IsModelLoaded);

        var infer = await service.InferAsync(tempImgPath);
        Assert.NotNull(infer);
        Assert.Equal(KaloscopeArtistConstants.EmbeddingDim, infer!.StyleEmbedding256.Length);
        Assert.All(infer.StyleEmbedding256, v => Assert.True(float.IsFinite(v)));

        float norm = MathF.Sqrt(infer.StyleEmbedding256.Sum(v => v * v));
        Assert.InRange(norm, 0.999f, 1.001f);
        Assert.InRange(infer.Top1ClassId, 0, service.BuiltInClassCount - 1);
        Assert.InRange(infer.Top1Prob, 0f, 1.0001f);
        Assert.False(string.IsNullOrWhiteSpace(infer.Top1ArtistName));

        service.ReleaseSession();
        Assert.False(service.IsModelLoaded);
        Assert.Equal(infer.Top1ArtistName, service.GetBuiltInClassName(infer.Top1ClassId));
    }

    [Fact]
    public async Task ArtistMatchingService_RematchCachedOnly_SkipsUnchangedTagsAndAppliesDiff()
    {
        var dbPath = Path.Combine(_testRoot, "rematch_diff_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var embeddingRepo = new ImageEmbeddingRepository(dbFactory, new CharacterTagSuppressionRepository(dbFactory));
        var artistStore = new ArtistEmbeddingStore();
        var chineseLib = new ChineseTagLibrary();

        var vecA = MakeAxisVector(256, 0);
        var vecB = MakeAxisVector(256, 1);
        var vecC = MakeAxisVector(256, 2);
        var vecD = MakeAxisVector(256, 3);
        var vecE = MakeAxisVector(256, 4);

        artistStore.Add("SelfA", vecA, 5);
        artistStore.Add("SelfB", vecB, 5);
        artistStore.Add("SelfE", vecE, 5);

        var folder = Path.Combine(_testRoot, "diff_folder");
        var p1 = CreateSolidImageFile(folder, "d1.jpg", SKColors.Red);
        var p2 = CreateSolidImageFile(folder, "d2.jpg", SKColors.Green);
        var p3 = CreateSolidImageFile(folder, "d3.jpg", SKColors.Blue);
        var p4 = CreateSolidImageFile(folder, "d4.jpg", SKColors.Yellow);
        var p5 = CreateSolidImageFile(folder, "d5.jpg", SKColors.Cyan);

        var fi1 = new FileInfo(p1);
        var fi2 = new FileInfo(p2);
        var fi3 = new FileInfo(p3);
        var fi4 = new FileInfo(p4);
        var fi5 = new FileInfo(p5);

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, p1, fi1.Length, fi1.LastWriteTimeUtc.Ticks, null, 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, p2, fi2.Length, fi2.LastWriteTimeUtc.Ticks, null, 1);
        var id3 = await InsertMetaAsync(metaRepo, dbFactory, p3, fi3.Length, fi3.LastWriteTimeUtc.Ticks, null, 1);
        var id4 = await InsertMetaAsync(metaRepo, dbFactory, p4, fi4.Length, fi4.LastWriteTimeUtc.Ticks, null, 1);
        var id5 = await InsertMetaAsync(metaRepo, dbFactory, p5, fi5.Length, fi5.LastWriteTimeUtc.Ticks, null, 1);

        await InsertTagAsync(dbFactory, id1, "manual_keep_1", "Manual");
        await InsertTagAsync(dbFactory, id2, "1girl", "AutoTag");

        var fakeKaloscope = new FakeKaloscopeArtistService(
            isAvailable: true,
            builtInNames: new Dictionary<int, string>
            {
                [100] = "builtin_100",
                [200] = "builtin_200",
                [300] = "builtin_300",
                [400] = "builtin_400",
                [500] = "builtin_500"
            },
            inferFunc: path => Path.GetFileName(path) switch
            {
                "d1.jpg" => new KaloscopeInferenceResult(vecA, 100, 0.60f, "builtin_100"),
                "d2.jpg" => new KaloscopeInferenceResult(vecC, 200, 0.85f, "builtin_200"),
                "d3.jpg" => new KaloscopeInferenceResult(vecD, 300, 0.40f, "builtin_300"),
                "d4.jpg" => new KaloscopeInferenceResult(vecB, 400, 0.55f, "builtin_400"),
                _ => new KaloscopeInferenceResult(vecE, 500, 0.88f, "builtin_500")
            });

        var service = new ArtistMatchingService(embeddingRepo, fakeKaloscope, artistStore, chineseLib);
        var resInit = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.ComputeMissingAndMatch,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: true,
            BuiltInProbThreshold: 0.50,
            BatchSize: 2));

        Assert.True(resInit.Completed);
        Assert.Equal(5, resInit.ComputedCount);
        Assert.Equal(4, resInit.WrittenTagsCount);

        // Repeat with exact same store & settings -> 0 writes, everything preserved.
        fakeKaloscope.ResetCounters();
        var resUnchanged = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.RematchCachedOnly,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: true,
            BuiltInProbThreshold: 0.50));

        Assert.True(resUnchanged.Completed);
        Assert.Equal(0, fakeKaloscope.EnsureLoadedCallCount);
        Assert.Equal(5, resUnchanged.CachedHitCount);
        Assert.Equal(3, resUnchanged.MatchedSelfTrainedCount);
        Assert.Equal(1, resUnchanged.MatchedBuiltInCount);
        Assert.Equal(0, resUnchanged.WrittenTagsCount);

        // Simulate dirty duplicate Kaloscope tags on id3 + mutate store/threshold:
        // - id1 unchanged ("SelfA") -> skipped
        // - id2 built-in -> "SelfNewC" (self-trained)
        // - id3 2 dirty tags -> cleared
        // - id4 "SelfB" -> cleared (prob 0.55 < 0.75)
        // - id5 "SelfE" -> "builtin_500" (prob 0.88 >= 0.75)
        await InsertTagAsync(dbFactory, id3, "dirty_art_self", KaloscopeArtistConstants.SelfTrainedTagSource);
        await InsertTagAsync(dbFactory, id3, "dirty_art_builtin", KaloscopeArtistConstants.BuiltInTagSource);

        artistStore.Remove("SelfB");
        artistStore.Remove("SelfE");
        artistStore.Add("SelfNewC", vecC, 5);

        var resDiff = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.RematchCachedOnly,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: true,
            BuiltInProbThreshold: 0.75));

        Assert.True(resDiff.Completed);
        Assert.Equal(0, fakeKaloscope.EnsureLoadedCallCount);
        Assert.Equal(5, resDiff.CachedHitCount);
        Assert.Equal(2, resDiff.MatchedSelfTrainedCount);
        Assert.Equal(1, resDiff.MatchedBuiltInCount);
        Assert.Equal(2, resDiff.WrittenTagsCount);

        var t1 = await GetImageTagsAsync(dbFactory, id1);
        Assert.Equal(2, t1.Count);
        Assert.Contains(("manual_keep_1", "Manual"), t1);
        Assert.Contains(("SelfA", KaloscopeArtistConstants.SelfTrainedTagSource), t1);

        var t2 = await GetImageTagsAsync(dbFactory, id2);
        Assert.Equal(2, t2.Count);
        Assert.Contains(("1girl", "AutoTag"), t2);
        Assert.Contains(("SelfNewC", KaloscopeArtistConstants.SelfTrainedTagSource), t2);

        Assert.Empty(await GetImageTagsAsync(dbFactory, id3));
        Assert.Empty(await GetImageTagsAsync(dbFactory, id4));

        var t5 = await GetImageTagsAsync(dbFactory, id5);
        var single5 = Assert.Single(t5);
        Assert.Equal(("builtin_500", KaloscopeArtistConstants.BuiltInTagSource), single5);
    }

    [Fact]
    public async Task ReplaceKaloscopeArtistTagsAsync_BatchPreservesManualAndRejectsStaleRevision()
    {
        var dbPath = Path.Combine(_testRoot, "batch_replace_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var embeddingRepo = new ImageEmbeddingRepository(dbFactory, new CharacterTagSuppressionRepository(dbFactory));

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "b1.jpg"), 100, 10, null, 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "b2.jpg"), 100, 10, null, 1);
        var id3 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "b3.jpg"), 100, 10, null, 1);
        var id4 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "b4.jpg"), 100, 10, null, 2);
        var id5 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "b5.jpg"), 100, 10, null, 1);
        var id6 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "b6.jpg"), 100, 10, null, 1);

        await InsertTagAsync(dbFactory, id1, "keep_manual", "Manual");
        await InsertTagAsync(dbFactory, id1, "old_builtin", KaloscopeArtistConstants.BuiltInTagSource);
        await InsertTagAsync(dbFactory, id3, "manual_3", "Manual");
        await InsertTagAsync(dbFactory, id3, "to_clear", KaloscopeArtistConstants.SelfTrainedTagSource);
        await InsertTagAsync(dbFactory, id4, "keep_stale", KaloscopeArtistConstants.SelfTrainedTagSource);
        await InsertTagAsync(dbFactory, id6, "SharedArtist", "Manual");

        int written = await embeddingRepo.ReplaceKaloscopeArtistTagsAsync(new[]
        {
            new KaloscopeTagReplacement(id1, 1, "SharedArtist", KaloscopeArtistConstants.SelfTrainedTagSource),
            new KaloscopeTagReplacement(id2, 1, "SharedArtist", KaloscopeArtistConstants.SelfTrainedTagSource),
            new KaloscopeTagReplacement(id3, 1, null, null),
            new KaloscopeTagReplacement(id4, 99, "ShouldNotApply", KaloscopeArtistConstants.BuiltInTagSource),
            new KaloscopeTagReplacement(id5, 1, "FirstArtist", KaloscopeArtistConstants.SelfTrainedTagSource),
            new KaloscopeTagReplacement(id5, 1, "FinalArtist", KaloscopeArtistConstants.BuiltInTagSource),
            new KaloscopeTagReplacement(id6, 1, "SharedArtist", KaloscopeArtistConstants.SelfTrainedTagSource)
        });

        Assert.Equal(3, written);

        var t1 = await GetImageTagsAsync(dbFactory, id1);
        Assert.Contains(("keep_manual", "Manual"), t1);
        Assert.Contains(("SharedArtist", KaloscopeArtistConstants.SelfTrainedTagSource), t1);
        Assert.DoesNotContain(t1, t => t.Name == "old_builtin");

        Assert.Equal(
            new[] { ("SharedArtist", (string?)KaloscopeArtistConstants.SelfTrainedTagSource) },
            await GetImageTagsAsync(dbFactory, id2));
        Assert.Equal(
            new[] { ("manual_3", (string?)"Manual") },
            await GetImageTagsAsync(dbFactory, id3));
        Assert.Equal(
            new[] { ("keep_stale", (string?)KaloscopeArtistConstants.SelfTrainedTagSource) },
            await GetImageTagsAsync(dbFactory, id4));
        Assert.Equal(
            new[] { ("FinalArtist", (string?)KaloscopeArtistConstants.BuiltInTagSource) },
            await GetImageTagsAsync(dbFactory, id5));
        Assert.Equal(
            new[] { ("SharedArtist", (string?)"Manual") },
            await GetImageTagsAsync(dbFactory, id6));
    }

    [Fact]
    public async Task DatabaseInitializer_PartialIndexes_UsedByKaloscopeAndCharacterQueries()
    {
        var dbPath = Path.Combine(_testRoot, "partial_index_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var suppressionRepo = new CharacterTagSuppressionRepository(dbFactory);
        var embeddingRepo = new ImageEmbeddingRepository(dbFactory, suppressionRepo);

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "p1.jpg"), 100, 10, null, 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "p2.jpg"), 100, 10, null, 1);
        await suppressionRepo.SuppressAsync(id2, new[] { "SuppressedChar" });

        await InsertTagAsync(dbFactory, id1, "ArtSelf", KaloscopeArtistConstants.SelfTrainedTagSource);
        await InsertTagAsync(dbFactory, id2, "ArtBuilt", KaloscopeArtistConstants.BuiltInTagSource);

        int charInserted = await embeddingRepo.AddCharacterEmbeddingTagsAsync(new[]
        {
            (id1, "Heroine", 1L),
            (id2, "SuppressedChar", 1L),
            (id2, "StaleHero", 99L)
        }, "CharacterEmbedding");
        Assert.Equal(1, charInserted);

        var existingArtistTags = await embeddingRepo.GetExistingKaloscopeArtistTagsAsync();
        Assert.Equal(2, existingArtistTags.Count);
        Assert.Equal(("ArtSelf", KaloscopeArtistConstants.SelfTrainedTagSource), Assert.Single(existingArtistTags[id1]));
        Assert.Equal(("ArtBuilt", KaloscopeArtistConstants.BuiltInTagSource), Assert.Single(existingArtistTags[id2]));

        using var conn = dbFactory.CreateConnection();
        var kDetails = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>("""
            EXPLAIN QUERY PLAN
            SELECT it.ImageMetaId, t.Name AS TagName, it.Source AS TagSource
            FROM ImageTag it
            INNER JOIN Tag t ON t.Id = it.TagId
            WHERE it.Source IN ('KaloscopeArtist', 'KaloscopeBuiltInArtist')
            """)).Select(r => r.Detail).ToList();

        var cDetails = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>("""
            EXPLAIN QUERY PLAN
            SELECT it.ImageMetaId, t.Name AS TagName
            FROM ImageTag it
            INNER JOIN Tag t ON t.Id = it.TagId
            WHERE it.Source = 'CharacterEmbedding'
            """)).Select(r => r.Detail).ToList();

        Assert.Contains(kDetails, d => d.Contains("idx_imagetag_kaloscope_source", StringComparison.Ordinal));
        Assert.DoesNotContain(kDetails, d => d.Contains("SCAN it", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(cDetails, d => d.Contains("idx_imagetag_character_source", StringComparison.Ordinal));
        Assert.DoesNotContain(cDetails, d => d.Contains("SCAN it", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TagCountQueries_UseCoveringIndexAndMatchExpectedOrdering()
    {
        var dbPath = Path.Combine(_testRoot, "tag_counts_index_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var tagRepo = new TagRepository(dbFactory);

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "tc1.jpg"), 100, 10, null, 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "tc2.jpg"), 100, 10, null, 1);
        var id3 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "tc3.jpg"), 100, 10, null, 1);

        await InsertTagAsync(dbFactory, id1, "tag_b", "AutoTag");
        await InsertTagAsync(dbFactory, id2, "tag_b", "AutoTag");
        await InsertTagAsync(dbFactory, id1, "tag_a", "Manual");
        await InsertTagAsync(dbFactory, id2, "tag_a", "Manual");
        await InsertTagAsync(dbFactory, id3, "tag_c", "AutoTag");

        using (var seedConn = dbFactory.CreateConnection())
        {
            await seedConn.ExecuteAsync("INSERT INTO Tag (Name) VALUES ('orphan_zero')");
        }

        var metaCounts = await metaRepo.GetTagCountsAsync();
        var tagCounts = await tagRepo.GetAllTagCountsAsync();

        var expected = new[] { ("tag_a", 2), ("tag_b", 2), ("tag_c", 1) };
        Assert.Equal(expected, metaCounts.Select(x => (x.Name, x.Count)));
        Assert.Equal(expected, tagCounts.Select(x => (x.Name, x.Count)));

        using var conn = dbFactory.CreateConnection();
        var planDetails = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>("""
            EXPLAIN QUERY PLAN
            SELECT t.Name, c.Count
            FROM (
                SELECT TagId, COUNT(*) AS Count
                FROM ImageTag
                GROUP BY TagId
            ) c
            INNER JOIN Tag t ON t.Id = c.TagId
            ORDER BY c.Count DESC, t.Name
            """)).Select(r => r.Detail).ToList();

        Assert.Contains(planDetails, d =>
            d.Contains("idx_imagetag_tag", StringComparison.Ordinal) &&
            d.Contains("COVERING INDEX", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetTagHitCountsBySourceAsync_HitsPartialCoveringIndexesAndCountsAccurately()
    {
        var dbPath = Path.Combine(_testRoot, "hit_counts_index_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var embeddingRepo = new ImageEmbeddingRepository(dbFactory, new CharacterTagSuppressionRepository(dbFactory));

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "hc1.jpg"), 100, 10, null, 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "hc2.jpg"), 100, 10, null, 1);
        var id3 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "hc3.jpg"), 100, 10, null, 1);

        await InsertTagAsync(dbFactory, id1, "SelfArt", KaloscopeArtistConstants.SelfTrainedTagSource);
        await InsertTagAsync(dbFactory, id2, "SelfArt", KaloscopeArtistConstants.SelfTrainedTagSource);
        await InsertTagAsync(dbFactory, id3, "BuiltArt", KaloscopeArtistConstants.BuiltInTagSource);
        await InsertTagAsync(dbFactory, id1, "HeroChar", "CharacterEmbedding");
        await InsertTagAsync(dbFactory, id2, "1girl", "AutoTag");

        var selfCounts = await embeddingRepo.GetTagHitCountsBySourceAsync([KaloscopeArtistConstants.SelfTrainedTagSource]);
        Assert.Single(selfCounts);
        Assert.Equal(2, selfCounts["SelfArt"]);

        var builtInCounts = await embeddingRepo.GetTagHitCountsBySourceAsync([KaloscopeArtistConstants.BuiltInTagSource]);
        Assert.Single(builtInCounts);
        Assert.Equal(1, builtInCounts["BuiltArt"]);

        var bothArtistCounts = await embeddingRepo.GetTagHitCountsBySourceAsync(
            [KaloscopeArtistConstants.SelfTrainedTagSource, KaloscopeArtistConstants.BuiltInTagSource]);
        Assert.Equal(2, bothArtistCounts.Count);
        Assert.Equal(2, bothArtistCounts["SelfArt"]);
        Assert.Equal(1, bothArtistCounts["BuiltArt"]);

        var charCounts = await embeddingRepo.GetTagHitCountsBySourceAsync(["CharacterEmbedding"]);
        Assert.Single(charCounts);
        Assert.Equal(1, charCounts["HeroChar"]);

        using var conn = dbFactory.CreateConnection();
        var singleArtistPlan = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>("""
            EXPLAIN QUERY PLAN
            SELECT t.Name, COUNT(DISTINCT it.ImageMetaId) AS HitCount
            FROM ImageTag it
            INNER JOIN Tag t ON t.Id = it.TagId
            WHERE it.Source IN ('KaloscopeArtist', 'KaloscopeBuiltInArtist')
              AND it.Source IN ('KaloscopeArtist')
            GROUP BY t.Name
            """)).Select(r => r.Detail).ToList();

        var charPlan = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>("""
            EXPLAIN QUERY PLAN
            SELECT t.Name, COUNT(DISTINCT it.ImageMetaId) AS HitCount
            FROM ImageTag it
            INNER JOIN Tag t ON t.Id = it.TagId
            WHERE it.Source = 'CharacterEmbedding'
            GROUP BY t.Name
            """)).Select(r => r.Detail).ToList();

        Assert.Contains(singleArtistPlan, d => d.Contains("idx_imagetag_kaloscope_source", StringComparison.Ordinal));
        Assert.DoesNotContain(singleArtistPlan, d => d.Contains("SCAN it", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(charPlan, d => d.Contains("idx_imagetag_character_source", StringComparison.Ordinal));
        Assert.DoesNotContain(charPlan, d => d.Contains("SCAN it", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ArtistTagSuppression_Repository_SuppressUnsuppressAndRename()
    {
        var dbPath = Path.Combine(_testRoot, "artist_suppression_repo_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var suppressionRepo = new ArtistTagSuppressionRepository(dbFactory);

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "as1.jpg"), 100, 10, null, 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "as2.jpg"), 100, 10, null, 1);

        await InsertTagAsync(dbFactory, id1, "SelfArt", KaloscopeArtistConstants.SelfTrainedTagSource);
        await InsertTagAsync(dbFactory, id1, "1girl", "AutoTag");
        await InsertTagAsync(dbFactory, id2, "BuiltArt", KaloscopeArtistConstants.BuiltInTagSource);
        await InsertTagAsync(dbFactory, id2, "ManualTag", "Manual");

        var sourced = await suppressionRepo.GetKaloscopeSourcedTagsAsync(new[] { id1, id2 });
        Assert.Single(sourced[id1], "SelfArt");
        Assert.Single(sourced[id2], "BuiltArt");

        await suppressionRepo.SuppressAsync(id1, new[] { "ArtistOne", "  ArtistTwo  " });
        await suppressionRepo.SuppressBatchAsync(new[]
        {
            (id1, "artistone"),
            (id2, "ArtistOne"),
            (id2, "TargetArtist")
        });

        var s1 = await suppressionRepo.GetSuppressedTagsAsync(id1);
        Assert.Equal(2, s1.Count);
        Assert.Contains("ARTISTONE", s1);
        Assert.Contains("ArtistTwo", s1);

        // Case-insensitive unsuppress
        await suppressionRepo.UnsuppressAsync(id1, new[] { "ARTISTTWO" });
        var afterUnsuppress = await suppressionRepo.GetSuppressedTagsAsync(id1);
        Assert.Single(afterUnsuppress);
        Assert.Contains("ArtistOne", afterUnsuppress);

        // Case-only rename
        await suppressionRepo.RenameTagAsync("ArtistOne", "artistone");
        // Cross-name rename where id2 already has TargetArtist -> merges without PK collision
        await suppressionRepo.RenameTagAsync("artistone", "TargetArtist");

        var allSuppressed = await suppressionRepo.GetAllSuppressedTagsAsync();
        Assert.Equal("TargetArtist", Assert.Single(allSuppressed[id1]));
        Assert.Equal("TargetArtist", Assert.Single(allSuppressed[id2]));
    }

    [Fact]
    public async Task ArtistMatchingService_SuppressedArtist_IsSkippedOnRematchAndResumesAfterUnsuppress()
    {
        var dbPath = Path.Combine(_testRoot, "artist_suppression_flow_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var artistSuppressionRepo = new ArtistTagSuppressionRepository(dbFactory);
        var embeddingRepo = new ImageEmbeddingRepository(
            dbFactory,
            new CharacterTagSuppressionRepository(dbFactory),
            artistSuppressionRepo);
        var artistStore = new ArtistEmbeddingStore();
        var chineseLib = new ChineseTagLibrary();

        var vecA = MakeAxisVector(256, 0);
        var vecB = MakeAxisVector(256, 1);
        artistStore.Add("SelfA", vecA, 5);
        artistStore.Add("SelfB", vecB, 5);

        var folder = Path.Combine(_testRoot, "suppress_flow_folder");
        var p1 = CreateSolidImageFile(folder, "sf1.jpg", SKColors.Red);
        var p2 = CreateSolidImageFile(folder, "sf2.jpg", SKColors.Blue);
        var fi1 = new FileInfo(p1);
        var fi2 = new FileInfo(p2);

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, p1, fi1.Length, fi1.LastWriteTimeUtc.Ticks, null, 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, p2, fi2.Length, fi2.LastWriteTimeUtc.Ticks, null, 1);
        await InsertTagAsync(dbFactory, id1, "manual_keep", "Manual");

        var fakeKaloscope = new FakeKaloscopeArtistService(
            isAvailable: true,
            builtInNames: new Dictionary<int, string> { [100] = "builtin_fallback" },
            inferFunc: path => Path.GetFileName(path) switch
            {
                "sf1.jpg" => new KaloscopeInferenceResult(vecA, 100, 0.90f, "builtin_fallback"),
                _ => new KaloscopeInferenceResult(vecB, 100, 0.90f, "builtin_fallback")
            });

        var service = new ArtistMatchingService(
            embeddingRepo,
            fakeKaloscope,
            artistStore,
            chineseLib,
            artistSuppressionRepo);

        // 1. Initial compute & match -> both matched
        var initRes = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.ComputeMissingAndMatch,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: false));

        Assert.True(initRes.Completed);
        Assert.Equal(2, initRes.WrittenTagsCount);
        Assert.Contains(("SelfA", KaloscopeArtistConstants.SelfTrainedTagSource), await GetImageTagsAsync(dbFactory, id1));
        Assert.Contains(("SelfB", KaloscopeArtistConstants.SelfTrainedTagSource), await GetImageTagsAsync(dbFactory, id2));

        // 2. Simulate manual tag deletion + artist suppression on id1
        await metaRepo.RemoveTagFromImagesAsync(new List<long> { id1 }, "SelfA");
        await artistSuppressionRepo.SuppressAsync(id1, new[] { "SelfA" });

        // 3. RematchCachedOnly must skip SelfA on id1 while leaving manual_keep & id2 untouched
        var rematchRes = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.RematchCachedOnly,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: false));

        Assert.True(rematchRes.Completed);
        Assert.Equal(0, rematchRes.WrittenTagsCount);
        Assert.Equal(1, rematchRes.MatchedSelfTrainedCount);
        Assert.Equal(new[] { ("manual_keep", (string?)"Manual") }, await GetImageTagsAsync(dbFactory, id1));
        Assert.Contains(("SelfB", KaloscopeArtistConstants.SelfTrainedTagSource), await GetImageTagsAsync(dbFactory, id2));

        // 4. Full GPU recompute must also respect suppression
        var recomputeRes = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.RecomputeAllAndMatch,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: false));

        Assert.True(recomputeRes.Completed);
        Assert.Equal(1, recomputeRes.MatchedSelfTrainedCount);
        Assert.Equal(new[] { ("manual_keep", (string?)"Manual") }, await GetImageTagsAsync(dbFactory, id1));

        // 5. Unsuppress resumes matching
        await artistSuppressionRepo.UnsuppressAsync(id1, new[] { "selfa" });
        var resumedRes = await service.MatchArtistsAsync(new ArtistMatchRequest(
            FolderPath: folder,
            Recursive: true,
            ComputeMode: ArtistMatchComputeMode.RematchCachedOnly,
            SimilarityThreshold: 0.62,
            MarginThreshold: 0.05,
            EnableBuiltInFallback: false));

        Assert.True(resumedRes.Completed);
        Assert.Equal(2, resumedRes.MatchedSelfTrainedCount);
        Assert.Equal(1, resumedRes.WrittenTagsCount);
        Assert.Contains(("SelfA", KaloscopeArtistConstants.SelfTrainedTagSource), await GetImageTagsAsync(dbFactory, id1));
    }

    [Fact]
    public async Task ReplaceKaloscopeArtistTagsAsync_RespectsSuppressedArtistGuard()
    {
        var dbPath = Path.Combine(_testRoot, "replace_suppressed_guard_test.db");
        var dbFactory = new DbContextFactory(dbPath);
        using (var initConn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(initConn);
        }

        var metaRepo = new ImageMetaRepository(dbFactory, new HashDataVersionTracker());
        var artistSuppressionRepo = new ArtistTagSuppressionRepository(dbFactory);
        var embeddingRepo = new ImageEmbeddingRepository(
            dbFactory,
            new CharacterTagSuppressionRepository(dbFactory),
            artistSuppressionRepo);

        var id1 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "g1.jpg"), 100, 10, null, 1);
        var id2 = await InsertMetaAsync(metaRepo, dbFactory, Path.Combine(_testRoot, "g2.jpg"), 100, 10, null, 1);

        await InsertTagAsync(dbFactory, id1, "keep_manual", "Manual");
        await InsertTagAsync(dbFactory, id1, "old_builtin", KaloscopeArtistConstants.BuiltInTagSource);
        await InsertTagAsync(dbFactory, id2, "keep_manual2", "Manual");

        await artistSuppressionRepo.SuppressAsync(id1, new[] { "BlockedArtist" });

        int written = await embeddingRepo.ReplaceKaloscopeArtistTagsAsync(new[]
        {
            new KaloscopeTagReplacement(id1, 1, "BlockedArtist", KaloscopeArtistConstants.SelfTrainedTagSource),
            new KaloscopeTagReplacement(id2, 1, "AllowedArtist", KaloscopeArtistConstants.SelfTrainedTagSource)
        });

        Assert.Equal(1, written);
        Assert.Equal(new[] { ("keep_manual", (string?)"Manual") }, await GetImageTagsAsync(dbFactory, id1));

        var t2 = await GetImageTagsAsync(dbFactory, id2);
        Assert.Equal(2, t2.Count);
        Assert.Contains(("keep_manual2", "Manual"), t2);
        Assert.Contains(("AllowedArtist", KaloscopeArtistConstants.SelfTrainedTagSource), t2);
    }

    private static void SaveBitmap(SKBitmap bitmap, string path, SKEncodedImageFormat format, int quality)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, quality);
        using var fs = File.Open(path, FileMode.Create, FileAccess.Write);
        data.SaveTo(fs);
    }

    private static string CreateSolidImageFile(string dir, string fileName, SKColor color)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        using var bmp = new SKBitmap(32, 32, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bmp))
            canvas.Clear(color);
        SaveBitmap(bmp, path, SKEncodedImageFormat.Jpeg, 85);
        return path;
    }

    private static float[] MakeAxisVector(int dim, int axis)
    {
        var vec = new float[dim];
        vec[axis] = 1f;
        return vec;
    }

    private static float[] CombineAndNormalize(float[] a, float wa, float[] b, float wb)
    {
        var res = new float[a.Length];
        for (int i = 0; i < res.Length; i++)
            res[i] = a[i] * wa + b[i] * wb;
        EmbeddingMath.Normalize(res);
        return res;
    }

    private static async Task<long> InsertMetaAsync(
        ImageMetaRepository metaRepo,
        DbContextFactory dbFactory,
        string filePath,
        long fileSize,
        long lastWriteTicks,
        long? folderId,
        long sourceRevision)
    {
        var id = await metaRepo.UpsertAsync(new ImageMeta
        {
            FilePath = filePath,
            FileHash = Guid.NewGuid().ToString("N"),
            FileSize = fileSize,
            LastWriteTicks = lastWriteTicks
        });

        using var conn = dbFactory.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE ImageMeta SET FolderId = @FolderId, SourceRevision = @SourceRevision WHERE Id = @Id",
            new { FolderId = folderId, SourceRevision = sourceRevision, Id = id });

        return id;
    }

    private static async Task InsertTagAsync(DbContextFactory dbFactory, long imageMetaId, string tagName, string source)
    {
        using var conn = dbFactory.CreateConnection();
        var tagId = await conn.ExecuteScalarAsync<long>(
            "INSERT OR IGNORE INTO Tag (Name) VALUES (@Name); SELECT Id FROM Tag WHERE Name = @Name;",
            new { Name = tagName });
        await conn.ExecuteAsync(
            "INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source) VALUES (@ImageMetaId, @TagId, @Source);",
            new { ImageMetaId = imageMetaId, TagId = tagId, Source = source });
    }

    private static async Task<List<(string Name, string? Source)>> GetImageTagsAsync(DbContextFactory dbFactory, long imageMetaId)
    {
        using var conn = dbFactory.CreateConnection();
        var rows = await conn.QueryAsync<(string Name, string? Source)>(
            "SELECT t.Name, it.Source FROM ImageTag it INNER JOIN Tag t ON t.Id = it.TagId WHERE it.ImageMetaId = @ImageMetaId",
            new { ImageMetaId = imageMetaId });
        return rows.ToList();
    }

    private sealed class FakeKaloscopeArtistService : IKaloscopeArtistService
    {
        private readonly Func<string, KaloscopeInferenceResult?> _inferFunc;
        private readonly Dictionary<int, string> _builtInNames;

        public FakeKaloscopeArtistService(
            bool isAvailable,
            Func<string, KaloscopeInferenceResult?> inferFunc,
            Dictionary<int, string>? builtInNames = null)
        {
            IsAvailable = isAvailable;
            _inferFunc = inferFunc;
            _builtInNames = builtInNames ?? new Dictionary<int, string>();
        }

        public bool IsAvailable { get; }
        public bool IsModelLoaded { get; private set; }
        public int BuiltInClassCount => _builtInNames.Count;
        public int EnsureLoadedCallCount { get; private set; }
        public int InferBatchCallCount { get; private set; }
        public int ReleaseSessionCallCount { get; private set; }
        public int LastConfiguredGpuMemLimitMb { get; private set; }
        public Action? OnInferBatch { get; set; }

        public void ResetCounters()
        {
            EnsureLoadedCallCount = 0;
            InferBatchCallCount = 0;
            ReleaseSessionCallCount = 0;
            OnInferBatch = null;
        }

        public void ConfigureGpuMemLimitMb(int gpuMemLimitMb)
        {
            LastConfiguredGpuMemLimitMb = gpuMemLimitMb;
        }

        public string? GetBuiltInClassName(int classId)
            => _builtInNames.TryGetValue(classId, out var name) ? name : null;

        public Task EnsureLoadedAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            EnsureLoadedCallCount++;
            IsModelLoaded = true;
            return Task.CompletedTask;
        }

        public async Task<KaloscopeInferenceResult?> InferAsync(string imagePath, CancellationToken ct = default)
        {
            var batch = await InferBatchAsync(new[] { imagePath }, ct);
            return batch.Count > 0 ? batch[0] : null;
        }

        public Task<IReadOnlyList<KaloscopeInferenceResult?>> InferBatchAsync(
            IReadOnlyList<string> imagePaths,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            InferBatchCallCount++;
            OnInferBatch?.Invoke();
            var list = imagePaths.Select(p => _inferFunc(p)).ToList();
            return Task.FromResult<IReadOnlyList<KaloscopeInferenceResult?>>(list);
        }

        public void ReleaseSession()
        {
            ReleaseSessionCallCount++;
            IsModelLoaded = false;
        }
    }

    private sealed class StubThumbnailCacheService : IThumbnailCacheService
    {
        public string CacheDirectory { get; set; }
        public long EstimatedMemoryBytes => 0;

        public StubThumbnailCacheService(string cacheDir) => CacheDirectory = cacheDir;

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

    private sealed class StubPixaiExtractor : IImageEmbeddingExtractor
    {
        public bool IsModelLoaded => false;
        public int LoadCalls { get; private set; }

        public Task<float[]?> GetEmbeddingAsync(string imagePath) => Task.FromResult<float[]?>(null);
        public Task<List<float[]>> GetEmbeddingsBatchAsync(List<string> imagePaths) => Task.FromResult(new List<float[]>());
        public Task LoadModelAsync(string modelPath, CancellationToken ct = default)
        {
            LoadCalls++;
            return Task.CompletedTask;
        }
    }
}
