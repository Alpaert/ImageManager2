using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Catalog;
using ImageManager.App.Gallery;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.App.Views;
using ImageManager.App.Views.Settings;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class HeadlessTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessTestApplication>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false
            });
}

public sealed class HeadlessAvaloniaFixture : IDisposable
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.StartNew(typeof(HeadlessTestAppBuilder));

    public Task RunAsync(Action action) =>
        _session.Dispatch(action, CancellationToken.None);

    public void Dispose() => _session.Dispose();
}

public sealed class HeadlessTestApplication : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://ImageManager.App/"))
        {
            Source = new Uri("avares://ImageManager.App/Views/WindowChromeStyles.axaml")
        });
        Styles.Add(new StyleInclude(new Uri("avares://ImageManager.App/"))
        {
            Source = new Uri("avares://ImageManager.App/Views/ScrollBarStyles.axaml")
        });
    }
}

/// <summary>
/// 基于 Avalonia.Headless 的无头 UI 自动化测试（在 dotnet test 中直接运行，不弹出真实系统窗口）：
/// 覆盖滚动条固定 16 DIP 走廊与空轨道隐藏、主窗体/子窗体 XAML 模板实例化、
/// SharedThumbnailContextMenu 状态更新与卡片原地回收自动关闭、以及文件夹右键批量菜单状态刷新。
/// </summary>
[Collection("MainWindowStaticSerial")]
public sealed class HeadlessUiSmokeTests(HeadlessAvaloniaFixture avalonia) : IClassFixture<HeadlessAvaloniaFixture>
{
    [Fact]
    public Task GalleryScrollViewer_ReservesFixed16DipLaneAndHidesTrackWhenNonScrollable() => avalonia.RunAsync(() =>
    {
        var spacer = new Border { Height = 200 };
        var scroller = new ScrollViewer
        {
            AllowAutoHide = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            Content = spacer
        };
        scroller.Classes.Add("gallery-scroller");

        var window = new Window { Width = 600, Height = 400, Content = scroller };
        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);

            var verticalBar = scroller.GetVisualDescendants()
                .OfType<ScrollBar>()
                .Single(sb => sb.Orientation == Avalonia.Layout.Orientation.Vertical);
            var trackRoot = verticalBar.GetVisualDescendants()
                .OfType<Control>()
                .FirstOrDefault(c => c.Name == "PART_Root");
            Assert.NotNull(trackRoot);

            // Short content: reserves fixed 16 DIP vertical scrollbar lane and hides visual track.
            var expectedViewportWidth = scroller.Bounds.Width - 16;
            Assert.Equal(16, verticalBar.Bounds.Width, precision: 1);
            Assert.Equal(expectedViewportWidth, scroller.Viewport.Width, precision: 1);
            Assert.False(trackRoot!.IsVisible);

            // Tall content: viewport width must NOT shift (zero layout oscillation), track becomes visible.
            var widthChanges = 0;
            scroller.ScrollChanged += (_, e) =>
            {
                if (Math.Abs(e.ViewportDelta.X) >= 0.01) widthChanges++;
            };

            spacer.Height = 1200;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            Assert.Equal(expectedViewportWidth, scroller.Viewport.Width, precision: 1);
            Assert.True(trackRoot.IsVisible);

            // Knife-edge toggle right around viewport height must cause zero width shifts.
            foreach (var h in new[] { 400.0, 400.005, 420.0, 399.0, 401.0, 200.0 })
            {
                spacer.Height = h;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            }
            Assert.Equal(0, widthChanges);
            Assert.False(trackRoot.IsVisible);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task MainWindow_HeadlessInstantiation_ConfiguresGalleryScrollerSharedMenuAndResponsiveLayout() => avalonia.RunAsync(() =>
    {
        using var ctx = new MainWindowTestContext(detailsPaneOpen: true);
        var vm = ctx.ViewModel;

        var window = new MainWindow { DataContext = vm, Width = 1360, Height = 820 };
        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);

            var scroller = window.FindControl<ScrollViewer>("ThumbnailScrollViewer");
            Assert.NotNull(scroller);
            Assert.False(scroller!.AllowAutoHide);
            Assert.Equal(ScrollBarVisibility.Disabled, scroller.HorizontalScrollBarVisibility);
            Assert.Equal(ScrollBarVisibility.Visible, scroller.VerticalScrollBarVisibility);

            Assert.True(window.Resources.TryGetResource("SharedThumbnailContextMenu", window.ActualThemeVariant, out var res));
            var menu = Assert.IsType<ContextMenu>(res);
            Assert.Contains(menu.Items.OfType<MenuItem>(), i => Equals(i.Header, "编辑 Tag"));
            Assert.Contains(menu.Items.OfType<MenuItem>(), i => Equals(i.Header, "在资源管理器中打开"));

            // Apply wide then narrow overlay geometry cleanly.
            var applyGeo = typeof(MainWindow).GetMethod("ApplyWorkspaceGeometry", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var detailsPane = window.FindControl<Control>("DetailsPaneView")!;
            var splitter = window.FindControl<Control>("DetailSplitter")!;

            applyGeo.Invoke(window, [1360d, 820d]);
            Assert.Equal(3, Grid.GetColumn(detailsPane));
            Assert.True(splitter.IsVisible);

            applyGeo.Invoke(window, [680d, 600d]);
            Assert.Equal(1, Grid.GetColumn(detailsPane));
            Assert.False(splitter.IsVisible);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        }
    });

