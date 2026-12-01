using Dapper;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Catalog.Duplicates;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Hashing;
using ImageManager.Infrastructure.Imaging;
using ImageManager.Infrastructure.Media;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class DuplicateWorkbenchIntegrationTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _vectorsRoot;
    private readonly DbContextFactory _dbFactory;
    private readonly TagInvertedBitmapCache _tagBitmapCache;
    private readonly ImageMetaRepository _metaRepo;
    private readonly FolderRepository _folderRepo;
    private readonly VirtualFolderRepository _virtualFolderRepo;
    private readonly ImageEmbeddingRepository _embeddingRepo;
    private readonly DatabaseSearchScopeResolver _scopeResolver;
    private readonly LightweightFeatureSidecarStore _lightweightSidecar;
    private readonly SidecarVectorStore _sidecarVectors;
    private readonly DuplicateIgnoreRepository _ignoreRepo;
    private readonly DuplicateScanCoordinator _scanCoordinator;
    private readonly FakeRecycleBinOperator _fakeRecycleBin;
    private readonly DuplicateDisposalService _disposalService;
    private readonly DuplicateWorkbenchService _workbench;
    private readonly HashService _hashService;

    public DuplicateWorkbenchIntegrationTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-DupWorkbenchTests-" + Guid.NewGuid().ToString("N"));
        _vectorsRoot = Path.Combine(_testRoot, "vectors");
        Directory.CreateDirectory(_testRoot);
        Directory.CreateDirectory(_vectorsRoot);

        var dbPath = Path.Combine(_testRoot, "dup_workbench.db");
        _dbFactory = new DbContextFactory(dbPath);
        using (var conn = _dbFactory.CreateConnection())
            DatabaseInitializer.Initialize(conn);

        var versionTracker = new HashDataVersionTracker();
        _tagBitmapCache = new TagInvertedBitmapCache();
        _metaRepo = new ImageMetaRepository(
            new ImageMetaReadRepository(_dbFactory),
            new ImageMetaWriteRepository(_dbFactory, versionTracker, _tagBitmapCache),
            new ImageTagRepository(_dbFactory, _tagBitmapCache),
            new ImageHashRepository(_dbFactory, versionTracker));
        _folderRepo = new FolderRepository(_dbFactory, versionTracker);
        _virtualFolderRepo = new VirtualFolderRepository(_dbFactory);
        _embeddingRepo = new ImageEmbeddingRepository(_dbFactory, new CharacterTagSuppressionRepository(_dbFactory));
        _scopeResolver = new DatabaseSearchScopeResolver(_dbFactory);
        _lightweightSidecar = new LightweightFeatureSidecarStore(_vectorsRoot, _dbFactory);
        _sidecarVectors = new SidecarVectorStore(_vectorsRoot, _dbFactory);
        _ignoreRepo = new DuplicateIgnoreRepository(_dbFactory);
        _fakeRecycleBin = new FakeRecycleBinOperator();
        _hashService = new HashService();

        _scanCoordinator = new DuplicateScanCoordinator(
            _dbFactory, _scopeResolver, _ignoreRepo, _lightweightSidecar, _sidecarVectors);
        _disposalService = new DuplicateDisposalService(
            _dbFactory, new TestThumbnailCacheService(), versionTracker, _tagBitmapCache, _fakeRecycleBin);
        _workbench = new DuplicateWorkbenchService(_scanCoordinator, _disposalService);
    }

    public void Dispose()
    {
        _lightweightSidecar.Dispose();
        _sidecarVectors.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch { }
    }

    private string CreateRichPatternImage(string subDir, string fileName, int width, int height, SKEncodedImageFormat format, int quality, int seed)
    {
        var dir = Path.Combine(_testRoot, subDir);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);

        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(seed == 1 ? new SKColor(28, 42, 80) : new SKColor(210, 180, 40));

        using var paint = new SKPaint { IsAntialias = true };
        if (seed == 1)
        {
            paint.Color = new SKColor(240, 90, 60);
            canvas.DrawCircle(width * 0.35f, height * 0.4f, width * 0.22f, paint);
            paint.Color = new SKColor(70, 210, 160);
            canvas.DrawRect(width * 0.55f, height * 0.25f, width * 0.32f, height * 0.55f, paint);
            paint.Color = SKColors.White;
            canvas.DrawRect(width * 0.1f, height * 0.72f, width * 0.8f, height * 0.12f, paint);
        }
        else
        {
            paint.Color = new SKColor(40, 120, 230);
            canvas.DrawRect(0, 0, width * 0.5f, height * 0.5f, paint);
            paint.Color = new SKColor(20, 20, 20);
            canvas.DrawCircle(width * 0.72f, height * 0.68f, width * 0.25f, paint);
        }

        using var encoded = bitmap.Encode(format, quality);
        using var stream = File.Create(path);
        encoded.SaveTo(stream);
        return path;
    }

    private async Task<long> AddFolderAndGetIdAsync(string path)
    {
        await _folderRepo.AddAsync(path);
        var folders = await _folderRepo.GetAllAsync();
        return folders.Single(f => string.Equals(f.Path.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)).Id;
    }

    private async Task<long> RegisterImageAsync(
        string path,
        long folderId,
        bool computePerceptualHash = false,
        bool storeFileHash = true)
    {
        var info = new FileInfo(path);
        string? fileHash = storeFileHash ? _hashService.ComputeFileHash(path) : null;
        string? pHash = computePerceptualHash ? _hashService.ComputePerceptualHash(await File.ReadAllBytesAsync(path)) : null;

        var meta = new ImageMeta
        {
            FilePath = path,
            FolderId = folderId,
            FileSize = info.Length,
            LastWriteTicks = info.LastWriteTimeUtc.Ticks,
            FileHash = fileHash,
            PerceptualHash = pHash,
            HashStatus = pHash is not null ? 1 : 0
        };
        return await _metaRepo.UpsertAsync(meta);
    }

    [Fact]
    public async Task Scan_ThreeTiers_DetectsMd5PerceptualAndSscdDisjointly()
    {
        var mainDir = Path.Combine(_testRoot, "lib");
        Directory.CreateDirectory(mainDir);
        var folderId = await AddFolderAndGetIdAsync(mainDir);

        // Pair 1 (MD5 exact, one missing FileHash in DB to test on-demand backfill)
        var exactA = CreateRichPatternImage("lib", "exact_a.png", 128, 128, SKEncodedImageFormat.Png, 100, seed: 1);
        var exactB = Path.Combine(mainDir, "exact_b.png");
        File.Copy(exactA, exactB);
        var idExactA = await RegisterImageAsync(exactA, folderId, computePerceptualHash: true, storeFileHash: true);
        var idExactB = await RegisterImageAsync(exactB, folderId, computePerceptualHash: true, storeFileHash: false);

        // Pair 2 (Perceptual near-duplicate: same scene PNG vs compressed JPG, different MD5)
        var percPng = CreateRichPatternImage("lib", "scene2.png", 160, 120, SKEncodedImageFormat.Png, 100, seed: 2);
        var percJpg = CreateRichPatternImage("lib", "scene2.jpg", 160, 120, SKEncodedImageFormat.Jpeg, 85, seed: 2);
        var idPercPng = await RegisterImageAsync(percPng, folderId, computePerceptualHash: true, storeFileHash: true);
        var idPercJpg = await RegisterImageAsync(percJpg, folderId, computePerceptualHash: true, storeFileHash: true);

        // Pair 3 (SSCD derivative: distinct pixels/perceptual, close 512d SSCD embeddings)
        var sscdOrig = CreateRichPatternImage("lib", "sscd_orig.png", 200, 150, SKEncodedImageFormat.Png, 100, seed: 1);
        var sscdCrop = CreateRichPatternImage("lib", "sscd_crop.jpg", 100, 100, SKEncodedImageFormat.Jpeg, 80, seed: 2);
        var idSscdOrig = await RegisterImageAsync(sscdOrig, folderId, computePerceptualHash: false, storeFileHash: true);
        var idSscdCrop = await RegisterImageAsync(sscdCrop, folderId, computePerceptualHash: false, storeFileHash: true);

        var vecA = new float[SscdEmbeddingService.Dimension];
        var vecB = new float[SscdEmbeddingService.Dimension];
        for (var i = 0; i < vecA.Length; i++)
        {
            vecA[i] = MathF.Sin(i * 0.13f + 0.5f);
            vecB[i] = vecA[i] + ((i % 7 == 0) ? 0.05f : -0.02f); // cosine > 0.99
        }
        var sscdWriter = new SscdIndexWriter(_dbFactory);
        var sscdWritten = await sscdWriter.WriteAsync(
            [
                new SscdIndexWrite(idSscdOrig, sscdOrig, new FileInfo(sscdOrig).Length, new FileInfo(sscdOrig).LastWriteTimeUtc.Ticks, vecA, ExpectedHash: _hashService.ComputeFileHash(sscdOrig)),
                new SscdIndexWrite(idSscdCrop, sscdCrop, new FileInfo(sscdCrop).Length, new FileInfo(sscdCrop).LastWriteTimeUtc.Ticks, vecB, ExpectedHash: _hashService.ComputeFileHash(sscdCrop))
            ]);
        Assert.Equal(2, sscdWritten);

        var result = await _workbench.ScanAsync(new DuplicateScanRequest(
            DuplicateScopeMode.SingleScope,
            SearchScopeSelection.AllLibrary()));

        Assert.False(result.Cancelled);
        Assert.Equal(6, result.Coverage.ScopedImageCount);
        Assert.True(result.Coverage.PerceptualIndexedCount >= 4);
        Assert.Equal(2, result.Coverage.SscdIndexedCount);

        // Verify strict disjointness (no image appears in more than 1 group)
        var seenIds = new HashSet<long>();
        foreach (var g in result.Groups)
        {
            foreach (var item in g.Items)
                Assert.True(seenIds.Add(item.ImageMetaId), $"Image {item.ImageMetaId} appeared in multiple duplicate groups.");
        }

        // Exact MD5 group detected and backfilled missing FileHash
        var exactGroup = result.Groups.FirstOrDefault(g => g.Items.Any(i => i.ImageMetaId == idExactA) && g.Items.Any(i => i.ImageMetaId == idExactB));
        Assert.NotNull(exactGroup);
        Assert.Equal(DuplicateMatchTier.ExactMd5, exactGroup!.GroupTier);
        var refreshedExactB = await _metaRepo.GetByIdAsync(idExactB);
        Assert.False(string.IsNullOrWhiteSpace(refreshedExactB?.FileHash));

        // Perceptual PNG vs JPG detected, recommending higher-quality PNG
        var percGroup = result.Groups.FirstOrDefault(g => g.Items.Any(i => i.ImageMetaId == idPercPng) && g.Items.Any(i => i.ImageMetaId == idPercJpg));
        Assert.NotNull(percGroup);
        Assert.Equal(DuplicateMatchTier.Perceptual, percGroup!.GroupTier);
        Assert.Equal(idPercPng, percGroup.RecommendedKeepImageId);

        // SSCD derivative detected, recommending higher-resolution PNG
        var sscdGroup = result.Groups.FirstOrDefault(g => g.Items.Any(i => i.ImageMetaId == idSscdOrig) && g.Items.Any(i => i.ImageMetaId == idSscdCrop));
        Assert.NotNull(sscdGroup);
        Assert.Equal(DuplicateMatchTier.SscdDerivative, sscdGroup!.GroupTier);
        Assert.Equal(idSscdOrig, sscdGroup.RecommendedKeepImageId);
    }

    [Fact]
    public async Task Scan_CrossPoolAllLibraryVsSubfolder_EmitsOnlyCrossPoolPairsAndHonorsIgnoreList()
    {
        var mainDir = Path.Combine(_testRoot, "main");
        var dlDir = Path.Combine(_testRoot, "downloads");
        Directory.CreateDirectory(mainDir);
        Directory.CreateDirectory(dlDir);
        var mainFolderId = await AddFolderAndGetIdAsync(mainDir);
        var dlFolderId = await AddFolderAndGetIdAsync(dlDir);

        // Internal duplicate inside main (should NOT appear in CrossPool A=AllLibrary vs B=downloads!)
        var main1 = CreateRichPatternImage("main", "internal1.png", 96, 96, SKEncodedImageFormat.Png, 100, seed: 1);
        var main2 = Path.Combine(mainDir, "internal2.png");
        File.Copy(main1, main2);
        await RegisterImageAsync(main1, mainFolderId);
        await RegisterImageAsync(main2, mainFolderId);

        // Cross-pool duplicate: exists in main AND in downloads
        var crossMain = CreateRichPatternImage("main", "hero.png", 120, 120, SKEncodedImageFormat.Png, 100, seed: 2);
        var crossDl = Path.Combine(dlDir, "hero_dl.png");
        File.Copy(crossMain, crossDl);
        var idMain = await RegisterImageAsync(crossMain, mainFolderId);
        var idDl = await RegisterImageAsync(crossDl, dlFolderId);

        var scanReq = new DuplicateScanRequest(
            ScopeMode: DuplicateScopeMode.CrossPoolComparison,
            SingleScope: SearchScopeSelection.AllLibrary(),
            PoolAScope: SearchScopeSelection.AllLibrary(),
            PoolBScope: SearchScopeSelection.Custom([SearchScopeTarget.ForPhysical(dlDir, recursive: true)]),
            EnableExactMd5: true,
            EnablePerceptual: false,
            EnableSscd: false);

        var res1 = await _workbench.ScanAsync(scanReq);
        Assert.Single(res1.Groups);
        var grp = res1.Groups[0];
        Assert.Contains(grp.Items, i => i.ImageMetaId == idMain && i.PoolRole == DuplicatePoolRole.BaselineA);
        Assert.Contains(grp.Items, i => i.ImageMetaId == idDl && i.PoolRole == DuplicatePoolRole.CandidateB);

        // Ignore this group and re-scan -> must disappear
        var inserted = await _ignoreRepo.AddIgnoredGroupAsync([idMain, idDl]);
        Assert.Equal(1, inserted);

        var res2 = await _workbench.ScanAsync(scanReq);
        Assert.Empty(res2.Groups);
        Assert.Equal(1, res2.Coverage.IgnoredPairsSkipped);

        // Remove ignored pair and re-scan -> reappears
        Assert.True(await _ignoreRepo.RemoveIgnoredPairAsync(idMain, idDl));
        var res3 = await _workbench.ScanAsync(scanReq);
        Assert.Single(res3.Groups);
    }

    [Fact]
    public async Task ExecuteDisposal_LosslessMergeQuarantineAndRecycleBin_PreservesMetadataAndRejectsEmptyQuarantine()
    {
        var dir = Path.Combine(_testRoot, "curated");
        Directory.CreateDirectory(dir);
        var folderId = await AddFolderAndGetIdAsync(dir);

        var keepPath = CreateRichPatternImage("curated", "keep.png", 160, 160, SKEncodedImageFormat.Png, 100, seed: 1);
        var dupQuarantinePath = CreateRichPatternImage("curated", "dup_q.jpg", 120, 120, SKEncodedImageFormat.Jpeg, 80, seed: 1);
        var dupRecyclePath = CreateRichPatternImage("curated", "dup_r.jpg", 100, 100, SKEncodedImageFormat.Jpeg, 75, seed: 1);

        var keepId = await RegisterImageAsync(keepPath, folderId);
        var dupQId = await RegisterImageAsync(dupQuarantinePath, folderId);
        var dupRId = await RegisterImageAsync(dupRecyclePath, folderId);

        // Setup tags: keep has AutoTag "sky", dupQ has manual "sky" + manual "favorite_scene"
        await _metaRepo.AddAutoTagsAsync(keepId, ["sky"]);
        await _metaRepo.SetTagsAsync(dupQId, ["sky", "favorite_scene"]);
        await _metaRepo.SetTagsAsync(dupRId, ["night_mood"]);

        // Setup personal ratings: keep=3, dupQ=5, dupR=4 -> merged must be 5
        await _metaRepo.SetPersonalRatingAsync(keepPath, 3);
        await _metaRepo.SetPersonalRatingAsync(dupQuarantinePath, 5);
        await _metaRepo.SetPersonalRatingAsync(dupRecyclePath, 4);

        // Setup virtual folder membership on dupQ & dupR (tests ON DELETE RESTRICT migration!)
        var vf1 = await _virtualFolderRepo.CreateAsync(null, "精选壁纸");
        var vf2 = await _virtualFolderRepo.CreateAsync(null, "待整理合集");
        await _virtualFolderRepo.AddMembersAsync(vf1.Id, [new(dupQId, dupQuarantinePath)]);
        await _virtualFolderRepo.AddMembersAsync(vf2.Id, [new(dupRId, dupRecyclePath)]);

        // 1. Guard: Quarantine mode with empty directory MUST throw and touch zero files/DB rows
        await Assert.ThrowsAsync<InvalidOperationException>(() => _workbench.ExecuteDisposalAsync(
            new DuplicateDisposalPlan(
                [new DuplicateGroupDecision("G1", keepId, [dupQId])],
                DuplicateDisposalMode.MoveToQuarantine,
                QuarantineDirectory: string.Empty,
                MergeMetadata: true)));
        Assert.True(File.Exists(dupQuarantinePath));

        // 2. Move dupQ to manual quarantine folder with lossless metadata merge
        var quarantineDir = Path.Combine(_testRoot, "quarantine_box");
        var qResult = await _workbench.ExecuteDisposalAsync(new DuplicateDisposalPlan(
            [new DuplicateGroupDecision("G1", keepId, [dupQId])],
            DuplicateDisposalMode.MoveToQuarantine,
            quarantineDir,
            MergeMetadata: true));

        Assert.Equal(1, qResult.DisposedCount);
        Assert.Equal(0, qResult.FailedCount);
        Assert.Equal(1, qResult.MergedTagCount); // "favorite_scene" inserted ("sky" upgraded in-place)
        Assert.Equal(1, qResult.MergedVirtualFolderCount);
        Assert.Equal(1, qResult.UpgradedRatingCount);
        Assert.False(File.Exists(dupQuarantinePath));
        Assert.True(File.Exists(Path.Combine(quarantineDir, "dup_q.jpg")));
        Assert.Null(await _metaRepo.GetByIdAsync(dupQId));

        // Verify "sky" tag source was upgraded from 'AutoTag' to manual (NULL)
        using (var conn = _dbFactory.CreateConnection())
        {
            var skySource = await conn.ExecuteScalarAsync<string?>(
                """
                SELECT it.Source FROM ImageTag it
                INNER JOIN Tag t ON t.Id = it.TagId
                WHERE it.ImageMetaId = @KeepId AND t.Name = 'sky'
                """, new { KeepId = keepId });
            Assert.Null(skySource);
        }

        // 3. Send dupR to Recycle Bin (mocked) with lossless metadata merge
        var rResult = await _workbench.ExecuteDisposalAsync(new DuplicateDisposalPlan(
            [new DuplicateGroupDecision("G2", keepId, [dupRId])],
            DuplicateDisposalMode.SendToRecycleBin,
            QuarantineDirectory: null,
            MergeMetadata: true));

        Assert.Equal(1, rResult.DisposedCount);
        Assert.Contains(dupRecyclePath, _fakeRecycleBin.RecycledPaths);
        Assert.False(File.Exists(dupRecyclePath));
        Assert.Null(await _metaRepo.GetByIdAsync(dupRId));

        // Verify final kept image has rating=5, all manual tags, and BOTH virtual folder memberships!
        var keptMeta = await _metaRepo.GetByIdAsync(keepId);
        Assert.NotNull(keptMeta);
        Assert.Equal(5, keptMeta!.PersonalRating);

        var tagMap = await _metaRepo.GetTagMapByPathsAsync([keepPath]);
        Assert.Contains("sky", tagMap[keepPath]);
        Assert.Contains("favorite_scene", tagMap[keepPath]);
        Assert.Contains("night_mood", tagMap[keepPath]);

        using (var conn = _dbFactory.CreateConnection())
        {
            var vfIds = (await conn.QueryAsync<long>(
                "SELECT VirtualFolderId FROM VirtualFolderMember WHERE ImageMetaId = @Id ORDER BY VirtualFolderId",
                new { Id = keepId })).ToArray();
            Assert.Equal(new[] { vf1.Id, vf2.Id }, vfIds);
        }
    }

    [Fact]
    public async Task ThumbnailCacheService_GetBestAvailableThumbnailAsync_ReusesExistingDiskCacheWithoutGeneratingSmallWidth()
    {
        var cacheRoot = Path.Combine(_testRoot, "thumb_cache");
        var imgPath = CreateRichPatternImage("cache_src", "sample.png", 640, 480, SKEncodedImageFormat.Png, 100, seed: 1);
        var countingProcessor = new CountingImageProcessor();
        using var thumbCache = new ThumbnailCacheService(new SingleProcessorFactory(countingProcessor), cacheRoot, decodeWidth: 384);

        // 模拟主图库已预先生成 w512 磁盘缓存
        var initial = await thumbCache.GetOrCreateThumbnailAsync(imgPath, 512);
        Assert.NotNull(initial.Data);
        Assert.Equal(1, countingProcessor.ExtractCallCount);

        // 清空内存 LRU，验证查重台请求 160px / 360px 时直接复用磁盘 w512，不再触发原图解码也不额外落盘 w96/w160/w360
        await thumbCache.ClearAsync();
        var cover = await thumbCache.GetBestAvailableThumbnailAsync(imgPath, 160);
        var card = await thumbCache.GetBestAvailableThumbnailAsync(imgPath, 360);

        Assert.NotNull(cover.Data);
        Assert.NotNull(card.Data);
        Assert.Equal(1, countingProcessor.ExtractCallCount);

        var writtenFiles = Directory.GetFiles(Path.Combine(cacheRoot, "media_v2"), "w*.json", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Single(writtenFiles);
        Assert.Equal("w512.json", writtenFiles[0]);
    }

    [Fact]
    public async Task ExecuteDisposal_MultiBatchAndMidRunCancellation_KeepsDiskAndDatabaseConsistent()
    {
        var batchDir = Path.Combine(_testRoot, "batch_lib");
        Directory.CreateDirectory(batchDir);
        var folderId = await AddFolderAndGetIdAsync(batchDir);
        var vf = await _virtualFolderRepo.CreateAsync(null, "批量测试合集");

        // Part A: 55 组（跨越 BatchChunkSize = 50 的两批事务）完整隔离清理 + 无损元数据合并
        var batchDecisions = new List<DuplicateGroupDecision>(55);
        var batchPairs = new List<(long KeepId, string KeepPath, long DupId, string DupPath)>(55);
        var seedFile = CreateRichPatternImage("batch_lib", "seed.png", 64, 64, SKEncodedImageFormat.Png, 100, seed: 1);
        for (var i = 0; i < 55; i++)
        {
            var keepPath = Path.Combine(batchDir, $"k_{i:D3}.png");
            var dupPath = Path.Combine(batchDir, $"d_{i:D3}.png");
            File.Copy(seedFile, keepPath);
            File.Copy(seedFile, dupPath);
            var keepId = await RegisterImageAsync(keepPath, folderId);
            var dupId = await RegisterImageAsync(dupPath, folderId);
            await _metaRepo.SetTagsAsync(dupId, [$"tag_{i:D3}"]);
            await _virtualFolderRepo.AddMembersAsync(vf.Id, [new(dupId, dupPath)]);
            batchDecisions.Add(new DuplicateGroupDecision($"G-{i:D3}", keepId, [dupId]));
            batchPairs.Add((keepId, keepPath, dupId, dupPath));
        }

        var quarantineDir = Path.Combine(_testRoot, "batch_quarantine");
        var batchResult = await _workbench.ExecuteDisposalAsync(new DuplicateDisposalPlan(
            batchDecisions,
            DuplicateDisposalMode.MoveToQuarantine,
            quarantineDir,
            MergeMetadata: true));

        Assert.False(batchResult.Cancelled);
        Assert.Equal(55, batchResult.DisposedCount);
        Assert.Equal(0, batchResult.FailedCount);
        Assert.Equal(55, batchResult.MergedTagCount);
        Assert.Equal(55, batchResult.MergedVirtualFolderCount);
        foreach (var (keepId, keepPath, dupId, dupPath) in batchPairs)
        {
            Assert.True(File.Exists(keepPath));
            Assert.False(File.Exists(dupPath));
            Assert.NotNull(await _metaRepo.GetByIdAsync(keepId));
            Assert.Null(await _metaRepo.GetByIdAsync(dupId));
        }

        // Part B: 10 组执行到第 3 组时触发中途取消，验证已处置的 3 组磁盘+DB 均已同步清理，其余 7 组磁盘+DB 完好保留
        var cancelDecisions = new List<DuplicateGroupDecision>(10);
        var cancelPairs = new List<(long KeepId, long DupId, string DupPath)>(10);
        for (var i = 0; i < 10; i++)
        {
            var keepPath = Path.Combine(batchDir, $"ck_{i:D2}.png");
            var dupPath = Path.Combine(batchDir, $"cd_{i:D2}.png");
            File.Copy(seedFile, keepPath);
            File.Copy(seedFile, dupPath);
            var keepId = await RegisterImageAsync(keepPath, folderId);
            var dupId = await RegisterImageAsync(dupPath, folderId);
            cancelDecisions.Add(new DuplicateGroupDecision($"C-{i:D2}", keepId, [dupId]));
            cancelPairs.Add((keepId, dupId, dupPath));
        }

        using var cts = new CancellationTokenSource();
        var cancellingBin = new CancellingAfterNRecycleBinOperator(3, cts);
        var cancelService = new DuplicateDisposalService(
            _dbFactory, new TestThumbnailCacheService(), null, null, cancellingBin);

        var cancelResult = await cancelService.ExecuteDisposalAsync(
            new DuplicateDisposalPlan(cancelDecisions, DuplicateDisposalMode.SendToRecycleBin, null, MergeMetadata: false),
            progress: null,
            ct: cts.Token);

        Assert.True(cancelResult.Cancelled);
        Assert.Equal(3, cancelResult.DisposedCount);
        Assert.Equal(3, cancelResult.DisposedPaths.Count);
        for (var i = 0; i < 10; i++)
        {
            var (_, dupId, dupPath) = cancelPairs[i];
            if (i < 3)
            {
                Assert.False(File.Exists(dupPath));
                Assert.Null(await _metaRepo.GetByIdAsync(dupId));
            }
            else
            {
                Assert.True(File.Exists(dupPath));
                Assert.NotNull(await _metaRepo.GetByIdAsync(dupId));
            }
        }
    }

    [Fact]
    public async Task ExecuteDisposal_FullGroupWithZeroKeepId_MovesAllFilesAndDeletesMetadataSafely()
    {
        var dir = Path.Combine(_testRoot, "full_dispose_lib");
        Directory.CreateDirectory(dir);
        var folderId = await AddFolderAndGetIdAsync(dir);
        var vf = await _virtualFolderRepo.CreateAsync(null, "整组删除测试合集");

        var imgA = CreateRichPatternImage("full_dispose_lib", "a.png", 96, 96, SKEncodedImageFormat.Png, 100, seed: 1);
        var imgB = Path.Combine(dir, "b.png");
        File.Copy(imgA, imgB);
        var idA = await RegisterImageAsync(imgA, folderId);
        var idB = await RegisterImageAsync(imgB, folderId);

        await _metaRepo.SetTagsAsync(idA, ["tag_a"]);
        await _metaRepo.SetTagsAsync(idB, ["tag_b"]);
        await _virtualFolderRepo.AddMembersAsync(vf.Id, [new(idA, imgA), new(idB, imgB)]);

        var quarantineDir = Path.Combine(_testRoot, "full_dispose_quarantine");
        var result = await _workbench.ExecuteDisposalAsync(new DuplicateDisposalPlan(
            [new DuplicateGroupDecision("G-ALL", KeepImageId: 0, DisposeImageIds: [idA, idB])],
            DuplicateDisposalMode.MoveToQuarantine,
            quarantineDir,
            MergeMetadata: true));

        Assert.False(result.Cancelled);
        Assert.Equal(2, result.DisposedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(0, result.MergedTagCount);
        Assert.Equal(0, result.MergedVirtualFolderCount);
        Assert.False(File.Exists(imgA));
        Assert.False(File.Exists(imgB));
        Assert.True(File.Exists(Path.Combine(quarantineDir, "a.png")));
        Assert.True(File.Exists(Path.Combine(quarantineDir, "b.png")));
        Assert.Null(await _metaRepo.GetByIdAsync(idA));
        Assert.Null(await _metaRepo.GetByIdAsync(idB));
    }

    private sealed class FakeRecycleBinOperator : IRecycleBinOperator
    {
        public List<string> RecycledPaths { get; } = new();

        public bool TrySendToRecycleBin(string filePath, out string? error)
        {
            File.Delete(filePath);
            RecycledPaths.Add(filePath);
            error = null;
            return true;
        }
    }

    private sealed class CancellingAfterNRecycleBinOperator(int cancelAfter, CancellationTokenSource cts) : IRecycleBinOperator
    {
        private int _count;

        public bool TrySendToRecycleBin(string filePath, out string? error)
        {
            File.Delete(filePath);
            error = null;
            if (Interlocked.Increment(ref _count) >= cancelAfter)
                cts.Cancel();
            return true;
        }
    }

    private sealed class SingleProcessorFactory(IMediaProcessor processor) : IMediaProcessorFactory
    {
        public IMediaProcessor GetProcessor(string filePath) => processor;
    }

    private sealed class CountingImageProcessor : IMediaProcessor
    {
        private readonly ImageMediaProcessor _inner = new();
        private int _extractCount;
        public int ExtractCallCount => Volatile.Read(ref _extractCount);

        public bool CanHandle(string extension) => _inner.CanHandle(extension);

        public Task<MediaResult?> ExtractThumbnailAsync(string filePath, int decodeWidth, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _extractCount);
            return _inner.ExtractThumbnailAsync(filePath, decodeWidth, ct);
        }

        public (int Width, int Height) GetDimensions(string filePath) => _inner.GetDimensions(filePath);
    }
}
