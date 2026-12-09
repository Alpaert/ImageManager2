using System.Diagnostics;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.Common.Helpers;
using ImageManager.Core.Messages;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AutoTagPreparation.UnitTests;

/// <summary>
/// 迁移自原 AutoTagPreparation.Tests 控制台回归程序的全部 11 项数据库与准备流水线回归用例。
/// </summary>
public sealed class AutoTagPreparationRegressionTests
{
    [Fact]
    public async Task DatabaseInitialization_IsIdempotentAndNocaseLookupUsesIndex()
    {
        await using var scope = await TestScope.CreateAsync();
        using var conn = scope.Factory.CreateConnection();
        await ExecuteAsync(conn, "DROP INDEX idx_imagemeta_filepath_nocase;");
        DatabaseInitializer.Initialize(conn);
        DatabaseInitializer.Initialize(conn);

        using var versionCommand = conn.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        var schemaVersion = Convert.ToInt32(await versionCommand.ExecuteScalarAsync());
        Assert.Equal(7, schemaVersion);

        await ExecuteAsync(conn, "INSERT INTO ImageMeta (FilePath, AutoTagStatus) VALUES ('C:/Index/Photo.PNG', 1);");
        using var plan = conn.CreateCommand();
        plan.CommandText = "EXPLAIN QUERY PLAN SELECT Id, FilePath, AutoTagStatus FROM ImageMeta WHERE FilePath COLLATE NOCASE IN ('c:/index/photo.png')";
        using var reader = await plan.ExecuteReaderAsync();
        var details = new List<string>();
        while (await reader.ReadAsync()) details.Add(reader.GetString(3));
        Assert.Contains(details, d =>
            d.Contains("SEARCH", StringComparison.OrdinalIgnoreCase) &&
            d.Contains("idx_imagemeta_filepath_nocase", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SortMetadataQueries_PreserveExactFolderScopeChunkPathsAndHonorCancellation()
    {
        await using var scope = await TestScope.CreateAsync();
        var root = Path.Combine(scope.Directory, "Root_%_A");
        var child = Path.Combine(root, "Child");
        var wildcardDecoy = Path.Combine(scope.Directory, "Root_XYZZA", "decoy.jpg");
        var sibling = root + "_sibling";
        var directPath = Path.Combine(root, "direct.jpg");
        var childPath = Path.Combine(child, "child.jpg");
        var siblingPath = Path.Combine(sibling, "sibling.jpg");

        using (var conn = scope.Factory.CreateConnection())
        using (var txn = conn.BeginTransaction())
        {
            var rows = new[]
            {
                (directPath, 11L, 101L, 10, 20),
                (childPath, 22L, 202L, 30, 40),
                (siblingPath, 33L, 303L, 50, 60),
                (wildcardDecoy, 44L, 404L, 70, 80)
            };
            foreach (var row in rows)
            {
                using var command = conn.CreateCommand();
                command.Transaction = txn;
                command.CommandText = """
                    INSERT INTO ImageMeta (FilePath, FileSize, LastWriteTicks, Width, Height)
                    VALUES (@path, @size, @ticks, @width, @height);
                    """;
                command.Parameters.AddWithValue("@path", row.Item1);
                command.Parameters.AddWithValue("@size", row.Item2);
                command.Parameters.AddWithValue("@ticks", row.Item3);
                command.Parameters.AddWithValue("@width", row.Item4);
                command.Parameters.AddWithValue("@height", row.Item5);
                await command.ExecuteNonQueryAsync();
            }
            txn.Commit();
        }

        var recursive = await scope.Repository.GetSortMetadataByFolderAsync(root, recursive: true);
        Assert.True(recursive.Select(row => row.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals([directPath, childPath]));

        var direct = await scope.Repository.GetSortMetadataByFolderAsync(root, recursive: false);
        Assert.Single(direct);
        Assert.Equal(new ImageSortMetadata(directPath, 11, 101, 10, 20), direct[0]);

        var requested = Enumerable.Range(0, 901).Select(i => $"Z:/missing-{i:D4}.jpg").ToList();
        requested.Add(childPath.ToUpperInvariant());
        var byPaths = await scope.Repository.GetSortMetadataByPathsAsync(requested);
        Assert.Single(byPaths);
        Assert.Equal(childPath, byPaths[0].FilePath, ignoreCase: true);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scope.Repository.GetSortMetadataByFolderAsync(root, true, canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scope.Repository.GetSortMetadataByPathsAsync([directPath], canceled.Token));
    }

    [Fact]
    public async Task Prepare_Skips20000TaggedMissingFilesWithoutOpeningThem()
    {
        await using var scope = await TestScope.CreateAsync();
        const int count = 20_000;
        const int libraryCount = 140_000;
        var paths = Enumerable.Range(0, count).Select(i => $"Z:/not-present/tagged-{i:D5}.png").ToList();
        using (var conn = scope.Factory.CreateConnection())
        using (var txn = conn.BeginTransaction())
        {
            for (var i = 0; i < libraryCount; i++)
            {
                using var command = conn.CreateCommand();
                command.Transaction = txn;
                command.CommandText = "INSERT INTO ImageMeta (FilePath, AutoTagStatus) VALUES (@path, 1);";
                command.Parameters.AddWithValue("@path", $"Z:/not-present/tagged-{i:D5}.png");
                await command.ExecuteNonQueryAsync();
            }
            txn.Commit();
        }

        using (var conn = scope.Factory.CreateConnection())
            await ExecuteAsync(conn, "DROP INDEX idx_imagemeta_filepath_nocase;");
        var noIndexStatuses = await scope.Repository.GetStatusMapByPathsAsync(paths);
        Assert.Equal(count, noIndexStatuses.Count);

        using (var conn = scope.Factory.CreateConnection())
            await ExecuteAsync(conn, "CREATE INDEX idx_imagemeta_filepath_nocase ON ImageMeta(FilePath COLLATE NOCASE);");
        var indexedStatuses = await scope.Repository.GetStatusMapByPathsAsync(paths);
        Assert.Equal(count, indexedStatuses.Count);

        var reported = new List<int>();
        var result = await new AutoTagPreparationService(scope.Repository).PrepareAsync(1, paths,
            progress: p => { if (p.Phase == "Filter") reported.Add(p.Processed); });
        Assert.Equal(count, result.Total);
        Assert.Equal(count, result.Skipped);
        Assert.Empty(result.Images);
        Assert.Equal(0, result.Failed);
        Assert.Contains(count, reported);
    }

    [Fact]
    public async Task Repository_TreatsPathCasingAndDuplicateRegistrationAsOneImage()
    {
        await using var scope = await TestScope.CreateAsync();
        var first = Registration("C:/Photos/Case.PNG", "case-hash", folderId: 9);
        var second = Registration("c:/photos/case.png", "different-hash", folderId: 99);
        var result = await scope.Repository.RegisterAutoTagFilesAsync([first, second]);
        Assert.Single(result);
        var rows = await QueryRowsAsync(scope, "SELECT Id, FileHash, FolderId, AutoTagStatus FROM ImageMeta");
        Assert.Single(rows);
        Assert.Equal("case-hash", (string)rows[0]["FileHash"]);
        Assert.Equal(9L, Convert.ToInt64(rows[0]["FolderId"]));
    }

    [Fact]
    public async Task Repository_PersistsKnownContentRatingsWithoutAcceptingUnknown()
    {
        await using var scope = await TestScope.CreateAsync();
        const string path = "C:/Ratings/Example.PNG";
        await scope.Repository.RegisterAutoTagFilesAsync([Registration(path, "rating-hash")]);

        await scope.Repository.SetSystemRatingByPathAsync("c:/ratings/example.png", 3);
        var ratings = await scope.Repository.GetSystemRatingsByPathsAsync([path]);
        Assert.True(ratings.TryGetValue(path, out var rating) && rating == 3);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            scope.Repository.SetSystemRatingByPathAsync(path, -1));

        ratings = await scope.Repository.GetSystemRatingsByPathsAsync([path]);
        Assert.Equal(3, ratings[path]);
    }

    [Fact]
    public async Task DatabaseMigration_BackfillsUnambiguousLegacyRatingTagsOnlyOnce()
    {
        await using var scope = await TestScope.CreateAsync();
        var generalId = await scope.Repository.UpsertAsync(new ImageMeta { FilePath = "C:/Ratings/general.png" });
        var explicitId = await scope.Repository.UpsertAsync(new ImageMeta { FilePath = "C:/Ratings/explicit.png" });
        var conflictId = await scope.Repository.UpsertAsync(new ImageMeta { FilePath = "C:/Ratings/conflict.png" });
        var preservedId = await scope.Repository.UpsertAsync(new ImageMeta { FilePath = "C:/Ratings/preserved.png" });
        await scope.Repository.UpsertAsync(new ImageMeta { FilePath = "C:/Ratings/unknown.png" });

        await scope.Repository.SetTagsAsync(generalId, ["全年龄", "general"]);
        await scope.Repository.SetTagsAsync(explicitId, ["R-18"]);
        await scope.Repository.SetTagsAsync(conflictId, ["敏感", "大尺度"]);
        await scope.Repository.SetTagsAsync(preservedId, ["全年龄"]);
        await scope.Repository.SetSystemRatingByPathAsync("C:/Ratings/preserved.png", 3);

        using (var conn = scope.Factory.CreateConnection())
        {
            await ExecuteAsync(conn, "DELETE FROM AppSetting WHERE Key = 'Internal.LegacySystemRatingBackfilled';");
            DatabaseInitializer.Initialize(conn);
            DatabaseInitializer.Initialize(conn);
        }

        var rows = await QueryRowsAsync(scope, "SELECT FilePath, SystemRating FROM ImageMeta ORDER BY FilePath");
        var ratings = rows.ToDictionary(
            row => (string)row["FilePath"],
            row => Convert.ToInt32(row["SystemRating"]),
            StringComparer.OrdinalIgnoreCase);
        Assert.Equal(0, ratings["C:/Ratings/general.png"]);
        Assert.Equal(3, ratings["C:/Ratings/explicit.png"]);
        Assert.Equal(-1, ratings["C:/Ratings/conflict.png"]);
        Assert.Equal(3, ratings["C:/Ratings/preserved.png"]);
        Assert.Equal(-1, ratings["C:/Ratings/unknown.png"]);

        // Subsequent startup with completion marker must skip legacy rating backfill.
        var postMigrationId = await scope.Repository.UpsertAsync(new ImageMeta { FilePath = "C:/Ratings/after-marker.png" });
        await scope.Repository.SetTagsAsync(postMigrationId, ["R-18"]);
        using (var conn = scope.Factory.CreateConnection())
        {
            DatabaseInitializer.Initialize(conn);
        }
        var afterRows = await QueryRowsAsync(scope, "SELECT SystemRating FROM ImageMeta WHERE FilePath = 'C:/Ratings/after-marker.png'");
        Assert.Equal(-1, Convert.ToInt32(afterRows[0]["SystemRating"]));
    }

    [Fact]
    public async Task Prepare_RegistersNewFilesAndRecordsDisappearedFilesAsFailures()
    {
        await using var scope = await TestScope.CreateAsync();
        var newFile = scope.CreateFile("new-image.png", [1, 2, 3, 4]);
        var goneFile = scope.CreateFile("gone-image.png", [5, 6, 7]);
        File.Delete(goneFile);

        var result = await new AutoTagPreparationService(scope.Repository).PrepareAsync(42, [newFile, goneFile]);
        Assert.Equal(2, result.Total);
        Assert.Equal(1, result.Failed);
        Assert.Single(result.Images);

        var meta = await scope.Repository.GetByPathAsync(newFile);
        Assert.NotNull(meta);
        Assert.Equal(42, meta!.FolderId);
        Assert.Equal(0, meta.AutoTagStatus);
        Assert.Equal(32, meta.FileHash?.Length);
    }

    [Fact]
    public async Task Prepare_MovesMatchingMissingMetadataWithoutLosingIdentityStatusOrTags()
    {
        await using var scope = await TestScope.CreateAsync();
        var oldPath = scope.CreateFile("old.png", [8, 9, 10]);
        var hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(await File.ReadAllBytesAsync(oldPath))).ToLowerInvariant();
        var oldId = await scope.Repository.UpsertAsync(new ImageMeta { FilePath = oldPath, FileHash = hash, FolderId = 3 });
        await scope.Repository.SetAutoTagStatusByPathAsync(oldPath, 1);
        await scope.Repository.SetTagsAsync(oldId, ["preserved-tag"]);
        var newPath = Path.Combine(scope.Directory, "moved.png");
        File.Move(oldPath, newPath);

        var result = await new AutoTagPreparationService(scope.Repository).PrepareAsync(77, [newPath]);
        Assert.Empty(result.Images);
        Assert.Equal(1, result.Skipped);

        var moved = await scope.Repository.GetByPathAsync(newPath);
        Assert.NotNull(moved);
        Assert.Equal(oldId, moved!.Id);
        Assert.Equal(1, moved.AutoTagStatus);
        Assert.Equal(77, moved.FolderId);
        Assert.Contains(moved.Tags, t => t.Name == "preserved-tag");
        Assert.Null(await scope.Repository.GetByPathAsync(oldPath));
    }

    [Fact]
    public async Task ConcurrentRegistration_PreservesExistingMetadataWithoutDuplicates()
    {
        await using var scope = await TestScope.CreateAsync();
        const string path = "C:/Concurrent/one.png";
        var first = Registration(path, "first", folderId: 5);
        var second = Registration("c:/concurrent/ONE.PNG", "second", folderId: 6);
        await Task.WhenAll(
            Task.Run(() => scope.Repository.RegisterAutoTagFilesAsync([first])),
            Task.Run(() => new ImageMetaRepository(scope.Factory).RegisterAutoTagFilesAsync([second])));

        var rows = await QueryRowsAsync(scope, "SELECT Id, FileHash, FolderId FROM ImageMeta");
        Assert.Single(rows);
        Assert.Contains((string)rows[0]["FileHash"], new[] { "first", "second" });
        Assert.Contains(Convert.ToInt64(rows[0]["FolderId"]), new[] { 5L, 6L });
    }

    [Fact]
    public async Task Orchestration_SkipsModelsSupportsPreparationCancelAndRejectsOverlappingRuns()
    {
        await using var scope = await TestScope.CreateAsync();
        const string path = "Z:/does-not-exist/already-tagged.png";
        await scope.Repository.RegisterAutoTagFilesAsync([Registration(path, "tagged")]);
        await scope.Repository.SetAutoTagStatusByPathAsync(path, 1);
        var messenger = new StrongReferenceMessenger();
        var trap = new ModelTrap();
        using var pipeline = new AutoTagPipelineService(scope.Repository, trap, null!, null!, null!);
        using var orchestrator = new AutoTagOrchestrator(pipeline, scope.Repository, null!, trap,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, messenger);
        var recipient = new object();
        var phases = new List<string>();
        var cancel = false;
        var overlapping = false;
        var pauseAtFilter = false;
        using var releaseFilter = new ManualResetEventSlim();
        Task? overlap = null;

        messenger.Register<AutoTagProgressMessage>(recipient, (_, message) =>
        {
            Assert.True(AutoTagRuntimeState.IsRunning);
            phases.Add(message.Phase);
            if (message.Phase == "Filter" && message.Processed == 0)
            {
                if (pauseAtFilter) releaseFilter.Wait(TimeSpan.FromSeconds(5));
                if (cancel) orchestrator.CancelAsync().GetAwaiter().GetResult();
                if (overlapping)
                {
                    try { overlap = orchestrator.RunSelectedImagesAsync([path]); }
                    catch (InvalidOperationException ex) { overlap = Task.FromException(ex); }
                }
            }
        });

        try
        {
            await orchestrator.RunSelectedImagesAsync([path, path.ToUpperInvariant()]);
            Assert.Equal(1, orchestrator.LastSkippedCount);
            Assert.Empty(orchestrator.LastProcessedPaths);
            Assert.Equal("Done", phases.Last());
            Assert.DoesNotContain("Model", phases);
            Assert.False(AutoTagRuntimeState.IsRunning);

            cancel = true;
            await orchestrator.RunPipelineAsync(0, "", [path], "Start");
            Assert.True(orchestrator.LastRunCancelled);
            Assert.Equal("Stopped", phases.Last());
            Assert.False(AutoTagRuntimeState.IsRunning);

            cancel = false;
            pauseAtFilter = true;
            var immediateRun = orchestrator.RunSelectedImagesAsync([path]);
            await orchestrator.CancelAsync();
            releaseFilter.Set();
            await immediateRun;
            Assert.True(orchestrator.LastRunCancelled);

            pauseAtFilter = false;
            overlapping = true;
            await orchestrator.RunPipelineAsync(0, "", [path], "Start");
            Assert.NotNull(overlap);
            await Assert.ThrowsAsync<InvalidOperationException>(() => overlap!);
            Assert.False(AutoTagRuntimeState.IsRunning);
            Assert.Equal(1, orchestrator.LastSkippedCount);
        }
        finally
        {
            messenger.UnregisterAll(recipient);
        }
    }

    [Fact]
    public async Task Cancellation_IsHonoredByLookupPreparationRegistrationAndDatabaseLockRetry()
    {
        await using var scope = await TestScope.CreateAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scope.Repository.GetStatusMapByPathsAsync(["C:/x.png"], cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AutoTagPreparationService(scope.Repository).PrepareAsync(1, ["C:/x.png"], ct: cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scope.Repository.RegisterAutoTagFilesAsync([Registration("C:/x.png", "x")], cancelled.Token));

        using var lockConn = scope.Factory.CreateConnection();
        await ExecuteAsync(lockConn, "BEGIN EXCLUSIVE;");
        using var lockCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var watch = Stopwatch.StartNew();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                scope.Repository.RegisterAutoTagFilesAsync([Registration("C:/locked.png", "locked")], lockCancellation.Token));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        }
        finally
        {
            await ExecuteAsync(lockConn, "ROLLBACK;");
        }
    }

    private static AutoTagFileRegistration Registration(string path, string hash, long? folderId = null) =>
        new(new ImageMeta { FilePath = path, FileHash = hash, FileSize = 1, LastWriteTicks = 1, FolderId = folderId });

    private static async Task<List<Dictionary<string, object>>> QueryRowsAsync(TestScope scope, string sql)
    {
        using var conn = scope.Factory.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private static async Task ExecuteAsync(SqliteConnection conn, string sql)
    {
        using var command = conn.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TestScope : IAsyncDisposable
    {
        private TestScope(string directory, DbContextFactory factory, ImageMetaRepository repository)
        {
            Directory = directory;
            Factory = factory;
            Repository = repository;
        }

        public string Directory { get; }
        public DbContextFactory Factory { get; }
        public ImageMetaRepository Repository { get; }

        public static Task<TestScope> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ImageManager2-AutoTagPreparation-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(directory);
            var factory = new DbContextFactory(Path.Combine(directory, "test.db"));
            using (var conn = factory.CreateConnection()) DatabaseInitializer.Initialize(conn);
            return Task.FromResult(new TestScope(directory, factory, new ImageMetaRepository(factory)));
        }

        public string CreateFile(string fileName, byte[] content)
        {
            var path = Path.Combine(Directory, fileName);
            File.WriteAllBytes(path, content);
            return path;
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            var resolved = Path.GetFullPath(Directory);
            if (!resolved.StartsWith(Path.Combine(Path.GetTempPath(), "ImageManager2-AutoTagPreparation-"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing cleanup outside the test directory.");
            try { System.IO.Directory.Delete(Directory, recursive: true); }
            catch (IOException) { }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ModelTrap : IEnsembleTagService
    {
        public event Action<AutoTagProgress>? ProgressChanged { add { } remove { } }
        public bool IsModelLoaded => throw new Exception("Model was accessed for a skip-only run.");
        public TagMode Mode => TagMode.Ensemble;
        public Task LoadModelAsync(string modelPath, CancellationToken ct = default) => throw new Exception("Unexpected model load.");
        public Task<List<TagPrediction>> PredictAsync(string imagePath, CancellationToken ct = default) => throw new Exception("Unexpected inference.");
        public Task<EnsembleResult> PredictWithSourcesAsync(string imagePath, CancellationToken ct = default) => throw new Exception("Unexpected inference.");
        public Task<SystemRating> PredictRatingAsync(string imagePath, CancellationToken ct = default) => throw new Exception("Unexpected inference.");
        public IReadOnlyList<ModelStatus> GetModelStatuses() => Array.Empty<ModelStatus>();
    }
}
