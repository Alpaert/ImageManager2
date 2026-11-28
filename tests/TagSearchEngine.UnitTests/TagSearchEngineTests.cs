using CommunityToolkit.Mvvm.Messaging;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace TagSearchEngine.UnitTests;

public sealed class TagSearchEngineTests
{
    [Fact]
    public void TypedSuggestionsUsePrefixPriorityAndStripLeadingDash()
    {
        var engine = new ImageManager.Infrastructure.Services.TagSearchEngine(null!, WeakReferenceMessenger.Default);
        engine.SetAllTagCounts(new List<TagCount>
        {
            new() { Name = "wildcat", Count = 100 },
            new() { Name = "cat", Count = 1 },
            new() { Name = "cater", Count = 50 },
            new() { Name = "anon (画师)", Count = 200 }
        });

        var results = engine.GetTypedSuggestions("ca");
        Assert.Equal(new[] { "cater", "cat", "wildcat" }, results.Select(x => x.Name));

        var dashResults = engine.GetTypedSuggestions("-ca");
        Assert.Equal(new[] { "cater", "cat", "wildcat" }, dashResults.Select(x => x.Name));

        // 含空格与括号的标签整词联想不被拆断
        var spacedResults = engine.GetTypedSuggestions("anon (");
        Assert.Equal(new[] { "anon (画师)" }, spacedResults.Select(x => x.Name));
    }

    [Fact]
    public void BlankInputReturnsNoSuggestions()
    {
        var engine = new ImageManager.Infrastructure.Services.TagSearchEngine(null!, WeakReferenceMessenger.Default);
        engine.SetAllTagCounts(new List<TagCount> { new() { Name = "cat", Count = 1 } });

        Assert.Empty(engine.GetTypedSuggestions("   "));
    }