    [Fact]
    public Task SharedThumbnailContextMenu_UpdatesMissingStateAndClosesOnInPlaceCardRecycle() => avalonia.RunAsync(() =>
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        const string missingPath = @"C:\virtual\missing.png";
        const string nextPath = @"C:\virtual\next.png";

        typeof(MainWindowViewModel)
            .GetProperty(nameof(MainWindowViewModel.CurrentLocation), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(vm, BrowseLocation.ForVirtual(9));
        var availability = (ConcurrentDictionary<string, MediaAvailability>)typeof(MainWindowViewModel)
            .GetField("_virtualAvailability", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!;
        availability[missingPath] = MediaAvailability.Missing;
        availability[nextPath] = MediaAvailability.Available;

        var firstItem = new ImageViewItem { FilePath = missingPath, FileName = "missing.png" };
        var secondItem = new ImageViewItem { FilePath = nextPath, FileName = "next.png" };
        var card = new Border { Width = 160, Height = 160, DataContext = firstItem };

        var needsSourceItem = new MenuItem { Header = "打开" };
        needsSourceItem.Classes.Add("needs-source");
        var menu = new ContextMenu { Items = { needsSourceItem } };

        var window = new Window { Width = 400, Height = 300, Content = card };
        var coordinator = new MediaContextActionCoordinator(
            owner: window,
            getVm: () => vm,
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

        menu.Opened += (_, _) =>
        {
            if (menu.PlacementTarget is Control target && target.DataContext is ImageViewItem clicked)
                coordinator.UpdateThumbnailContextMenu(menu, clicked);
        };

        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);

            coordinator.OpenSharedThumbnailContextMenu(menu, card, firstItem);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);

            Assert.True(menu.IsOpen);
            Assert.Same(card, menu.PlacementTarget);
            Assert.False(needsSourceItem.IsEnabled);

            // Simulate WaterfallRealizationTracker in-place container rebinding to a new item while menu is open.
            card.DataContext = secondItem;
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            Assert.False(menu.IsOpen);
        }
        finally
        {
            if (menu.IsOpen) menu.Close();
            window.Close();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        }
    });

    [Theory]
    [InlineData("SettingsCenter")]
    [InlineData("DuplicateReview")]
    [InlineData("TagEdit")]
    [InlineData("Help")]
    [InlineData("RenameTag")]
    [InlineData("StartupCache")]
    public Task SecondaryWindow_HeadlessXamlInstantiation_SucceedsWithoutErrors(string kind) => avalonia.RunAsync(() =>
    {
        Window win = kind switch
        {
            "SettingsCenter" => new SettingsCenterWindow(),
            "DuplicateReview" => new DuplicateReviewWindow(),
            "TagEdit" => new TagEditWindow { DataContext = new TagEditViewModel("cat, sky", [], [], 50) },
            "Help" => new HelpWindow(),
            "RenameTag" => new RenameTagWindow(),
            "StartupCache" => new StartupCacheWindow(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        try
        {
            win.Show();
            win.UpdateLayout();
            Assert.True(win.IsVisible);
        }
        finally
        {
            win.Close();
        }
    });

    [Fact]
    public Task FolderBatchMenuCoordinator_RefreshFolderMenuState_UpdatesMenuItemsCorrectly() => avalonia.RunAsync(() =>
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        var tempRoot = ctx.CreateTempFolderWithImages(0, "menu-state-");
        var childDir = Path.Combine(tempRoot, "sub");
        Directory.CreateDirectory(childDir);

        var childNode = new FolderTreeNode { Path = childDir, DisplayName = "sub" };
        var rootNode = new FolderTreeNode { Path = tempRoot, DisplayName = "root", Children = [childNode] };
        FolderTreeNode? currentMenuFolder = rootNode;

        var items = new FolderMenuItems(
            CollapseBranch: new MenuItem(),
            AutoTag: new MenuItem(),
            Character: new MenuItem(),
            Artist: new MenuItem(),
            StopArtist: new MenuItem(),
            MatchAllArtists: new MenuItem(),
            StopAllArtists: new MenuItem(),
            ClearTags: new MenuItem(),
            Video: new MenuItem(),
            StopVideo: new MenuItem(),
            PrewarmThumbnails: new MenuItem(),
            StopPrewarmThumbnails: new MenuItem());

        var coordinator = new FolderBatchMenuCoordinator(
            owner: null!,
            getVmOrNull: () => vm,
            getVm: () => vm,
            getContextMenuFolder: () => currentMenuFolder,
            menu: items);

        // Collapsed branch disables CollapseBranch; idle batches hide Stop* items and enable start items.
        coordinator.RefreshFolderMenuState();
        Assert.False(items.CollapseBranch.IsEnabled);
        Assert.True(items.AutoTag.IsEnabled);
        Assert.True(items.Artist.IsEnabled);
        Assert.False(items.StopArtist.IsVisible);
        Assert.True(items.Video.IsEnabled);
        Assert.False(items.StopVideo.IsVisible);
        Assert.True(items.PrewarmThumbnails.IsEnabled);
        Assert.False(items.StopPrewarmThumbnails.IsVisible);

        // Expanding root enables CollapseBranch; setting null folder disables it again.
        rootNode.IsExpanded = true;
        coordinator.RefreshFolderMenuState();
        Assert.True(items.CollapseBranch.IsEnabled);

        currentMenuFolder = null;
        coordinator.RefreshFolderMenuState();
        Assert.False(items.CollapseBranch.IsEnabled);
    });
}
