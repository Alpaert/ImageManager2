using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Catalog;
using ImageManager.App.Controls;
using ImageManager.App.Gallery;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Recognition;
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

    [Fact]
    public Task SidebarBottomMenuStyle_AppliesUpwardTopEdgeAlignedLeftPlacementOnRealFluentTemplate() => avalonia.RunAsync(() =>
    {
        var aiItem = new MenuItem { Header = "AI" };
        aiItem.Items.Add(new MenuItem { Header = "AI 推荐" });
        var toolsItem = new MenuItem { Header = "工具" };
        toolsItem.Items.Add(new MenuItem { Header = "标签管理" });

        var sidebarMenu = new Menu();
        sidebarMenu.Classes.Add("workspace-sidebar-menu");
        sidebarMenu.Items.Add(aiItem);
        sidebarMenu.Items.Add(toolsItem);

        var normalItem = new MenuItem { Header = "普通菜单" };
        normalItem.Items.Add(new MenuItem { Header = "子项" });
        var normalMenu = new Menu();
        normalMenu.Items.Add(normalItem);

        var window = new Window
        {
            Width = 600,
            Height = 400,
            Content = new StackPanel { Children = { normalMenu, sidebarMenu } }
        };
        window.Styles.Add(new StyleInclude(new Uri("avares://ImageManager.App/"))
        {
            Source = new Uri("avares://ImageManager.App/Views/MainWindowStyles.axaml")
        });

        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);

            var aiPopup = aiItem.GetTemplateDescendants().OfType<Popup>().FirstOrDefault(p => p.Name == "PART_Popup");
            var toolsPopup = toolsItem.GetTemplateDescendants().OfType<Popup>().FirstOrDefault(p => p.Name == "PART_Popup");
            var normalPopup = normalItem.GetTemplateDescendants().OfType<Popup>().FirstOrDefault(p => p.Name == "PART_Popup");

            Assert.NotNull(aiPopup);
            Assert.NotNull(toolsPopup);
            Assert.NotNull(normalPopup);

            Assert.Equal(PlacementMode.TopEdgeAlignedLeft, aiPopup!.Placement);
            Assert.Equal(-4, aiPopup.VerticalOffset);
            Assert.Equal(PlacementMode.TopEdgeAlignedLeft, toolsPopup!.Placement);
            Assert.Equal(-4, toolsPopup.VerticalOffset);

            // Regular menus outside workspace-sidebar-menu remain unaffected
            Assert.NotEqual(PlacementMode.TopEdgeAlignedLeft, normalPopup!.Placement);

            // Updating attached properties after template application also updates PART_Popup immediately
            MenuPopupPlacementHelper.SetPlacement(toolsItem, PlacementMode.Top);
            MenuPopupPlacementHelper.SetVerticalOffset(toolsItem, -8);
            Assert.Equal(PlacementMode.Top, toolsPopup.Placement);
            Assert.Equal(-8, toolsPopup.VerticalOffset);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task ResponsiveCardGridPanel_FillsWidthScalesImageHeightAlignsRowsAndKeepsPartialLastRowLeftAligned() => avalonia.RunAsync(() =>
    {
        var itemsControl = new ItemsControl
        {
            ItemsPanel = new FuncTemplate<Panel?>(() => new ResponsiveCardGridPanel
            {
                MinItemWidth = 148,
                ItemSpacing = 8,
                ImageAspectRatio = 1.22,
                ImageHorizontalInset = 14
            }),
            ItemTemplate = new FuncDataTemplate<double>((footerHeight, _) =>
            {
                var previewBox = new Grid { Name = "PreviewBox" };
                previewBox.Bind(Layoutable.HeightProperty, previewBox.GetObservable(ResponsiveCardGridPanel.ImageHeightProperty));

                return new Border
                {
                    Padding = new Thickness(6),
                    BorderThickness = new Thickness(1),
                    Child = new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            previewBox,
                            new Border { Height = footerHeight }
                        }
                    }
                };
            }),
            // 5 items: card 1 has taller footer (48px vs 16px) to verify per-row height equalization
            ItemsSource = new double[] { 16, 48, 16, 16, 16 }
        };

        var scrollViewer = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = itemsControl
        };

        var host = new Border
        {
            Width = 600,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = scrollViewer
        };

        var window = new Window
        {
            Width = 1100,
            Height = 900,
            Content = host
        };

        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            window.UpdateLayout();

            var panel = itemsControl.GetVisualDescendants().OfType<ResponsiveCardGridPanel>().Single();
            var containers = panel.Children.OfType<Control>().ToList();
            Assert.Equal(5, containers.Count);

            // Width = 600, MinItemWidth = 148, Spacing = 8 -> floor(608 / 156) = 3 columns
            // Avalonia UseLayoutRounding snaps child bounds to integer pixels (<= 1px tolerance from exact fraction)
            var expectedWidth600 = (600d - 8d * 2) / 3d;
            Assert.InRange(Math.Abs(containers[0].Bounds.Width - expectedWidth600), 0, 1.0);
            Assert.Equal(0d, containers[0].Bounds.Left, 1);
            Assert.Equal(600d, containers[2].Bounds.Right, 1);

            // Row 0 cards share the tallest card's height
            Assert.Equal(containers[1].Bounds.Height, containers[0].Bounds.Height, 1);
            Assert.Equal(containers[1].Bounds.Height, containers[2].Bounds.Height, 1);

            // Partial last row (2 cards) stays left-aligned at single-column width, not stretched
            Assert.InRange(Math.Abs(containers[3].Bounds.Width - expectedWidth600), 0, 1.0);
            Assert.InRange(Math.Abs(containers[4].Bounds.Width - expectedWidth600), 0, 1.0);
            Assert.Equal(0d, containers[3].Bounds.Left, 1);
            Assert.InRange(Math.Abs(containers[4].Bounds.Left - (expectedWidth600 + 8d)), 0, 1.0);
            Assert.True(containers[3].Bounds.Top > containers[0].Bounds.Bottom);

            var previewBoxes = panel.GetVisualDescendants().OfType<Grid>().Where(g => g.Name == "PreviewBox").ToList();
            Assert.Equal(5, previewBoxes.Count);
            var imageHeight600 = ResponsiveCardGridPanel.GetImageHeight(panel);
            Assert.Equal(imageHeight600, previewBoxes[0].Bounds.Height, 1);

            // Shrink container from 600 -> 500 (still 3 columns: floor(508 / 156) = 3) to verify proportional image height scaling
            host.Width = 500;
            window.UpdateLayout();
            var expectedWidth500 = (500d - 8d * 2) / 3d;
            Assert.InRange(Math.Abs(containers[0].Bounds.Width - expectedWidth500), 0, 1.0);
            Assert.Equal(500d, containers[2].Bounds.Right, 1);
            var imageHeight500 = ResponsiveCardGridPanel.GetImageHeight(panel);
            Assert.True(imageHeight500 < imageHeight600, $"Expected image height to shrink at narrower width ({imageHeight500} < {imageHeight600})");
            Assert.Equal(imageHeight500, previewBoxes[0].Bounds.Height, 1);

            // Widen to 960 -> floor(968 / 156) = 6 columns for 5 items: all on 1 row, single-column width, no stretch across empty 6th slot
            host.Width = 960;
            window.UpdateLayout();
            var expectedWidth960 = (960d - 8d * 5) / 6d;
            Assert.InRange(Math.Abs(containers[0].Bounds.Width - expectedWidth960), 0, 1.0);
            Assert.InRange(Math.Abs(containers[4].Bounds.Width - expectedWidth960), 0, 1.0);
            Assert.Equal(containers[0].Bounds.Top, containers[4].Bounds.Top, 1);
            Assert.True(containers[4].Bounds.Right < 960d - expectedWidth960 * 0.5);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task CustomLibraryManagerWindow_InitialAndNarrowSizes_HaveNoTextOrControlOverlaps() => avalonia.RunAsync(() =>
    {
        static Rect BoundsInRoot(Visual visual, Visual root)
        {
            var origin = visual.TranslatePoint(new Point(0, 0), root) ?? default;
            return new Rect(origin, visual.Bounds.Size);
        }

        static void AssertNoOverlap(Visual a, Visual b, Visual root, string label)
        {
            var ra = BoundsInRoot(a, root);
            var rb = BoundsInRoot(b, root);
            Assert.True(ra.Width > 0 && ra.Height > 0, $"{label}: A has empty bounds {ra}");
            Assert.True(rb.Width > 0 && rb.Height > 0, $"{label}: B has empty bounds {rb}");
            var inter = ra.Intersect(rb);
            Assert.True(inter.Width <= 0.5 || inter.Height <= 0.5,
                $"{label} overlapped: A={ra}, B={rb}, Intersection={inter}");
        }

        using var vm = new CustomLibraryManagerViewModel(initialTab: LibraryBuildTarget.Artist);
        var longEntry = new EntryListItemViewModel(
            Id: 1,
            Target: LibraryBuildTarget.Artist,
            Name: "梵·醺儿（酒鬼女神的酒诡 · 超长条目名排版压力测试）",
            IsBuilt: true,
            BuiltSampleCount: 547,
            FolderCount: 0,
            FolderImageCount: 0,
            DirectLinkCount: 547,
            CollectionCount: 0,
            CollectionImageCount: 0,
            DedupSampleCount: 547,
            SyncState: RecognitionEntrySyncState.Synced,
            MatchedTagCount: 397,
            NegativeCacheEnabled: true,
            SuppressedCount: 57,
            CachedNegativeCount: 57);

        vm.FilteredEntries.Add(longEntry);
        vm.SelectedEntry = longEntry;
        vm.PreviewCountText = "混合样本预览（去重共 547 张）";
        vm.HasMoreSamples = true;
        vm.LoadMoreSamplesText = "加载更多（剩余 487 张）";
        vm.CalibrationVm.SuppressedVm.HasSuppressedSamples = true;
        vm.CalibrationVm.SuppressedVm.SuppressedCountText = "历史抑制样本（共 57 张 · 可用负缓存 53 张）";

        var window = new CustomLibraryManagerWindow { DataContext = vm };

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);

            var cmbSampleFilter = Assert.IsType<ComboBox>(window.FindControl<ComboBox>("CmbSampleFilter"));
            var txtSampleTip = Assert.IsType<TextBlock>(window.FindControl<TextBlock>("TxtSamplePreviewTip"));
            var txtFolderSub = Assert.IsType<TextBlock>(window.FindControl<TextBlock>("TxtLocalFolderSubtitle"));
            var btnBindFolder = Assert.IsType<Button>(window.FindControl<Button>("BtnBindFolder"));
            var txtColSub = Assert.IsType<TextBlock>(window.FindControl<TextBlock>("TxtCollectionSubtitle"));
            var btnBindCol = Assert.IsType<Button>(window.FindControl<Button>("BtnBindCollection"));
            var titleWrap = Assert.IsType<WrapPanel>(window.FindControl<WrapPanel>("EntryTitleWrapPanel"));
            var headerActions = Assert.IsType<StackPanel>(window.FindControl<StackPanel>("EntryHeaderActionsPanel"));
            var sampleScroller = Assert.IsType<ScrollViewer>(window.FindControl<ScrollViewer>("SamplePreviewScrollViewer"));
            var calibrationPanel = Assert.IsType<EntryCalibrationPanel>(window.FindControl<EntryCalibrationPanel>("CalibrationPanel"));

            Assert.Equal(TextWrapping.Wrap, txtFolderSub.TextWrapping);
            Assert.Equal(TextWrapping.Wrap, txtColSub.TextWrapping);
            Assert.Equal(TextWrapping.Wrap, txtSampleTip.TextWrapping);

            // Check default (1220x820), old cramped (1060x740), and MinSize (880x620)
            foreach (var (w, h) in new[] { (1220d, 820d), (1060d, 740d), (880d, 620d) })
            {
                window.Width = w;
                window.Height = h;
                vm.SwitchRightSubTabCommand.Execute(0);
                vm.IsRenamingSelected = false;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                window.UpdateLayout();

                AssertNoOverlap(cmbSampleFilter, txtSampleTip, window, $"[{w}x{h}] SampleFilter vs Tip");
                AssertNoOverlap(txtFolderSub, btnBindFolder, window, $"[{w}x{h}] LocalFolderSubtitle vs BindBtn");
                AssertNoOverlap(txtColSub, btnBindCol, window, $"[{w}x{h}] CollectionSubtitle vs BindBtn");
                AssertNoOverlap(titleWrap, headerActions, window, $"[{w}x{h}] EntryTitle vs HeaderActions");

                if (w >= 1220 && h >= 820)
                {
                    Assert.True(sampleScroller.Bounds.Height >= 200,
                        $"Expected generous default sample preview viewport height (>= 200), actual={sampleScroller.Bounds.Height:F1}");
                }

                // Inline rename editor must also never collide with right-side action buttons
                vm.BeginRenameSelectedCommand.Execute(null);
                window.UpdateLayout();
                AssertNoOverlap(titleWrap, headerActions, window, $"[{w}x{h}] RenameEditor vs HeaderActions");
                vm.CancelRenameSelectedCommand.Execute(null);

                // Switch to calibration sub-tab and verify sections 3 & 4 headers have zero overlap
                vm.SwitchRightSubTabCommand.Execute(1);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                window.UpdateLayout();

                var dryRunHeader = Assert.IsType<StackPanel>(calibrationPanel.FindControl<StackPanel>("DryRunHeaderTextPanel"));
                var dryRunButtons = Assert.IsType<WrapPanel>(calibrationPanel.FindControl<WrapPanel>("DryRunActionButtonsPanel"));
                var supLeft = Assert.IsType<WrapPanel>(calibrationPanel.FindControl<WrapPanel>("SuppressedHeaderLeftPanel"));
                var supActions = Assert.IsType<StackPanel>(calibrationPanel.FindControl<StackPanel>("SuppressedHeaderActionsPanel"));

                AssertNoOverlap(dryRunHeader, dryRunButtons, window, $"[{w}x{h}] DryRunHeader vs Buttons");
                AssertNoOverlap(supLeft, supActions, window, $"[{w}x{h}] SuppressedHeaderLeft vs Actions");
            }
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task RegularGrid_VirtualizingWaterfallPanel_FillsWidthScalesThumbnailHeightAndResetsInVerticalMode() => avalonia.RunAsync(() =>
    {
        var items = Enumerable.Range(0, 7).Select(i => new ImageViewItem
        {
            FileName = $"img_{i}.jpg",
            FilePath = $@"C:\gallery\img_{i}.jpg",
            Width = 800,
            Height = 600
        }).ToArray();

        VirtualizingWaterfallPanel? panel = null;
        var gallery = new ThumbnailItemsControl
        {
            ItemsSource = items,
            ItemTemplate = new FuncDataTemplate<ImageViewItem>((_, _) =>
            {
                var image = new AsyncThumbnailImage { Name = "GalleryThumbnail", Stretch = Stretch.UniformToFill };
                image.Bind(Layoutable.WidthProperty, image.GetObservable(SmartWaterfallPanel.ItemWidthProperty));
                image.Bind(Layoutable.HeightProperty, image.GetObservable(SmartWaterfallPanel.ItemHeightProperty));

                return new Border
                {
                    Margin = new Thickness(5),
                    Child = new Grid
                    {
                        MinHeight = 80,
                        Children = { image }
                    }
                };
            }),
            ItemsPanel = new FuncTemplate<Panel?>(() =>
            {
                panel = new VirtualizingWaterfallPanel
                {
                    IsPaged = true,
                    Mode = "None",
                    ColumnWidth = 160,
                    GridThumbnailHeight = 160,
                    KeepPadding = false,
                    ViewportBuffer = 400
                };
                return panel;
            })
        };

        var host = new Border
        {
            Width = 900,
            Height = 700,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                Content = gallery
            }
        };

        var window = new Window { Width = 1200, Height = 800, Content = host };

        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            window.UpdateLayout();

            Assert.NotNull(panel);
            // Width = 900, BaseWidth = 160 -> minCell = 170 -> 5 cols -> cell = 180, image = 170x170
            var c0 = Assert.IsAssignableFrom<Control>(gallery.ContainerFromIndex(0));
            var c4 = Assert.IsAssignableFrom<Control>(gallery.ContainerFromIndex(4));
            var c5 = Assert.IsAssignableFrom<Control>(gallery.ContainerFromIndex(5));
            var img0 = c0.GetVisualDescendants().OfType<AsyncThumbnailImage>().Single();
            var imgHost0 = Assert.IsType<Grid>(img0.Parent);

            Assert.Equal(180d, c0.Bounds.Width, 1);
            Assert.Equal(180d, c0.Bounds.Height, 1);
            Assert.Equal(900d, c4.Bounds.Right, 1);
            Assert.Equal(0d, c5.Bounds.Left, 1);
            Assert.Equal(180d, c5.Bounds.Width, 1); // Partial last row stays single-column width
            Assert.Equal(170d, img0.Width, 1);
            Assert.Equal(170d, img0.Height, 1);
            Assert.Equal(170d, imgHost0.Bounds.Width, 1);
            Assert.Equal(170d, imgHost0.Bounds.Height, 1);

            // Widen host from 900 -> 1000 (still 5 cols -> cell = 200, image = 190x190)
            host.Width = 1000;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            window.UpdateLayout();

            Assert.Equal(200d, c0.Bounds.Width, 1);
            Assert.Equal(200d, c0.Bounds.Height, 1);
            Assert.Equal(1000d, c4.Bounds.Right, 1);
            Assert.Equal(190d, img0.Width, 1);
            Assert.Equal(190d, img0.Height, 1);
            Assert.Equal(190d, imgHost0.Bounds.Width, 1);
            Assert.Equal(190d, imgHost0.Bounds.Height, 1);

            // Switching to Vertical waterfall clears fixed grid ItemHeight back to NaN on realized containers
            panel!.Mode = "Vertical";
            panel.GridThumbnailHeight = double.NaN;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            window.UpdateLayout();

            var verticalContainer = Assert.IsAssignableFrom<Control>(gallery.ContainerFromIndex(0));
            var verticalImg = verticalContainer.GetVisualDescendants().OfType<AsyncThumbnailImage>().Single();
            Assert.True(double.IsNaN(SmartWaterfallPanel.GetItemHeight(verticalContainer)));
            Assert.True(double.IsNaN(verticalImg.Height));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task BorderedWaterfallCards_HaveUniformSymmetricPaddingAndConcentricInnerCornerRadius() => avalonia.RunAsync(() =>
    {
        // Verify concentric inner corner radius formula (Option 2A) and UniformToFill (Option 1A)
        static CornerRadius ComputeInnerRadius(double outer, bool keepPadding) =>
            new(outer <= 0 ? 0 : keepPadding ? Math.Max(2, outer - 2) : outer);

        Assert.Equal(new CornerRadius(0), ComputeInnerRadius(0, true));
        Assert.Equal(new CornerRadius(2), ComputeInnerRadius(3, true));
        Assert.Equal(new CornerRadius(2), ComputeInnerRadius(4, true));
        Assert.Equal(new CornerRadius(4), ComputeInnerRadius(6, true));
        Assert.Equal(new CornerRadius(8), ComputeInnerRadius(10, true));
        Assert.Equal(new CornerRadius(6), ComputeInnerRadius(6, false));

        var items = new[]
        {
            new ImageViewItem { FileName = "wide.jpg", FilePath = @"C:\g\wide.jpg", Width = 1600, Height = 900 },
            new ImageViewItem { FileName = "tall.jpg", FilePath = @"C:\g\tall.jpg", Width = 800, Height = 1200 },
            new ImageViewItem { FileName = "sq.jpg", FilePath = @"C:\g\sq.jpg", Width = 1000, Height = 1000 },
            new ImageViewItem { FileName = "w2.jpg", FilePath = @"C:\g\w2.jpg", Width = 1200, Height = 900 }
        };

        VirtualizingWaterfallPanel? panel = null;
        var gallery = new ThumbnailItemsControl
        {
            ItemsSource = items,
            ItemTemplate = new FuncDataTemplate<ImageViewItem>((_, _) =>
            {
                var image = new AsyncThumbnailImage { Name = "GalleryThumbnail", Stretch = Stretch.UniformToFill };
                image.Bind(Layoutable.WidthProperty, image.GetObservable(SmartWaterfallPanel.ItemWidthProperty));
                image.Bind(Layoutable.HeightProperty, image.GetObservable(SmartWaterfallPanel.ItemHeightProperty));

                return new Border
                {
                    Margin = new Thickness(5),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Child = new Border
                    {
                        Name = "InnerClipBorder",
                        Margin = new Thickness(3),
                        CornerRadius = new CornerRadius(4),
                        ClipToBounds = true,
                        Child = new Grid { MinHeight = 80, Children = { image } }
                    }
                };
            }),
            ItemsPanel = new FuncTemplate<Panel?>(() =>
            {
                panel = new VirtualizingWaterfallPanel
                {
                    IsPaged = true,
                    Mode = "Vertical",
                    ColumnWidth = 180,
                    GridThumbnailHeight = double.NaN,
                    KeepPadding = true,
                    ViewportBuffer = 400
                };
                return panel;
            })
        };

        var host = new Border
        {
            Width = 720, // 4 cols * 180
            Height = 700,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                Content = gallery
            }
        };

        var window = new Window { Width = 900, Height = 800, Content = host };

        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            window.UpdateLayout();

            // Vertical mode with KeepPadding = true: every card's inner clip border is inset by exactly 9px on all 4 sides
            // and its inner aspect ratio matches the image's true aspect ratio (zero extra top/bottom white bars).
            for (int i = 0; i < items.Length; i++)
            {
                var container = Assert.IsAssignableFrom<Control>(gallery.ContainerFromIndex(i));
                var innerBorder = container.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "InnerClipBorder");
                var inset = innerBorder.TranslatePoint(default, container)!.Value;
                Assert.Equal(9d, inset.X, 1);
                Assert.Equal(9d, inset.Y, 1);
                Assert.Equal(container.Bounds.Width - 18d, innerBorder.Bounds.Width, 1);
                Assert.Equal(container.Bounds.Height - 18d, innerBorder.Bounds.Height, 1);

                var expectedAspect = (double)items[i].Width / items[i].Height;
                var actualAspect = innerBorder.Bounds.Width / innerBorder.Bounds.Height;
                Assert.InRange(Math.Abs(actualAspect - expectedAspect), 0, 0.03);
            }

            // Switch to Horizontal waterfall with KeepPadding = true: exact 9px inset on all 4 sides & zero extra left/right bars
            panel!.Mode = "Horizontal";
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            window.UpdateLayout();

            for (int i = 0; i < items.Length; i++)
            {
                var container = Assert.IsAssignableFrom<Control>(gallery.ContainerFromIndex(i));
                var innerBorder = container.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "InnerClipBorder");
                var inset = innerBorder.TranslatePoint(default, container)!.Value;
                Assert.Equal(9d, inset.X, 1);
                Assert.Equal(9d, inset.Y, 1);
                Assert.Equal(container.Bounds.Width - 18d, innerBorder.Bounds.Width, 1);
                Assert.Equal(container.Bounds.Height - 18d, innerBorder.Bounds.Height, 1);

                var expectedAspect = (double)items[i].Width / items[i].Height;
                var actualAspect = innerBorder.Bounds.Width / innerBorder.Bounds.Height;
                Assert.InRange(Math.Abs(actualAspect - expectedAspect), 0, 0.03);
            }
        }
        finally
        {
            window.Close();
        }
    });
}
