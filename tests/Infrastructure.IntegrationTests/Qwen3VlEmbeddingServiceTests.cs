using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Hashing;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class Qwen3VlEmbeddingServiceTests : IAsyncLifetime
{
    private readonly string _testRoot;
    private readonly DbContextFactory _dbFactory;
    private readonly HashDataVersionTracker _versionTracker;
    private readonly ImageMetaRepository _metaRepo;
    private readonly ImageEmbeddingRepository _embeddingRepo;

    public Qwen3VlEmbeddingServiceTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-Qwen3VlTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        var dbPath = Path.Combine(_testRoot, "test.db");
        _dbFactory = new DbContextFactory(dbPath);
        using var conn = _dbFactory.CreateConnection();
        DatabaseInitializer.Initialize(conn);

        _versionTracker = new HashDataVersionTracker();
        _metaRepo = new ImageMetaRepository(_dbFactory, _versionTracker);
        _embeddingRepo = new ImageEmbeddingRepository(_dbFactory, new CharacterTagSuppressionRepository(_dbFactory));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task BuildSemantic_RebuildClearsLegacyChineseClipRows_AndWrites768DimBatch()
    {
        var imgA = CreateTestImage("a.png");
        var imgB = CreateTestImage("b.png");
        var imgBad = CreateTestImage("bad.png");

        var idA = await InsertMetaAsync(imgA, "ha");
        var idB = await InsertMetaAsync(imgB, "hb");
        var idBad = await InsertMetaAsync(imgBad, "hbad");

        // Seed legacy Chinese-CLIP vectors that must be wiped on semantic rebuild
        var legacyVec = MakeUnitVector(512, 0);
        await _embeddingRepo.UpsertSearchBatchAsync(
            [
                new SearchEmbeddingWrite(idA, new FileInfo(imgA).Length, new FileInfo(imgA).LastWriteTimeUtc.Ticks, legacyVec),
                new SearchEmbeddingWrite(idB, new FileInfo(imgB).Length, new FileInfo(imgB).LastWriteTimeUtc.Ticks, legacyVec)
            ],
            Qwen3VlEmbeddingService.LegacyChineseClipModelKey,
            Qwen3VlEmbeddingService.LegacyChineseClipModelVersion);

        var legacyBefore = await _embeddingRepo.GetValidSearchEmbeddingIdsAsync(
            Qwen3VlEmbeddingService.LegacyChineseClipModelKey,
            Qwen3VlEmbeddingService.LegacyChineseClipModelVersion);
        Assert.Equal(2, legacyBefore.Count);

        using var fakeSemantic = new FakeSemanticEmbeddingService(path =>
        {
            if (path.EndsWith("bad.png", StringComparison.OrdinalIgnoreCase))
                return null;
            return path.EndsWith("a.png", StringComparison.OrdinalIgnoreCase)
                ? MakeUnitVector(768, 1)
                : MakeUnitVector(768, 2);
        });
        using var similar = new SimilarImageService(_metaRepo, _embeddingRepo, fakeSemantic, _versionTracker);
        var indexService = new VectorIndexService(_embeddingRepo, _metaRepo, fakeSemantic, similar);

        await indexService.BuildAsync(VectorIndexKind.Semantic, rebuild: true, VectorIndexScope.All);

        Assert.Equal(1, fakeSemantic.BatchCallCount);
        Assert.True(fakeSemantic.ReleaseCallCount >= 1);

        var legacyAfter = await _embeddingRepo.GetValidSearchEmbeddingIdsAsync(
            Qwen3VlEmbeddingService.LegacyChineseClipModelKey,
            Qwen3VlEmbeddingService.LegacyChineseClipModelVersion);
        Assert.Empty(legacyAfter);

        var qwenIds = await _embeddingRepo.GetValidSearchEmbeddingIdsAsync(
            Qwen3VlEmbeddingService.DefaultModelKey,
            Qwen3VlEmbeddingService.DefaultModelVersion);
        Assert.Contains(idA, qwenIds);
        Assert.Contains(idB, qwenIds);
        Assert.DoesNotContain(idBad, qwenIds);

        // Verify SearchByTextAsync ranks imgA first for vector aligned with dim 1
        fakeSemantic.TextVector = MakeUnitVector(768, 1);
        var results = await similar.SearchByTextAsync("test query", [imgA, imgB, imgBad], limit: 10);
        Assert.NotEmpty(results);
        Assert.Equal(imgA, results[0].FilePath, ignoreCase: true);
        Assert.True(results[0].Score > 0.99f);
    }

    private string CreateTestImage(string name)
    {
        var path = Path.Combine(_testRoot, name);
        using var bitmap = new SkiaSharp.SKBitmap(32, 32);
        using var canvas = new SkiaSharp.SKCanvas(bitmap);
        canvas.Clear(SkiaSharp.SKColors.CornflowerBlue);
        using var encoded = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        encoded.SaveTo(stream);
        return path;
    }

    private async Task<long> InsertMetaAsync(string path, string hash)
    {
        var info = new FileInfo(path);
        await _metaRepo.UpsertAsync(new ImageMeta
        {
            FilePath = path,
            FileHash = hash,
            PerceptualHash = new string('0', 64),
            Width = 32,
            Height = 32,
            FileSize = info.Length,
            LastWriteTicks = info.LastWriteTimeUtc.Ticks
        });
        var loaded = await _metaRepo.GetByPathAsync(path);
        return loaded!.Id;
    }

    private static float[] MakeUnitVector(int dim, int hotIndex)
    {
        var vec = new float[dim];
        vec[hotIndex] = 1.0f;
        return vec;
    }

    private sealed class FakeSemanticEmbeddingService : ISemanticEmbeddingService
    {
        private readonly Func<string, float[]?> _imageEncoder;

        public FakeSemanticEmbeddingService(Func<string, float[]?> imageEncoder)
        {
            _imageEncoder = imageEncoder;
        }

        public string ModelKey => Qwen3VlEmbeddingService.DefaultModelKey;
        public string ModelVersion => Qwen3VlEmbeddingService.DefaultModelVersion;
        public int EmbeddingDimension => Qwen3VlEmbeddingService.DefaultEmbeddingDimension;
        public string ModelDirectory => "fake-model";
        public string RuntimeDirectory => "fake-runtime";
        public int BatchCallCount { get; private set; }
        public int ReleaseCallCount { get; private set; }
        public float[] TextVector { get; set; } = MakeUnitVector(768, 0);

        public void ValidateModelFiles() { }

        public Task<float[]> GetImageEmbeddingAsync(string imagePath, CancellationToken ct = default)
            => Task.FromResult(_imageEncoder(imagePath) ?? []);

        public Task<IReadOnlyList<float[]?>> GetImageEmbeddingsBatchAsync(
            IReadOnlyList<string> imagePaths,
            CancellationToken ct = default)
        {
            BatchCallCount++;
            var list = imagePaths.Select(_imageEncoder).ToArray();
            return Task.FromResult<IReadOnlyList<float[]?>>(list);
        }

        public Task<float[]> GetTextEmbeddingAsync(string text, CancellationToken ct = default)
            => Task.FromResult(TextVector);

        public void ReleaseModel() => ReleaseCallCount++;
        public void Dispose() { }
    }
}