    [Fact]
    public async Task StructuredQuery_GreenAndBlue_NeverIncludesNonGreenImages()
    {
        var tempDirectory = Path.Combine(AppContext.BaseDirectory, "TestData");
        Directory.CreateDirectory(tempDirectory);
        var databasePath = Path.Combine(tempDirectory, $"imagemanager-pills-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new DbContextFactory(databasePath);
            using (var conn = factory.CreateConnection())
            {
                DatabaseInitializer.Initialize(conn);
            }

            var repo = new ImageMetaRepository(factory);
            var files = new[]
            {
                "rossi_uniform_black.jpg",  // 洛茜 + 制服 + 黑丝 + anon (画师)
                "rossi_uniform_white.jpg",  // 洛茜 + 制服 + 白丝 + 模糊
                "rossi_swimsuit.jpg",       // 洛茜 + 泳装（缺制服）
                "other_uniform_black.jpg",  // 制服 + 黑丝（缺洛茜，绝不能被蓝胶囊混入！）
                "untagged.jpg"              // 无标签
            };

            var ids = new Dictionary<string, long>();
            foreach (var f in files)
            {
                await repo.UpsertAsync(new ImageMeta { FilePath = f, FileHash = f, Width = 100, Height = 100, FileSize = 100 });
                ids[f] = (await repo.GetByPathAsync(f))!.Id;
            }

            await repo.SetTagsAsync(ids["rossi_uniform_black.jpg"], ["洛茜", "制服", "黑丝", "anon (画师)", "R-18"]);
            await repo.SetTagsAsync(ids["rossi_uniform_white.jpg"], ["洛茜", "制服", "白丝", "模糊"]);
            await repo.SetTagsAsync(ids["rossi_swimsuit.jpg"], ["洛茜", "泳装"]);
            await repo.SetTagsAsync(ids["other_uniform_black.jpg"], ["制服", "黑丝"]);

            using var engine = new ImageManager.Infrastructure.Services.TagSearchEngine(repo, WeakReferenceMessenger.Default);
            var allFiles = files.ToList();

            // 1. 绿(洛茜, 制服) + 蓝(黑丝, 白丝)：仅命中同时满足绿组且命中黑丝或白丝的 2 张，绝不混入 other_uniform_black.jpg
            await engine.SearchByTagAsync(
                new TagSearchQuery(["洛茜", "制服"], ["黑丝", "白丝"], []),
                allFiles);
            Assert.Equal(["rossi_uniform_black.jpg", "rossi_uniform_white.jpg"], engine.SearchResultFiles);

            // 2. 绿(洛茜, 制服) + 蓝(黑丝, 白丝) + 红(模糊)：排除含模糊的 rossi_uniform_white.jpg
            await engine.SearchByTagAsync(
                new TagSearchQuery(["洛茜", "制服"], ["黑丝", "白丝"], ["模糊"]),
                allFiles);
            Assert.Equal(["rossi_uniform_black.jpg"], engine.SearchResultFiles);

            // 3. 纯蓝(黑丝, 泳装)：纯 OR
            await engine.SearchByTagAsync(
                new TagSearchQuery([], ["黑丝", "泳装"], []),
                allFiles);
            Assert.Equal(["other_uniform_black.jpg", "rossi_swimsuit.jpg", "rossi_uniform_black.jpg"], engine.SearchResultFiles);

            // 4. 含空格括号与横杠的特殊标签（anon (画师) + R-18）
            await engine.SearchByTagAsync(
                new TagSearchQuery(["anon (画师)", "R-18"], [], []),
                allFiles);
            Assert.Equal(["rossi_uniform_black.jpg"], engine.SearchResultFiles);

            // 5. 纯红排除（-模糊 -泳装）
            await engine.SearchByTagAsync(
                new TagSearchQuery([], [], ["模糊", "泳装"]),
                allFiles);
            Assert.Equal(["other_uniform_black.jpg", "rossi_uniform_black.jpg", "untagged.jpg"], engine.SearchResultFiles);

            // 6. 无标签
            await engine.SearchByTagAsync(TagSearchQuery.Untagged, allFiles);
            Assert.Equal(["untagged.jpg"], engine.SearchResultFiles);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    [Fact]
    public async Task CoTagSessionFindsTagOutsideOverviewSample()
    {
        var tempDirectory = Path.Combine(AppContext.BaseDirectory, "TestData");
        Directory.CreateDirectory(tempDirectory);
        var databasePath = Path.Combine(tempDirectory, $"imagemanager-cotag-{Guid.NewGuid():N}.db");
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE ImageMeta (
                        Id INTEGER PRIMARY KEY,
                        FilePath TEXT NOT NULL UNIQUE COLLATE NOCASE
                    );
                    CREATE TABLE Tag (
                        Id INTEGER PRIMARY KEY,
                        Name TEXT NOT NULL UNIQUE COLLATE NOCASE
                    );
                    CREATE TABLE ImageTag (
                        ImageMetaId INTEGER NOT NULL,
                        TagId INTEGER NOT NULL,
                        PRIMARY KEY (ImageMetaId, TagId)
                    );
                    CREATE INDEX idx_imagetag_image ON ImageTag(ImageMetaId);
                    CREATE INDEX idx_imagetag_tag ON ImageTag(TagId);

                    WITH RECURSIVE ids(value) AS (
                        SELECT 1
                        UNION ALL
                        SELECT value + 1 FROM ids WHERE value < 6001
                    )
                    INSERT INTO ImageMeta(Id, FilePath)
                    SELECT value, printf('image-%04d.jpg', value) FROM ids;

                    WITH RECURSIVE tag_ids(value) AS (
                        SELECT 1
                        UNION ALL
                        SELECT value + 1 FROM tag_ids WHERE value < 301
                    )
                    INSERT INTO Tag(Id, Name)
                    SELECT value, printf('common-%03d', value) FROM tag_ids;

                    INSERT INTO Tag(Id, Name) VALUES (302, 'rare-target');

                    WITH RECURSIVE tag_ids(value) AS (
                        SELECT 1
                        UNION ALL
                        SELECT value + 1 FROM tag_ids WHERE value < 301
                    )
                    INSERT INTO ImageTag(ImageMetaId, TagId)
                    SELECT 1, value FROM tag_ids;

                    INSERT INTO ImageTag(ImageMetaId, TagId) VALUES (6001, 302);
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var repository = new ImageMetaRepository(new DbContextFactory(databasePath));
            var paths = Enumerable.Range(1, 6001)
                .Select(i => $"image-{i:0000}.jpg")
                .ToList();

            await using (var session = await repository.CreateCoTagQuerySessionAsync(paths))
            {
                var results = await session.QueryAsync("rare");
                var match = Assert.Single(results);
                Assert.Equal("rare-target", match.Name);
                Assert.Equal(1, match.Count);
            }

            await using (var secondSession = await repository.CreateCoTagQuerySessionAsync(paths))
            {
                var secondResults = await secondSession.QueryAsync("rare");
                Assert.Single(secondResults);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
