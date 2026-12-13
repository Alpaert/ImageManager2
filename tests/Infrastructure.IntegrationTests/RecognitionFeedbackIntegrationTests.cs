using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Recognition;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class RecognitionFeedbackIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly DbContextFactory _dbFactory;

    public RecognitionFeedbackIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"recog_fb_int_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
        _dbFactory = new DbContextFactory(_dbPath);
        using var conn = _dbFactory.CreateConnection();
        DatabaseInitializer.Initialize(conn);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient file locks on temp SQLite WAL cleanup
        }
    }

    [Fact]
    public async Task Migration_V7ToV8_PreservesSuppressionsAndAddsFeedbackTableAndColumns()
    {
        var v7Path = Path.Combine(_tempDir, "v7_upgrade.db");
        using (var conn = new SqliteConnection($"Data Source={v7Path}"))
        {
            conn.Open();
            conn.Execute("""
                CREATE TABLE ImageMeta (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    FilePath TEXT NOT NULL UNIQUE,
                    FileHash TEXT,
                    PerceptualHash TEXT,
                    Width INTEGER DEFAULT 0,
                    Height INTEGER DEFAULT 0,
                    FileSize INTEGER DEFAULT 0,
                    LastWriteTicks INTEGER DEFAULT 0,
                    SourceRevision INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL DEFAULT (datetime('now')),
                    UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')),
                    SystemRating INTEGER DEFAULT -1,
                    PersonalRating INTEGER DEFAULT NULL,
                    FolderId INTEGER,
                    AutoTagStatus INTEGER DEFAULT 0,
                    HashStatus INTEGER DEFAULT 0,
                    Duration REAL DEFAULT NULL,
                    ThumbnailTimestamp REAL DEFAULT NULL
                );
                CREATE TABLE Tag (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL UNIQUE);
                CREATE TABLE ImageTag (ImageMetaId INTEGER NOT NULL, TagId INTEGER NOT NULL, Source TEXT DEFAULT NULL, PRIMARY KEY (ImageMetaId, TagId));
                CREATE TABLE Folder (Id INTEGER PRIMARY KEY AUTOINCREMENT, Path TEXT NOT NULL UNIQUE, Alias TEXT, SortOrder INTEGER DEFAULT 0, LastPageIndex INTEGER DEFAULT 0, IsArchived INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE FavoriteTag (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL UNIQUE);
                CREATE TABLE AppSetting (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                CREATE TABLE TagMapping (Id INTEGER PRIMARY KEY AUTOINCREMENT, EnglishName TEXT NOT NULL UNIQUE, ChineseName TEXT NOT NULL, Category INTEGER DEFAULT 0, Source TEXT DEFAULT 'model', UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')));
                CREATE TABLE AutoTagState (FolderId INTEGER PRIMARY KEY, Status TEXT NOT NULL DEFAULT 'Pending', TotalFiles INTEGER DEFAULT 0, Processed INTEGER DEFAULT 0, LastFileCount INTEGER DEFAULT 0, StartedAt TEXT, CompletedAt TEXT);
                CREATE TABLE ImageEmbedding (ImageMetaId INTEGER NOT NULL, ModelKey TEXT NOT NULL, ModelVersion TEXT NOT NULL, EmbeddingDim INTEGER NOT NULL, EmbeddingBlob BLOB NOT NULL, FileHash TEXT, SourceFileSize INTEGER, SourceLastWriteTicks INTEGER, UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')), PRIMARY KEY (ImageMetaId, ModelKey, ModelVersion));
                CREATE TABLE SuppressedCharacterTag (ImageMetaId INTEGER NOT NULL, TagName TEXT NOT NULL COLLATE NOCASE, CreatedAt TEXT NOT NULL DEFAULT (datetime('now')), PRIMARY KEY (ImageMetaId, TagName));
                CREATE TABLE SuppressedArtistTag (ImageMetaId INTEGER NOT NULL, TagName TEXT NOT NULL COLLATE NOCASE, CreatedAt TEXT NOT NULL DEFAULT (datetime('now')), PRIMARY KEY (ImageMetaId, TagName));
                INSERT INTO ImageMeta (Id, FilePath) VALUES (1, 'C:\img\1.png');
                INSERT INTO SuppressedCharacterTag (ImageMetaId, TagName) VALUES (1, '祀');
                INSERT INTO SuppressedArtistTag (ImageMetaId, TagName) VALUES (1, 'anon');
                PRAGMA user_version = 7;
                """);

            DatabaseInitializer.Initialize(conn);

            Assert.Equal(8, conn.ExecuteScalar<int>("PRAGMA user_version;"));
            Assert.Equal(0, conn.ExecuteScalar<int>("SELECT ExcludeFromNegativeCache FROM SuppressedCharacterTag WHERE ImageMetaId = 1 AND TagName = '祀';"));
            Assert.Equal(0, conn.ExecuteScalar<int>("SELECT ExcludeFromNegativeCache FROM SuppressedArtistTag WHERE ImageMetaId = 1 AND TagName = 'anon';"));
            var tableExists = conn.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='RecognitionEntryFeedbackConfig';");
            Assert.Equal(1, tableExists);
        }

        // Verify CharacterTagSuppressionRepository.RenameTagAsync preserves ExcludeFromNegativeCache
        var charSuppressRepo = new CharacterTagSuppressionRepository(new DbContextFactory(v7Path));
        var feedbackRepo = new RecognitionFeedbackRepository(new DbContextFactory(v7Path));
        await feedbackRepo.SetExcludeFromNegativeCacheAsync(LibraryBuildTarget.Character, "祀", [1], excluded: true);
        await charSuppressRepo.RenameTagAsync("祀", "祀_终末地");

        var samples = await feedbackRepo.GetSuppressedSamplesForEntryAsync(LibraryBuildTarget.Character, "祀_终末地");
        Assert.Single(samples);
        Assert.True(samples[0].ExcludeFromNegativeCache);
    }

    [Fact]
    public async Task DryRunAndApply_CharacterEntry_RevokesOnlyStaleAutoTags_PreservesManualTags_AndInvalidatesBitmapCache()
    {
        const int dim = 1024;
        var charSuppressionRepo = new CharacterTagSuppressionRepository(_dbFactory);
        var artistSuppressionRepo = new ArtistTagSuppressionRepository(_dbFactory);
        var embeddingRepo = new ImageEmbeddingRepository(_dbFactory, charSuppressionRepo, artistSuppressionRepo);
        var libraryRepo = new RecognitionLibraryRepository(_dbFactory, embeddingRepo);
        var feedbackRepo = new RecognitionFeedbackRepository(_dbFactory);
        var bitmapCache = new CountingBitmapCache();
        var tagSyncRepo = new CharacterEmbeddingTagSyncRepository(_dbFactory, charSuppressionRepo, artistSuppressionRepo, bitmapCache);

        var artistStore = new ArtistEmbeddingStore(KaloscopeArtistConstants.EmbeddingDim);
        var charStore = new CharacterEmbeddingStore(dim);
        var thumbStub = new StubThumbnailCacheService(_tempDir);

        var calibrationService = new RecognitionCalibrationService(
            _dbFactory, libraryRepo, feedbackRepo, artistStore, charStore, thumbStub);
        var dryRunService = new RecognitionDryRunService(
            _dbFactory, libraryRepo, calibrationService, artistStore, charStore, tagSyncRepo);

        // Insert 5 tight positive images + 1 gray-zone false positive + 1 suppressed hard negative + 1 manual-tagged gray-zone image
        var posFiles = new List<(long Id, string Path)>();
        for (int i = 0; i < 5; i++)
        {
            string p = CreateTempImageFile($"pos_{i}.png");
            long id = InsertImage(p);
            posFiles.Add((id, p));
            var vec = Normalize(Combine(Basis(dim, 0), 0.98f, Basis(dim, i + 1), 0.15f));
            await embeddingRepo.UpsertAsync(id, null, vec, "pixai", "v0.9", sourceRevision: 1);
            InsertImageTag(id, "祀", "CharacterEmbedding");
        }

        // Suppressed hard negative in gray zone (axis 0 = 0.65, axis 10 = 0.76)
        long negId = InsertImage(CreateTempImageFile("neg_hard.png"));
        var hardNegVec = Normalize(Combine(Basis(dim, 0), 0.65f, Basis(dim, 10), 0.76f));
        await embeddingRepo.UpsertAsync(negId, null, hardNegVec, "pixai", "v0.9", sourceRevision: 1);
        await charSuppressionRepo.SuppressAsync(negId, ["祀"]);

        // Unseen lookalike false positive (currently auto-tagged '祀' with Source='CharacterEmbedding')
        long fpAutoId = InsertImage(CreateTempImageFile("fp_auto.png"));
        var fpVec = Normalize(Combine(Basis(dim, 0), 0.66f, Basis(dim, 10), 0.751f));
        await embeddingRepo.UpsertAsync(fpAutoId, null, fpVec, "pixai", "v0.9", sourceRevision: 1);
        InsertImageTag(fpAutoId, "祀", "CharacterEmbedding");

        // User-manually-tagged image in same gray zone (Source = NULL) -> MUST NEVER BE REVOKED!
        long manualId = InsertImage(CreateTempImageFile("manual_keep.png"));
        await embeddingRepo.UpsertAsync(manualId, null, fpVec, "pixai", "v0.9", sourceRevision: 1);
        InsertImageTag(manualId, "祀", source: null);

        // Create built character entry linked to the 5 positives
        var entry = await libraryRepo.CreateEntryAsync(LibraryBuildTarget.Character, "祀");
        await libraryRepo.AddDirectImageLinksAsync(
            entry.Id,
            posFiles.Select(x => new MediaReference(x.Id, x.Path)).ToList());
        await libraryRepo.MarkEntriesBuiltAsync([(entry.Id, 5, "sig1", "v0.9")]);

        // Put centroid in store
        charStore.Add("祀", Basis(dim, 0), 5);

        // 1. AnalyzeEntryAsync: check LOO & negative diagnostics
        var analysis = await calibrationService.AnalyzeEntryAsync(entry.Id, globalThreshold: 0.45);
        Assert.NotNull(analysis);
        Assert.True(analysis!.LooStats.HasEnoughSamples);
        Assert.Equal(1, analysis.ActiveNegativeCount);
        Assert.Equal(0, analysis.AutoExcludedLeakCount);

        // 2. Dry-Run Preview with Guarded Negative Cache enabled (global thr 0.45, no DB mutation)
        var preview = await dryRunService.PreviewEntryImpactAsync(new DryRunImpactRequest(
            EntryId: entry.Id,
            GlobalThreshold: 0.45,
            GlobalArtistMarginThreshold: 0.05,
            ArtistEnableBuiltInFallback: true,
            ArtistBuiltInProbThreshold: 0.50,
            CharacterMaxMatchesPerImage: 1,
            CandidateCustomThreshold: null,
            CandidateNegativeCacheEnabled: true,
            CandidateNegativeMarginDelta: 0.03));

        Assert.Equal(1, preview.TotalToRevokeCount);
        Assert.Equal(0, preview.TotalToAddCount);
        Assert.Single(preview.ToRevokePreview);
        Assert.Equal(fpAutoId, preview.ToRevokePreview[0].ImageMetaId);
        Assert.Equal(DryRunDecisionReason.NegativeCacheBlocked, preview.ToRevokePreview[0].Reason);
        Assert.Equal(1, preview.SuppressedSampleNaturalBlockedCount);

        // 3. Apply calibration and sync tags
        var applyResult = await dryRunService.ApplyEntryCalibrationAsync(new EntryCalibrationApplyRequest(
            EntryId: entry.Id,
            GlobalThreshold: 0.45,
            GlobalArtistMarginThreshold: 0.05,
            ArtistEnableBuiltInFallback: true,
            ArtistBuiltInProbThreshold: 0.50,
            CharacterMaxMatchesPerImage: 1,
            CustomThreshold: null,
            NegativeCacheEnabled: true,
            NegativeMarginDelta: 0.03,
            SyncExistingAutoTags: true));

        Assert.Equal(1, applyResult.RevokedAutoTagCount);
        Assert.Equal(0, applyResult.AddedAutoTagCount);
        Assert.True(bitmapCache.InvalidateAllCount >= 1);

        // Verify DB state: fpAutoId revoked, all 5 positives kept, manualId (Source IS NULL) strictly preserved!
        using var conn = _dbFactory.CreateConnection();
        Assert.Equal(0, CountImageTag(conn, fpAutoId, "祀"));
        Assert.Equal(1, CountImageTag(conn, manualId, "祀"));
        foreach (var (pid, _) in posFiles)
            Assert.Equal(1, CountImageTag(conn, pid, "祀"));

        // 4. Verify CharacterMatchingService full rematch also revokes obsolete CharacterEmbedding tags when threshold rises
        var matcher = new CharacterMatchingService(
            new ImageMetaRepository(_dbFactory),
            embeddingRepo,
            charStore,
            tagSyncRepo);
        var rematch = await matcher.MatchCharactersAsync(new CharacterMatchRequest(
            FolderPath: null, Recursive: true, MatchThreshold: 0.995, MaxMatchesPerImage: 1));
        Assert.True(rematch.Completed);
        Assert.Equal(1, CountImageTag(conn, manualId, "祀")); // manual tag still untouched!
    }

    private string CreateTempImageFile(string fileName)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47]);
        return path;
    }

    private long InsertImage(string filePath)
    {
        using var conn = _dbFactory.CreateConnection();
        return conn.ExecuteScalar<long>(
            "INSERT INTO ImageMeta (FilePath, FileSize, LastWriteTicks, SourceRevision) VALUES (@Path, 100, 100, 1); SELECT last_insert_rowid();",
            new { Path = filePath });
    }

    private void InsertImageTag(long imageId, string tagName, string? source)
    {
        using var conn = _dbFactory.CreateConnection();
        conn.Execute("INSERT OR IGNORE INTO Tag (Name) VALUES (@Name);", new { Name = tagName });
        long tagId = conn.ExecuteScalar<long>("SELECT Id FROM Tag WHERE Name = @Name;", new { Name = tagName });
        conn.Execute("INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source) VALUES (@Img, @Tag, @Src);",
            new { Img = imageId, Tag = tagId, Src = source });
    }

    private static int CountImageTag(SqliteConnection conn, long imageId, string tagName) =>
        conn.ExecuteScalar<int>("""
            SELECT COUNT(*)
            FROM ImageTag it
            INNER JOIN Tag t ON t.Id = it.TagId
            WHERE it.ImageMetaId = @Img AND t.Name = @Name
            """, new { Img = imageId, Name = tagName });

    private static float[] Basis(int dim, int axis) { var v = new float[dim]; v[axis] = 1f; return v; }
    private static float[] Combine(float[] a, float wa, float[] b, float wb)
    {
        var r = new float[a.Length];
        for (int i = 0; i < a.Length; i++) r[i] = a[i] * wa + b[i] * wb;
        return r;
    }
    private static float[] Normalize(float[] raw) => RecognitionFeedbackEvaluator.NormalizeCopy(raw)!;

    private sealed class CountingBitmapCache : ITagBitmapCache
    {
        public int InvalidateAllCount { get; private set; }
        public long MaxMemoryBytes => 0;
        public long CurrentMemoryBytes => 0;
        public int CachedTagCount => 0;
        public void InvalidateTagIds(IEnumerable<long> tagIds) { }
        public void InvalidateAll() => InvalidateAllCount++;
    }

    private sealed class StubThumbnailCacheService(string cacheDir) : IThumbnailCacheService
    {
        public string CacheDirectory { get; set; } = cacheDir;
        public long EstimatedMemoryBytes => 0;
        public Task<(byte[]? Data, int Width, int Height)> GetOrCreateThumbnailAsync(string filePath, int decodeWidth, CancellationToken ct = default)
            => Task.FromResult<(byte[]?, int, int)>((null, 0, 0));
        public Task ClearAsync() => Task.CompletedTask;
        public void Trim(long maxBytes, string? protectedKey = null) { }
        public void MoveDiskCache(string oldPath, string newPath) { }
        public void InvalidateThumbnail(string filePath) { }
        public (int Width, int Height) GetDimensions(string filePath) => (0, 0);
        public (int Width, int Height) GetDimensionsOrUnknown(string filePath) => (0, 0);
        public byte[]? DecodeForHashInput(string filePath, int maxSize = 256) => null;
        public Task<Dictionary<string, (int Width, int Height)>> GetCachedDimensionsAsync(IReadOnlyCollection<string> filePaths, CancellationToken ct = default)
            => Task.FromResult(new Dictionary<string, (int Width, int Height)>());
    }
}
