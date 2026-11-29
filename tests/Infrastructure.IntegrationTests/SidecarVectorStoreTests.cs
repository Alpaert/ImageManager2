using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class SidecarVectorStoreTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _vectorsRoot;
    private readonly DbContextFactory _dbFactory;

    public SidecarVectorStoreTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-SidecarVecTests-" + Guid.NewGuid().ToString("N"));
        _vectorsRoot = Path.Combine(_testRoot, "vectors");
        Directory.CreateDirectory(_testRoot);
        var dbPath = Path.Combine(_testRoot, "sidecar.db");
        _dbFactory = new DbContextFactory(dbPath);
        using var conn = _dbFactory.CreateConnection();
        DatabaseInitializer.Initialize(conn);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, true);
        }
        catch { }
    }

    [Fact]
    public void VectorQuantizer_Sq8AndBq1PreserveCosineOrderingWithHighPrecision()
    {
        const int dim = 768;
        var rng = new Random(42);
        var query = CreateRandomUnitVector(rng, dim);
        var close = PerturbAndNormalize(query, rng, noiseScale: 0.15f);
        var medium = PerturbAndNormalize(query, rng, noiseScale: 0.65f);
        var far = CreateRandomUnitVector(rng, dim);

        Span<sbyte> closeSq8 = new sbyte[dim];
        Span<sbyte> mediumSq8 = new sbyte[dim];
        Span<sbyte> farSq8 = new sbyte[dim];
        VectorQuantizer.QuantizeSq8(close, closeSq8, out var closeScale);
        VectorQuantizer.QuantizeSq8(medium, mediumSq8, out var mediumScale);
        VectorQuantizer.QuantizeSq8(far, farSq8, out var farScale);

        var closeExact = ExactDot(query, close);
        var closeApprox = VectorQuantizer.DotProductFloatSq8(query, closeSq8, closeScale);
        var mediumApprox = VectorQuantizer.DotProductFloatSq8(query, mediumSq8, mediumScale);
        var farApprox = VectorQuantizer.DotProductFloatSq8(query, farSq8, farScale);

        // SQ8 cosine approximation error should be tiny (< 0.01) and preserve strict ordering.
        Assert.InRange(MathF.Abs(closeExact - closeApprox), 0f, 0.01f);
        Assert.True(closeApprox > mediumApprox);
        Assert.True(mediumApprox > farApprox);

        var words = VectorQuantizer.GetBq1WordCount(dim);
        Span<ulong> qBq1 = new ulong[words];
        Span<ulong> cBq1 = new ulong[words];
        Span<ulong> fBq1 = new ulong[words];
        VectorQuantizer.QuantizeBq1(query, qBq1);
        VectorQuantizer.QuantizeBq1(close, cBq1);
        VectorQuantizer.QuantizeBq1(far, fBq1);

        var closeDist = VectorQuantizer.ComputeHammingDistance(qBq1, cBq1);
        var farDist = VectorQuantizer.ComputeHammingDistance(qBq1, fBq1);
        Assert.True(closeDist < farDist);
    }

    [Fact]
    public async Task SidecarStore_UpsertUpdateCompactAndScopeFilterWorkAccurately()
    {
        const int dim = 128;
        var rng = new Random(7);
        var target = CreateRandomUnitVector(rng, dim);
        var near = PerturbAndNormalize(target, rng, 0.1f);
        var orthogonal = CreateRandomUnitVector(rng, dim);

        using var store = new SidecarVectorStore(_vectorsRoot);
        await store.UpsertBatchAsync("test-model", "v1", dim,
        [
            new SidecarVectorWriteItem(1, orthogonal, 100, 1000),
            new SidecarVectorWriteItem(2, near, 200, 2000),
            new SidecarVectorWriteItem(3, target, 300, 3000)
        ]);

        // Update id=1 to match target even closer, turning old slot into a tombstone.
        await store.UpsertBatchAsync("test-model", "v1", dim,
        [
            new SidecarVectorWriteItem(1, target, 101, 1001)
        ]);

        var statsBeforeCompact = await store.GetModelStatsAsync();
        var modelStats = Assert.Single(statsBeforeCompact);
        Assert.Equal(3, modelStats.ActiveCount);
        Assert.Equal(1, modelStats.TombstoneCount);

        await store.CompactAsync("test-model", "v1");
        var statsAfterCompact = Assert.Single(await store.GetModelStatsAsync());
        Assert.Equal(3, statsAfterCompact.ActiveCount);
        Assert.Equal(0, statsAfterCompact.TombstoneCount);

        // Search restricted to ids {1, 2}: id=1 (updated to target) must rank #1.
        var allowed = new HashSet<long> { 1, 2 };
        var result = await store.SearchTopKAsync("test-model", "v1", dim, target, allowed, limit: 5);
        Assert.False(result.UsedTwoStageBq1);
        Assert.Equal(2, result.EvaluatedCount);
        Assert.Equal(2, result.Matches.Count);
        Assert.Equal(1, result.Matches[0].ImageMetaId);
        Assert.Equal(101, result.Matches[0].SourceFileSize);
        Assert.Equal(2, result.Matches[1].ImageMetaId);
    }

    [Fact]
    public async Task SidecarStore_TwoStageBq1ThenSq8MeetsHighRecallOn20kVectors()
    {
        // Exceeds TwoStageSlotThreshold (15,000) to exercise real Stage 1 BQ1 + Stage 2 SQ8 pipeline.
        const int dim = 512;
        const int totalVectors = 16_000;
        var rng = new Random(2026);
        var query = CreateRandomUnitVector(rng, dim);

        // Plant 20 genuine high-similarity neighbors with descending ground-truth similarity.
        var plantedTopIds = new HashSet<long>();
        var items = new List<SidecarVectorWriteItem>(totalVectors);
        for (var i = 1; i <= 20; i++)
        {
            var noise = 0.08f + i * 0.015f;
            items.Add(new SidecarVectorWriteItem(i, PerturbAndNormalize(query, rng, noise), 1000 + i, 5000 + i));
            plantedTopIds.Add(i);
        }

        for (var i = 21; i <= totalVectors; i++)
        {
            items.Add(new SidecarVectorWriteItem(i, CreateRandomUnitVector(rng, dim), 1000 + i, 5000 + i));
        }

        using var store = new SidecarVectorStore(_vectorsRoot);
        await store.UpsertBatchAsync("sscd", "disc-mixup-512-v1", dim, items);

        var result = await store.SearchTopKAsync("sscd", "disc-mixup-512-v1", dim, query, allowedImageMetaIds: null, limit: 20);
        Assert.True(result.UsedTwoStageBq1);
        Assert.Equal(totalVectors, result.EvaluatedCount);
        Assert.Equal(20, result.Matches.Count);

        var hits = result.Matches.Count(m => plantedTopIds.Contains(m.ImageMetaId));
        Assert.True(hits >= 19, $"Expected Recall@20 >= 19/20 in two-stage BQ1->SQ8 search, got {hits}/20.");
    }

    [Fact]
    public async Task Synchronizer_SyncsFromSqliteHandlesIncrementalAddsAndLazyFileValidation()
    {
        const int dim = 768;
        var rng = new Random(99);
        var query = CreateRandomUnitVector(rng, dim);
        var bestVec = PerturbAndNormalize(query, rng, 0.05f);
        var staleVec = PerturbAndNormalize(query, rng, 0.01f); // closer vector, but its file on disk will be modified!
        var farVec = CreateRandomUnitVector(rng, dim);

        var bestFile = Path.Combine(_testRoot, "best.png");
        var staleFile = Path.Combine(_testRoot, "stale.png");
        var farFile = Path.Combine(_testRoot, "far.png");
        await File.WriteAllBytesAsync(bestFile, new byte[128]);
        await File.WriteAllBytesAsync(staleFile, new byte[128]);
        await File.WriteAllBytesAsync(farFile, new byte[128]);

        var bestInfo = new FileInfo(bestFile);
        var staleInfo = new FileInfo(staleFile);
        var farInfo = new FileInfo(farFile);

        using (var conn = _dbFactory.CreateConnection())
        {
            InsertMetaAndEmbedding(conn, 1, bestFile, bestInfo.Length, bestInfo.LastWriteTimeUtc.Ticks,
                "qwen3-vl-embedding-2b", "mrl768-v1", bestVec, "2026-11-29 10:00:00");
            InsertMetaAndEmbedding(conn, 2, staleFile, staleInfo.Length, staleInfo.LastWriteTimeUtc.Ticks,
                "qwen3-vl-embedding-2b", "mrl768-v1", staleVec, "2026-11-29 10:00:01");
        }

        // Modify staleFile on disk AFTER indexing so Lazy File Validation must reject it.
        await File.WriteAllBytesAsync(staleFile, new byte[256]);

        using var store = new SidecarVectorStore(_vectorsRoot, _dbFactory);
        var metaRepo = new ImageMetaRepository(_dbFactory, new HashDataVersionTracker());
        var embRepo = new ImageEmbeddingRepository(_dbFactory, new CharacterTagSuppressionRepository(_dbFactory));
        var stubSemantic = new StubSemanticService(query);
        using var similarService = new SimilarImageService(metaRepo, embRepo, stubSemantic, sidecarStore: store);

        // First search triggers full stream sync from SQLite and filters out staleFile via Lazy Validation.
        var results1 = await similarService.SearchByTextAsync("sunset", [bestFile, staleFile], limit: 10);
        Assert.Single(results1);
        Assert.Equal(bestFile, results1[0].FilePath);

        // Add a new row in SQLite with a newer UpdatedAt -> triggers incremental sync.
        using (var conn = _dbFactory.CreateConnection())
        {
            InsertMetaAndEmbedding(conn, 3, farFile, farInfo.Length, farInfo.LastWriteTimeUtc.Ticks,
                "qwen3-vl-embedding-2b", "mrl768-v1", farVec, "2026-11-29 10:05:00");
        }

        var results2 = await similarService.SearchByTextAsync("sunset", [bestFile, staleFile, farFile], limit: 10);
        Assert.Equal(2, results2.Count);
        Assert.Equal(bestFile, results2[0].FilePath);
        Assert.Equal(farFile, results2[1].FilePath);
    }

    private static void InsertMetaAndEmbedding(
        SqliteConnection conn,
        long id,
        string path,
        long fileSize,
        long lastWriteTicks,
        string modelKey,
        string modelVersion,
        float[] vector,
        string updatedAt)
    {
        conn.Execute("""
            INSERT INTO ImageMeta (Id, FilePath, FileSize, LastWriteTicks)
            VALUES (@Id, @Path, @Size, @Ticks);
            """, new { Id = id, Path = path, Size = fileSize, Ticks = lastWriteTicks });

        var blob = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, blob, 0, blob.Length);
        conn.Execute("""
            INSERT INTO ImageEmbedding (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob, SourceFileSize, SourceLastWriteTicks, UpdatedAt)
            VALUES (@Id, @ModelKey, @ModelVersion, @Dim, @Blob, @Size, @Ticks, @UpdatedAt);
            """, new
        {
            Id = id,
            ModelKey = modelKey,
            ModelVersion = modelVersion,
            Dim = vector.Length,
            Blob = blob,
            Size = fileSize,
            Ticks = lastWriteTicks,
            UpdatedAt = updatedAt
        });
    }

    private static float[] CreateRandomUnitVector(Random rng, int dim)
    {
        var v = new float[dim];
        for (var i = 0; i < dim; i++)
            v[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
        VectorQuantizer.TryNormalizeL2(v, v);
        return v;
    }

    private static float[] PerturbAndNormalize(float[] baseVec, Random rng, float noiseScale)
    {
        var noise = CreateRandomUnitVector(rng, baseVec.Length);
        var v = new float[baseVec.Length];
        for (var i = 0; i < baseVec.Length; i++)
            v[i] = baseVec[i] + noise[i] * noiseScale;
        VectorQuantizer.TryNormalizeL2(v, v);
        return v;
    }

    private static float ExactDot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float sum = 0;
        for (var i = 0; i < a.Length; i++)
            sum += a[i] * b[i];
        return sum;
    }

    private sealed class StubSemanticService(float[] queryVector) : ISemanticEmbeddingService
    {
        public string ModelKey => "qwen3-vl-embedding-2b";
        public string ModelVersion => "mrl768-v1";
        public string ModelDirectory => string.Empty;
        public string RuntimeDirectory => string.Empty;
        public int EmbeddingDimension => queryVector.Length;
        public bool IsAvailable => true;
        public void ValidateModelFiles() { }
        public Task<float[]> GetImageEmbeddingAsync(string imagePath, CancellationToken ct = default) => Task.FromResult(queryVector);
        public Task<IReadOnlyList<float[]?>> GetImageEmbeddingsBatchAsync(IReadOnlyList<string> imagePaths, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<float[]?>>(imagePaths.Select(_ => (float[]?)queryVector).ToList());
        public Task<float[]> GetTextEmbeddingAsync(string text, CancellationToken ct = default) => Task.FromResult(queryVector);
        public void ReleaseModel() { }
        public void Dispose() { }
    }
}
