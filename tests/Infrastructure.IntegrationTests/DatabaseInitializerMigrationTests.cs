using Dapper;
using ImageManager.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class DatabaseInitializerMigrationTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _dbPath;

    public DatabaseInitializerMigrationTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-DbInitTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        _dbPath = Path.Combine(_testRoot, "init_test.db");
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
    public void Initialize_FreshDatabase_CreatesAllTablesAndSetsVersionTo5()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        // Act
        DatabaseInitializer.Initialize(conn);

        // Assert: latest schema version.
        var version = conn.ExecuteScalar<int>("PRAGMA user_version;");
        Assert.Equal(8, version);

        // Tables created
        var tables = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='table'").ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("ImageMeta", tables);
        Assert.Contains("Tag", tables);
        Assert.Contains("ImageTag", tables);
        Assert.Contains("Folder", tables);
        Assert.Contains("FavoriteTag", tables);
        Assert.Contains("AppSetting", tables);
        Assert.Contains("TagMapping", tables);
        Assert.Contains("AutoTagState", tables);
        Assert.Contains("ImageEmbedding", tables);
        Assert.Contains("SuppressedCharacterTag", tables);
        Assert.Contains("SuppressedArtistTag", tables);
        Assert.Contains("MediaMoveJournal", tables);
        Assert.Contains("RecognitionLibraryEntry", tables);
        Assert.Contains("RecognitionLibraryFolder", tables);
        Assert.Contains("RecognitionLibraryImageLink", tables);
        Assert.Contains("RecognitionLibraryCollectionLink", tables);
    }

    [Fact]
    public void Initialize_LegacyDatabaseVersion0_MissingColumns_SuccessfullyMigratesAndPreservesData()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        // 1. Setup a legacy v0 database with missing columns and old tags
        conn.Execute("""
            PRAGMA user_version = 0;

            CREATE TABLE ImageMeta (
                Id              INTEGER PRIMARY KEY AUTOINCREMENT,
                FilePath        TEXT NOT NULL UNIQUE,
                FileHash        TEXT,
                PerceptualHash  TEXT,
                Width           INTEGER DEFAULT 0,
                Height          INTEGER DEFAULT 0,
                FileSize        INTEGER DEFAULT 0,
                LastWriteTicks  INTEGER DEFAULT 0,
                CreatedAt       TEXT NOT NULL DEFAULT (datetime('now')),
                UpdatedAt       TEXT NOT NULL DEFAULT (datetime('now'))
            );

            CREATE TABLE Tag (
                Id   INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL UNIQUE
            );

            CREATE TABLE ImageTag (
                ImageMetaId INTEGER NOT NULL,
                TagId       INTEGER NOT NULL,
                PRIMARY KEY (ImageMetaId, TagId)
            );

            CREATE TABLE Folder (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                Path          TEXT NOT NULL UNIQUE,
                Alias         TEXT,
                SortOrder     INTEGER DEFAULT 0,
                LastPageIndex INTEGER DEFAULT 0
            );

            INSERT INTO ImageMeta (Id, FilePath, FileHash, Width, Height)
            VALUES (1, 'C:\legacy\img1.png', 'hash1', 800, 600);

            INSERT INTO Tag (Id, Name) VALUES (10, 'sensitive');
            INSERT INTO ImageTag (ImageMetaId, TagId) VALUES (1, 10);
            """);

        // Act: Initialize triggers RunMigrations and BackfillSystemRatings
        DatabaseInitializer.Initialize(conn);

        // Assert: Version updated to 7
        var version = conn.ExecuteScalar<int>("PRAGMA user_version;");
        Assert.Equal(8, version);

        // Columns added to ImageMeta
        var columns = conn.Query<string>("SELECT name FROM pragma_table_info('ImageMeta')").ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("FolderId", columns);
        Assert.Contains("SystemRating", columns);
        Assert.Contains("AutoTagStatus", columns);
        Assert.Contains("HashStatus", columns);
        Assert.Contains("Duration", columns);
        Assert.Contains("ThumbnailTimestamp", columns);

        // Folder column added
        var folderColumns = conn.Query<string>("SELECT name FROM pragma_table_info('Folder')").ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("IsArchived", folderColumns);

        // MediaMoveJournal table created
        var tables = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='table'").ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("MediaMoveJournal", tables);

        // Existing data preserved
        var row = conn.QuerySingle("SELECT FilePath, FileHash, Width, Height, SystemRating FROM ImageMeta WHERE Id = 1");
        Assert.Equal(@"C:\legacy\img1.png", (string)row.FilePath);
        Assert.Equal("hash1", (string)row.FileHash);
        Assert.Equal(800, (int)row.Width);
        Assert.Equal(600, (int)row.Height);

        // Legacy tag 'sensitive' was backfilled to SystemRating = 1
        Assert.Equal(1, (int)row.SystemRating);

        // Assert ImageTag and Tag relationships are fully preserved
        var tagCount = conn.ExecuteScalar<int>("SELECT COUNT(*) FROM Tag WHERE Id = 10 AND Name = 'sensitive'");
        Assert.Equal(1, tagCount);
        var imageTagCount = conn.ExecuteScalar<int>("SELECT COUNT(*) FROM ImageTag WHERE ImageMetaId = 1 AND TagId = 10");
        Assert.Equal(1, imageTagCount);

        var joinedTag = conn.QuerySingle<string>(
            "SELECT t.Name FROM Tag t INNER JOIN ImageTag it ON t.Id = it.TagId WHERE it.ImageMetaId = 1");
        Assert.Equal("sensitive", joinedTag);
    }

    [Fact]
    public void Initialize_MigrationFailure_RollsBackTransaction_AndRetainsOriginalVersionAndData()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        // 1. Setup a legacy v0 database with an image and a tag
        conn.Execute("""
            PRAGMA user_version = 0;

            CREATE TABLE ImageMeta (
                Id              INTEGER PRIMARY KEY AUTOINCREMENT,
                FilePath        TEXT NOT NULL UNIQUE,
                FileHash        TEXT,
                PerceptualHash  TEXT,
                Width           INTEGER DEFAULT 0,
                Height          INTEGER DEFAULT 0,
                FileSize        INTEGER DEFAULT 0,
                LastWriteTicks  INTEGER DEFAULT 0,
                CreatedAt       TEXT NOT NULL DEFAULT (datetime('now')),
                UpdatedAt       TEXT NOT NULL DEFAULT (datetime('now'))
            );

            CREATE TABLE Tag (
                Id   INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL UNIQUE
            );

            CREATE TABLE ImageTag (
                ImageMetaId INTEGER NOT NULL,
                TagId       INTEGER NOT NULL,
                PRIMARY KEY (ImageMetaId, TagId)
            );

            INSERT INTO ImageMeta (Id, FilePath, FileHash, Width, Height)
            VALUES (1, 'C:\legacy\fail_test.png', 'hash_orig', 100, 100);

            INSERT INTO Tag (Id, Name) VALUES (5, 'sensitive');
            INSERT INTO ImageTag (ImageMetaId, TagId) VALUES (1, 5);

            -- Install trigger that causes BackfillSystemRatingsFromLegacyTags to fail on UPDATE
            CREATE TRIGGER trg_fail_migration
            BEFORE UPDATE ON ImageMeta
            BEGIN
                SELECT RAISE(ABORT, 'Simulated mid-migration failure');
            END;
            """);

        // Record baseline schema before migration attempt
        var baselineMaster = conn.Query<string>(
            "SELECT sql FROM sqlite_master WHERE type IN ('table', 'index', 'trigger') AND sql IS NOT NULL ORDER BY name").ToList();
        var baselineColumns = conn.Query<string>(
            "SELECT name FROM pragma_table_info('ImageMeta') ORDER BY cid").ToList();

        // Act: Initialize should fail inside the transaction
        var ex = Assert.Throws<SqliteException>(() => DatabaseInitializer.Initialize(conn));
        Assert.Contains("Simulated mid-migration failure", ex.Message);

        // Close connection and reopen a fresh connection to verify on-disk persistent rollback
        conn.Close();
        using var conn2 = new SqliteConnection($"Data Source={_dbPath}");
        conn2.Open();

        // Assert: Entire transaction rolled back!
        // user_version is still 0
        var versionAfterFailure = conn2.ExecuteScalar<int>("PRAGMA user_version;");
        Assert.Equal(0, versionAfterFailure);

        // Complete schema rollback assertion: tables, indices, and triggers match baseline exactly
        var schemaAfterFailure = conn2.Query<string>(
            "SELECT sql FROM sqlite_master WHERE type IN ('table', 'index', 'trigger') AND sql IS NOT NULL ORDER BY name").ToList();
        Assert.Equal(baselineMaster, schemaAfterFailure);

        // Columns of ImageMeta must match baseline; new columns like SystemRating must not leak
        var columnsAfterFailure = conn2.Query<string>(
            "SELECT name FROM pragma_table_info('ImageMeta') ORDER BY cid").ToList();
        Assert.Equal(baselineColumns, columnsAfterFailure);
        Assert.DoesNotContain("SystemRating", columnsAfterFailure);

        // New tables introduced in schema must not have been committed
        var tablesAfterFailure = conn2.Query<string>(
            "SELECT name FROM sqlite_master WHERE type = 'table'").ToList();
        Assert.DoesNotContain("Folder", tablesAfterFailure);

        // Original data is intact
        var row = conn2.QuerySingle("SELECT FilePath, FileHash FROM ImageMeta WHERE Id = 1");
        Assert.Equal(@"C:\legacy\fail_test.png", (string)row.FilePath);
        Assert.Equal("hash_orig", (string)row.FileHash);

        var imageTagCount = conn2.ExecuteScalar<int>("SELECT COUNT(*) FROM ImageTag WHERE ImageMetaId = 1 AND TagId = 5");
        Assert.Equal(1, imageTagCount);

        // Now remove the fault trigger and re-initialize
        conn2.Execute("DROP TRIGGER trg_fail_migration;");

        // Act 2: Re-run initialization
        DatabaseInitializer.Initialize(conn2);

        // Assert: Now version is 7 and system rating was backfilled
        var versionAfterRecovery = conn2.ExecuteScalar<int>("PRAGMA user_version;");
        Assert.Equal(8, versionAfterRecovery);

        var recoveredRow = conn2.QuerySingle("SELECT FilePath, SystemRating FROM ImageMeta WHERE Id = 1");
        Assert.Equal(@"C:\legacy\fail_test.png", (string)recoveredRow.FilePath);
        Assert.Equal(1, (int)recoveredRow.SystemRating);
    }

    [Fact]
    public void Initialize_Version3Database_MigratesToVersion4AndCreatesRecognitionTables()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        conn.Execute("""
            PRAGMA user_version = 3;

            CREATE TABLE ImageMeta (
                Id              INTEGER PRIMARY KEY AUTOINCREMENT,
                FilePath        TEXT NOT NULL UNIQUE,
                FileHash        TEXT,
                PerceptualHash  TEXT,
                Width           INTEGER DEFAULT 0,
                Height          INTEGER DEFAULT 0,
                FileSize        INTEGER DEFAULT 0,
                LastWriteTicks  INTEGER DEFAULT 0,
                SourceRevision  INTEGER NOT NULL DEFAULT 0,
                CreatedAt       TEXT NOT NULL DEFAULT (datetime('now')),
                UpdatedAt       TEXT NOT NULL DEFAULT (datetime('now')),
                FolderId        INTEGER,
                SystemRating    INTEGER DEFAULT -1,
                AutoTagStatus   INTEGER DEFAULT 0,
                HashStatus      INTEGER DEFAULT 0,
                Duration        REAL DEFAULT NULL,
                ThumbnailTimestamp REAL DEFAULT NULL,
                PersonalRating  INTEGER DEFAULT NULL
            );

            CREATE TABLE Tag (
                Id   INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL UNIQUE
            );

            CREATE TABLE ImageTag (
                ImageMetaId INTEGER NOT NULL REFERENCES ImageMeta(Id) ON DELETE CASCADE,
                TagId       INTEGER NOT NULL REFERENCES Tag(Id) ON DELETE CASCADE,
                Source      TEXT DEFAULT NULL,
                PRIMARY KEY (ImageMetaId, TagId)
            );

            CREATE TABLE Folder (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                Path          TEXT NOT NULL UNIQUE,
                Alias         TEXT,
                SortOrder     INTEGER DEFAULT 0,
                LastPageIndex INTEGER DEFAULT 0,
                IsArchived    INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE FavoriteTag (
                Id   INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL UNIQUE
            );

            CREATE TABLE AppSetting (
                Key   TEXT PRIMARY KEY,
                Value TEXT
            );

            CREATE TABLE TagMapping (
                Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                EnglishName TEXT NOT NULL UNIQUE COLLATE NOCASE,
                ChineseName TEXT NOT NULL,
                ConfirmedAt TEXT NOT NULL DEFAULT (datetime('now')),
                UpdatedAt   TEXT NOT NULL DEFAULT (datetime('now'))
            );

            CREATE TABLE AutoTagState (
                FolderId      INTEGER PRIMARY KEY,
                Status        TEXT NOT NULL DEFAULT 'Pending',
                TotalFiles    INTEGER DEFAULT 0,
                Processed     INTEGER DEFAULT 0,
                LastFileCount INTEGER DEFAULT 0,
                StartedAt     TEXT,
                CompletedAt   TEXT,
                ErrorMsg      TEXT
            );

            CREATE TABLE ImageEmbedding (
                ImageMetaId          INTEGER NOT NULL REFERENCES ImageMeta(Id) ON DELETE CASCADE,
                ModelKey             TEXT NOT NULL,
                ModelVersion         TEXT NOT NULL,
                EmbeddingDim         INTEGER NOT NULL,
                EmbeddingBlob        BLOB NOT NULL,
                FileHash             TEXT,
                SourceFileSize       INTEGER,
                SourceLastWriteTicks INTEGER,
                UpdatedAt            TEXT NOT NULL DEFAULT (datetime('now')),
                PRIMARY KEY (ImageMetaId, ModelKey, ModelVersion)
            );

            CREATE TABLE ImageArtistPrediction (
                ImageMetaId          INTEGER NOT NULL REFERENCES ImageMeta(Id) ON DELETE CASCADE,
                ModelVersion         TEXT NOT NULL,
                Top1ClassId          INTEGER NOT NULL,
                Top1Prob             REAL NOT NULL,
                FileHash             TEXT,
                SourceFileSize       INTEGER,
                SourceLastWriteTicks INTEGER,
                UpdatedAt            TEXT NOT NULL DEFAULT (datetime('now')),
                PRIMARY KEY (ImageMetaId, ModelVersion)
            );

            CREATE TABLE SuppressedCharacterTag (
                ImageMetaId INTEGER NOT NULL REFERENCES ImageMeta(Id) ON DELETE CASCADE,
                TagName     TEXT NOT NULL COLLATE NOCASE,
                CreatedAt   TEXT NOT NULL DEFAULT (datetime('now')),
                PRIMARY KEY (ImageMetaId, TagName)
            );

            CREATE TABLE MediaMoveJournal (
                Id             INTEGER PRIMARY KEY AUTOINCREMENT,
                OperationId    TEXT NOT NULL,
                ItemType       TEXT NOT NULL,
                SourcePath     TEXT NOT NULL,
                TargetPath     TEXT NOT NULL,
                TargetFolderId INTEGER,
                State          TEXT NOT NULL,
                ErrorMessage   TEXT,
                CreatedAt      TEXT NOT NULL DEFAULT (datetime('now')),
                UpdatedAt      TEXT NOT NULL DEFAULT (datetime('now'))
            );

            CREATE TABLE VirtualFolder (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                ParentId      INTEGER NULL REFERENCES VirtualFolder(Id) ON DELETE CASCADE,
                Name          TEXT NOT NULL CHECK (length(trim(Name)) > 0),
                SortOrder     INTEGER NOT NULL DEFAULT 0,
                LastPageIndex INTEGER NOT NULL DEFAULT 0 CHECK (LastPageIndex >= 0)
            );

            CREATE TABLE VirtualFolderMember (
                VirtualFolderId INTEGER NOT NULL REFERENCES VirtualFolder(Id) ON DELETE CASCADE,
                ImageMetaId     INTEGER NOT NULL REFERENCES ImageMeta(Id) ON DELETE RESTRICT,
                PRIMARY KEY (VirtualFolderId, ImageMetaId)
            );

            INSERT INTO ImageMeta (Id, FilePath, SystemRating) VALUES (1, 'C:\v3\sample.jpg', 0);
            INSERT INTO VirtualFolder (Id, Name) VALUES (2, '佩丽卡');
            INSERT INTO VirtualFolderMember (VirtualFolderId, ImageMetaId) VALUES (2, 1);
            """);

        DatabaseInitializer.Initialize(conn);

        Assert.Equal(8, conn.ExecuteScalar<int>("PRAGMA user_version;"));

        var tables = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='table'")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("RecognitionLibraryEntry", tables);
        Assert.Contains("RecognitionLibraryFolder", tables);
        Assert.Contains("RecognitionLibraryImageLink", tables);
        Assert.Contains("RecognitionLibraryCollectionLink", tables);
        Assert.Contains("SuppressedArtistTag", tables);

        var indexes = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='index'")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("idx_recog_entry_target", indexes);
        Assert.Contains("idx_recog_folder_entry", indexes);
        Assert.Contains("idx_recog_imglink_media", indexes);
        Assert.Contains("idx_recog_collink_vf", indexes);
        Assert.Contains("idx_suppressedartisttag_image", indexes);

        Assert.Equal(@"C:\v3\sample.jpg", conn.QuerySingle<string>("SELECT FilePath FROM ImageMeta WHERE Id = 1"));
        Assert.Equal("佩丽卡", conn.QuerySingle<string>("SELECT Name FROM VirtualFolder WHERE Id = 2"));
    }

    [Fact]
    public void Initialize_Version4Database_MigratesToVersion5AndCreatesSuppressedArtistTagTable()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        conn.Execute("""
            PRAGMA user_version = 4;

            CREATE TABLE ImageMeta (
                Id              INTEGER PRIMARY KEY AUTOINCREMENT,
                FilePath        TEXT NOT NULL UNIQUE,
                FileHash        TEXT,
                PerceptualHash  TEXT,
                Width           INTEGER DEFAULT 0,
                Height          INTEGER DEFAULT 0,
                FileSize        INTEGER DEFAULT 0,
                LastWriteTicks  INTEGER DEFAULT 0,
                SourceRevision  INTEGER NOT NULL DEFAULT 0,
                CreatedAt       TEXT NOT NULL DEFAULT (datetime('now')),
                UpdatedAt       TEXT NOT NULL DEFAULT (datetime('now')),
                SystemRating    INTEGER DEFAULT -1,
                PersonalRating  INTEGER DEFAULT NULL
            );

            CREATE TABLE Tag (Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL UNIQUE);
            CREATE TABLE ImageTag (ImageMetaId INTEGER NOT NULL, TagId INTEGER NOT NULL, Source TEXT DEFAULT NULL, PRIMARY KEY (ImageMetaId, TagId));
            CREATE TABLE Folder (Id INTEGER PRIMARY KEY AUTOINCREMENT, Path TEXT NOT NULL UNIQUE, Alias TEXT, SortOrder INTEGER DEFAULT 0, LastPageIndex INTEGER DEFAULT 0, IsArchived INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE FavoriteTag (Name TEXT PRIMARY KEY);
            CREATE TABLE AppSetting (Key TEXT PRIMARY KEY, Value TEXT);
            CREATE TABLE TagMapping (Id INTEGER PRIMARY KEY AUTOINCREMENT, EnglishName TEXT NOT NULL UNIQUE, ChineseName TEXT NOT NULL, ConfirmedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL);
            CREATE TABLE AutoTagState (FolderId INTEGER PRIMARY KEY, Status TEXT NOT NULL, TotalFiles INTEGER DEFAULT 0, Processed INTEGER DEFAULT 0, LastFileCount INTEGER DEFAULT 0, ErrorMsg TEXT, UpdatedAt TEXT NOT NULL);
            CREATE TABLE ImageEmbedding (ImageMetaId INTEGER NOT NULL, ModelKey TEXT NOT NULL, ModelVersion TEXT NOT NULL, EmbeddingDim INTEGER NOT NULL, EmbeddingBlob BLOB NOT NULL, FileHash TEXT, SourceFileSize INTEGER, SourceLastWriteTicks INTEGER, UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')), PRIMARY KEY (ImageMetaId, ModelKey, ModelVersion));
            CREATE TABLE ImageArtistPrediction (ImageMetaId INTEGER NOT NULL, ModelVersion TEXT NOT NULL, Top1ClassId INTEGER NOT NULL, Top1Prob REAL NOT NULL, FileHash TEXT, SourceFileSize INTEGER, SourceLastWriteTicks INTEGER, UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')), PRIMARY KEY (ImageMetaId, ModelVersion));
            CREATE TABLE SuppressedCharacterTag (ImageMetaId INTEGER NOT NULL, TagName TEXT NOT NULL COLLATE NOCASE, CreatedAt TEXT NOT NULL DEFAULT (datetime('now')), PRIMARY KEY (ImageMetaId, TagName));
            CREATE TABLE MediaMoveJournal (Id INTEGER PRIMARY KEY AUTOINCREMENT, OperationId TEXT NOT NULL, ItemType TEXT NOT NULL, SourcePath TEXT NOT NULL, TargetPath TEXT NOT NULL, TargetFolderId INTEGER, State TEXT NOT NULL, ErrorMessage TEXT, CreatedAt TEXT NOT NULL DEFAULT (datetime('now')), UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')));
            CREATE TABLE VirtualFolder (Id INTEGER PRIMARY KEY AUTOINCREMENT, ParentId INTEGER NULL, Name TEXT NOT NULL, SortOrder INTEGER NOT NULL DEFAULT 0, LastPageIndex INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE VirtualFolderMember (VirtualFolderId INTEGER NOT NULL, ImageMetaId INTEGER NOT NULL, PRIMARY KEY (VirtualFolderId, ImageMetaId));
            CREATE TABLE RecognitionLibraryEntry (Id INTEGER PRIMARY KEY AUTOINCREMENT, Target TEXT NOT NULL, Name TEXT NOT NULL, IsBuilt INTEGER NOT NULL DEFAULT 0, BuiltSampleCount INTEGER NOT NULL DEFAULT 0, BuiltSignature TEXT, BuiltModelVersion TEXT, BuiltAtUtc TEXT, CreatedAt TEXT NOT NULL DEFAULT (datetime('now')), UpdatedAt TEXT NOT NULL DEFAULT (datetime('now')));
            CREATE TABLE RecognitionLibraryFolder (Id INTEGER PRIMARY KEY AUTOINCREMENT, EntryId INTEGER NOT NULL, FolderPath TEXT NOT NULL, IncludeSubdirs INTEGER NOT NULL DEFAULT 0, CreatedAt TEXT NOT NULL DEFAULT (datetime('now')));
            CREATE TABLE RecognitionLibraryImageLink (EntryId INTEGER NOT NULL, ImageMetaId INTEGER NOT NULL, CreatedAt TEXT NOT NULL DEFAULT (datetime('now')), PRIMARY KEY (EntryId, ImageMetaId));
            CREATE TABLE RecognitionLibraryCollectionLink (EntryId INTEGER NOT NULL, VirtualFolderId INTEGER NOT NULL, IncludeSubdirs INTEGER NOT NULL DEFAULT 1, CreatedAt TEXT NOT NULL DEFAULT (datetime('now')), PRIMARY KEY (EntryId, VirtualFolderId));

            INSERT INTO ImageMeta (Id, FilePath, SystemRating) VALUES (1, 'C:\v4\artist.jpg', 0);
            INSERT INTO RecognitionLibraryEntry (Id, Target, Name, IsBuilt, BuiltSampleCount) VALUES (10, 'Artist', 'anon（画师）', 1, 50);
            """);

        DatabaseInitializer.Initialize(conn);

        Assert.Equal(8, conn.ExecuteScalar<int>("PRAGMA user_version;"));

        var tables = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='table'")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("SuppressedArtistTag", tables);

        var indexes = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='index'")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("idx_suppressedartisttag_image", indexes);
        Assert.Contains("idx_imagetag_tag_image", indexes);
        Assert.Contains("idx_tag_name_nocase", indexes);
        Assert.Contains("idx_imagemeta_folderid_id", indexes);
        Assert.DoesNotContain("idx_imagetag_tag", indexes);

        Assert.Equal(@"C:\v4\artist.jpg", conn.QuerySingle<string>("SELECT FilePath FROM ImageMeta WHERE Id = 1"));
        Assert.Equal("anon（画师）", conn.QuerySingle<string>("SELECT Name FROM RecognitionLibraryEntry WHERE Id = 10"));
    }

    [Fact]
    public void Initialize_Version5Database_MigratesToVersion6AndCreatesSearchCoveringIndexes()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        DatabaseInitializer.Initialize(conn);
        // Simulate a v5 database that still has legacy idx_imagetag_tag and lacks v6 covering indexes.
        conn.Execute("""
            DROP INDEX IF EXISTS idx_imagetag_tag_image;
            DROP INDEX IF EXISTS idx_tag_name_nocase;
            DROP INDEX IF EXISTS idx_imagemeta_folderid_id;
            CREATE INDEX idx_imagetag_tag ON ImageTag(TagId);
            INSERT INTO ImageMeta (Id, FilePath, FolderId, SystemRating) VALUES (1, 'C:\v5\pic.png', 7, 0);
            INSERT INTO Tag (Id, Name) VALUES (10, '1girl');
            INSERT INTO ImageTag (ImageMetaId, TagId) VALUES (1, 10);
            PRAGMA user_version = 5;
            """);

        DatabaseInitializer.Initialize(conn);

        Assert.Equal(8, conn.ExecuteScalar<int>("PRAGMA user_version;"));
        var indexes = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='index'")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("idx_imagetag_tag", indexes);
        Assert.Contains("idx_imagetag_tag_image", indexes);
        Assert.Contains("idx_tag_name_nocase", indexes);
        Assert.Contains("idx_imagemeta_folderid_id", indexes);
        Assert.Equal(1, conn.ExecuteScalar<int>("SELECT COUNT(*) FROM ImageTag WHERE ImageMetaId = 1 AND TagId = 10;"));
    }

    [Fact]
    public void Initialize_Version6Database_MigratesToVersion7AndCreatesDuplicateIgnoredPairTable()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        DatabaseInitializer.Initialize(conn);
        conn.Execute("""
            DROP TABLE IF EXISTS DuplicateIgnoredPair;
            INSERT INTO ImageMeta (Id, FilePath, SystemRating) VALUES (1, 'C:\v6\a.png', 0);
            INSERT INTO ImageMeta (Id, FilePath, SystemRating) VALUES (2, 'C:\v6\b.png', 0);
            PRAGMA user_version = 6;
            """);

        DatabaseInitializer.Initialize(conn);

        Assert.Equal(8, conn.ExecuteScalar<int>("PRAGMA user_version;"));
        var tables = conn.Query<string>("SELECT name FROM sqlite_master WHERE type='table'")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("DuplicateIgnoredPair", tables);

        conn.Execute("INSERT INTO DuplicateIgnoredPair (ImageIdA, ImageIdB) VALUES (1, 2);");
        Assert.Equal(1, conn.ExecuteScalar<int>("SELECT COUNT(*) FROM DuplicateIgnoredPair;"));

        // Verify ON DELETE CASCADE removes ignored pair when either image is deleted
        conn.Execute("PRAGMA foreign_keys = ON; DELETE FROM ImageMeta WHERE Id = 2;");
        Assert.Equal(0, conn.ExecuteScalar<int>("SELECT COUNT(*) FROM DuplicateIgnoredPair;"));
    }

    [Fact]
    public void Initialize_FutureDatabaseVersion_ThrowsInvalidOperationException()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        conn.Execute("PRAGMA user_version = 999;");

        // Act & Assert
        var ex = Assert.Throws<InvalidOperationException>(() => DatabaseInitializer.Initialize(conn));
        Assert.Contains("999", ex.Message);
        Assert.Contains("高于当前程序支持的版本", ex.Message);
    }

    [Fact]
    public async Task Initialize_SecondRunSkipsLegacyRatingBackfill_AndPersistsFlagAcrossSettingsSave()
    {
        var dbFactory = new DbContextFactory(_dbPath);
        using (var conn = dbFactory.CreateConnection())
        {
            DatabaseInitializer.Initialize(conn);
            var marker = conn.ExecuteScalar<string>(
                "SELECT Value FROM AppSetting WHERE Key = @Key",
                new { Key = DatabaseInitializer.LegacyRatingBackfillSettingKey });
            Assert.Equal("1", marker);
        }

        // Saving AppSettings must preserve internal migration markers.
        using (var settingsRepo = new ImageManager.Infrastructure.Data.Repositories.SettingsRepository(dbFactory))
        {
            await settingsRepo.SaveAsync(new ImageManager.Core.Models.AppSettings());
        }

        using (var conn = dbFactory.CreateConnection())
        {
            var markerAfterSave = conn.ExecuteScalar<string>(
                "SELECT Value FROM AppSetting WHERE Key = @Key",
                new { Key = DatabaseInitializer.LegacyRatingBackfillSettingKey });
            Assert.Equal("1", markerAfterSave);

            // Insert an unrated row with a legacy rating tag after initial backfill already ran.
            conn.Execute("""
                INSERT INTO ImageMeta (Id, FilePath, SystemRating) VALUES (99, 'C:\after\new.png', -1);
                INSERT INTO Tag (Id, Name) VALUES (99, 'explicit');
                INSERT INTO ImageTag (ImageMetaId, TagId) VALUES (99, 99);
                """);

            // Second startup must skip the expensive legacy backfill scan.
            DatabaseInitializer.Initialize(conn);

            var rating = conn.ExecuteScalar<int>("SELECT SystemRating FROM ImageMeta WHERE Id = 99;");
            Assert.Equal(-1, rating);
        }
    }
}
