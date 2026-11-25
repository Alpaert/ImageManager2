using System.Collections.Concurrent;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Models;
using ImageManager.App.Recognition;
using ImageManager.App.Search;
using ImageManager.App.ViewModels;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class VirtualNavigationPublicationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly BrowseLocation OriginalLocation = BrowseLocation.ForVirtual(10);
    private static readonly BrowseLocation TargetLocation = BrowseLocation.ForVirtual(20);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingWorkspaceQueryKeepsTheVisibleWorkspace(bool reopenSameLocation)
    {
        using var fixture = new NavigationFixture();
        await fixture.OpenOriginalAsync();
        var view = fixture.View;
        ImageViewItem? visibleItem = null;
        byte[]? originalThumbnail = null;
        if (reopenSameLocation)
        {
            Assert.True(await view.TrySetDisplayModeAsync(ImageDisplayMode.Continuous));
            Assert.True(await view.PrepareContinuousDisplayGeometryAsync(800));
            var source = Assert.IsType<ImageManager.App.Services.ContinuousImageItemSource>(view.ContinuousImageItemSource);
            visibleItem = Assert.IsType<ImageViewItem>(source[0]);
            originalThumbnail = File.ReadAllBytes(visibleItem.FilePath);
            visibleItem.ThumbnailData = originalThumbnail;
            visibleItem.IsLoaded = true;
            var viewport = new ImageDisplayRange(0, source.Count);
            view.UpdateContinuousDisplayViewport(viewport, viewport);
        }
        var originalSource = view.ContinuousImageItemSource;
        var originalGeometry = view.ContinuousDisplayGeometrySnapshot;
        var originalFiles = view.ActiveFileList.ToArray();
        var originalCards = view.FolderItems.Select(card => card.VirtualFolderId).ToArray();
        Assert.Equal(4, originalFiles.Length);
        Assert.Equal(11L, Assert.Single(originalCards));

        var destination = reopenSameLocation ? OriginalLocation : TargetLocation;
        var ancestors = fixture.Repository.PauseAncestors(destination.VirtualFolderId!.Value);
        var pending = view.NavigateToLocationAsync(destination);
        try
        {
            await ancestors.Entered.Task.WaitAsync(Timeout);
            Assert.Multiple(
                () => Assert.Equal(OriginalLocation, view.CurrentLocation),
                () => Assert.Equal("原目录", view.WorkspaceTitle),
                () => Assert.Equal(originalCards, view.FolderItems.Select(card => card.VirtualFolderId)),
                () => Assert.Equal(originalFiles, view.ActiveFileList),
                () => Assert.Same(originalSource, view.ContinuousImageItemSource),
                () => Assert.Same(originalGeometry, view.ContinuousDisplayGeometrySnapshot),
                () => Assert.Same(originalThumbnail, visibleItem?.ThumbnailData),
                () => Assert.Equal(reopenSameLocation, visibleItem?.IsLoaded ?? false),
                () => Assert.Equal("1 个合集 · 4 个文件", view.WorkspaceCountText));
        }
        finally
        {
            ancestors.Release.TrySetResult();
            await pending.WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task NewWorkspaceAndCountsArePublishedBeforeItsMediaArrives()
    {
        using var fixture = new NavigationFixture();
        await fixture.OpenOriginalAsync();
        var view = fixture.View;
        var visibleCounts = new ConcurrentQueue<string>();
        view.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.WorkspaceCountText))
                visibleCounts.Enqueue(view.WorkspaceCountText);
        };

        var media = fixture.Repository.PauseMembers(TargetLocation.VirtualFolderId!.Value);
        var pending = view.NavigateToLocationAsync(TargetLocation);
        try
        {
            await media.Entered.Task.WaitAsync(Timeout);
            Assert.Multiple(
                () => Assert.Equal(TargetLocation, view.CurrentLocation),
                () => Assert.Equal("目标目录", view.WorkspaceTitle),
                () => Assert.Equal("收藏", Assert.Single(view.WorkspaceAncestorBreadcrumbs).DisplayName),
                () => Assert.Equal(new[] { "子目录一", "子目录二" }, view.FolderItems.Select(card => card.DisplayName)),
                () => Assert.Empty(view.ActiveFileList),
                () => Assert.Equal("2 个合集 · 0 个文件", visibleCounts.LastOrDefault()));
        }
        finally
        {
            media.Release.TrySetResult();
            await pending.WaitAsync(Timeout);
        }

        Assert.Single(view.ActiveFileList);
        Assert.Equal("2 个合集 · 1 个文件", visibleCounts.LastOrDefault());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersededWorkspaceQueryCannotPublishAfterLaterNavigation(bool toPhysicalFolder)
    {
        using var fixture = new NavigationFixture();
        await fixture.OpenOriginalAsync();
        var view = fixture.View;
        var ancestors = fixture.Repository.PauseAncestors(TargetLocation.VirtualFolderId!.Value);
        var pending = view.NavigateToLocationAsync(TargetLocation);
        var next = toPhysicalFolder
            ? BrowseLocation.ForPhysical(fixture.Context.CreateTempFolderWithImages(2))
            : BrowseLocation.ForVirtual(30);
        try
        {
            await ancestors.Entered.Task.WaitAsync(Timeout);
            await view.NavigateToLocationAsync(next).WaitAsync(Timeout);
            Assert.Equal(next, view.CurrentLocation);
        }
        finally
        {
            ancestors.Release.TrySetResult();
            await pending.WaitAsync(Timeout);
        }

        Assert.Equal(next, view.CurrentLocation);
        Assert.Equal(toPhysicalFolder ? Path.GetFileName(next.PhysicalPath) : "后进入的目录", view.WorkspaceTitle);
        Assert.Equal(toPhysicalFolder ? 2 : 0, view.ActiveFileList.Count);
    }

    [Fact]
    public async Task SearchStartedInVisibleWorkspaceCannotReplaceTheNewWorkspace()
    {
        using var fixture = new NavigationFixture();
        await fixture.OpenOriginalAsync();
        var view = fixture.View;
        var originalFiles = view.ActiveFileList.Order().ToArray();
        var searchEntered = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSearch = new TaskCompletionSource<List<SimilaritySearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Context.SimilarService.OnSearchByImage = (_, candidates, _, _, _) =>
        {
            searchEntered.TrySetResult(candidates.Order().ToArray());
            return releaseSearch.Task;
        };

        var ancestors = fixture.Repository.PauseAncestors(TargetLocation.VirtualFolderId!.Value);
        var navigation = view.NavigateToLocationAsync(TargetLocation);
        Task? search = null;
        string targetFile;
        try
        {
            await ancestors.Entered.Task.WaitAsync(Timeout);
            search = view.SearchWholeImageAsync(originalFiles[0], SimilaritySearchMode.Semantic);
            Assert.Equal(originalFiles, await searchEntered.Task.WaitAsync(Timeout));

            ancestors.Release.TrySetResult();
            await navigation.WaitAsync(Timeout);
            Assert.Equal(TargetLocation, view.CurrentLocation);
            targetFile = Assert.Single(view.ActiveFileList);
            Assert.NotEqual(targetFile, originalFiles[1]);
        }
        finally
        {
            ancestors.Release.TrySetResult();
            releaseSearch.TrySetResult([new(originalFiles[1], .9f)]);
            await navigation.WaitAsync(Timeout);
            if (search is not null) await search.WaitAsync(Timeout);
        }

        Assert.Multiple(
            () => Assert.Equal(TargetLocation, view.CurrentLocation),
            () => Assert.False(view.IsShowingSearchResult),
            () => Assert.Equal(targetFile, Assert.Single(view.ActiveFileList)),
            () => Assert.Equal(new[] { "子目录一", "子目录二" }, view.FolderItems.Select(card => card.DisplayName)));
    }

    [Fact]
    public async Task CancelingPendingNavigationNotifiesSidebarOfTheVisibleLocation()
    {
        using var fixture = new NavigationFixture();
        await fixture.OpenOriginalAsync();
        var view = fixture.View;
        var locationChanges = new ConcurrentQueue<BrowseLocation?>();
        view.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.CurrentLocation))
                locationChanges.Enqueue(view.CurrentLocation);
        };

        using var cancellation = new CancellationTokenSource();
        var ancestors = fixture.Repository.PauseAncestors(TargetLocation.VirtualFolderId!.Value);
        var navigation = view.NavigateToLocationAsync(TargetLocation, cancellation.Token);
        try
        {
            await ancestors.Entered.Task.WaitAsync(Timeout);
        }
        finally
        {
            cancellation.Cancel();
            ancestors.Release.TrySetResult();
            await navigation.WaitAsync(Timeout);
        }

        Assert.Equal(OriginalLocation, view.CurrentLocation);
        Assert.Equal(OriginalLocation, Assert.Single(locationChanges));
        Assert.Equal(4, view.ActiveFileList.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsuccessfulPreparationDoesNotInterruptVisibleWorkspaceMedia(bool cancelPreparation)
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        var originalMedia = fixture.Repository.PauseMembers(OriginalLocation.VirtualFolderId!.Value);
        var originalNavigation = view.NavigateToLocationAsync(OriginalLocation);
        try
        {
            await originalMedia.Entered.Task.WaitAsync(Timeout);
            Assert.Equal(OriginalLocation, view.CurrentLocation);
            Assert.Equal("原目录", view.WorkspaceTitle);
            Assert.Empty(view.ActiveFileList);

            using var cancellation = new CancellationTokenSource();
            var targetAncestors = fixture.Repository.PauseAncestors(TargetLocation.VirtualFolderId!.Value);
            var targetNavigation = view.NavigateToLocationAsync(TargetLocation, cancellation.Token);
            try
            {
                await targetAncestors.Entered.Task.WaitAsync(Timeout);
                if (cancelPreparation)
                    cancellation.Cancel();
                else
                    targetAncestors.Release.TrySetException(new IOException("Workspace query failed"));
            }
            finally
            {
                targetAncestors.Release.TrySetResult();
                await targetNavigation.WaitAsync(Timeout);
            }
        }
        finally
        {
            originalMedia.Release.TrySetResult();
            await originalNavigation.WaitAsync(Timeout);
        }

        Assert.Equal(OriginalLocation, view.CurrentLocation);
        Assert.Equal("原目录", view.WorkspaceTitle);
        Assert.Equal(4, view.ActiveFileList.Count);
        Assert.Equal("1 个合集 · 4 个文件", view.WorkspaceCountText);
    }

    [Fact]
    public async Task DeletionFallbackCannotOverrideANewerNavigationPreparation()
    {
        using var fixture = new NavigationFixture();
        await fixture.OpenOriginalAsync();
        var view = fixture.View;
        var lookup = fixture.Repository.PauseLookup(100);
        var fallback = view.NavigateAfterVirtualFolderDeletionAsync([100]);
        Task? navigation = null;
        var ancestors = fixture.Repository.PauseAncestors(TargetLocation.VirtualFolderId!.Value);
        try
        {
            await lookup.Entered.Task.WaitAsync(Timeout);
            navigation = view.NavigateToLocationAsync(TargetLocation);
            await ancestors.Entered.Task.WaitAsync(Timeout);
            lookup.Release.TrySetResult();
            await fallback.WaitAsync(Timeout);
            Assert.Equal(OriginalLocation, view.CurrentLocation);
        }
        finally
        {
            lookup.Release.TrySetResult();
            ancestors.Release.TrySetResult();
            await fallback.WaitAsync(Timeout);
            if (navigation is not null) await navigation.WaitAsync(Timeout);
        }
        Assert.Equal(TargetLocation, view.CurrentLocation);
        Assert.Single(view.ActiveFileList);
    }

    [Fact]
    public async Task RefreshOfVisibleLocationRestoresSidebarAfterSupersedingPendingTarget()
    {
        using var fixture = new NavigationFixture();
        await fixture.OpenOriginalAsync();
        var view = fixture.View;
        var ancestors = fixture.Repository.PauseAncestors(TargetLocation.VirtualFolderId!.Value);
        var pending = view.NavigateToLocationAsync(TargetLocation);
        var locationChanges = new ConcurrentQueue<BrowseLocation?>();
        view.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.CurrentLocation))
                locationChanges.Enqueue(view.CurrentLocation);
        };
        try
        {
            await ancestors.Entered.Task.WaitAsync(Timeout);
            await view.RefreshVirtualLocationAsync(preserveState: false).WaitAsync(Timeout);
            Assert.Equal(OriginalLocation, Assert.Single(locationChanges));
        }
        finally
        {
            ancestors.Release.TrySetResult();
            await pending.WaitAsync(Timeout);
        }
        Assert.Equal(OriginalLocation, view.CurrentLocation);
        Assert.Equal(4, view.ActiveFileList.Count);
    }

    private sealed class NavigationFixture : IDisposable
    {
        public MainWindowTestContext Context { get; } = new();
        public NavigationRepository Repository { get; }
        public MainWindowViewModel View { get; }

        public NavigationFixture()
        {
            var files = Directory.GetFiles(Context.CreateTempFolderWithImages(4)).Order().ToArray();
            Repository = new NavigationRepository(files);
            View = new MainWindowViewModel(
                Context.SettingsRepo,
                Context.MetaRepo,
                Context.CacheService,
                Context.PageManager,
                Context.Messenger,
                Context.Dispatcher,
                new SearchWorkspaceViewModel(
                    Context.TagSearchEngine,
                    Context.Messenger,
                    Context.Dispatcher,
                    Context.SimilarService),
                new FolderSidebarViewModel(
                    Context.FolderRepo,
                    Context.MetaRepo,
                    Context.CacheService,
                    Context.Dispatcher,
                    virtualFolderRepository: Repository),
                new BackgroundTaskCenterViewModel(Context.DuplicateService, Context.Messenger, Context.Dispatcher),
                tagRepo: Context.TagRepo,
                aiWorkspace: new AiWorkspaceDialogFactory(
                    Context.ArtistStore,
                    Context.CharacterStore,
                    Context.CacheService,
                    characterTagSuppressionRepo: Context.SuppressionRepo,
                    chineseLib: Context.ChineseLib));
            View.AppSettings.DetailsPaneOpen = false;
            View.DetailsPane.IsOpen = false;
        }

        public async Task OpenOriginalAsync()
        {
            await View.NavigateToLocationAsync(OriginalLocation).WaitAsync(Timeout);
            await View.RefreshFolderItemsAsync().WaitAsync(Timeout);
        }

        public void Dispose()
        {
            View.ShutdownBackgroundWork();
            Context.Dispose();
        }
    }

    private sealed class QueryPause(long folderId)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WaitIfMatchingAsync(long requestedId)
        {
            if (requestedId != folderId) return;
            Entered.TrySetResult();
            // Simulate a query which returns even after its navigation was superseded.
            await Release.Task;
        }
    }

    private sealed class NavigationRepository(string[] files) : IVirtualFolderRepository
    {
        private static readonly VirtualFolderInfo Root = new() { Id = 100, Name = "收藏", HasChildren = true };
        private static readonly VirtualFolderInfo[] Folders =
        [
            Root,
            new() { Id = 10, ParentId = Root.Id, Name = "原目录", HasChildren = true },
            new() { Id = 11, ParentId = 10, Name = "原子目录" },
            new() { Id = 20, ParentId = Root.Id, Name = "目标目录", HasChildren = true },
            new() { Id = 21, ParentId = 20, Name = "子目录一" },
            new() { Id = 22, ParentId = 20, Name = "子目录二" },
            new() { Id = 30, ParentId = Root.Id, Name = "后进入的目录" }
        ];

        private QueryPause? _ancestorsPause;
        private QueryPause? _membersPause;
        private QueryPause? _lookupPause;

        public QueryPause PauseAncestors(long folderId) => _ancestorsPause = new QueryPause(folderId);
        public QueryPause PauseMembers(long folderId) => _membersPause = new QueryPause(folderId);
        public QueryPause PauseLookup(long folderId) => _lookupPause = new QueryPause(folderId);

        public async Task<IReadOnlyList<VirtualFolderInfo>> GetAncestorsAsync(long folderId, CancellationToken cancellationToken)
        {
            if (_ancestorsPause is { } pause) await pause.WaitIfMatchingAsync(folderId);
            return [Root, Folders.Single(folder => folder.Id == folderId)];
        }

        public Task<IReadOnlyList<VirtualFolderInfo>> GetChildrenAsync(long? parentId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VirtualFolderInfo>>(Folders.Where(folder => folder.ParentId == parentId).ToArray());

        public async Task<IReadOnlyList<VirtualMediaEntry>> GetMembersAsync(long folderId, bool recursive,
            CancellationToken cancellationToken)
        {
            if (!recursive && _membersPause is { } pause) await pause.WaitIfMatchingAsync(folderId);
            var count = folderId switch { 10 => files.Length, 20 => 1, _ => 0 };
            return files.Take(count).Select((path, index) =>
                new VirtualMediaEntry(new ImageMeta { Id = index + 1, FilePath = path }, [folderId])).ToArray();
        }

        public async Task<VirtualFolderInfo?> GetByIdAsync(long folderId, CancellationToken cancellationToken)
        {
            if (_lookupPause is { } pause) await pause.WaitIfMatchingAsync(folderId);
            return Folders.SingleOrDefault(folder => folder.Id == folderId);
        }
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
            IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VirtualFolderDeletePlan> PreviewDeleteAsync(long folderId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteSubtreeAsync(long folderId, string expectedSnapshotToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
