using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class VirtualBrowseScopeTests
{
    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(true, 0, 1)]
    [InlineData(false, 1, 2)]
    [InlineData(true, 1, 2)]
    public async Task PhysicalSearchDependsOnSearchScopeRegardlessOfBrowseDepthAndFilter(
        bool showAll, int searchDepth, int expectedCount)
    {
        using var context = new MainWindowTestContext();
        var root = context.CreateTempFolderWithImages(1);
        var directPath = Path.Combine(root, "img_0.png");
        var child = Directory.CreateDirectory(Path.Combine(root, "child"));
        var nestedPath = Path.Combine(child.FullName, "nested.png");
        File.Copy(directPath, nestedPath);

        var view = context.ViewModel;
        view.ShowAllSubfolders = showAll;
        view.SearchScope = searchDepth;
        await view.LoadFolderAsync(root);
        await view.ApplyDisplayFilterAsync(new(TypeId: "video"));
        Assert.True(view.HasDisplayFilter);
        Assert.Empty(view.ActiveFileList);

        string[]? candidates = null;
        context.SimilarService.OnSearchByImage = (_, scope, _, _, _) =>
        {
            candidates = scope.ToArray();
            return Task.FromResult(new List<SimilaritySearchResult>());
        };
        await view.SearchWholeImageAsync(directPath, SimilaritySearchMode.Semantic);

        Assert.NotNull(candidates);
        Assert.Equal(expectedCount, candidates.Length);
        Assert.Contains(directPath, candidates);
        Assert.Equal(searchDepth != 0, candidates.Contains(nestedPath));
    }

    [Fact]
    public async Task VirtualSearchRetainsCapturedScopeAndSkipsMissingMembers()
    {
        using var context = new MainWindowTestContext();
        var folder = context.CreateTempFolderWithImages(2);
        var direct = Path.Combine(folder, "img_0.png");
        var nested = Path.Combine(folder, "img_1.png");
        var missing = Path.Combine(folder, "missing.png");
        var repo = new VirtualBrowseRepository
        {
            Direct = [Member(1, direct, 10), Member(3, missing, 10)],
            Recursive = [Member(1, direct, 10, 11), Member(2, nested, 11), Member(3, missing, 10)]
        };
        using var pages = new PageManager(context.CacheService, context.FolderRepo, context.MetaRepo, context.Dispatcher);
        var region = new ScopeRecordingRegionService(direct);
        var view = MakeViewModel(context, pages, repo, region);
        try
        {
            await view.NavigateToLocationAsync(BrowseLocation.ForVirtual(10));
            Assert.Equal(string.Empty, view.CurrentFolder);
            Assert.Equal(new[] { direct, missing }, view.ActiveFileList);
            Assert.Equal(3, view.GetMediaId(missing));

            view.SearchScope = 1;
            context.SimilarService.OnSearchByImage = (_, candidates, _, _, _) =>
            {
                Assert.Equal(new[] { direct, nested }, candidates.Order());
                return Task.FromResult(new List<SimilaritySearchResult> { new(nested, .9f) });
            };
            await view.SearchWholeImageAsync(direct, SimilaritySearchMode.Semantic);
            view.SearchScope = 0;
            Assert.True(view.TryCaptureVirtualMembershipScope(out var folderId, out var recursive));
            Assert.Equal(10, folderId);
            Assert.True(recursive);
            Assert.Equal(nested, Assert.Single(view.ActiveFileList));

            view.BeginRegionSearchSession(0);
            await view.QueueRegionSearchAsync(direct, null, RegionSearchMode.FindOriginal, immediate: true);
            Assert.Equal(direct, Assert.Single(region.Candidates));
            Assert.Equal(direct, Assert.Single(view.ActiveFileList));
            await view.ExitRegionSearchSessionAsync();
            Assert.Equal(nested, Assert.Single(view.ActiveFileList));
            Assert.True(view.TryCaptureVirtualMembershipScope(out _, out var restoredRecursive));
            Assert.True(restoredRecursive);
        }
        finally { view.ShutdownBackgroundWork(); }
    }

    [Fact]
    public async Task DelayedTagReadCannotPublishAcrossLocations()
    {
        using var context = new MainWindowTestContext();
        var original = context.CreateTempFolderWithImages(1);
        var next = context.CreateTempFolderWithImages(1);
        var originalPath = Path.Combine(original, "img_0.png");
        var nextPath = Path.Combine(next, "img_0.png");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.MetaProxy.CustomHandler = (method, _) =>
        {
            if (method.Name != "GetFilePathsByTagAsync") return null;
            started.TrySetResult();
            return release.Task;
        };
        var view = context.ViewModel;
        await view.LoadFolderAsync(original);
        view.TagSearchText = "test tag";
        var pending = view.SearchByTagCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await view.LoadFolderAsync(next);
        release.SetResult([originalPath, nextPath]);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(view.IsShowingSearchResult);
        Assert.False(view.HasSearchResults);
        Assert.Equal(nextPath, Assert.Single(view.ActiveFileList));
    }

    [Fact]
    public async Task DelayedVirtualLoadCannotReplaceNewPhysicalLocation()
    {
        using var context = new MainWindowTestContext();
        var physical = context.CreateTempFolderWithImages(1);
        var nested = context.CreateTempFolderWithImages(1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<VirtualMediaEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var repo = new VirtualBrowseRepository
        {
            Read = _ =>
            {
                started.TrySetResult();
                return release.Task;
            }
        };
        using var pages = new PageManager(context.CacheService, context.FolderRepo, context.MetaRepo, context.Dispatcher);
        var view = MakeViewModel(context, pages, repo);
        try
        {
            var first = view.NavigateToLocationAsync(BrowseLocation.ForVirtual(10));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await view.LoadFolderAsync(physical);
            release.SetResult([Member(1, Path.Combine(nested, "img_0.png"), 10)]);
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BrowseLocation.ForPhysical(physical), view.CurrentLocation);
            Assert.Equal(Path.Combine(physical, "img_0.png"), Assert.Single(view.ActiveFileList));
            Assert.False(view.TryCaptureVirtualMembershipScope(out _, out _));
        }
        finally { view.ShutdownBackgroundWork(); }
    }

    [Fact]
    public async Task RefreshKeepsRatingDecisionAndOrderAcrossAnAdditionAndRelink()
    {
        using var context = new MainWindowTestContext();
        var folder = context.CreateTempFolderWithImages(3);
        var first = Path.Combine(folder, "img_0.png");
        var survivor = Path.Combine(folder, "img_1.png");
        var added = Path.Combine(folder, "img_2.png");
        var relinked = Path.Combine(folder, "moved.png");
        Dictionary<string, int?> ratings = new(StringComparer.OrdinalIgnoreCase)
        {
            [first] = 5, [survivor] = 4, [added] = 5, [relinked] = 2
        };
        context.MetaProxy.CustomHandler = (method, args) => method.Name switch
        {
            "GetPersonalRatingsByPathsAsync" => Task.FromResult(((IEnumerable<string>)args![0]!)
                .ToDictionary(path => path, path => ratings.GetValueOrDefault(path), StringComparer.OrdinalIgnoreCase)),
            "GetSortMetadataByPathsAsync" => Task.FromResult<IReadOnlyList<ImageSortMetadata>>(((IEnumerable<string>)args![0]!)
                .Select(path => new ImageSortMetadata(path, 512, 1, 100, 100, ratings.GetValueOrDefault(path))).ToArray()),
            _ => null
        };
        var repo = new VirtualBrowseRepository { Direct = [Member(1, first, 10), Member(2, survivor, 10)] };
        // This test exercises scope/rating state, not decoding. Match the window's
        // viewport-owned loading so an unrelated thumbnail read cannot lock File.Move.
        using var pages = new PageManager(context.CacheService, context.FolderRepo, context.MetaRepo, context.Dispatcher)
            { UseViewportLoading = true };
        var view = MakeViewModel(context, pages, repo);
        view.AppSettings.DetailsPaneOpen = false;
        view.DetailsPane.IsOpen = false;
        try
        {
            await view.NavigateToLocationAsync(BrowseLocation.ForVirtual(10));
            await view.SortImagesAsync(ImageSortOrder.PersonalRatingDesc);
            await view.ApplyDisplayFilterAsync(new(PersonalRatingGreaterThan: 3));
            Assert.Equal(new[] { first, survivor }, view.ActiveFileList);
            view.ReplaceSelectedFiles([first]);
            ratings[first] = 2;
            File.Move(first, relinked);
            repo.Direct = [Member(1, relinked, 10), Member(2, survivor, 10), Member(3, added, 10)];

            await view.RefreshVirtualLocationAsync();
            Assert.Equal(new[] { added, relinked, survivor }, view.ActiveFileList);
            Assert.Equal(relinked, Assert.Single(view.SelectedFilePaths));
            await view.SortImagesAsync(ImageSortOrder.PersonalRatingAsc);
            Assert.Equal(new[] { relinked, survivor, added }, view.ActiveFileList);
            await view.ApplyDisplayFilterAsync(new(PersonalRatingGreaterThan: 3));
            Assert.Equal(new[] { survivor, added }, view.ActiveFileList);
        }
        finally { view.ShutdownBackgroundWork(); }
    }

    [Fact]
    public void RegroupingMovesChangedMembershipAndKeepsSurvivorOrder()
    {
        var source = BrowseLocation.ForVirtual(10);
        var previous = new MediaScopeSnapshot(source, true, 1,
        [
            new(1, "a.png", [10, 11], 10, 0), new(2, "b.png", [10], 10, 0),
            new(3, "c.png", [10], 10, 0), new(4, "d.png", [11], 11, 1)
        ]);
        var next = new MediaScopeSnapshot(source, true, 2,
        [
            new(1, "renamed.png", [11], 11, 1), new(2, "b.png", [10], 10, 0),
            new(3, "c.png", [10], 10, 0), new(4, "d.png", [11], 11, 1)
        ]);
        var order = next.PreserveRelativeOrder(previous,
            ["a.png", "c.png", "b.png", "d.png"],
            ["b.png", "c.png", "d.png", "renamed.png"], grouped: true);
        Assert.Equal(new[] { "c.png", "b.png", "d.png", "renamed.png" }, order);
    }

    private static VirtualMediaEntry Member(long id, string path, params long[] folderIds) =>
        new(new ImageMeta { Id = id, FilePath = path }, folderIds, checked((int)(folderIds[0] - 10)));

    private static MainWindowViewModel MakeViewModel(
        MainWindowTestContext context, PageManager pages, IVirtualFolderRepository repository,
        IRegionSearchService? region = null) =>
        new(
            context.SettingsRepo,
            context.MetaRepo,
            context.CacheService,
            pages,
            context.Messenger,
            context.Dispatcher,
            new ImageManager.App.Search.SearchWorkspaceViewModel(
                new ImageManager.Infrastructure.Services.TagSearchEngine(context.MetaRepo, context.Messenger, 10),
                context.Messenger,
                context.Dispatcher,
                context.SimilarService,
                region),
            new ImageManager.App.Catalog.FolderSidebarViewModel(
                context.FolderRepo,
                context.MetaRepo,
                context.CacheService,
                context.Dispatcher,
                virtualFolderRepository: repository),
            new ImageManager.App.AutoTag.BackgroundTaskCenterViewModel(
                context.DuplicateService,
                context.Messenger,
                context.Dispatcher),
            tagRepo: context.TagRepo,
            aiWorkspace: new ImageManager.App.Recognition.AiWorkspaceDialogFactory(
                context.ArtistStore,
                context.CharacterStore,
                context.CacheService,
                characterTagSuppressionRepo: context.SuppressionRepo,
                chineseLib: context.ChineseLib));

    private sealed class ScopeRecordingRegionService(string result) : IRegionSearchService
    {
        public IReadOnlyCollection<string> Candidates { get; private set; } = [];
        public Task<RegionSearchResponse> SearchAsync(string path, ImageRegion? region,
            IReadOnlyCollection<string> candidates, RegionSearchMode mode, int limit, CancellationToken ct = default)
        {
            Candidates = candidates;
            return Task.FromResult(new RegionSearchResponse([new(result, .9f)], candidates.Count, candidates.Count));
        }
    }

    private sealed class VirtualBrowseRepository : IVirtualFolderRepository
    {
        private static readonly VirtualFolderInfo Folder = new() { Id = 10, Name = "收藏" };
        public IReadOnlyList<VirtualMediaEntry> Direct { get; set; } = [];
        public IReadOnlyList<VirtualMediaEntry>? Recursive { get; init; }
        public Func<bool, Task<IReadOnlyList<VirtualMediaEntry>>>? Read { get; init; }

        public Task<IReadOnlyList<VirtualMediaEntry>> GetMembersAsync(long folderId, bool recursive, CancellationToken cancellationToken) =>
            Read?.Invoke(recursive) ?? Task.FromResult(recursive ? Recursive ?? Direct : Direct);
        public Task<IReadOnlyList<VirtualFolderInfo>> GetChildrenAsync(long? parentId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VirtualFolderInfo>>(parentId is null ? [Folder] : []);
        public Task<IReadOnlyList<VirtualFolderInfo>> GetAncestorsAsync(long folderId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VirtualFolderInfo>>([Folder]);
        public Task<VirtualFolderInfo?> GetByIdAsync(long folderId, CancellationToken cancellationToken) =>
            Task.FromResult<VirtualFolderInfo?>(folderId == Folder.Id ? Folder : null);
        public Task SetLastPageIndexAsync(long folderId, int pageIndex, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<VirtualFolderMatch>> FindByPrefixAsync(string prefix, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<VirtualFolderInfo> CreateAsync(long? parentId, string name, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task RenameAsync(long folderId, string name, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<VirtualFolderMembership>> GetMembershipsAsync(long rootFolderId, bool recursive,
            IReadOnlyCollection<long> mediaIds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VirtualFolderAddResult> AddMembersAsync(long folderId, IReadOnlyCollection<MediaReference> media,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> RemoveMembersAsync(long rootFolderId, bool recursive,
            IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<VirtualFolderDeletePlan> PreviewDeleteAsync(long folderId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteSubtreeAsync(long folderId, string expectedSnapshotToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
