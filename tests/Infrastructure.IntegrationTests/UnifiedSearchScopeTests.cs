using CommunityToolkit.Mvvm.Messaging;
using Dapper;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Media;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class UnifiedSearchScopeTests : IAsyncLifetime
{
    private readonly string _testRoot;
    private readonly IDbContextFactory _dbFactory;
    private readonly TagInvertedBitmapCache _tagBitmapCache;
    private readonly ImageMetaRepository _metaRepo;
    private readonly DatabaseSearchScopeResolver _scopeResolver;

    public UnifiedSearchScopeTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "ImageManager_UnifiedScope_" + Guid.NewGuid().ToString("N"));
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
        _scopeResolver = new DatabaseSearchScopeResolver(_dbFactory);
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
    public void SearchScopeSelection_NormalizesRedundantChildrenAndRoundTripsJson()
    {
        var rootA = Path.Combine(_testRoot, "Art");
        var childA = Path.Combine(rootA, "2026");
        var rootB = Path.Combine(_testRoot, "Artist");
        var childB = Path.Combine(rootB, "WLOP");

        // rootA 递归选中应折叠掉 childA；rootB 非递归选中不应折叠 childB；重复项应合并且优先保留 Recursive=true
        var selection = SearchScopeSelection.Custom([
            SearchScopeTarget.ForPhysical(rootA, recursive: true, "插画"),
            SearchScopeTarget.ForPhysical(childA, recursive: true, "2026"),
            SearchScopeTarget.ForPhysical(rootB, recursive: false, "画师"),
            SearchScopeTarget.ForPhysical(childB, recursive: true, "WLOP"),
            SearchScopeTarget.ForVirtual(10, recursive: false, "收藏"),
            SearchScopeTarget.ForVirtual(10, recursive: true, "收藏")
        ]);

        Assert.Equal(SearchScopeMode.Custom, selection.Mode);
        Assert.True(selection.IsLockedCrossLocation);
        Assert.Equal(4, selection.EffectiveCustomTargets.Count); // rootA, rootB, childB, virtual#10
        Assert.DoesNotContain(selection.EffectiveCustomTargets, t => string.Equals(t.PhysicalPath, SearchScopeTarget.NormalizePhysicalPath(childA), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(selection.EffectiveCustomTargets, t => t.VirtualFolderId == 10 && t.Recursive);
        Assert.Equal("自选范围 (4)", selection.FormatButtonLabel(null));

        var json = selection.Serialize();
        var restored = SearchScopeSelection.Deserialize(json);
        Assert.Equal(selection.Mode, restored.Mode);
        Assert.Equal(selection.IncludeArchivedFolders, restored.IncludeArchivedFolders);
        Assert.Equal(selection.EffectiveCustomTargets.Count, restored.EffectiveCustomTargets.Count);
        Assert.Equal("自选范围 (4)", restored.FormatButtonLabel(null));
    }

    [Fact]
    public async Task ResolverAndTagEngine_SupportAllLibraryArchivedToggleAndCustomPhysicalVirtualUnion()
    {
        var dirA = Path.Combine(_testRoot, "RootA");
        var dirASub = Path.Combine(dirA, "SubA");
        var dirB = Path.Combine(_testRoot, "RootB");
        var dirBSub = Path.Combine(dirB, "SubB");
        var dirArchived = Path.Combine(_testRoot, "ArchivedWall");
        Directory.CreateDirectory(dirASub);
        Directory.CreateDirectory(dirBSub);
        Directory.CreateDirectory(dirArchived);

        long fA, fB, fArch, vfId;
        using (var conn = _dbFactory.CreateConnection())
        {
            fA = await conn.ExecuteScalarAsync<long>("INSERT INTO Folder (Path, IsArchived) VALUES (@P, 0); SELECT last_insert_rowid();", new { P = dirA });
            fB = await conn.ExecuteScalarAsync<long>("INSERT INTO Folder (Path, IsArchived) VALUES (@P, 0); SELECT last_insert_rowid();", new { P = dirB });
            fArch = await conn.ExecuteScalarAsync<long>("INSERT INTO Folder (Path, IsArchived) VALUES (@P, 1); SELECT last_insert_rowid();", new { P = dirArchived });
            vfId = await conn.ExecuteScalarAsync<long>("INSERT INTO VirtualFolder (Name) VALUES ('精选合集'); SELECT last_insert_rowid();");
        }

        var pathA1 = Path.Combine(dirA, "a1.jpg");
        var pathASub = Path.Combine(dirASub, "asub.jpg");
        var pathB1 = Path.Combine(dirB, "b1.jpg");
        var pathBSub = Path.Combine(dirBSub, "bsub.jpg");
        var pathArch = Path.Combine(dirArchived, "arch.jpg");
        var pathUntagged = Path.Combine(dirA, "untagged.jpg");

        var idA1 = await InsertMetaAsync(pathA1, fA);
        var idASub = await InsertMetaAsync(pathASub, fA);
        var idB1 = await InsertMetaAsync(pathB1, fB);
        var idBSub = await InsertMetaAsync(pathBSub, fB);
        var idArch = await InsertMetaAsync(pathArch, fArch);
        var idUntagged = await InsertMetaAsync(pathUntagged, fA);

        await _metaRepo.SetTagsAsync(idA1, ["1girl", "blue_eyes"]);
        await _metaRepo.SetTagsAsync(idASub, ["1girl", "monochrome"]);
        await _metaRepo.SetTagsAsync(idB1, ["1girl", "blue_eyes"]);
        await _metaRepo.SetTagsAsync(idBSub, ["1girl", "red_eyes"]);
        await _metaRepo.SetTagsAsync(idArch, ["1girl", "blue_eyes"]);

        using (var conn = _dbFactory.CreateConnection())
            await conn.ExecuteAsync("INSERT INTO VirtualFolderMember (VirtualFolderId, ImageMetaId) VALUES (@V, @M)", new { V = vfId, M = idArch });

        using var engine = new TagSearchEngine(_metaRepo, new WeakReferenceMessenger());
        Assert.True(engine.SupportsIdScopeSearch);

        var queryGreenNotRed = new TagSearchQuery(
            IncludeAllTags: ["1girl"],
            IncludeAnyTags: [],
            ExcludeTags: ["monochrome"]);

        // 1. 全图库（默认排除归档目录）
        var scopeAllActive = await _scopeResolver.ResolveSelectionAsync(SearchScopeSelection.AllLibrary(includeArchived: false), null);
        await engine.SearchByTagInScopeAsync(queryGreenNotRed, scopeAllActive);
        AssertSamePaths([pathA1, pathB1, pathBSub], engine.SearchResultFiles);

        // 2. 全图库（包含归档目录 → Unrestricted 零过滤）
        var scopeAllWithArchived = await _scopeResolver.ResolveSelectionAsync(SearchScopeSelection.AllLibrary(includeArchived: true), null);
        Assert.True(scopeAllWithArchived.IsUnrestricted);
        await engine.SearchByTagInScopeAsync(queryGreenNotRed, scopeAllWithArchived);
        AssertSamePaths([pathA1, pathB1, pathBSub, pathArch], engine.SearchResultFiles);

        // 3. 自定义多选混选：dirA(仅直属) + dirBSub(递归) + 虚拟合集(含 arch.jpg)
        var customSelection = SearchScopeSelection.Custom([
            SearchScopeTarget.ForPhysical(dirA, recursive: false, "RootA"),
            SearchScopeTarget.ForPhysical(dirBSub, recursive: true, "SubB"),
            SearchScopeTarget.ForVirtual(vfId, recursive: true, "精选合集")
        ]);
        var customScope = await _scopeResolver.ResolveSelectionAsync(customSelection, BrowseLocation.ForPhysical(dirB));
        await engine.SearchByTagInScopeAsync(queryGreenNotRed, customScope);
        AssertSamePaths([pathA1, pathBSub, pathArch], engine.SearchResultFiles);

        // 4. 自定义范围内纯排除红标签（ExcludeOnly 走位图 AndNot）
        var excludeOnlyQuery = new TagSearchQuery([], [], ["blue_eyes"]);
        await engine.SearchByTagInScopeAsync(excludeOnlyQuery, customScope);
        AssertSamePaths([pathBSub, pathUntagged], engine.SearchResultFiles);

        // 5. 自定义范围内无标签查询（OnlyUntagged）
        var untaggedQuery = new TagSearchQuery([], [], [], OnlyUntagged: true);
        await engine.SearchByTagInScopeAsync(untaggedQuery, customScope);
        AssertSamePaths([pathUntagged], engine.SearchResultFiles);
    }

    private async Task<long> InsertMetaAsync(string path, long? folderId)
        => await _metaRepo.UpsertAsync(new ImageMeta
        {
            FilePath = path,
            FileHash = Guid.NewGuid().ToString("N"),
            FolderId = folderId,
            SystemRating = 0
        });

    private static void AssertSamePaths(IReadOnlyCollection<string> expected, IReadOnlyCollection<string> actual)
    {
        var exp = new HashSet<string>(expected, StringComparer.OrdinalIgnoreCase);
        var act = new HashSet<string>(actual, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(exp.Count, act.Count);
        Assert.Subset(exp, act);
    }
}
