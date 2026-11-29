using Dapper;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class TagBooleanQueryExecutorTests : IDisposable
{
    private readonly string _testRoot;
    private readonly DbContextFactory _dbFactory;
    private readonly ImageMetaRepository _metaRepo;

    public TagBooleanQueryExecutorTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-TagBoolTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        var dbPath = Path.Combine(_testRoot, "tagbool.db");
        _dbFactory = new DbContextFactory(dbPath);

        using var conn = _dbFactory.CreateConnection();
        DatabaseInitializer.Initialize(conn);
        _metaRepo = new ImageMetaRepository(_dbFactory, new HashDataVersionTracker());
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
    public void Planner_SelectsRarestIncludeAllAsDriverAndShortCircuitsContradictions()
    {
        var lookup = new Dictionary<string, ResolvedTagGroup>(StringComparer.OrdinalIgnoreCase)
        {
            ["1girl"] = new("1girl", [1], 45000),
            ["rare_artist"] = new("rare_artist", [2], 120),
            ["long_hair"] = new("long_hair", [3], 32000),
            ["blush"] = new("blush", [4], 20000),
            ["nsfw"] = new("nsfw", [5], 8000)
        };

        var plan = TagBooleanPlanner.BuildPlan(
            ["1girl", "long_hair", "rare_artist"],
            ["blush"],
            ["nsfw"],
            lookup);

        Assert.Equal(TagBooleanPlanKind.DriveByIncludeAll, plan.Kind);
        Assert.Equal("rare_artist", plan.DriverGroup!.NormalizedName);
        Assert.Equal(2, plan.AdditionalIncludeAllGroups.Count);
        Assert.Equal("long_hair", plan.AdditionalIncludeAllGroups[0].NormalizedName);
        Assert.Equal("1girl", plan.AdditionalIncludeAllGroups[1].NormalizedName);
        Assert.Equal([4L], plan.IncludeAnyTagIds);
        Assert.Equal([5L], plan.ExcludeTagIds);

        // Missing required tag -> Empty
        var missingPlan = TagBooleanPlanner.BuildPlan(["1girl", "nonexistent"], [], [], lookup);
        Assert.Equal(TagBooleanPlanKind.Empty, missingPlan.Kind);

        // Contradiction (require + exclude same tag) -> Empty
        var conflictPlan = TagBooleanPlanner.BuildPlan(["1girl"], [], ["1GIRL"], lookup);
        Assert.Equal(TagBooleanPlanKind.Empty, conflictPlan.Kind);

        // All OR tags excluded -> Empty
        var excludedOrPlan = TagBooleanPlanner.BuildPlan([], ["blush"], ["blush"], lookup);
        Assert.Equal(TagBooleanPlanKind.Empty, excludedOrPlan.Kind);
    }

    [Fact]
    public async Task BooleanCombinations_MatchExactSemanticsAcrossAndOrNotAndUntagged()
    {
        using (var conn = _dbFactory.CreateConnection())
        {
            conn.Execute("""
                INSERT INTO ImageMeta (Id, FilePath) VALUES
                    (1, 'C:\lib\a.jpg'),
                    (2, 'C:\lib\b.jpg'),
                    (3, 'C:\lib\c.jpg'),
                    (4, 'C:\lib\d.jpg'),
                    (5, 'C:\lib\e.jpg'),
                    (6, 'C:\lib\untagged.jpg');

                INSERT INTO Tag (Id, Name) VALUES
                    (10, '1girl'),
                    (11, 'long_hair'),
                    (12, 'blush'),
                    (13, 'smile'),
                    (14, 'hat');

                INSERT INTO ImageTag (ImageMetaId, TagId) VALUES
                    (1, 10), (1, 11), (1, 12),
                    (2, 10), (2, 11), (2, 13), (2, 14),
                    (3, 10), (3, 12),
                    (4, 11), (4, 13),
                    (5, 14);
                """);
        }

        // 绿(1girl AND long_hair) + 蓝(blush OR smile) + 红(NOT hat) => only a.jpg
        var combo = await _metaRepo.GetFilePathsByTagAndEachAsync(
            ["1girl", "long_hair"],
            requireAllBase: true,
            ["blush", "smile"],
            ["hat"]);
        Assert.Equal([@"C:\lib\a.jpg"], combo);

        // requireAllBase=false: (1girl OR long_hair) AND (blush OR smile) AND NOT hat => a, c, d
        var orAndOr = await _metaRepo.GetFilePathsByTagAndEachAsync(
            ["1girl", "long_hair"],
            requireAllBase: false,
            ["blush", "smile"],
            ["hat"]);
        Assert.Equal(
            [@"C:\lib\a.jpg", @"C:\lib\c.jpg", @"C:\lib\d.jpg"],
            orAndOr.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());

        // Exclude ANY of (hat, blush) => d, untagged
        var excludeAny = await _metaRepo.GetFilePathsExcludingTagsAsync(["hat", "blush"], requireAll: false);
        Assert.Equal(
            [@"C:\lib\d.jpg", @"C:\lib\untagged.jpg"],
            excludeAny.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());

        // Exclude ALL of (1girl AND hat) => everyone except b.jpg
        var excludeAll = await _metaRepo.GetFilePathsExcludingTagsAsync(["1girl", "hat"], requireAll: true);
        Assert.Equal(5, excludeAll.Count);
        Assert.DoesNotContain(@"C:\lib\b.jpg", excludeAll);

        // Exclude ALL containing a nonexistent tag => returns all 6 images
        var excludeMissing = await _metaRepo.GetFilePathsExcludingTagsAsync(["1girl", "does_not_exist"], requireAll: true);
        Assert.Equal(6, excludeMissing.Count);

        // Untagged => only untagged.jpg
        var untagged = await _metaRepo.GetFilePathsWithNoTagsAsync();
        Assert.Equal([@"C:\lib\untagged.jpg"], untagged);
    }

    [Fact]
    public async Task CaseDuplicateTagRows_AreMergedCaseInsensitively()
    {
        using (var conn = _dbFactory.CreateConnection())
        {
            conn.Execute("""
                INSERT INTO ImageMeta (Id, FilePath) VALUES
                    (1, 'C:\case\one.jpg'),
                    (2, 'C:\case\two.jpg');
                INSERT INTO Tag (Id, Name) VALUES
                    (1, 'BlueHair'),
                    (2, 'bluehair'),
                    (3, 'solo');
                INSERT INTO ImageTag (ImageMetaId, TagId) VALUES
                    (1, 1), (1, 3),
                    (2, 2), (2, 3);
                """);
        }

        var matched = await _metaRepo.GetFilePathsByTagsAsync(["BLUEHAIR", "solo"], requireAll: true);
        Assert.Equal(
            [@"C:\case\one.jpg", @"C:\case\two.jpg"],
            matched.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [Fact]
    public async Task LargeTagSetsOver500_UseIntegerTempTablesWithoutParameterOverflow()
    {
        using (var conn = _dbFactory.CreateConnection())
        using (var tx = conn.BeginTransaction())
        {
            conn.Execute("INSERT INTO ImageMeta (Id, FilePath) VALUES (1, 'C:\\many\\hit.jpg'), (2, 'C:\\many\\miss.jpg');", transaction: tx);
            for (var i = 1; i <= 520; i++)
                conn.Execute("INSERT INTO Tag (Id, Name) VALUES (@Id, @Name);", new { Id = i, Name = $"tag_{i:D3}" }, transaction: tx);
            conn.Execute("INSERT INTO ImageTag (ImageMetaId, TagId) VALUES (1, 515), (2, 518);", transaction: tx);
            tx.Commit();
        }

        var anyTags = Enumerable.Range(1, 520).Select(i => $"tag_{i:D3}").ToList();
        var excluded = new List<string> { "tag_518" };

        var matched = await _metaRepo.GetFilePathsByTagsExcludingAsync(anyTags, requireAll: false, excluded);
        Assert.Equal([@"C:\many\hit.jpg"], matched);
    }

    [Fact]
    public async Task CoTagQuery_UsesV6CoveringIndexAndExcludesByIntegerIds()
    {
        using (var conn = _dbFactory.CreateConnection())
        {
            conn.Execute("""
                INSERT INTO ImageMeta (Id, FilePath) VALUES
                    (1, 'C:\co\1.jpg'),
                    (2, 'C:\co\2.jpg'),
                    (3, 'C:\co\3.jpg');
                INSERT INTO Tag (Id, Name) VALUES
                    (10, '1girl'),
                    (11, 'smile'),
                    (12, 'blue_eyes');
                INSERT INTO ImageTag (ImageMetaId, TagId) VALUES
                    (1, 10), (1, 11), (1, 12),
                    (2, 10), (2, 11),
                    (3, 12);
                """);
        }

        var coTags = await _metaRepo.GetCoOccurringTagsAsync(
            [@"C:\co\1.jpg", @"C:\co\2.jpg"],
            excludeNames: ["1GIRL"]);
        Assert.Equal([("smile", 2), ("blue_eyes", 1)], coTags.Select(x => (x.Name, x.Count)).ToArray());

        await using var session = await _metaRepo.CreateCoTagQuerySessionAsync(
            [@"C:\co\1.jpg", @"C:\co\2.jpg"],
            excludeNames: ["1girl"]);
        var filtered = await session.QueryAsync("sm");
        Assert.Single(filtered);
        Assert.Equal("smile", filtered[0].Name);
        Assert.Equal(2, filtered[0].Count);
    }

    [Fact]
    public void QueryPlan_IdFirstComboUsesCoveringIndexesWithoutFilePathTempBTrees()
    {
        using var conn = _dbFactory.CreateConnection();
        var plan = conn.Query<(int Id, int Parent, int NotUsed, string Detail)>("""
            EXPLAIN QUERY PLAN
            SELECT im.FilePath
            FROM (SELECT ImageMetaId FROM ImageTag WHERE TagId = 10) d
            INNER JOIN ImageMeta im ON im.Id = d.ImageMetaId
            WHERE 1=1
              AND EXISTS (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = d.ImageMetaId AND it.TagId = 11)
              AND EXISTS (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = d.ImageMetaId AND it.TagId IN (12, 13))
              AND NOT EXISTS (SELECT 1 FROM ImageTag it WHERE it.ImageMetaId = d.ImageMetaId AND it.TagId IN (14))
            """).Select(r => r.Detail).ToList();

        Assert.Contains(plan, d => d.Contains("idx_imagetag_tag_image", StringComparison.Ordinal) &&
                                   d.Contains("COVERING INDEX", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan, d => d.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase));
    }
}
