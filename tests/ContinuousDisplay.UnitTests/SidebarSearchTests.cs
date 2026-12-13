using ImageManager.App.Catalog;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Catalog;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class SidebarSearchTests : IDisposable
{
    private readonly string _tempRoot;

    public SidebarSearchTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ImageManager_SidebarSearch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void Matcher_RanksExactPrefixSubstringAndDepth_AndAvoidsSingleTokenParentNoise()
    {
        var candidates = new[]
        {
            new PhysicalFolderSearchResult(@"E:\画师", "画师", null, 0, "画师"),
            new PhysicalFolderSearchResult(@"E:\画师\anon", "anon", null, 1, @"画师\anon"),
            new PhysicalFolderSearchResult(@"E:\画师\画师精选", "画师精选", null, 1, @"画师\画师精选"),
            new PhysicalFolderSearchResult(@"E:\其他\同人画师合集", "同人画师合集", null, 1, @"其他\同人画师合集"),
            new PhysicalFolderSearchResult(@"E:\其他\深度\画师", "画师", null, 2, @"其他\深度\画师")
        };

        var singleToken = SidebarSearchMatcher.RankPhysicalFolders(candidates, "画师");
        Assert.Equal(4, singleToken.Count);
        Assert.Equal(@"E:\画师", singleToken[0].Path);         // exact + depth 0
        Assert.Equal(@"E:\其他\深度\画师", singleToken[1].Path); // exact + depth 2
        Assert.Equal(@"E:\画师\画师精选", singleToken[2].Path); // prefix
        Assert.Equal(@"E:\其他\同人画师合集", singleToken[3].Path); // substring
        Assert.DoesNotContain(singleToken, x => x.Path == @"E:\画师\anon"); // no parent-only noise on single token

        var multiToken = SidebarSearchMatcher.RankPhysicalFolders(candidates, "画师 anon");
        Assert.Single(multiToken);
        Assert.Equal(@"E:\画师\anon", multiToken[0].Path);
    }

    [Fact]
    public async Task PhysicalFolderSearchService_FindsDeepUnexpandedSubfoldersAndHandlesLifecycle()
    {
        var libraryRoot = Path.Combine(_tempRoot, "Library");
        var deepTarget = Path.Combine(libraryRoot, "Level1", "Level2", "Level3", "HiddenArtist_Anon");
        var siblingDir = Path.Combine(libraryRoot, "Level1", "OtherDir");
        Directory.CreateDirectory(deepTarget);
        Directory.CreateDirectory(siblingDir);

        var cacheDir = Path.Combine(_tempRoot, "cache");
        using var treeCache = new FolderTreeCacheService(cacheDir);
        await treeCache.SaveChildrenAsync(libraryRoot, [new CachedFolderChild("Level1", true)]);
        await treeCache.SaveChildrenAsync(Path.Combine(libraryRoot, "Level1"), [new CachedFolderChild("OtherDir", false)]);

        using var service = new PhysicalFolderSearchService(treeCache);
        var roots = new[]
        {
            new PhysicalFolderSearchRoot(libraryRoot, "我的图库", "我的图库"),
            new PhysicalFolderSearchRoot(Path.Combine(_tempRoot, "OfflineDriveMissing"), "离线目录")
        };

        // 1. Deep unexpanded subfolder is discovered without expanding any parent node.
        var partialObserved = false;
        var deepHits = await service.SearchAsync(
            roots,
            "HiddenArtist",
            onPartialResults: _ => partialObserved = true);

        Assert.True(partialObserved);
        var hit = Assert.Single(deepHits);
        Assert.Equal(FolderContentOperations.NormalizeComparisonPath(deepTarget), FolderContentOperations.NormalizeComparisonPath(hit.Path));
        Assert.Equal("HiddenArtist_Anon", hit.DisplayName);
        Assert.Equal(4, hit.Depth);

        // 2. Root custom alias matches.
        var aliasHits = await service.SearchAsync(roots, "我的图库");
        Assert.Contains(aliasHits, h => string.Equals(h.DisplayName, "我的图库", StringComparison.Ordinal));

        // 3. Adding a new folder + invalidating picks up the new folder on next search.
        var newlyCreated = Path.Combine(libraryRoot, "Level1", "BrandNewFolder");
        Directory.CreateDirectory(newlyCreated);
        service.NotifyDirectorySynced(
            Path.Combine(libraryRoot, "Level1"),
            [Path.Combine(libraryRoot, "Level1", "Level2"), siblingDir, newlyCreated]);

        var newHits = await service.SearchAsync(roots, "BrandNew");
        Assert.Single(newHits);
        Assert.Equal("BrandNewFolder", newHits[0].DisplayName);

        // 4. Deleting a folder + invalidating removes it from results.
        Directory.Delete(newlyCreated);
        service.InvalidatePath(newlyCreated, includeDescendants: true);

        var afterDeleteHits = await service.SearchAsync(roots, "BrandNew");
        Assert.Empty(afterDeleteHits);
    }

    [Fact]
    public async Task SidebarSearchViewModel_OrchestratesPhysicalAndVirtualSearchAndDismissal()
    {
        var libraryRoot = Path.Combine(_tempRoot, "RootA");
        var targetDir = Path.Combine(libraryRoot, "Sub1", "Sub2", "TargetSub");
        Directory.CreateDirectory(targetDir);

        using var physicalService = new PhysicalFolderSearchService();
        var virtualRepo = new StubVirtualSearchRepository(
            new VirtualFolderMatch(10, "佩丽卡", [
                new VirtualFolderInfo { Id = 1, Name = "人物" },
                new VirtualFolderInfo { Id = 2, Name = "终末地" },
                new VirtualFolderInfo { Id = 10, Name = "佩丽卡" }
            ]));

        string? navigatedPhysical = null;
        long? navigatedVirtual = null;

        using var vm = new SidebarSearchViewModel(
            physicalService,
            virtualRepo,
            new ImmediateDispatcher(),
            () => [new PhysicalFolderSearchRoot(libraryRoot, "RootA")],
            path => { navigatedPhysical = path; return Task.CompletedTask; },
            id => { navigatedVirtual = id; return Task.CompletedTask; },
            folderDebounceMs: 0,
            virtualDebounceMs: 0);

        // Physical folder deep search
        vm.FolderSearchText = "TargetSub";
        await WaitUntilAsync(() => !vm.IsFolderSearching && vm.FolderSearchSuggestions.Count == 1);
        Assert.True(vm.IsFolderSearchPopupOpen);
        Assert.Equal("TargetSub", vm.FolderSearchSuggestions[0].DisplayName);

        await vm.SelectFolderSuggestionCommand.ExecuteAsync(vm.FolderSearchSuggestions[0]);
        Assert.Equal(FolderContentOperations.NormalizeComparisonPath(targetDir), FolderContentOperations.NormalizeComparisonPath(navigatedPhysical!));
        Assert.Equal(string.Empty, vm.FolderSearchText);
        Assert.False(vm.IsFolderSearchPopupOpen);

        // Virtual collection collapsible search
        vm.IsVirtualSearchVisible = true;
        vm.VirtualSearchText = "终末地";
        await WaitUntilAsync(() => vm.VirtualSearchSuggestions.Count == 1);
        Assert.True(vm.IsVirtualSearchPopupOpen);
        Assert.Equal("人物 / 终末地 / 佩丽卡", vm.VirtualSearchSuggestions[0].FullPath);

        // First Escape dismisses popup; second collapses search bar
        vm.DismissVirtualSearch();
        Assert.False(vm.IsVirtualSearchPopupOpen);
        Assert.True(vm.IsVirtualSearchVisible);
        vm.DismissVirtualSearch();
        Assert.False(vm.IsVirtualSearchVisible);
        Assert.Equal(string.Empty, vm.VirtualSearchText);

        // Selecting virtual suggestion navigates and clears state
        vm.IsVirtualSearchVisible = true;
        vm.VirtualSearchText = "佩丽卡";
        await WaitUntilAsync(() => vm.VirtualSearchSuggestions.Count == 1);
        await vm.SelectVirtualSuggestionCommand.ExecuteAsync(vm.VirtualSearchSuggestions[0]);
        Assert.Equal(10, navigatedVirtual);
        Assert.Equal(string.Empty, vm.VirtualSearchText);
        Assert.False(vm.IsVirtualSearchPopupOpen);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition was not satisfied within timeout.");
            await Task.Delay(15);
        }
    }

    private sealed class ImmediateDispatcher : IDispatcher
    {
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task InvokeAsync(Func<Task> callback) => callback();
        public Task<T> InvokeAsync<T>(Func<T> callback) => Task.FromResult(callback());
        public Task<T> InvokeAsync<T>(Func<Task<T>> callback) => callback();
    }

    private sealed class StubVirtualSearchRepository(params VirtualFolderMatch[] matches) : IVirtualFolderRepository
    {
        public Task<IReadOnlyList<VirtualFolderMatch>> SearchByKeywordAsync(
            string keyword, int maxResults = 50, CancellationToken cancellationToken = default)
        {
            var result = matches
                .Where(m => m.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                            m.FullPath.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .Take(maxResults)
                .ToArray();
            return Task.FromResult<IReadOnlyList<VirtualFolderMatch>>(result);
        }

        public Task<IReadOnlyList<VirtualFolderInfo>> GetChildrenAsync(long? parentId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VirtualFolderInfo>>([]);
        public Task<VirtualFolderInfo?> GetByIdAsync(long folderId, CancellationToken cancellationToken = default) =>
            Task.FromResult<VirtualFolderInfo?>(null);
        public Task<IReadOnlyList<VirtualFolderInfo>> GetAncestorsAsync(long folderId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VirtualFolderInfo>>([]);
        public Task<IReadOnlyList<VirtualFolderMatch>> FindByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VirtualFolderMatch>>([]);
        public Task<VirtualFolderInfo> CreateAsync(long? parentId, string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task RenameAsync(long folderId, string name, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task SetLastPageIndexAsync(long folderId, int pageIndex, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<VirtualMediaEntry>> GetMembersAsync(long folderId, bool recursive, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VirtualMediaEntry>>([]);
        public Task<IReadOnlyList<VirtualFolderMembership>> GetMembershipsAsync(long rootFolderId, bool recursive, IReadOnlyCollection<long> mediaIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VirtualFolderMembership>>([]);
        public Task<VirtualFolderAddResult> AddMembersAsync(long folderId, IReadOnlyCollection<MediaReference> media, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<int> RemoveMembersAsync(long rootFolderId, bool recursive, IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<VirtualFolderDeletePlan> PreviewDeleteAsync(long folderId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task DeleteSubtreeAsync(long folderId, string expectedSnapshotToken, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
