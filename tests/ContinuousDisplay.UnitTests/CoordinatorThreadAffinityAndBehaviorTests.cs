using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using ImageManager.App.Catalog;
using ImageManager.App.Gallery;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class CoordinatorThreadAffinityAndBehaviorTests
{
    private static Func<T> CreateStrictUiThreadGetter<T>(T value, Action? onRead = null)
    {
        var uiThreadId = Environment.CurrentManagedThreadId;
        return () =>
        {
            if (Environment.CurrentManagedThreadId != uiThreadId)
                throw new InvalidOperationException("Simulated Dispatcher.VerifyAccess() failure: accessed off UI thread.");
            onRead?.Invoke();
            return value;
        };
    }

    private static MediaContextActionCoordinator CreateMediaCoordinator(MainWindowViewModel vm, Action? onGetVm = null) =>
        new(
            owner: null!,
            getVm: CreateStrictUiThreadGetter(vm, onGetVm),
            isWindowClosing: () => false,
            findActiveFileIndex: path => vm.ActiveFileList.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)),
            editSingleTagAsync: (_, _) => Task.FromResult(false),
            editBatchTagsAsync: _ => Task.CompletedTask,
            openRegionSearchAsync: _ => Task.CompletedTask,
            openRegionImageSearchAsync: _ => Task.CompletedTask,
            searchSimilarAsync: (_, _) => Task.CompletedTask,
            tryOpenFolderPathAsync: _ => Task.FromResult(false),
            createVirtualRootAsync: _ => Task.FromResult(false),
            reportVirtualFolderError: (_, _) => { });

    private static ConcurrentDictionary<string, MediaAvailability> GetVirtualAvailabilityMap(MainWindowViewModel vm) =>
        (ConcurrentDictionary<string, MediaAvailability>)typeof(MainWindowViewModel)
            .GetField("_virtualAvailability", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!;

    private static void SetCurrentLocation(MainWindowViewModel vm, BrowseLocation location) =>
        typeof(MainWindowViewModel)
            .GetProperty(nameof(MainWindowViewModel.CurrentLocation), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(vm, location);

    private static void SetDisplayFilteredFiles(MainWindowViewModel vm, List<string> files) =>
        typeof(MainWindowViewModel)
            .GetField("_displayFilteredFiles", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, files);

    [Fact]
    public void MediaContextAction_BuildPreviewFileList_HandlesMixedMediaCaseInsensitivityAndFallbackIndex()
    {
        var files = new[]
        {
            @"C:\v\movie.MP4",
            @"C:\v\song.flac",
            @"C:\v\missing.jpg",
            @"C:\v\first.PNG",
            @"C:\v\second.webp",
            @"C:\v\unreadable.gif"
        };

        var (list, index) = MediaContextActionCoordinator.BuildPreviewFileList(
            files,
            @"c:\v\SECOND.WEBP",
            p => !p.Contains("missing", StringComparison.OrdinalIgnoreCase) &&
                 !p.Contains("unreadable", StringComparison.OrdinalIgnoreCase));

        Assert.Equal([@"C:\v\first.PNG", @"C:\v\second.webp"], list);
        Assert.Equal(1, index);

        // If target image is filtered out, fallback index stays at 0 (not out of range).
        var (fallbackList, fallbackIndex) = MediaContextActionCoordinator.BuildPreviewFileList(
            files,
            @"C:\v\missing.jpg",
            p => !p.Contains("missing", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, fallbackList.Count);
        Assert.Equal(0, fallbackIndex);

        // Non-image-only input produces empty preview list.
        var (emptyList, emptyIndex) = MediaContextActionCoordinator.BuildPreviewFileList(
            [@"C:\v\a.mp4", @"C:\v\b.mp3"], @"C:\v\a.mp4", _ => true);
        Assert.Empty(emptyList);
        Assert.Equal(0, emptyIndex);
    }

    [Fact]
    public void MediaContextAction_SourceAvailabilityAndRequireMediaSources_ReportMissingAndUnreadable()
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        SetCurrentLocation(vm, BrowseLocation.ForVirtual(7));
        var map = GetVirtualAvailabilityMap(vm);
        const string okPath = @"C:\virtual\ok.png";
        const string unknownPath = @"C:\virtual\unknown.png";
        const string missingPath = @"C:\virtual\missing.png";
        const string unreadablePath = @"C:\virtual\broken.png";
        map[okPath] = MediaAvailability.Available;
        map[unknownPath] = MediaAvailability.Unknown;
        map[missingPath] = MediaAvailability.Missing;
        map[unreadablePath] = MediaAvailability.Unreadable;

        var coordinator = CreateMediaCoordinator(vm);

        Assert.True(coordinator.IsSourceAvailable(okPath));
        Assert.True(coordinator.IsSourceAvailable(unknownPath));
        Assert.False(coordinator.IsSourceAvailable(missingPath));
        Assert.False(coordinator.IsSourceAvailable(unreadablePath));

        Assert.Null(coordinator.SourceUnavailableMessage(okPath));
        Assert.Contains("源文件缺失", coordinator.SourceUnavailableMessage(missingPath));
        Assert.Contains("无法读取源文件", coordinator.SourceUnavailableMessage(unreadablePath));

        Assert.True(coordinator.RequireMediaSources([okPath, unknownPath]));

        Assert.False(coordinator.RequireMediaSources([okPath, missingPath]));
        Assert.Contains("源文件缺失", vm.StatusText);

        Assert.False(coordinator.RequireMediaSources([okPath, unreadablePath]));
        Assert.Contains("无法读取源文件", vm.StatusText);
    }

    [Fact]
    public void MediaContextAction_GetTargetFilePathsForContextMenu_RespectsMultiSelectionMembership()
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        const string a = @"C:\dir\a.png";
        const string b = @"C:\dir\b.png";
        const string c = @"C:\dir\c.png";
        SetDisplayFilteredFiles(vm, [a, b, c]);
        vm.ReplaceSelectedFiles([a, b]);

        var coordinator = CreateMediaCoordinator(vm);

        // Right-clicking an item inside multi-selection targets the whole selection.
        var inside = coordinator.GetTargetFilePathsForContextMenu(new ImageViewItem { FilePath = b });
        Assert.Equal(2, inside.Count);
        Assert.Contains(a, inside);
        Assert.Contains(b, inside);

        // Right-clicking an unselected item targets only that clicked item.
        var outside = coordinator.GetTargetFilePathsForContextMenu(new ImageViewItem { FilePath = c });
        Assert.Equal([c], outside);

        // Single selection targets only the clicked item.
        vm.ReplaceSelectedFiles([a]);
        var single = coordinator.GetTargetFilePathsForContextMenu(new ImageViewItem { FilePath = a });
        Assert.Equal([a], single);
    }

    [Fact]
    public async Task MediaContextAction_CreateTemporaryImageItemsAsync_DeduplicatesAndOptionallyLoadsTags()
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        const string pathA = @"C:\dir\alpha.png";
        const string pathB = @"C:\dir\beta.jpg";
        ctx.MetaProxy.TagMap[pathA] = ["cat", "outdoor"];
        ctx.MetaProxy.TagMap[pathB] = ["portrait"];

        var coordinator = CreateMediaCoordinator(vm);

        var withoutTags = await coordinator.CreateTemporaryImageItemsAsync(
            ["", "  ", pathA, pathA.ToUpperInvariant(), pathB], loadTags: false);
        Assert.Equal(2, withoutTags.Count);
        Assert.Equal("alpha.png", withoutTags[0].FileName);
        Assert.Empty(withoutTags[0].Tags);

        var withTags = await coordinator.CreateTemporaryImageItemsAsync(
            [pathA, pathA.ToUpperInvariant(), pathB], loadTags: true);
        Assert.Equal(2, withTags.Count);
        Assert.Equal(["cat", "outdoor"], withTags[0].Tags);
        Assert.Equal(["portrait"], withTags[1].Tags);
    }

    [Fact]
    public async Task MediaContextAction_OpenPreviewForFileAsync_SkipsNonImagesAndMissingOffUiThreadWithoutCallingGetVm()
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        SetCurrentLocation(vm, BrowseLocation.ForVirtual(3));
        var files = new List<string>
        {
            @"C:\v\clip.mp4",
            @"C:\v\music.mp3",
            @"C:\v\gone1.png",
            @"C:\v\gone2.webp"
        };
        SetDisplayFilteredFiles(vm, files);
        var map = GetVirtualAvailabilityMap(vm);
        map[@"C:\v\gone1.png"] = MediaAvailability.Missing;
        map[@"C:\v\gone2.webp"] = MediaAvailability.Unreadable;

        var getVmReads = 0;
        var coordinator = CreateMediaCoordinator(vm, () => Interlocked.Increment(ref getVmReads));

        await coordinator.OpenPreviewForFileAsync(@"C:\v\gone1.png");
        Assert.Equal(1, getVmReads);
    }

    [Fact]
    public void PreviewViewModel_NavigateIndex_SkipsNonImagesAndEnforcesBounds()
    {
        var pv = new PreviewViewModel();
        Assert.Equal(-1, pv.NavigateIndex(1));
        Assert.Equal(-1, pv.NavigateIndex(-1));

        pv.ImagePaths =
        [
            @"C:\p\intro.mp4",
            @"C:\p\img1.png",
            @"C:\p\song.mp3",
            @"C:\p\clip.mkv",
            @"C:\p\img2.jpg",
            @"C:\p\outro.flac"
        ];
        pv.CurrentIndex = 1;

        // Forward skips mp3 and mkv to land on img2.jpg (index 4).
        Assert.Equal(4, pv.NavigateIndex(1));
        Assert.Equal(4, pv.CurrentIndex);
        Assert.True(pv.HasPrev);
        Assert.True(pv.HasNext); // index 4 < count-1 (5)

        // Forward from img2.jpg skips outro.flac and stops out of range (-1) without mutating index.
        Assert.Equal(-1, pv.NavigateIndex(1));
        Assert.Equal(4, pv.CurrentIndex);

        // Backward skips mkv and mp3 back to img1.png (index 1).
        Assert.Equal(1, pv.NavigateIndex(-1));
        Assert.Equal(1, pv.CurrentIndex);

        // Backward past intro.mp4 stops out of range (-1).
        Assert.Equal(-1, pv.NavigateIndex(-1));
        Assert.Equal(1, pv.CurrentIndex);
    }

    [Fact]
    public void PreviewViewModel_UpdateInfoReleaseImageAndMinZoom_BehaveConsistently()
    {
        var pv = new PreviewViewModel
        {
            PixelWidth = 1920,
            PixelHeight = 1080,
            FileSizeBytes = 2048,
            ZoomFactor = 1.5,
            FitZoom = 0.8,
            ImageData = [1, 2, 3],
            GifCurrentFrame = [4, 5, 6]
        };

        Assert.Equal(0.04, pv.MinZoom, precision: 6);
        pv.UpdateInfo();
        Assert.Contains("1920 x 1080", pv.InfoText);
        Assert.Contains("150%", pv.InfoText);
        Assert.DoesNotContain("[", pv.InfoText);

        pv.ImagePaths = ["a.png", "b.png", "c.png"];
        pv.CurrentIndex = 1;
        pv.UpdateInfo();
        Assert.Contains("[2/3]", pv.InfoText);

        pv.ReleaseImage();
        Assert.Null(pv.ImageData);
        Assert.Null(pv.GifCurrentFrame);
    }

    [Theory]
    [InlineData(1440, 210, false, 312, false, 1230, 0, 0, false)]
    [InlineData(1440, 210, true, 312, false, 911, 312, 7, false)]
    [InlineData(1440, 210, true, 900, false, 703, 520, 7, false)]
    [InlineData(1440, 210, true, 100, false, 975, 248, 7, false)]
    [InlineData(740, 184, true, 312, false, 270, 279, 7, false)]
    [InlineData(700, 184, true, 312, false, 516, 312, 0, true)]
    [InlineData(900, 0, true, 500, true, 593, 300, 7, false)]
    public void DetailPaneLayout_Calculate_HandlesDockedClampedOverlayAndRegionModes(
        double clientWidth, double sidebar, bool open, double preferred, bool regionSearch,
        double expectedGallery, double expectedPane, double expectedSplitter, bool expectedOverlay)
    {
        var layout = DetailPaneLayout.Calculate(clientWidth, sidebar, open, preferred, regionSearch);
        Assert.Equal(expectedGallery, layout.GalleryWidth, precision: 2);
        Assert.Equal(expectedPane, layout.PaneWidth, precision: 2);
        Assert.Equal(expectedSplitter, layout.SplitterWidth, precision: 2);
        Assert.Equal(expectedOverlay, layout.IsOverlay);
    }

    [Fact]
    public void DetailPaneLayout_NormalizeAndAdjustPreferredWidth_PreserveClampedPreference()
    {
        Assert.Equal(DetailPaneLayout.DefaultWidth, DetailPaneLayout.NormalizePreferredWidth(double.NaN));
        Assert.Equal(DetailPaneLayout.DefaultWidth, DetailPaneLayout.NormalizePreferredWidth(double.PositiveInfinity));
        Assert.Equal(DetailPaneLayout.MinimumWidth, DetailPaneLayout.NormalizePreferredWidth(50));
        Assert.Equal(DetailPaneLayout.MaximumWidth, DetailPaneLayout.NormalizePreferredWidth(999));

        // On narrow 740px window (sidebar 184), pane is clamped at 279px; requesting 340px yields same actual width so preferred stays 312.
        var adjusted = DetailPaneLayout.AdjustPreferredWidth(740, 184, preferredWidth: 312, requestedWidth: 340);
        Assert.Equal(312, adjusted);

        // Requesting 260px actually changes rendered width, so preference updates to 260.
        var narrowed = DetailPaneLayout.AdjustPreferredWidth(740, 184, preferredWidth: 312, requestedWidth: 260);
        Assert.Equal(260, narrowed);
    }

    [Fact]
    public void WorkspaceLayoutController_CalculateChromeMetrics_ReservesRightScrollbarCorridor()
    {
        // Wide screen: searchGutter = round(1600 * 0.021) = 32 (clamped), right margin = max(4, 32 - 24) = 8.
        var wide = WorkspaceLayoutController.CalculateChromeMetrics(width: 1600, sidebar: 210, galleryWidth: 1070);
        Assert.Equal(32, wide.SearchGutter);
        Assert.False(wide.NarrowGallery);
        Assert.Equal(32, wide.Gutter);
        Assert.Equal(new Thickness(27, 0, 8, 0), wide.GalleryMargin);
        Assert.False(wide.StackSearch);

        // Narrow gallery (<= 520) forces 12px gutter, left=7, right=4 (minimum corridor).
        var narrow = WorkspaceLayoutController.CalculateChromeMetrics(width: 900, sidebar: 210, galleryWidth: 480);
        Assert.True(narrow.NarrowGallery);
        Assert.Equal(12, narrow.Gutter);
        Assert.Equal(new Thickness(7, 0, 4, 0), narrow.GalleryMargin);
        Assert.True(narrow.StackSearch);
    }

    [Fact]
    public void ContinuousReflowOscillationGuard_TripsOnTwoWidthPingPongAndReleasesOnCooldownOrNewWidth()
    {
        var guard = new ContinuousReflowOscillationGuard();
        var t = TimeSpan.Zero;

        // Invalid dimensions always pass safely.
        Assert.True(guard.TryAllowWidthOnlyReflow(double.NaN, 800, t, out var tripped));
        Assert.False(tripped);

        // Rapid alternating 800 <-> 784 trips at the 4th transition.
        Assert.True(guard.TryAllowWidthOnlyReflow(800, 784, t += TimeSpan.FromMilliseconds(50), out tripped));
        Assert.False(tripped);
        Assert.True(guard.TryAllowWidthOnlyReflow(784, 800, t += TimeSpan.FromMilliseconds(50), out tripped));
        Assert.False(tripped);
        Assert.True(guard.TryAllowWidthOnlyReflow(800, 784, t += TimeSpan.FromMilliseconds(50), out tripped));
        Assert.False(tripped);

        // 4th transition going wider (784 -> 800) trips and is rejected so layout settles on narrower 784.
        Assert.False(guard.TryAllowWidthOnlyReflow(784, 800, t += TimeSpan.FromMilliseconds(50), out tripped));
        Assert.True(tripped);
        Assert.True(guard.IsLocked);

        // Subsequent oscillation within 1500ms cooldown stays blocked.
        Assert.False(guard.TryAllowWidthOnlyReflow(784, 800, t += TimeSpan.FromMilliseconds(500), out tripped));
        Assert.False(tripped);

        // A genuinely different viewport width unlocks immediately.
        Assert.True(guard.TryAllowWidthOnlyReflow(784, 1024, t += TimeSpan.FromMilliseconds(100), out tripped));
        Assert.False(guard.IsLocked);

        // Trip again going narrower (800 -> 784): on trip itself, narrower direction IS allowed to avoid clipping.
        guard.Reset();
        t = TimeSpan.FromSeconds(10);
        Assert.True(guard.TryAllowWidthOnlyReflow(784, 800, t += TimeSpan.FromMilliseconds(40), out _));
        Assert.True(guard.TryAllowWidthOnlyReflow(800, 784, t += TimeSpan.FromMilliseconds(40), out _));
        Assert.True(guard.TryAllowWidthOnlyReflow(784, 800, t += TimeSpan.FromMilliseconds(40), out _));
        Assert.True(guard.TryAllowWidthOnlyReflow(800, 784, t += TimeSpan.FromMilliseconds(40), out tripped));
        Assert.True(tripped);
        Assert.True(guard.IsLocked);

        // Waiting past cooldown (> 1500ms) unlocks even for the same width pair.
        Assert.True(guard.TryAllowWidthOnlyReflow(784, 800, t + TimeSpan.FromMilliseconds(1600), out tripped));
        Assert.False(guard.IsLocked);
    }

    [Fact]
    public void TagEditDialogCoordinator_ClampToWorkingArea_KeepsDialogInsideMonitorBounds()
    {
        var bounds = new PixelRect(100, 50, 1280, 720);

        // Inside bounds stays unchanged.
        Assert.Equal(new PixelPoint(300, 200),
            TagEditDialogCoordinator.ClampToWorkingArea(new PixelPoint(300, 200), 400, 300, bounds));

        // Bottom-right overflow pulls back inside working area.
        Assert.Equal(new PixelPoint(980, 470),
            TagEditDialogCoordinator.ClampToWorkingArea(new PixelPoint(1300, 700), 400, 300, bounds));

        // Top-left overflow clamps to origin (and oversized window prioritizes top-left visibility).
        Assert.Equal(new PixelPoint(100, 50),
            TagEditDialogCoordinator.ClampToWorkingArea(new PixelPoint(10, -20), 400, 300, bounds));
        Assert.Equal(new PixelPoint(100, 50),
            TagEditDialogCoordinator.ClampToWorkingArea(new PixelPoint(500, 500), 2000, 1000, bounds));
    }

    [Fact]
    public void VirtualFolderAndCardController_EnumerateTreeBranch_VisitsRootAndAllNestedDescendants()
    {
        var leaf = new TestBranchNode(@"C:\r\a\leaf", isExpanded: true);
        var childA = new TestBranchNode(@"C:\r\a", isExpanded: true, leaf);
        var childB = new TestBranchNode(@"C:\r\b", isExpanded: false);
        var root = new TestBranchNode(@"C:\r", isExpanded: true, childA, childB);

        var visited = VirtualFolderAndCardController.EnumerateTreeBranch(root, n => n.Children)
            .Select(n => n.Path)
            .ToList();

        Assert.Equal([@"C:\r", @"C:\r\b", @"C:\r\a", @"C:\r\a\leaf"], visited);

        // CollapseBranch collapses descendants in reverse order (leaves before ancestors).
        var collapsedOrder = new List<string>();
        VirtualFolderAndCardController.CollapseBranch(root, n => n.Children, n =>
        {
            n.IsExpanded = false;
            collapsedOrder.Add(n.Path);
        });
        Assert.Equal([@"C:\r\a\leaf", @"C:\r\a", @"C:\r\b", @"C:\r"], collapsedOrder);
        Assert.False(root.IsExpanded);
        Assert.False(childA.IsExpanded);
        Assert.False(leaf.IsExpanded);
    }

    private sealed class TestBranchNode(string path, bool isExpanded, params TestBranchNode[] children)
    {
        public string Path { get; } = path;
        public bool IsExpanded { get; set; } = isExpanded;
        public IReadOnlyList<TestBranchNode> Children { get; } = children;
    }

    [Fact]
    public void FolderBatchMenuCoordinator_CancelActiveBatches_IsSafeWhenIdle()
    {
        using var ctx = new MainWindowTestContext();
        var coordinator = new FolderBatchMenuCoordinator(
            owner: null!,
            getVmOrNull: CreateStrictUiThreadGetter<MainWindowViewModel?>(ctx.ViewModel),
            getVm: CreateStrictUiThreadGetter(ctx.ViewModel),
            getContextMenuFolder: () => null,
            menu: null!);

        var ex = Record.Exception(() => coordinator.CancelActiveBatches());
        Assert.Null(ex);
    }
}
