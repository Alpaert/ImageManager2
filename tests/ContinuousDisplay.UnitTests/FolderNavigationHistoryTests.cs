using System.Reflection;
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
public sealed class FolderNavigationHistoryTests
{
    private static readonly BrowseLocation Root = BrowseLocation.ForVirtual(1);
    private static readonly BrowseLocation Child = BrowseLocation.ForVirtual(2);
    private static readonly BrowseLocation AnotherRoot = BrowseLocation.ForVirtual(3);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task HistoryCrossesLocationKindsAndSurvivesRefreshes()
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        var physical = BrowseLocation.ForPhysical(fixture.Context.CreateTempFolderWithImages(0));
        await view.NavigateToLocationAsync(physical);
        await view.NavigateToLocationAsync(Child);
        await view.RefreshVirtualLocationAsync();
        await view.NavigateToLocationAsync(AnotherRoot);
        await view.NavigateBackAsync();
        Assert.Equal(Child, view.CurrentLocation);
        await view.NavigateBackAsync();
        Assert.Equal(physical, view.CurrentLocation);
        await view.NavigateBackAsync();
        Assert.Equal(physical, view.CurrentLocation);
    }

    [Fact]
    public async Task ParentNavigationAddsTheChildToHistoryAndStopsAtRoots()
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        await view.NavigateToLocationAsync(Child);
        await view.NavigateToParentAsync();
        Assert.Equal(Root, view.CurrentLocation);
        await view.NavigateToParentAsync();
        Assert.Equal(Root, view.CurrentLocation);
        await view.NavigateBackAsync();
        Assert.Equal(Child, view.CurrentLocation);

        var physical = fixture.Context.CreateTempFolderWithImages(0);
        var localChild = Directory.CreateDirectory(Path.Combine(physical, "Child")).FullName;
        await fixture.Context.FolderRepo.AddAsync(physical);
        await view.RefreshFolderTreeAsync();
        var existingTreeRoot = Assert.Single(view.FolderTree);
        await view.NavigateToLocationAsync(BrowseLocation.ForPhysical(localChild));
        await view.NavigateToParentAsync();
        Assert.Equal(BrowseLocation.ForPhysical(physical), view.CurrentLocation);
        Assert.Same(existingTreeRoot, Assert.Single(view.FolderTree));
        await view.NavigateToParentAsync();
        Assert.Equal(BrowseLocation.ForPhysical(physical), view.CurrentLocation);
        await view.NavigateBackAsync();
        Assert.Equal(BrowseLocation.ForPhysical(localChild), view.CurrentLocation);
    }

    [Fact]
    public async Task DefinitivelyMissingTargetsAreSkipped()
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        var folder = fixture.Context.CreateTempFolderWithImages(0);
        var removed = Directory.CreateDirectory(Path.Combine(folder, "Removed")).FullName;
        await view.NavigateToLocationAsync(Root);
        await view.NavigateToLocationAsync(BrowseLocation.ForPhysical(removed));
        await view.NavigateToLocationAsync(Child);
        await view.NavigateToLocationAsync(AnotherRoot);
        Directory.Delete(removed);
        fixture.Repository.OnReadAncestors = id => id == Child.VirtualFolderId ? Task.FromResult<IReadOnlyList<VirtualFolderInfo>>([]) :
            RepositoryProxy.ReadAncestors(id);

        await view.NavigateBackAsync();

        Assert.Equal(Root, view.CurrentLocation);
    }

    [Fact]
    public async Task TemporaryLookupFailurePreservesHistoryForRetry()
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        await view.NavigateToLocationAsync(Child);
        await view.NavigateToLocationAsync(AnotherRoot);
        fixture.Repository.OnReadAncestors = _ => Task.FromException<IReadOnlyList<VirtualFolderInfo>>(new IOException("Transient"));

        await view.NavigateBackAsync();
        Assert.Equal(AnotherRoot, view.CurrentLocation);

        fixture.Repository.OnReadAncestors = RepositoryProxy.ReadAncestors;
        await view.NavigateBackAsync();
        Assert.Equal(Child, view.CurrentLocation);
    }

    [Fact]
    public async Task TransientMembershipReadFailureKeepsCurrentContentAndHistory()
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        var file = Directory.GetFiles(fixture.Context.CreateTempFolderWithImages(1)).Single();
        fixture.Repository.OnReadMembers = (id, _) => Task.FromResult<IReadOnlyList<VirtualMediaEntry>>(
            id == AnotherRoot.VirtualFolderId ? [new(new ImageMeta { Id = 10, FilePath = file }, [id])] : []);
        await view.NavigateToLocationAsync(Child);
        await view.NavigateToLocationAsync(AnotherRoot);
        Assert.Equal(file, Assert.Single(view.ActiveFileList));

        fixture.Repository.OnReadMembers = (id, _) => id == Child.VirtualFolderId
            ? Task.FromException<IReadOnlyList<VirtualMediaEntry>>(new IOException("Temporary membership failure"))
            : Task.FromResult<IReadOnlyList<VirtualMediaEntry>>([]);
        await view.NavigateBackAsync();

        Assert.Equal(AnotherRoot, view.CurrentLocation);
        Assert.Equal(file, Assert.Single(view.ActiveFileList));
        Assert.Contains("Temporary membership failure", view.StatusText);

        fixture.Repository.OnReadMembers = (_, _) => Task.FromResult<IReadOnlyList<VirtualMediaEntry>>([]);
        await view.NavigateBackAsync();
        Assert.Equal(Child, view.CurrentLocation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalShortcutReadFailureKeepsCurrentContentAndHistory(bool recursive)
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        view.ShowAllSubfolders = recursive;
        var physical = BrowseLocation.ForPhysical(fixture.Context.CreateTempFolderWithImages(1));
        await view.NavigateToLocationAsync(physical);
        await view.NavigateToLocationAsync(AnotherRoot);

        fixture.Context.FolderRepo.ThrowOnGetByPath = new IOException("Temporary folder read failure");
        await view.NavigateBackAsync();
        Assert.Equal(AnotherRoot, view.CurrentLocation);
        Assert.Contains("Temporary folder read failure", view.StatusText);

        fixture.Context.FolderRepo.ThrowOnGetByPath = null;
        await view.NavigateBackAsync();
        Assert.Equal(physical, view.CurrentLocation);
        Assert.Single(view.ActiveFileList);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ShortcutPreparesDestinationSortMetadataBeforeCommitting(bool collection, bool recursive)
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        view.ShowAllSubfolders = recursive;
        var targetFolder = fixture.Context.CreateTempFolderWithImages(1);
        var file = Directory.GetFiles(targetFolder).Single();
        BrowseLocation destination = collection ? Child : BrowseLocation.ForPhysical(targetFolder);
        fixture.Repository.OnReadMembers = (id, _) => Task.FromResult<IReadOnlyList<VirtualMediaEntry>>(
            id == Child.VirtualFolderId ? [new(new ImageMeta { Id = 10, FilePath = file }, [id])] : []);
        await view.NavigateToLocationAsync(destination);
        var source = BrowseLocation.ForPhysical(fixture.Context.CreateTempFolderWithImages(1));
        await view.NavigateToLocationAsync(source);
        var previousFiles = view.ActiveFileList.ToArray();
        Assert.Single(previousFiles);
        var reads = 0;
        fixture.Context.MetaProxy.CustomHandler = (method, args) =>
        {
            var isDestinationQuery = collection
                ? method.Name == "GetSortMetadataByPathsAsync" &&
                  args?[0] is IReadOnlyList<string> paths && paths.Contains(file)
                : method.Name == "GetSortMetadataByFolderAsync" && Equals(args?[0], targetFolder);
            if (!isDestinationQuery) return null;
            Interlocked.Increment(ref reads);
            return Task.FromException<IReadOnlyList<ImageSortMetadata>>(new IOException("Temporary sort data failure"));
        };

        await view.NavigateBackAsync();
        Assert.Equal(1, reads);
        Assert.Equal(source, view.CurrentLocation);
        Assert.Equal(previousFiles, view.ActiveFileList.ToArray());
        Assert.Contains("Temporary sort data failure", view.StatusText);

        fixture.Context.MetaProxy.CustomHandler = null;
        await view.NavigateBackAsync();
        Assert.Equal(destination, view.CurrentLocation);
        Assert.Equal(file, Assert.Single(view.ActiveFileList));
    }

    [Fact]
    public async Task SupersededBackCannotConsumeHistoryOrOverrideMouseNavigation()
    {
        using var fixture = new NavigationFixture();
        var view = fixture.View;
        await view.NavigateToLocationAsync(Child);
        await view.NavigateToLocationAsync(AnotherRoot);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Repository.OnReadAncestors = async id =>
        {
            if (id == Child.VirtualFolderId)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return await RepositoryProxy.ReadAncestors(id);
        };

        var oldBack = view.NavigateBackAsync();
        try
        {
            await entered.Task.WaitAsync(Timeout);
            await view.NavigateBackAsync().WaitAsync(Timeout);
            await view.NavigateToLocationAsync(Root).WaitAsync(Timeout);
        }
        finally
        {
            release.TrySetResult();
            await oldBack.WaitAsync(Timeout);
        }

        Assert.Equal(Root, view.CurrentLocation);
        await view.NavigateBackAsync();
        Assert.Equal(AnotherRoot, view.CurrentLocation);
        await view.NavigateBackAsync();
        Assert.Equal(Child, view.CurrentLocation);
    }

    private sealed class NavigationFixture : IDisposable
    {
        public MainWindowTestContext Context { get; } = new();
        public RepositoryProxy Repository { get; }
        public MainWindowViewModel View { get; }

        public NavigationFixture()
        {
            var repository = DispatchProxy.Create<IVirtualFolderRepository, RepositoryProxy>();
            Repository = (RepositoryProxy)repository;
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
                    virtualFolderRepository: repository),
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

        public void Dispose()
        {
            View.ShutdownBackgroundWork();
            Context.Dispose();
        }
    }

    public class RepositoryProxy : DispatchProxy
    {
        private static readonly VirtualFolderInfo ParentFolder = new() { Id = 1, Name = "Parent", HasChildren = true };
        private static readonly VirtualFolderInfo ChildFolder = new() { Id = 2, ParentId = 1, Name = "Child" };
        private static readonly VirtualFolderInfo OtherFolder = new() { Id = 3, Name = "Other" };

        public Func<long, Task<IReadOnlyList<VirtualFolderInfo>>> OnReadAncestors { get; set; } = ReadAncestors;
        public Func<long, bool, Task<IReadOnlyList<VirtualMediaEntry>>> OnReadMembers { get; set; } =
            (_, _) => Task.FromResult<IReadOnlyList<VirtualMediaEntry>>([]);

        public static Task<IReadOnlyList<VirtualFolderInfo>> ReadAncestors(long id)
            => Task.FromResult<IReadOnlyList<VirtualFolderInfo>>(id switch
            {
                1 => [ParentFolder],
                2 => [ParentFolder, ChildFolder],
                3 => [OtherFolder],
                _ => []
            });

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            nameof(IVirtualFolderRepository.GetAncestorsAsync) => OnReadAncestors((long)args![0]!),
            nameof(IVirtualFolderRepository.GetChildrenAsync) => Task.FromResult<IReadOnlyList<VirtualFolderInfo>>(
                args![0] is 1L ? [ChildFolder] : []),
            nameof(IVirtualFolderRepository.GetMembersAsync) => OnReadMembers((long)args![0]!, (bool)args[1]!),
            nameof(IVirtualFolderRepository.SetLastPageIndexAsync) => Task.CompletedTask,
            _ => throw new NotSupportedException(method?.Name)
        };
    }
}
