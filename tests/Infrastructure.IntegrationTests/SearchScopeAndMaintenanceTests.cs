using Dapper;
using ImageManager.Core.Catalog;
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

public sealed class SearchScopeAndMaintenanceTests : IAsyncLifetime
{
    private readonly string _testRoot;
    private readonly string _vectorsRoot;
    private readonly IDbContextFactory _dbFactory;
    private readonly ImageMetaRepository _metaRepo;
    private readonly ImageEmbeddingRepository _embeddingRepo;
    private readonly SidecarVectorStore _sidecarStore;
    private readonly LightweightFeatureSidecarStore _lightweightStore;
    private readonly TagInvertedBitmapCache _tagBitmapCache;
    private readonly DatabaseSearchScopeResolver _scopeResolver;

    public SearchScopeAndMaintenanceTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "ImageManager_Phase4_" + Guid.NewGuid().ToString("N"));
        _vectorsRoot = Path.Combine(_testRoot, "vectors");
        Directory.CreateDirectory(_testRoot);

        _dbFactory = new DbContextFactory(Path.Combine(_testRoot, "test.db"));
        using var conn = _dbFactory.CreateConnection();
        DatabaseInitializer.Initialize(conn);

        _tagBitmapCache = new TagInvertedBitmapCache();
        _metaRepo = new ImageMetaRepository(
            new ImageMetaReadRepository(_dbFactory),
            new ImageMetaWriteRepository(_dbFactory, tagBitmapCache: _tagBitmapCache),
            new ImageTagRepository(_dbFactory, _tagBitmapCache),
            new ImageHashRepository(_dbFactory));
        _embeddingRepo = new ImageEmbeddingRepository(_dbFactory, new CharacterTagSuppressionRepository(_dbFactory));
        _sidecarStore = new SidecarVectorStore(_vectorsRoot, _dbFactory);
        _lightweightStore = new LightweightFeatureSidecarStore(_vectorsRoot, _dbFactory);
        _scopeResolver = new DatabaseSearchScopeResolver(_dbFactory);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _sidecarStore.Dispose();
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
    public async Task DatabaseSearchScopeResolver_PhysicalAndVirtualScopes_ResolveExactIdBitmaps()
    {
        var rootDir = Path.Combine(_testRoot, "Root");
        var subManaged = Path.Combine(rootDir, "SubManaged");
        var subUnregistered = Path.Combine(rootDir, "SubUnreg");
        var otherDir = Path.Combine(_testRoot, "Other");
        Directory.CreateDirectory(subManaged);
        Directory.CreateDirectory(subUnregistered);
        Directory.CreateDirectory(otherDir);

        long rootFolderId;
        long subFolderId;
        long vfParentId;
        long vfChildId;
        using (var conn = _dbFactory.CreateConnection())
        {
            rootFolderId = await conn.ExecuteScalarAsync<long>("INSERT INTO Folder (Path) VALUES (@P); SELECT last_insert_rowid();", new { P = rootDir });
            subFolderId = await conn.ExecuteScalarAsync<long>("INSERT INTO Folder (Path) VALUES (@P); SELECT last_insert_rowid();", new { P = subManaged });
            vfParentId = await conn.ExecuteScalarAsync<long>("INSERT INTO VirtualFolder (Name) VALUES ('Parent'); SELECT last_insert_rowid();");
            vfChildId = await conn.ExecuteScalarAsync<long>("INSERT INTO VirtualFolder (ParentId, Name) VALUES (@Pid, 'Child'); SELECT last_insert_rowid();", new { Pid = vfParentId });
        }

        var idRootDirect = await InsertDummyMetaAsync(Path.Combine(rootDir, "a.jpg"), rootFolderId);
        var idRootNullFolder = await InsertDummyMetaAsync(Path.Combine(rootDir, "orphan.jpg"), folderId: null);
        var idSubManaged = await InsertDummyMetaAsync(Path.Combine(subManaged, "b.jpg"), subFolderId);
        var idSubUnreg = await InsertDummyMetaAsync(Path.Combine(subUnregistered, "c.jpg"), rootFolderId);
        var idOther = await InsertDummyMetaAsync(Path.Combine(otherDir, "d.jpg"), folderId: null);

        using (var conn = _dbFactory.CreateConnection())
        {
            await conn.ExecuteAsync("INSERT INTO VirtualFolderMember (VirtualFolderId, ImageMetaId) VALUES (@V, @M)", new { V = vfParentId, M = idRootDirect });
            await conn.ExecuteAsync("INSERT INTO VirtualFolderMember (VirtualFolderId, ImageMetaId) VALUES (@V, @M)", new { V = vfChildId, M = idOther });
        }

        // 1. 物理已纳管根目录 + 递归（走 FolderId 覆盖索引 + FolderId IS NULL 补漏）
        var recursiveRoot = await _scopeResolver.ResolveIdScopeAsync(BrowseLocation.ForPhysical(rootDir), recursive: true);
        Assert.Equal(4, recursiveRoot.EffectiveCount);
        Assert.True(recursiveRoot.Contains(idRootDirect));
        Assert.True(recursiveRoot.Contains(idRootNullFolder));
        Assert.True(recursiveRoot.Contains(idSubManaged));
        Assert.True(recursiveRoot.Contains(idSubUnreg));
        Assert.False(recursiveRoot.Contains(idOther));

        // 2. 物理根目录 + 非递归
        var directRoot = await _scopeResolver.ResolveIdScopeAsync(BrowseLocation.ForPhysical(rootDir), recursive: false);
        Assert.Equal(2, directRoot.EffectiveCount);
        Assert.True(directRoot.Contains(idRootDirect));
        Assert.True(directRoot.Contains(idRootNullFolder));
        Assert.False(directRoot.Contains(idSubManaged));

        // 3. 未独立纳管的物理子目录 + 递归（走路径前缀谓词，不误收同 FolderId 的父目录图片）
        var unregSub = await _scopeResolver.ResolveIdScopeAsync(BrowseLocation.ForPhysical(subUnregistered), recursive: true);
        Assert.Equal(1, unregSub.EffectiveCount);
        Assert.True(unregSub.Contains(idSubUnreg));
        Assert.False(unregSub.Contains(idRootDirect));

        // 4. 虚拟合集递归与非递归
        var vfDirect = await _scopeResolver.ResolveIdScopeAsync(BrowseLocation.ForVirtual(vfParentId), recursive: false);
        Assert.Equal(1, vfDirect.EffectiveCount);
        Assert.True(vfDirect.Contains(idRootDirect));

        var vfRec = await _scopeResolver.ResolveIdScopeAsync(BrowseLocation.ForVirtual(vfParentId), recursive: true);
        Assert.Equal(2, vfRec.EffectiveCount);
        Assert.True(vfRec.Contains(idRootDirect));
        Assert.True(vfRec.Contains(idOther));

        // 5. Top-K 路径批量回表与单图 ID 查询
        var mapped = await _scopeResolver.GetPathsByIdsAsync([idSubManaged, idOther]);
        Assert.Equal(2, mapped.Count);
        Assert.Equal(Path.Combine(subManaged, "b.jpg"), mapped[idSubManaged]);
        Assert.Equal(idSubUnreg, await _scopeResolver.GetImageIdByPathAsync(Path.Combine(subUnregistered, "c.jpg")));
    }

    [Fact]
    public async Task SimilarImageService_IdScopeSearch_WorksAcrossAllModesAndRejectsStaleDiskFiles()
    {
        var scopeDir = Path.Combine(_testRoot, "Gallery");
        var outsideDir = Path.Combine(_testRoot, "Outside");
        Directory.CreateDirectory(scopeDir);
        Directory.CreateDirectory(outsideDir);

        long scopeFolderId;
        using (var conn = _dbFactory.CreateConnection())
            scopeFolderId = await conn.ExecuteScalarAsync<long>("INSERT INTO Folder (Path) VALUES (@P); SELECT last_insert_rowid();", new { P = scopeDir });

        var queryPath = CreateColorImage(Path.Combine(scopeDir, "query.png"), SKColors.Crimson, SKColors.Orange);
        var matchPath = CreateColorImage(Path.Combine(scopeDir, "match.png"), SKColors.Crimson, SKColors.DarkOrange);
        var stalePath = CreateColorImage(Path.Combine(scopeDir, "stale.png"), SKColors.Crimson, SKColors.Orange);
        var outsidePath = CreateColorImage(Path.Combine(outsideDir, "outside.png"), SKColors.Crimson, SKColors.Orange);

        var idQuery = await InsertHashedMetaAsync(queryPath, scopeFolderId);
        var idMatch = await InsertHashedMetaAsync(matchPath, scopeFolderId);
        var idStale = await InsertHashedMetaAsync(stalePath, scopeFolderId);
        var idOutside = await InsertHashedMetaAsync(outsidePath, folderId: null);

        var semanticStub = new FixedSemanticService();
        var semWrites = new List<SearchEmbeddingWrite>();
        var colorWrites = new List<SearchEmbeddingWrite>();
        var atmoWrites = new List<SearchEmbeddingWrite>();
        foreach (var (id, path, semVec) in new[]
        {
            (idQuery, queryPath, CreateUnitVec(64, 0)),
            (idMatch, matchPath, CreateUnitVec(64, 0, 0.05f)),
            (idStale, stalePath, CreateUnitVec(64, 0)),
            (idOutside, outsidePath, CreateUnitVec(64, 0))
        })
        {
            var info = new FileInfo(path);
            semWrites.Add(new SearchEmbeddingWrite(id, info.Length, info.LastWriteTimeUtc.Ticks, semVec));
            colorWrites.Add(new SearchEmbeddingWrite(id, info.Length, info.LastWriteTimeUtc.Ticks, ImageSignatureService.ComputeColor(path)));
            atmoWrites.Add(new SearchEmbeddingWrite(id, info.Length, info.LastWriteTimeUtc.Ticks, ImageSignatureService.ComputeAtmosphere(path)));
        }

        await _embeddingRepo.UpsertSearchBatchAsync(semWrites, semanticStub.ModelKey, semanticStub.ModelVersion);
        await _embeddingRepo.UpsertSearchBatchAsync(colorWrites, ImageSignatureService.ColorModelKey, ImageSignatureService.ModelVersion);
        await _embeddingRepo.UpsertSearchBatchAsync(atmoWrites, ImageSignatureService.AtmosphereModelKey, ImageSignatureService.ModelVersion);

        // 篡改 stalePath 磁盘内容
        await using (var fs = new FileStream(stalePath, FileMode.Append, FileAccess.Write, FileShare.None))
            await fs.WriteAsync(new byte[] { 1, 2, 3, 4 });

        using var service = new SimilarImageService(
            _metaRepo, _embeddingRepo, semanticStub,
            sidecarStore: _sidecarStore,
            lightweightSidecarStore: _lightweightStore,
            scopeResolver: _scopeResolver);
        Assert.True(service.SupportsIdScopeSearch);

        var scope = await _scopeResolver.ResolveIdScopeAsync(BrowseLocation.ForPhysical(scopeDir), recursive: true);

        foreach (var mode in new[] { SimilaritySearchMode.Semantic, SimilaritySearchMode.Color, SimilaritySearchMode.Atmosphere, SimilaritySearchMode.Perceptual })
        {
            var results = await service.SearchByImageInScopeAsync(queryPath, scope, mode, limit: 10);
            Assert.Single(results);
            Assert.Equal(matchPath, results[0].FilePath);
        }

        var textResults = await service.SearchByTextInScopeAsync("red sunset", scope, limit: 10);
        Assert.Equal(2, textResults.Count); // queryPath + matchPath (stalePath rejected, outsidePath out of scope)
        Assert.DoesNotContain(textResults, r => string.Equals(r.FilePath, stalePath, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(textResults, r => string.Equals(r.FilePath, outsidePath, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task VectorStorageMaintenanceService_ReportsHealthCompactsTombstonesAndCleansLegacyVectors()
    {
        var img1 = CreateColorImage(Path.Combine(_testRoot, "m1.png"), SKColors.SteelBlue, SKColors.White);
        var img2 = CreateColorImage(Path.Combine(_testRoot, "m2.png"), SKColors.ForestGreen, SKColors.Yellow);
        var id1 = await InsertHashedMetaAsync(img1, folderId: null);
        var id2 = await InsertHashedMetaAsync(img2, folderId: null);
        var info1 = new FileInfo(img1);
        var info2 = new FileInfo(img2);

        // 写入有效 Qwen3-VL 向量 + 旧版 Chinese-CLIP 向量 + 失效尺寸向量
        await _embeddingRepo.UpsertSearchBatchAsync(
            [
                new SearchEmbeddingWrite(id1, info1.Length, info1.LastWriteTimeUtc.Ticks, CreateUnitVec(64, 1)),
                new SearchEmbeddingWrite(id2, info2.Length, info2.LastWriteTimeUtc.Ticks, CreateUnitVec(64, 2))
            ],
            Qwen3VlEmbeddingService.DefaultModelKey,
            Qwen3VlEmbeddingService.DefaultModelVersion);

        await _embeddingRepo.UpsertSearchBatchAsync(
            [new SearchEmbeddingWrite(id1, info1.Length, info1.LastWriteTimeUtc.Ticks, CreateUnitVec(64, 3))],
            Qwen3VlEmbeddingService.LegacyChineseClipModelKey,
            Qwen3VlEmbeddingService.LegacyChineseClipModelVersion);

        // 模拟历史文件尺寸变化后遗留的失效向量记录
        await _embeddingRepo.UpsertSearchBatchAsync(
            [new SearchEmbeddingWrite(id2, info2.Length, info2.LastWriteTimeUtc.Ticks, CreateUnitVec(32, 0))],
            ImageSignatureService.ColorModelKey,
            ImageSignatureService.ModelVersion);
        using (var conn = _dbFactory.CreateConnection())
        {
            await conn.ExecuteAsync(
                "UPDATE ImageEmbedding SET SourceFileSize = @StaleSize WHERE ImageMetaId = @Id AND ModelKey = @Key",
                new { StaleSize = info2.Length + 999, Id = id2, Key = ImageSignatureService.ColorModelKey });
        }

        // 触发一次侧车同步并制造墓碑槽位（二次 Upsert 同 ID 会将旧槽标为墓碑）
        await _sidecarStore.EnsureSyncedFromDatabaseAsync(
            Qwen3VlEmbeddingService.DefaultModelKey, Qwen3VlEmbeddingService.DefaultModelVersion, 64);
        await _sidecarStore.UpsertBatchAsync(
            Qwen3VlEmbeddingService.DefaultModelKey,
            Qwen3VlEmbeddingService.DefaultModelVersion,
            64,
            [new SidecarVectorWriteItem(id1, CreateUnitVec(64, 4), info1.Length, info1.LastWriteTimeUtc.Ticks)]);
        await _lightweightStore.EnsurePerceptualSyncedAsync();

        var maintenance = new VectorStorageMaintenanceService(
            _dbFactory, _sidecarStore, _lightweightStore, _tagBitmapCache);

        var reportBefore = await maintenance.GetHealthReportAsync();
        Assert.True(reportBefore.MainDatabaseBytes > 0);
        Assert.True(reportBefore.SidecarTotalBytes > 0);
        Assert.DoesNotContain(reportBefore.Items, i => string.IsNullOrWhiteSpace(i.ModelKey) || i.DisplayName.Contains("(0维)"));
        Assert.Equal(reportBefore.Items.Sum(i => i.DiskBytes), reportBefore.SidecarTotalBytes);
        Assert.Equal(1, reportBefore.LegacyChineseClipRowCount);
        Assert.Equal(1, reportBefore.StaleEmbeddingRowCount);

        var qwenItem = reportBefore.Items.First(i => i.ModelKey == Qwen3VlEmbeddingService.DefaultModelKey);
        Assert.Equal(2, qwenItem.ActiveCount);
        Assert.Equal(1, qwenItem.TombstoneCount);
        Assert.True(qwenItem.FragmentationRatio > 0);

        // 1. 紧缩侧车索引清除墓碑
        var compactResult = await maintenance.CompactSidecarIndexesAsync();
        Assert.Equal(1, compactResult.CompactedModels);
        Assert.Equal(1, compactResult.RemovedTombstones);

        var reportAfterCompact = await maintenance.GetHealthReportAsync();
        Assert.Equal(0, reportAfterCompact.Items.First(i => i.ModelKey == Qwen3VlEmbeddingService.DefaultModelKey).TombstoneCount);

        // 2. 清理旧版 Chinese-CLIP 与失效向量 + VACUUM（不删除有效 Qwen3-VL 向量）
        var cleanupResult = await maintenance.CleanupLegacyVectorsAndVacuumAsync();
        Assert.Equal(1, cleanupResult.DeletedLegacyRows);
        Assert.Equal(1, cleanupResult.DeletedStaleRows);
        Assert.True(cleanupResult.DatabaseBytesAfter > 0);

        var reportAfterCleanup = await maintenance.GetHealthReportAsync();
        Assert.Equal(0, reportAfterCleanup.LegacyChineseClipRowCount);
        Assert.Equal(0, reportAfterCleanup.StaleEmbeddingRowCount);
        Assert.Equal(2, reportAfterCleanup.TotalDatabaseEmbeddingRows); // 有效 Qwen3-VL 向量 100% 保留
    }

    private async Task<long> InsertDummyMetaAsync(string path, long? folderId)
    {
        return await _metaRepo.UpsertAsync(new ImageMeta
        {
            FilePath = path,
            FileHash = Guid.NewGuid().ToString("N"),
            FolderId = folderId,
            SystemRating = 0
        });
    }

    private async Task<long> InsertHashedMetaAsync(string filePath, long? folderId)
    {
        var info = new FileInfo(filePath);
        return await _metaRepo.UpsertAsync(new ImageMeta
        {
            FilePath = filePath,
            FileHash = Guid.NewGuid().ToString("N"),
            PerceptualHash = HashService.ComputeCombinedPerceptualHashFromFile(filePath),
            Width = 64,
            Height = 64,
            FileSize = info.Length,
            LastWriteTicks = info.LastWriteTimeUtc.Ticks,
            FolderId = folderId,
            HashStatus = 1
        });
    }

    private static string CreateColorImage(string path, SKColor top, SKColor bottom)
    {
        using var bitmap = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(bitmap);
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0), new SKPoint(64, 64), [top, bottom], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(0, 0, 64, 64, paint);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        using var stream = File.Open(path, FileMode.Create, FileAccess.Write);
        data.SaveTo(stream);
        return path;
    }

    private static float[] CreateUnitVec(int dim, int hotIndex, float jitter = 0f)
    {
        var vec = new float[dim];
        vec[hotIndex % dim] = 1f;
        vec[(hotIndex + 1) % dim] = jitter;
        VectorQuantizer.TryNormalizeL2(vec, vec);
        return vec;
    }

    private sealed class FixedSemanticService : ISemanticEmbeddingService
    {
        public string ModelKey => Qwen3VlEmbeddingService.DefaultModelKey;
        public string ModelVersion => Qwen3VlEmbeddingService.DefaultModelVersion;
        public string ModelDirectory => string.Empty;
        public string RuntimeDirectory => string.Empty;
        public int EmbeddingDimension => 64;
        public bool IsAvailable => true;
        public void ValidateModelFiles() { }
        public Task<float[]> GetImageEmbeddingAsync(string filePath, CancellationToken ct = default)
            => Task.FromResult(CreateUnitVec(64, 0));
        public Task<IReadOnlyList<float[]?>> GetImageEmbeddingsBatchAsync(IReadOnlyList<string> filePaths, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<float[]?>>(filePaths.Select(_ => CreateUnitVec(64, 0)).ToArray());
        public Task<float[]> GetTextEmbeddingAsync(string query, CancellationToken ct = default)
            => Task.FromResult(CreateUnitVec(64, 0));
        public void ReleaseModel() { }
        public void Dispose() { }
    }
}
