using ImageManager.Core.Models;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Media;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class FolderIdResolutionTests : IDisposable
{
    private readonly string _testRoot;
    private readonly DbContextFactory _dbFactory;
    private readonly FolderRepository _folderRepo;
    private readonly ImageMetaWriteRepository _writeRepo;
    private readonly ImageMetaRepository _metaRepo;

    public FolderIdResolutionTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-FolderIdTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);

        var dbPath = Path.Combine(_testRoot, "test.db");
        _dbFactory = new DbContextFactory(dbPath);
        using (var conn = _dbFactory.CreateConnection())
            DatabaseInitializer.Initialize(conn);

        _folderRepo = new FolderRepository(_dbFactory);
        _writeRepo = new ImageMetaWriteRepository(_dbFactory);
        _metaRepo = new ImageMetaRepository(
            new ImageMetaReadRepository(_dbFactory),
            _writeRepo,
            new ImageTagRepository(_dbFactory),
            new ImageHashRepository(_dbFactory));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task WritePaths_WithNullFolderId_ResolveLongestMatchingManagedRoot()
    {
        var rootA = Path.Combine(_testRoot, "library");
        var nestedB = Path.Combine(rootA, "artists");
        var siblingC = Path.Combine(_testRoot, "library2");
        var deepA = Path.Combine(rootA, "pixiv", "sub");
        var deepB = Path.Combine(nestedB, "akipeko");
        Directory.CreateDirectory(deepA);
        Directory.CreateDirectory(deepB);
        Directory.CreateDirectory(siblingC);

        await _folderRepo.AddAsync(rootA);
        await _folderRepo.AddAsync(nestedB);
        long rootAId = (await _folderRepo.GetByPathAsync(rootA))!.Id;
        long nestedBId = (await _folderRepo.GetByPathAsync(nestedB))!.Id;

        var autoTagFile = CreateDummyFile(Path.Combine(deepA, "autotag.png"));
        var hashFile = CreateDummyFile(Path.Combine(deepB, "hash.png"));
        var ratingFile = CreateDummyFile(Path.Combine(deepA, "rating.png"));
        var upsertFile = CreateDummyFile(Path.Combine(deepB, "upsert.png"));
        var bulkFile = CreateDummyFile(Path.Combine(deepA, "bulk.png"));
        var outsideFile = CreateDummyFile(Path.Combine(siblingC, "outside.png"));

        // 1. AutoTag registration (FolderId = null) -> matches rootA
        await _metaRepo.RegisterAutoTagFilesAsync(new[]
        {
            new AutoTagFileRegistration(new ImageMeta
            {
                FilePath = autoTagFile,
                FileHash = "hash-autotag",
                FolderId = null,
                FileSize = 10,
                LastWriteTicks = 1
            })
        });

        // 2. Hash precompute registration (FolderId = null) -> matches nestedB (longest prefix) and outside -> null
        await _metaRepo.RegisterNewFilesBatchAsync(new[]
        {
            new ImageMeta { FilePath = hashFile, FolderId = null, FileSize = 10, LastWriteTicks = 1 },
            new ImageMeta { FilePath = outsideFile, FolderId = null, FileSize = 10, LastWriteTicks = 1 }
        });

        // 3. Personal rating on unregistered subfolder file -> matches rootA
        await _writeRepo.SetPersonalRatingAsync(ratingFile, 5);

        // 4. UpsertAsync & BulkUpsertAsync (FolderId = null)
        await _metaRepo.UpsertAsync(new ImageMeta
        {
            FilePath = upsertFile,
            FolderId = null,
            FileSize = 10,
            LastWriteTicks = 1
        });
        await _metaRepo.BulkUpsertAsync(new List<ImageMeta>
        {
            new() { FilePath = bulkFile, FolderId = null, FileSize = 10, LastWriteTicks = 1 }
        });

        Assert.Equal(rootAId, (await _metaRepo.GetByPathAsync(autoTagFile))?.FolderId);
        Assert.Equal(nestedBId, (await _metaRepo.GetByPathAsync(hashFile))?.FolderId);
        Assert.Equal(rootAId, (await _metaRepo.GetByPathAsync(ratingFile))?.FolderId);
        Assert.Equal(nestedBId, (await _metaRepo.GetByPathAsync(upsertFile))?.FolderId);
        Assert.Equal(rootAId, (await _metaRepo.GetByPathAsync(bulkFile))?.FolderId);
        // Sibling "library2" must NOT false-match "library".
        Assert.Null((await _metaRepo.GetByPathAsync(outsideFile))?.FolderId);
    }

    private static string CreateDummyFile(string path)
    {
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        return path;
    }
}
