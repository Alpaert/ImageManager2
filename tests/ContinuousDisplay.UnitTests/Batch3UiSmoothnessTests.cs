using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Reflection;
using ImageManager.App.Gallery;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class Batch3UiSmoothnessTests
{
    [Fact]
    public void ContinuousImageItemSource_BulkRemovePaths_UsesSingleResetAndPreservesSurvivingCache()
    {
        var paths = Enumerable.Range(0, 100).Select(i => $@"C:\gallery\img_{i:D3}.png").ToArray();
        var sizes = Enumerable.Range(0, 100).Select(i => new ImageDisplayItemSize(200 + i, 300)).ToArray();
        var source = new ContinuousImageItemSource(paths, sizes, _ => []);

        // Materialize one item that will be deleted (index 5) and one that will survive (index 50).
        var deletedItem = Assert.IsType<ImageViewItem>(source[5]);
        deletedItem.ThumbnailData = [1, 2, 3];
        var survivingItem = Assert.IsType<ImageViewItem>(source[50]);
        survivingItem.ThumbnailData = [4, 5, 6];

        var events = new List<NotifyCollectionChangedAction>();
        source.CollectionChanged += (_, e) => events.Add(e.Action);

        // Delete 30 items (> 16 threshold): indices 0..29
        var toDelete = paths.Take(30).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removedIndexes = source.RemovePaths(toDelete);

        Assert.Equal(30, removedIndexes.Count);
        Assert.Equal(29, removedIndexes[0]);
        Assert.Equal(0, removedIndexes[^1]);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);
        Assert.Equal(70, source.Count);
        Assert.Null(deletedItem.ThumbnailData);

        // Index 50 shifted left by 30 -> index 20, preserving exact object reference and thumbnail bytes.
        var relocated = Assert.IsType<ImageViewItem>(source[20]);
        Assert.Same(survivingItem, relocated);
        Assert.Equal(new byte[] { 4, 5, 6 }, relocated.ThumbnailData);
    }

    [Fact]
    public void ContinuousImageItemSource_SmallRemovePaths_UsesIncrementalRemove()
    {
        var paths = Enumerable.Range(0, 30).Select(i => $@"C:\gallery\small_{i:D2}.png").ToArray();
        var sizes = Enumerable.Range(0, 30).Select(_ => new ImageDisplayItemSize(200, 200)).ToArray();
        var source = new ContinuousImageItemSource(paths, sizes, _ => []);

        var events = new List<NotifyCollectionChangedAction>();
        source.CollectionChanged += (_, e) => events.Add(e.Action);

        source.RemovePaths(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { paths[2], paths[5], paths[10] });

        Assert.Equal(3, events.Count);
        Assert.All(events, action => Assert.Equal(NotifyCollectionChangedAction.Remove, action));
        Assert.Equal(27, source.Count);
    }

    [Fact]
    public void ContinuousImageItemSource_UpdateSizes_UsesIndexMapAndRemainsValidAfterRemoval()
    {
        var paths = Enumerable.Range(0, 40).Select(i => $@"C:\gallery\size_{i:D2}.png").ToArray();
        var sizes = Enumerable.Range(0, 40).Select(_ => new ImageDisplayItemSize(0, 0)).ToArray();
        var source = new ContinuousImageItemSource(paths, sizes, _ => []);

        var item10 = Assert.IsType<ImageViewItem>(source[10]);
        var changed = source.UpdateSizes(new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase)
        {
            [paths[10]] = (1280, 720)
        });
        Assert.True(changed);
        Assert.Equal(1280, item10.Width);
        Assert.Equal(720, item10.Height);

        // Bulk remove first 20 items, then update size of what was index 25 (now index 5).
        source.RemovePaths(paths.Take(20).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var relocatedItem = Assert.IsType<ImageViewItem>(source[5]);
        var changedAfterRemove = source.UpdateSizes(new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase)
        {
            [paths[25]] = (1920, 1080),
            [paths[0]] = (800, 600) // deleted path must be safely ignored
        });
        Assert.True(changedAfterRemove);
        Assert.Equal(1920, relocatedItem.Width);
        Assert.Equal(1080, relocatedItem.Height);
    }

    [Fact]
    public async Task FolderMetadataCleanup_DefersHashSetMaterializationUntilRunAsync()
    {
        int enumerationCount = 0;
        var existingCollection = new TrackingReadOnlyCollection<string>([@"C:\lib\keep.png"], () => enumerationCount++);
        using var ctx = new MainWindowTestContext();
        ctx.MetaProxy.CustomHandler = (method, _) =>
        {
            if (method.Name == nameof(IImageMetaReadRepository.GetSortMetadataByFolderAsync))
                return Task.FromResult<IReadOnlyList<ImageSortMetadata>>([new ImageSortMetadata(@"C:\lib\keep.png", 10, 10, 10, 10, null)]);
            return null;
        };

        var cleanup = new FolderMetadataCleanup(ctx.MetaRepo, @"C:\lib", recursive: true, existingCollection);
        Assert.Equal(0, enumerationCount);

        await cleanup.RunAsync(CancellationToken.None, () => { });
        Assert.Equal(1, enumerationCount);
    }

    [Fact]
    public void TagManageAndTagEditViewModels_UseBatchObservableCollection()
    {
        var tagEdit = new TagEditViewModel(
            currentTagsText: string.Empty,
            allTagCounts: [new TagCount { Name = "solo", Count = 10 }],
            favoriteTags: new List<string>(),
            maxSuggestionCount: 50);
        Assert.IsType<BatchObservableCollection<TagDisplayItem>>(tagEdit.AutoTagSuggestions);

        var tagManage = new TagManageViewModel(
            allTags: [new TagCount { Name = "solo", Count = 10 }],
            onRename: (_, _) => Task.FromResult(new RenameResult()),
            onMerge: (_, _) => Task.CompletedTask,
            onDelete: _ => Task.CompletedTask);
        Assert.IsType<BatchObservableCollection<TagCount>>(tagManage.Tags);
        tagManage.Dispose();
    }

    [Fact]
    public void MediaContextActionCoordinator_BuildPreviewFileList_FiltersNonImagesAndUnavailableItems()
    {
        var files = new[]
        {
            @"C:\gallery\clip.mp4",
            @"C:\gallery\missing.png",
            @"C:\gallery\a.jpg",
            @"C:\gallery\song.mp3",
            @"C:\gallery\b.webp"
        };

        var (list, index) = MediaContextActionCoordinator.BuildPreviewFileList(
            files,
            @"C:\gallery\b.webp",
            p => !p.EndsWith("missing.png", StringComparison.OrdinalIgnoreCase));

        Assert.Equal([@"C:\gallery\a.jpg", @"C:\gallery\b.webp"], list);
        Assert.Equal(1, index);
    }

    [Fact]
    public async Task MediaContextActionCoordinator_OpenPreviewForFileAsync_OnlyReadsGetVmOnCallingThread()
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        const string missingImage = @"C:\virtual\missing.png";
        typeof(MainWindowViewModel)
            .GetProperty(nameof(MainWindowViewModel.CurrentLocation), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(vm, BrowseLocation.ForVirtual(1));
        typeof(MainWindowViewModel)
            .GetField("_displayFilteredFiles", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new List<string> { missingImage });
        var availability = (ConcurrentDictionary<string, MediaAvailability>)typeof(MainWindowViewModel)
            .GetField("_virtualAvailability", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!;
        availability[missingImage] = MediaAvailability.Missing;

        var callingThreadId = Environment.CurrentManagedThreadId;
        var getVmCalls = 0;
        var coordinator = new MediaContextActionCoordinator(
            owner: null!,
            getVm: () =>
            {
                if (Environment.CurrentManagedThreadId != callingThreadId)
                    throw new InvalidOperationException("Simulated Dispatcher.VerifyAccess failure: _getVm() invoked off UI thread.");
                Interlocked.Increment(ref getVmCalls);
                return vm;
            },
            isWindowClosing: () => false,
            findActiveFileIndex: _ => 0,
            editSingleTagAsync: (_, _) => Task.FromResult(false),
            editBatchTagsAsync: _ => Task.CompletedTask,
            openRegionSearchAsync: _ => Task.CompletedTask,
            openRegionImageSearchAsync: _ => Task.CompletedTask,
            searchSimilarAsync: (_, _) => Task.CompletedTask,
            tryOpenFolderPathAsync: _ => Task.FromResult(false),
            createVirtualRootAsync: _ => Task.FromResult(false),
            reportVirtualFolderError: (_, _) => { });

        // The single image is marked Missing in a virtual location, so OpenPreviewForFileAsync exercises
        // IsSourceAvailable inside Task.Run on a ThreadPool thread and returns before creating PreviewWindow.
        await coordinator.OpenPreviewForFileAsync(missingImage);

        Assert.Equal(1, getVmCalls);
    }

    private sealed class TrackingReadOnlyCollection<T>(IReadOnlyList<T> inner, Action onEnumerate) : IReadOnlyCollection<T>
    {
        public int Count => inner.Count;
        public IEnumerator<T> GetEnumerator()
        {
            onEnumerate();
            return inner.GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
