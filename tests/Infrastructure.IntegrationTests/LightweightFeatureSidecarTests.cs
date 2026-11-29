using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Hashing;
using ImageManager.Infrastructure.Media;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class LightweightFeatureSidecarTests : IAsyncLifetime
{
    private readonly string _testRoot;
    private readonly string _vectorsRoot;
    private readonly IDbContextFactory _dbFactory;
    private readonly ImageMetaRepository _metaRepo;
    private readonly ImageEmbeddingRepository _embeddingRepo;
    private readonly LightweightFeatureSidecarStore _lightweightStore;

    public LightweightFeatureSidecarTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "ImageManager_LightweightSidecar_" + Guid.NewGuid().ToString("N"));
        _vectorsRoot = Path.Combine(_testRoot, "vectors");
        Directory.CreateDirectory(_testRoot);

        _dbFactory = new DbContextFactory(Path.Combine(_testRoot, "test.db"));
        using var conn = _dbFactory.CreateConnection();
        DatabaseInitializer.Initialize(conn);

        _metaRepo = new ImageMetaRepository(
            new ImageMetaReadRepository(_dbFactory),
            new ImageMetaWriteRepository(_dbFactory),
            new ImageTagRepository(_dbFactory),
            new ImageHashRepository(_dbFactory));
        _embeddingRepo = new ImageEmbeddingRepository(_dbFactory, new CharacterTagSuppressionRepository(_dbFactory));
        _lightweightStore = new LightweightFeatureSidecarStore(_vectorsRoot, _dbFactory);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _lightweightStore.Dispose();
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
    public async Task PerceptualSidecar_MatchesScorerParityShortCircuitsAndValidatesDiskFiles()
    {
        var queryPath = CreateGradientImage("query.jpg", SKColors.RoyalBlue, SKColors.Gold, stripe: false);
        var closePath = CreateGradientImage("close.jpg", SKColors.RoyalBlue, SKColors.Gold, stripe: false);
        var stalePath = CreateGradientImage("stale.jpg", SKColors.RoyalBlue, SKColors.Gold, stripe: false);
        var farPaths = new List<string>();
        for (var i = 0; i < 60; i++)
        {
            var c1 = new SKColor((byte)((i * 37) % 256), (byte)((i * 73) % 256), (byte)((i * 19) % 256));
            var c2 = new SKColor((byte)((i * 53 + 120) % 256), (byte)((i * 11 + 80) % 256), (byte)((i * 97) % 256));
            farPaths.Add(CreateGradientImage($"far_{i}.jpg", c1, c2, stripe: true));
        }

        var allPaths = new List<string> { queryPath, closePath, stalePath };
        allPaths.AddRange(farPaths);

        foreach (var path in allPaths)
            await InsertHashedMetaAsync(path);

        // 也插入 200 条随机极端远距离合成感知哈希，验证 3-Hash 汉明上界短路跳过直方图读取
        var queryHashStr = HashService.ComputeCombinedPerceptualHashFromFile(queryPath);
        Assert.True(SimilarImageScorer.TryParsePerceptualHash(queryHashStr, out var queryParsed));
        var invertedA = new string(queryHashStr.Split('|')[0].Select(c => c == '0' ? '1' : '0').ToArray());
        var invertedD = new string(queryHashStr.Split('|')[1].Select(c => c == '0' ? '1' : '0').ToArray());
        var invertedP = new string(queryHashStr.Split('|')[2].Select(c => c == '0' ? '1' : '0').ToArray());
        var dummyHist = string.Join(",", Enumerable.Repeat("0.0156", 64));
        var oppositeHash = $"{invertedA}|{invertedD}|{invertedP}|{dummyHist}";
        for (var i = 0; i < 200; i++)
        {
            var fakePath = Path.Combine(_testRoot, $"opposite_{i}.jpg");
            await _metaRepo.UpsertAsync(new ImageMeta
            {
                FilePath = fakePath,
                FileHash = $"opp_{i}",
                PerceptualHash = oppositeHash,
                Width = 64,
                Height = 64,
                FileSize = 100,
                LastWriteTicks = DateTime.UtcNow.Ticks,
                HashStatus = 1
            });
            allPaths.Add(fakePath);
        }

        // 先用侧车同步并验证短路效果
        await _lightweightStore.EnsurePerceptualSyncedAsync();
        var rawSearch = await _lightweightStore.SearchPerceptualTopKAsync(
            queryParsed.Average, queryParsed.Difference, queryParsed.Perceptual, queryParsed.Histogram,
            allowedImageIds: null, limit: 10);
        Assert.True(rawSearch.EvaluatedCount >= 260);
        Assert.True(rawSearch.HistogramEvaluatedCount < rawSearch.EvaluatedCount / 2,
            $"Expected 3-hash short-circuit to prune distant hashes, evaluated={rawSearch.EvaluatedCount}, histEvaluated={rawSearch.HistogramEvaluatedCount}");

        // 篡改 stalePath 磁盘内容，验证后置 Lazy File Validation 自动剔除失效文件
        await AppendBytesAsync(stalePath, [1, 2, 3, 4, 5]);

        using var sidecarService = new SimilarImageService(
            _metaRepo, _embeddingRepo, new NoOpSemanticEmbeddingService(),
            lightweightSidecarStore: _lightweightStore);
        using var legacyService = new SimilarImageService(
            _metaRepo, _embeddingRepo, new NoOpSemanticEmbeddingService());

        var sidecarResults = await sidecarService.SearchByImageAsync(
            queryPath, allPaths, SimilaritySearchMode.Perceptual, limit: 10);
        var legacyResults = await legacyService.SearchByImageAsync(
            queryPath, allPaths.Where(p => !string.Equals(p, stalePath, StringComparison.OrdinalIgnoreCase)),
            SimilaritySearchMode.Perceptual, limit: 10);

        Assert.NotEmpty(sidecarResults);
        Assert.Equal(closePath, sidecarResults[0].FilePath);
        Assert.Equal(SimilarityMatchKind.PerceptualStrict, sidecarResults[0].MatchKind);
        Assert.DoesNotContain(sidecarResults, r => string.Equals(r.FilePath, stalePath, StringComparison.OrdinalIgnoreCase));

        // 校验与原浮点和直方图算法的分值误差 < 0.001
        var legacyTop = legacyResults.First(r => string.Equals(r.FilePath, closePath, StringComparison.OrdinalIgnoreCase));
        Assert.True(MathF.Abs(sidecarResults[0].Score - legacyTop.Score) < 0.001f,
            $"Perceptual score drift too large: sidecar={sidecarResults[0].Score} vs legacy={legacyTop.Score}");

        // 数据库更新感知哈希后，再次同步应自动感知变更
        var refreshedHash = HashService.ComputeCombinedPerceptualHashFromFile(closePath);
        var updatedPath = CreateGradientImage("newly_added.jpg", SKColors.RoyalBlue, SKColors.Gold, stripe: false);
        await InsertHashedMetaAsync(updatedPath, refreshedHash);
        allPaths.Add(updatedPath);

        var afterAdd = await sidecarService.SearchByImageAsync(
            queryPath, allPaths, SimilaritySearchMode.Perceptual, limit: 10);
        Assert.Contains(afterAdd, r => string.Equals(r.FilePath, updatedPath, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ColorAndAtmosphereSidecars_MatchFloat32RankingAndRejectStaleDiskFiles()
    {
        var queryPath = CreateGradientImage("sig_query.jpg", SKColors.Crimson, SKColors.OrangeRed, stripe: false);
        var nearPath = CreateGradientImage("sig_near.jpg", SKColors.Crimson, SKColors.DarkOrange, stripe: false);
        var midPath = CreateGradientImage("sig_mid.jpg", SKColors.MediumPurple, SKColors.CornflowerBlue, stripe: false);
        var farPath = CreateGradientImage("sig_far.jpg", SKColors.DarkSlateGray, SKColors.ForestGreen, stripe: true);
        var stalePath = CreateGradientImage("sig_stale.jpg", SKColors.Crimson, SKColors.OrangeRed, stripe: false);

        var paths = new[] { queryPath, nearPath, midPath, farPath, stalePath };
        var colorWrites = new List<SearchEmbeddingWrite>();
        var atmoWrites = new List<SearchEmbeddingWrite>();

        foreach (var path in paths)
        {
            var id = await InsertHashedMetaAsync(path);
            var info = new FileInfo(path);
            colorWrites.Add(new SearchEmbeddingWrite(id, info.Length, info.LastWriteTimeUtc.Ticks, ImageSignatureService.ComputeColor(path)));
            atmoWrites.Add(new SearchEmbeddingWrite(id, info.Length, info.LastWriteTimeUtc.Ticks, ImageSignatureService.ComputeAtmosphere(path)));
        }

        await _embeddingRepo.UpsertSearchBatchAsync(colorWrites, ImageSignatureService.ColorModelKey, ImageSignatureService.ModelVersion);
        await _embeddingRepo.UpsertSearchBatchAsync(atmoWrites, ImageSignatureService.AtmosphereModelKey, ImageSignatureService.ModelVersion);

        // 修改 stalePath，触发后置文件校验拦截
        await AppendBytesAsync(stalePath, [9, 8, 7, 6]);

        using var sidecarService = new SimilarImageService(
            _metaRepo, _embeddingRepo, new NoOpSemanticEmbeddingService(),
            lightweightSidecarStore: _lightweightStore);
        using var legacyService = new SimilarImageService(
            _metaRepo, _embeddingRepo, new NoOpSemanticEmbeddingService());

        foreach (var mode in new[] { SimilaritySearchMode.Color, SimilaritySearchMode.Atmosphere })
        {
            var sidecarResults = await sidecarService.SearchByImageAsync(queryPath, paths, mode, limit: 10);
            var legacyResults = await legacyService.SearchByImageAsync(queryPath, paths, mode, limit: 10);

            Assert.Equal(3, sidecarResults.Count);
            Assert.Equal(legacyResults.Select(r => r.FilePath).ToList(), sidecarResults.Select(r => r.FilePath).ToList());
            Assert.Equal(nearPath, sidecarResults[0].FilePath);
            Assert.DoesNotContain(sidecarResults, r => string.Equals(r.FilePath, stalePath, StringComparison.OrdinalIgnoreCase));

            for (var i = 0; i < sidecarResults.Count; i++)
            {
                Assert.True(MathF.Abs(sidecarResults[i].Score - legacyResults[i].Score) < 0.001f,
                    $"Mode={mode} idx={i} score drift: sidecar={sidecarResults[i].Score} legacy={legacyResults[i].Score}");
            }
        }

        var stats = await _lightweightStore.GetStatsAsync();
        Assert.Contains(stats, s => s.Key == $"{ImageSignatureService.ColorModelKey}/{ImageSignatureService.ModelVersion}" && s.ActiveCount == 5);
        Assert.Contains(stats, s => s.Key == $"{ImageSignatureService.AtmosphereModelKey}/{ImageSignatureService.ModelVersion}" && s.ActiveCount == 5);

        await _lightweightStore.DeleteSignatureModelAsync(ImageSignatureService.ColorModelKey, ImageSignatureService.ModelVersion);
        var statsAfterDelete = await _lightweightStore.GetStatsAsync();
        Assert.DoesNotContain(statsAfterDelete, s => s.Key == $"{ImageSignatureService.ColorModelKey}/{ImageSignatureService.ModelVersion}");
    }

    private async Task<long> InsertHashedMetaAsync(string filePath, string? explicitHash = null)
    {
        var info = new FileInfo(filePath);
        var hash = explicitHash ?? HashService.ComputeCombinedPerceptualHashFromFile(filePath);
        return await _metaRepo.UpsertAsync(new ImageMeta
        {
            FilePath = filePath,
            FileHash = Guid.NewGuid().ToString("N"),
            PerceptualHash = hash,
            Width = 64,
            Height = 64,
            FileSize = info.Length,
            LastWriteTicks = info.LastWriteTimeUtc.Ticks,
            HashStatus = 1
        });
    }

    private string CreateGradientImage(string fileName, SKColor topColor, SKColor bottomColor, bool stripe)
    {
        var path = Path.Combine(_testRoot, fileName);
        using var bitmap = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(bitmap);
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0), new SKPoint(64, 64), [topColor, bottomColor], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(0, 0, 64, 64, paint);

        if (stripe)
        {
            using var stripePaint = new SKPaint { Color = SKColors.Black };
            for (var x = 0; x < 64; x += 8)
                canvas.DrawRect(x, 0, 3, 64, stripePaint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        using var stream = File.Open(path, FileMode.Create, FileAccess.Write);
        data.SaveTo(stream);
        return path;
    }

    private static async Task AppendBytesAsync(string path, byte[] extra)
    {
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(extra);
    }

    private sealed class NoOpSemanticEmbeddingService : ISemanticEmbeddingService
    {
        public string ModelKey => "noop";
        public string ModelVersion => "v1";
        public string ModelDirectory => string.Empty;
        public string RuntimeDirectory => string.Empty;
        public int EmbeddingDimension => 8;
        public bool IsAvailable => false;
        public void ValidateModelFiles() { }
        public Task<float[]> GetImageEmbeddingAsync(string filePath, CancellationToken ct = default) => Task.FromResult(Array.Empty<float>());
        public Task<IReadOnlyList<float[]?>> GetImageEmbeddingsBatchAsync(IReadOnlyList<string> filePaths, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<float[]?>>([]);
        public Task<float[]> GetTextEmbeddingAsync(string query, CancellationToken ct = default) => Task.FromResult(Array.Empty<float>());
        public void ReleaseModel() { }
        public void Dispose() { }
    }
}
