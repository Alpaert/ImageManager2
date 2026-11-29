using Dapper;
using ImageManager.Core.Models;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Search;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class TagInvertedBitmapCacheTests : IAsyncLifetime
{
    private readonly string _testRoot;
    private readonly IDbContextFactory _dbFactory;

    public TagInvertedBitmapCacheTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "ImageManager_TagBitmapCache_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        _dbFactory = new DbContextFactory(Path.Combine(_testRoot, "test.db"));
        using var conn = _dbFactory.CreateConnection();
        DatabaseInitializer.Initialize(conn);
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
    public async Task BitmapExecutor_BooleanCombinationsAndDenseBitset_MatchSqlExactly()
    {
        // 插入 5,200 张图，使热门标签 "1girl" 超过 4096 阈值自动晋升为 8KB Bitset 容器
        using (var conn = _dbFactory.CreateConnection())
        using (var tx = conn.BeginTransaction())
        {
            await conn.ExecuteAsync("""
                INSERT INTO Tag (Id, Name) VALUES
                    (1, '1girl'),
                    (2, 'solo'),
                    (3, 'long_hair'),
                    (4, 'blue_eyes'),
                    (5, 'red_eyes'),
                    (6, 'monochrome'),
                    (7, 'rare_artist'),
                    (8, '1GIRL');
                """, transaction: tx);

            using var metaCmd = conn.CreateCommand();
            metaCmd.Transaction = tx;
            metaCmd.CommandText = "INSERT INTO ImageMeta (Id, FilePath, SystemRating) VALUES ($id, $path, 0);";
            var pId = metaCmd.CreateParameter(); pId.ParameterName = "$id";
            var pPath = metaCmd.CreateParameter(); pPath.ParameterName = "$path";
            metaCmd.Parameters.Add(pId);
            metaCmd.Parameters.Add(pPath);
            metaCmd.Prepare();

            using var linkCmd = conn.CreateCommand();
            linkCmd.Transaction = tx;
            linkCmd.CommandText = "INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId) VALUES ($img, $tag);";
            var lImg = linkCmd.CreateParameter(); lImg.ParameterName = "$img";
            var lTag = linkCmd.CreateParameter(); lTag.ParameterName = "$tag";
            linkCmd.Parameters.Add(lImg);
            linkCmd.Parameters.Add(lTag);
            linkCmd.Prepare();

            for (long id = 1; id <= 5200; id++)
            {
                pId.Value = id;
                pPath.Value = $@"C:\gallery\img_{id:D5}.png";
                metaCmd.ExecuteNonQuery();

                lImg.Value = id;
                if (id <= 4800) { lTag.Value = 1L; linkCmd.ExecuteNonQuery(); } // dense bitset
                if (id > 4800 && id <= 4820) { lTag.Value = 8L; linkCmd.ExecuteNonQuery(); } // case-duplicate 1GIRL
                if (id % 2 == 0) { lTag.Value = 2L; linkCmd.ExecuteNonQuery(); } // solo
                if (id % 3 == 0) { lTag.Value = 3L; linkCmd.ExecuteNonQuery(); } // long_hair
                if (id % 5 == 0) { lTag.Value = 4L; linkCmd.ExecuteNonQuery(); } // blue_eyes
                if (id % 7 == 0) { lTag.Value = 5L; linkCmd.ExecuteNonQuery(); } // red_eyes
                if (id % 11 == 0) { lTag.Value = 6L; linkCmd.ExecuteNonQuery(); } // monochrome
                if (id % 200 == 0) { lTag.Value = 7L; linkCmd.ExecuteNonQuery(); } // rare_artist
            }

            tx.Commit();
        }

        var cache = new TagInvertedBitmapCache();
        var cachedRepo = new ImageTagRepository(_dbFactory, cache);
        var sqlOnlyRepo = new ImageTagRepository(_dbFactory);

        // 1. 绿(AND 含大小写重复) + 蓝(OR) + 红(NOT)
        var cachedAndOrNot = await cachedRepo.GetFilePathsByTagAndEachAsync(
            ["1girl", "solo", "long_hair"], requireAllBase: true, ["blue_eyes", "red_eyes"], ["monochrome"]);
        var sqlAndOrNot = await sqlOnlyRepo.GetFilePathsByTagAndEachAsync(
            ["1girl", "solo", "long_hair"], requireAllBase: true, ["blue_eyes", "red_eyes"], ["monochrome"]);
        AssertSamePathSet(sqlAndOrNot, cachedAndOrNot);
        Assert.NotEmpty(cachedAndOrNot);

        var missesAfterFirst = cache.CacheMisses;
        Assert.True(cache.CachedTagCount >= 7);

        // 2. 第二次执行完全命中位图缓存（0 新增 miss，命中数上升）
        var cachedRepeat = await cachedRepo.GetFilePathsByTagAndEachAsync(
            ["1girl", "solo", "long_hair"], requireAllBase: true, ["blue_eyes", "red_eyes"], ["monochrome"]);
        AssertSamePathSet(sqlAndOrNot, cachedRepeat);
        Assert.Equal(missesAfterFirst, cache.CacheMisses);
        Assert.True(cache.CacheHits >= 7);

        // 3. OR-and-Each（requireAllBase = false）
        var cachedOrEach = await cachedRepo.GetFilePathsByTagAndEachAsync(
            ["rare_artist", "red_eyes"], requireAllBase: false, ["blue_eyes", "long_hair"], ["monochrome"]);
        var sqlOrEach = await sqlOnlyRepo.GetFilePathsByTagAndEachAsync(
            ["rare_artist", "red_eyes"], requireAllBase: false, ["blue_eyes", "long_hair"], ["monochrome"]);
        AssertSamePathSet(sqlOrEach, cachedOrEach);

        // 4. 仅蓝标签 + 排除红标签
        var cachedOrNot = await cachedRepo.GetFilePathsByTagsExcludingAsync(
            ["rare_artist", "blue_eyes"], requireAll: false, ["monochrome"]);
        var sqlOrNot = await sqlOnlyRepo.GetFilePathsByTagsExcludingAsync(
            ["rare_artist", "blue_eyes"], requireAll: false, ["monochrome"]);
        AssertSamePathSet(sqlOrNot, cachedOrNot);

        // 5. 缺失必含标签短路
        var emptyResult = await cachedRepo.GetFilePathsByTagsAsync(["1girl", "does_not_exist"], requireAll: true);
        Assert.Empty(emptyResult);
    }

    [Fact]
    public async Task BitmapCache_SurgicalInvalidationAndExternalDriftGuard_PreventStaleReads()
    {
        var cache = new TagInvertedBitmapCache();
        var tagRepo = new TagRepository(_dbFactory, cache);
        var imageTagRepo = new ImageTagRepository(_dbFactory, cache);
        var writeRepo = new ImageMetaWriteRepository(_dbFactory, tagBitmapCache: cache);
        var embeddingRepo = new TagCacheInvalidatingEmbeddingRepository(
            new ImageEmbeddingRepository(_dbFactory, new CharacterTagSuppressionRepository(_dbFactory)), cache);

        var id1 = await writeRepo.UpsertAsync(new ImageMeta { FilePath = @"C:\t\a.jpg", FileHash = "h1", SystemRating = 0 });
        var id2 = await writeRepo.UpsertAsync(new ImageMeta { FilePath = @"C:\t\b.jpg", FileHash = "h2", SystemRating = 0 });
        var id3 = await writeRepo.UpsertAsync(new ImageMeta { FilePath = @"C:\t\c.jpg", FileHash = "h3", SystemRating = 0 });

        await imageTagRepo.SetTagsAsync(id1, ["cat", "warm"]);
        await imageTagRepo.SetTagsAsync(id2, ["dog", "warm"]);

        AssertSamePathSet([@"C:\t\a.jpg"], await imageTagRepo.GetFilePathsByTagAsync("cat"));
        AssertSamePathSet([@"C:\t\a.jpg", @"C:\t\b.jpg"], await imageTagRepo.GetFilePathsByTagAsync("warm"));
        Assert.Equal(2, cache.CachedTagCount);

        // 1. 精准失效：仅给 id3 添加 "cat"，不应驱逐未修改的 "warm" 位图！
        var hitsBefore = cache.CacheHits;
        await imageTagRepo.AddTagToImagesAsync([id3], "cat");
        Assert.Equal(1, cache.CachedTagCount); // "warm" 仍保留在缓存中
        AssertSamePathSet([@"C:\t\a.jpg", @"C:\t\b.jpg"], await imageTagRepo.GetFilePathsByTagAsync("warm"));
        Assert.True(cache.CacheHits > hitsBefore); // "warm" 直接命中缓存！
        AssertSamePathSet([@"C:\t\a.jpg", @"C:\t\c.jpg"], await imageTagRepo.GetFilePathsByTagAsync("cat"));

        // 2. 移除标签立即生效
        await imageTagRepo.RemoveTagFromImagesAsync([id1], "cat");
        AssertSamePathSet([@"C:\t\c.jpg"], await imageTagRepo.GetFilePathsByTagAsync("cat"));

        // 3. 合并标签（TagRepository.MergeTagsAsync）立即生效
        await tagRepo.MergeTagsAsync("dog", "cat");
        AssertSamePathSet([@"C:\t\b.jpg", @"C:\t\c.jpg"], await imageTagRepo.GetFilePathsByTagAsync("cat"));
        Assert.Empty(await imageTagRepo.GetFilePathsByTagAsync("dog"));

        // 4. 外部绕过仓储直接 INSERT INTO ImageTag → MAX(rowid) 漂移检测自动失效，零脏读
        using (var conn = _dbFactory.CreateConnection())
        {
            var catTagId = await conn.ExecuteScalarAsync<long>("SELECT Id FROM Tag WHERE Name = 'cat'");
            await conn.ExecuteAsync("INSERT INTO ImageTag (ImageMetaId, TagId) VALUES (@Img, @Tag)", new { Img = id1, Tag = catTagId });
        }
        AssertSamePathSet([@"C:\t\a.jpg", @"C:\t\b.jpg", @"C:\t\c.jpg"], await imageTagRepo.GetFilePathsByTagAsync("cat"));

        // 5. 角色/画师标签装饰器 DeleteTagsByNameAndSourcesAsync 失效缓存
        await embeddingRepo.AddCharacterEmbeddingTagsAsync([(id1, "char_alpha", 0)], "CharacterEmbedding");
        AssertSamePathSet([@"C:\t\a.jpg"], await imageTagRepo.GetFilePathsByTagAsync("char_alpha"));
        await embeddingRepo.DeleteTagsByNameAndSourcesAsync("char_alpha", ["CharacterEmbedding"]);
        Assert.Empty(await imageTagRepo.GetFilePathsByTagAsync("char_alpha"));

        // 6. 删除 ImageMeta 级联删除 ImageTag 时同步失效缓存
        await writeRepo.DeleteAsync(id3);
        AssertSamePathSet([@"C:\t\a.jpg", @"C:\t\b.jpg"], await imageTagRepo.GetFilePathsByTagAsync("cat"));
    }

    [Fact]
    public async Task BitmapCache_EnforcesLruMemoryBudgetUnderPressure()
    {
        // 5 个稠密标签（每个 > 4096 图 → ~8.3 KB），设定 20 KB 预算，最多只能同时容纳 2 个标签
        using (var conn = _dbFactory.CreateConnection())
        using (var tx = conn.BeginTransaction())
        {
            for (long t = 1; t <= 5; t++)
                await conn.ExecuteAsync("INSERT INTO Tag (Id, Name) VALUES (@Id, @Name)", new { Id = t, Name = $"dense_{t}" }, tx);

            using var metaCmd = conn.CreateCommand();
            metaCmd.Transaction = tx;
            metaCmd.CommandText = "INSERT INTO ImageMeta (Id, FilePath, SystemRating) VALUES ($id, $path, 0);";
            var pId = metaCmd.CreateParameter(); pId.ParameterName = "$id";
            var pPath = metaCmd.CreateParameter(); pPath.ParameterName = "$path";
            metaCmd.Parameters.Add(pId);
            metaCmd.Parameters.Add(pPath);
            metaCmd.Prepare();

            using var linkCmd = conn.CreateCommand();
            linkCmd.Transaction = tx;
            linkCmd.CommandText = "INSERT INTO ImageTag (ImageMetaId, TagId) VALUES ($img, $tag);";
            var lImg = linkCmd.CreateParameter(); lImg.ParameterName = "$img";
            var lTag = linkCmd.CreateParameter(); lTag.ParameterName = "$tag";
            linkCmd.Parameters.Add(lImg);
            linkCmd.Parameters.Add(lTag);
            linkCmd.Prepare();

            for (long id = 1; id <= 4500; id++)
            {
                pId.Value = id;
                pPath.Value = $@"C:\lru\img_{id:D5}.png";
                metaCmd.ExecuteNonQuery();

                lImg.Value = id;
                for (long t = 1; t <= 5; t++)
                {
                    lTag.Value = t;
                    linkCmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }

        const long tightBudget = 20_000; // 20 KB
        var cache = new TagInvertedBitmapCache(maxMemoryBytes: tightBudget);
        var repo = new ImageTagRepository(_dbFactory, cache);

        for (var t = 1; t <= 5; t++)
        {
            var hits = await repo.GetFilePathsByTagAsync($"dense_{t}");
            Assert.Equal(4500, hits.Count);
            Assert.True(cache.CurrentMemoryBytes <= tightBudget,
                $"Cache exceeded budget: {cache.CurrentMemoryBytes} > {tightBudget}");
        }

        Assert.True(cache.EvictionCount >= 3, $"Expected >= 3 LRU evictions, actual={cache.EvictionCount}");
        Assert.InRange(cache.CachedTagCount, 1, 2);
    }

    private static void AssertSamePathSet(IReadOnlyCollection<string> expected, IReadOnlyCollection<string> actual)
    {
        var expSet = new HashSet<string>(expected, StringComparer.OrdinalIgnoreCase);
        var actSet = new HashSet<string>(actual, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(expSet.Count, actSet.Count);
        Assert.Subset(expSet, actSet);
    }
}
