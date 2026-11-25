using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.Core.Messages;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Catalog;
using ImageManager.App.Controls;
using ImageManager.App.Gallery;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.App.Views.Settings;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel Vm => (MainWindowViewModel)DataContext!;

    private readonly HoverPreviewController _hoverPreviewController;
    private readonly TagEditDialogCoordinator _tagEditDialogs;
    private readonly SettingsDialogCoordinator _settingsDialogs;
    private readonly VirtualFolderAndCardController _virtualAndCards;
    private readonly FolderBatchMenuCoordinator _folderBatchMenu;
    private readonly MediaContextActionCoordinator _mediaActions;

    private readonly DispatcherTimer _scrollIdleTimer;
    private long _lastScrollActivity;
    private readonly SmoothScrollMotion _wheelMotion = new();
    private readonly WheelAnimationDiagnostics? _wheelDiagnostics = WheelAnimationDiagnostics.CreateIfEnabled();
    private readonly Action<TimeSpan> _wheelFrameCallback;
    private long _wheelMotionTimestamp;
    private bool _wheelFramePending;
    private CancellationTokenSource? _continuousModeCts;
    private CancellationTokenSource? _continuousReflowCts;
    private readonly DispatcherTimer _continuousResizeTimer;
    private VirtualizingWaterfallPanel? _continuousWaterfallPanel;
    private VirtualizingWaterfallPanel? _pagedWaterfallPanel;
    private bool _pagedViewportUpdatePending;
    private ResponsiveFolderGridPanel? _folderGridPanel;
    private bool _folderViewportUpdatePending;
    private ImageDisplayRange _continuousVisibleRange;
    private ContinuousScrollDirection _continuousScrollDirection;
    private int _continuousResizeAnchorIndex;
    private double _continuousResizeRequestedWidth;
    private ContinuousResizeAnchor? _continuousResizeAnchor;
    private double? _restoredContinuousOffset;
    private bool _continuousInitialLayoutRunning;
    private bool _windowCloseStarted;
    private bool _windowCloseReady;
    private static readonly DataFormat<string> InternalMediaDragFormat =
        DataFormat.CreateStringApplicationFormat("image-manager-media-drag");
    private string? _internalMediaDragKey;
    private IReadOnlyCollection<MediaReference>? _internalMediaDragSelection;
    private bool _folderNavigationShortcutRunning;

    private sealed record ContinuousResizeAnchor(
        ContinuousImageItemSource Source, string Path, int Index, double RelativeY);

    public MainWindow()
    {
        InitializeComponent();
        _tagEditDialogs = new TagEditDialogCoordinator(this, () => Vm);
        _settingsDialogs = new SettingsDialogCoordinator(this, () => Vm);
        _virtualAndCards = new VirtualFolderAndCardController(
            this, LstFolders, LstVirtualFolders, () => Vm, () => _windowCloseStarted,
            GetInternalDragSelection, folder => _rightClickedFolder = folder);
        _folderBatchMenu = new FolderBatchMenuCoordinator(
            this, () => DataContext as MainWindowViewModel, () => Vm, () => GetContextMenuFolder(null),
            new FolderMenuItems(
                FolderCollapseBranchMenu, FolderAutoTagMenu, FolderCharacterMenu, FolderArtistMenu,
                FolderStopArtistMenu, MenuMatchAllArtistsItem, MenuStopAllArtistsItem, FolderClearTagsMenu,
                FolderVideoMenu, FolderStopVideoMenu, FolderPrewarmThumbnailsMenu, FolderStopPrewarmThumbnailsMenu));
        _mediaActions = new MediaContextActionCoordinator(
            this, () => Vm, () => _windowCloseStarted, FindActiveFileIndex,
            (item, placement) => EditTagForItemAsync(item, placement),
            EditTagsForItemsAsync,
            OpenRegionSearchAsync,
            OpenRegionImageSearchAsync,
            SearchSimilarForFileAsync,
            _virtualAndCards.TryOpenFolderPathAsync,
            owner => _virtualAndCards.CreateVirtualFolderAsync(owner, null),
            _virtualAndCards.ReportVirtualFolderError);
        _hoverPreviewController = new HoverPreviewController(
            this, RootGrid, HoverPreviewHost, HoverPreviewContent,
            () => DataContext as MainWindowViewModel,
            path => _mediaActions.IsSourceAvailable(path));

        InitializeRegionSearch();
        DetailsPaneView.ActionRequested += OnDetailAction;
        _wheelFrameCallback = OnWheelAnimationFrame;
        _continuousResizeTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16),
            DispatcherPriority.Background,
            OnContinuousResizeTimerTick);
        SizeChanged += OnWindowSizeChanged;
        AddHandler(InputElement.KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        BackRequested += OnWindowBackRequested;
        ThumbnailScrollViewer.AddHandler(ScrollViewer.PointerWheelChangedEvent,
            OnThumbnailScrollWheel, RoutingStrategies.Tunnel);
        ThumbnailScrollViewer.AddHandler(PointerPressedEvent, OnThumbnailScrollPointerPressed, RoutingStrategies.Tunnel);
        ThumbnailScrollViewer.ScrollChanged += OnThumbnailScrollChanged;
        _scrollIdleTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background,
            OnScrollIdleTimerTick);
        ItemsImages.LayoutUpdated += OnPagedItemsImagesLayoutUpdated;
        ItemsFolders.LayoutUpdated += OnFolderItemsLayoutUpdated;
        ContinuousItemsImages.LayoutUpdated += OnContinuousItemsImagesLayoutUpdated;
        LstFolders.AddHandler(InputElement.PointerPressedEvent,
            (_, e) =>
            {
                if (!e.GetCurrentPoint(LstFolders).Properties.IsRightButtonPressed) return;
                e.Handled = true;
                var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
                _rightClickedFolder = item?.DataContext as ViewModels.FolderTreeNode;
            },
            RoutingStrategies.Tunnel);
        LstFolders.AddHandler(InputElement.KeyDownEvent, OnFolderTreeKeyDown, RoutingStrategies.Tunnel);
        LstVirtualFolders.AddHandler(InputElement.KeyDownEvent, OnVirtualFolderTreeKeyDown, RoutingStrategies.Tunnel);
        LstVirtualFolders.AddHandler(DragDrop.DragLeaveEvent, (_, _) => _virtualAndCards.SetVirtualDropTarget(null));
        Closed += (_, _) => Vm.CancelActiveBackgroundTasks();
    }

    protected override async void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        Vm.PropertyChanged += OnViewModelPropertyChanged;
        Vm.DetailsPane.PropertyChanged += OnDetailPanePropertyChanged;
        Vm.ContinuousDisplayRefreshRequested += ApplyDisplayModeAsync;
        Vm.PageManager.UseViewportLoading = true;
        Vm.PageManager.ThumbnailRefreshRequested += RefreshPagedViewportThumbnails;
        await Vm.InitializeAsync();
        if (_windowCloseStarted)
            return;
        await _virtualAndCards.SyncVirtualTreeSelectionAsync();

        OnlineSearchHelper.SetTempDir(Path.Combine(Vm.AppSettings.DiskCacheDirectory, "search_temp"));
        OnlineSearchHelper.CleanupOldTempFiles();

        Vm.ScrollRestoreRequested += OnScrollRestore;
        Vm.ScrollToSelectedRequested += OnScrollToSelected;
        Vm.ScrollSearchResultsToTopRequested += OnScrollSearchResultsToTop;
        Vm.TreeScrollToNodeRequested += OnTreeScrollToNode;
        if (Vm.SelectedFolderNode is { } startupNode)
            Dispatcher.UIThread.Post(() =>
            {
                if (!_windowCloseStarted && ReferenceEquals(Vm.SelectedFolderNode, startupNode))
                    OnTreeScrollToNode(startupNode);
            }, DispatcherPriority.Loaded);
        AttachContinuousWaterfallPanelWhenAvailable();
        AttachPagedWaterfallPanelWhenAvailable();
        AttachFolderGridPanelWhenAvailable();

        // Restore startup size
        if (Vm.AppSettings.StartupWidth > 0) Width = Vm.AppSettings.StartupWidth;
        if (Vm.AppSettings.StartupHeight > 0) Height = Vm.AppSettings.StartupHeight;
        ApplyWorkspaceGeometry(ClientSize.Width, ClientSize.Height);

        _settingsDialogs.ApplyWallpaper();

        // UI 心跳日志：检测 UI 线程是否被阻塞
        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            var elapsed = sw.ElapsedMilliseconds;
            sw.Restart();
            if (elapsed > 2500)
                PerfLogger.Log($"[HEARTBEAT] UI THREAD BLOCKED! gap={elapsed}ms (expected ~2000ms)");
        });
        timer.Start();
    }

    // ==================== Keyboard Shortcuts ====================

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is MainWindowViewModel { IsRegionSearchActive: true })
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (RegionLimitButton.Flyout?.IsOpen == true) RegionLimitButton.Flyout.Hide();
                else if (Vm.DetailsPane.IsOpen)
                    SetRegionDetailsPaneOpen(false);
                else await ExitRegionSearchAsync();
                return;
            }
            if (RegionSearchEditor.IsKeyboardFocusWithin) return;
            if (e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control && e.Source is not TextBox)
            {
                e.Handled = true;
                await RegionSearchEditor.PasteImageAsync();
                return;
            }
        }
        if ((e.Key == Key.Back && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Alt) ||
            (e.Key == Key.BrowserBack && e.KeyModifiers == KeyModifiers.None))
        {
            // Both the routed source and the focus owner can sit inside a control template.
            if (UsesOwnFolderNavigationInput(e.Source) ||
                UsesOwnFolderNavigationInput(FocusManager?.GetFocusedElement()))
                return;

            await RunFolderNavigationShortcutAsync(e, goToParent: e.KeyModifiers == KeyModifiers.Alt);
            return;
        }

        if (e.Source is Visual source &&
            (ReferenceEquals(source, PreviewToggle) || ReferenceEquals(source, RegionPreviewToggle) ||
             source.FindAncestorOfType<DetailPreviewPane>(includeSelf: true) is not null ||
             source.FindAncestorOfType<ResponsiveBreadcrumbBar>(includeSelf: true) is not null ||
             ReferenceEquals(source, DetailSplitter) ||
             source is Control control && (control.Classes.Contains("detail-pane-menu-item") ||
                                           control.Classes.Contains("breadcrumb-menu-item"))))
            return;

        if (e.Key == Key.Escape)
            CloseHoverPreview();

        // Don't intercept shortcuts when user is typing in a text field
        if (e.Source is TextBox)
            return;

        // Ctrl+C — copy selected images to clipboard
        if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            await _mediaActions.CopySelectedImagesToClipboardAsync();
            return;
        }

        // Delete key — delete selected images
        if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            var selectedPaths = _mediaActions.GetSelectedFilePaths();
            if (selectedPaths.Count > 0)
                await _mediaActions.DeleteSelectedFilesAsync(selectedPaths);
            return;
        }

        // Ctrl+A — select all images on current page
        if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            // Preserve paged-mode behavior: Ctrl+A selects the current page only.
            Vm.ReplaceSelectedFiles(Vm.Images.Select(img => img.FilePath));
            return;
        }

        // Ctrl+Shift+G — force GC + LOH compaction + show memory stats (debug)
        if (e.Key == Key.G && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            var memBefore = GC.GetTotalMemory(false);
            var privBefore = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576.0;
            MemoryPressureMonitor.CompactLoh(force: true);
            var memAfter = GC.GetTotalMemory(false);
            var privAfter = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576.0;
            Vm.StatusText = $"GC: Heap {memBefore/1048576:F0}→{memAfter/1048576:F0}MB | " +
                $"Private {privBefore:F0}→{privAfter:F0}MB | " +
                $"FragScore {MemoryPressureMonitor.FragmentationScore:F1} " +
                $"({MemoryPressureMonitor.Current})";
            return;
        }

        // Only handle modifier+key combos (Ctrl+X, Ctrl+Shift+X, etc.) for IME compatibility
        if (e.KeyModifiers == KeyModifiers.None)
            return;

        var gesture = KeyGestureHelper.KeyEventArgsToGesture(e);
        var bindings = Vm.AppSettings.ShortcutBindings;
        var configured = bindings?.GetValueOrDefault("EditTag", "Ctrl+T");
        if (!string.Equals(gesture, configured, StringComparison.OrdinalIgnoreCase))
            return;

        e.Handled = true;

        // Find target image: hovered > first selected
        var target = _lastHoveredItem
            ?? MediaContextActionCoordinator.CreateTemporaryImageItems(_mediaActions.GetSelectedFilePaths()).FirstOrDefault();
        if (target == null)
            return;

        await EditTagForItemAsync(target);
    }

    private async void OnWindowBackRequested(object? sender, RoutedEventArgs e)
    {
        if (UsesOwnFolderNavigationInput(FocusManager?.GetFocusedElement())) return;
        await RunFolderNavigationShortcutAsync(e, goToParent: false);
    }

    private async Task RunFolderNavigationShortcutAsync(RoutedEventArgs e, bool goToParent)
    {
        if (_windowCloseStarted || DataContext is not MainWindowViewModel { CanUseFolderNavigationShortcuts: true } vm)
            return;

        e.Handled = true;
        if (_folderNavigationShortcutRunning) return;

        _folderNavigationShortcutRunning = true;
        try
        {
            if (goToParent)
                await vm.NavigateToParentAsync();
            else
                await vm.NavigateBackAsync();
        }
        catch (OperationCanceledException)
        {
            // A newer navigation or window shutdown can supersede this request.
        }
        catch (Exception ex)
        {
            _virtualAndCards.ReportVirtualFolderError(goToParent ? "返回上一级失败" : "返回上一位置失败", ex);
        }
        finally
        {
            _folderNavigationShortcutRunning = false;
        }
    }

    private bool UsesOwnFolderNavigationInput(object? element)
    {
        static bool OwnsInput(object item) => item is TextBox or AutoCompleteBox or NumericUpDown or
            MenuBase or MenuItem or Popup or OverlayLayer or ComboBox { IsDropDownOpen: true };

        if (element is Visual visual &&
            (TopLevel.GetTopLevel(visual) is { } topLevel && !ReferenceEquals(topLevel, this) ||
             visual.GetSelfAndVisualAncestors().Any(OwnsInput)))
            return true;

        return element is ILogical logical && logical.GetSelfAndLogicalAncestors().Any(OwnsInput);
    }

    private void OnThumbnailScrollWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || !double.IsFinite(e.Delta.Y))
            return;

        CloseHoverPreview();
        _continuousResizeAnchor = null;
        BeginScrollActivity();
        // Ctrl+Wheel = zoom
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            StopWheelAnimation("zoom");
            e.Handled = true;
            double step = e.Delta.Y > 0 ? 0.5 : -0.5;
            Vm.ZoomTick = Math.Clamp(Vm.ZoomTick + step, 1, 10);
            return;
        }

        e.Handled = true;

        var viewer = ThumbnailScrollViewer;
        var maxY = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
        if (maxY <= 0)
        {
            StopWheelAnimation("no-scroll-range");
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_wheelMotion.ObserveExternalOffset(viewer.Offset.Y))
        {
            _wheelDiagnostics?.Complete("external-offset", viewer.Offset.Y);
            _wheelMotionTimestamp = now;
        }

        AdvanceWheelMotion(now, maxY);
        var distance = -e.Delta.Y * 400;
        _wheelMotion.ScrollBy(distance, maxY);
        _wheelDiagnostics?.RecordInput(now, distance);
        if (_wheelMotion.NeedsFrame)
            RequestWheelFrame();
        else
            _wheelDiagnostics?.Complete("at-boundary", viewer.Offset.Y);
    }

    private void OnThumbnailScrollPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source ||
            (source is not ScrollBar && source.FindAncestorOfType<ScrollBar>() is null))
            return;

        StopWheelAnimation("scrollbar");
        _continuousResizeAnchor = null;
        BeginScrollActivity();
    }

    private void RequestWheelFrame()
    {
        if (_wheelFramePending)
            return;

        _wheelFramePending = true;
        RequestAnimationFrame(_wheelFrameCallback);
    }

    private void OnWheelAnimationFrame(TimeSpan _)
    {
        _wheelFramePending = false;
        var viewer = ThumbnailScrollViewer;
        var before = viewer.Offset.Y;
        if (_wheelMotion.ObserveExternalOffset(before))
        {
            _wheelDiagnostics?.Complete("external-offset", before);
            return;
        }
        if (!_wheelMotion.NeedsFrame)
            return;

        var now = Stopwatch.GetTimestamp();
        var maxY = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
        AdvanceWheelMotion(now, maxY);
        if (before != _wheelMotion.Position)
            viewer.Offset = new Vector(viewer.Offset.X, _wheelMotion.Position);
        var applied = viewer.Offset.Y;
        _wheelMotion.RecordAppliedOffset(applied);
        _wheelDiagnostics?.RecordFrame(now, applied - before);

        if (_wheelMotion.NeedsFrame)
            RequestWheelFrame();
        else
            _wheelDiagnostics?.Complete("settled", applied);
    }

    private void AdvanceWheelMotion(long now, double maximumOffset)
    {
        var elapsed = _wheelMotionTimestamp == 0
            ? TimeSpan.Zero
            : Stopwatch.GetElapsedTime(_wheelMotionTimestamp, now);
        _wheelMotionTimestamp = now;
        _wheelMotion.Advance(elapsed, maximumOffset);
    }

    private void StopWheelAnimation(string reason = "interrupted")
    {
        var offset = ThumbnailScrollViewer.Offset.Y;
        _wheelMotion.Reset(offset);
        _wheelMotionTimestamp = 0;
        _wheelDiagnostics?.Complete(reason, offset);
    }

    private void OnThumbnailScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, ThumbnailScrollViewer))
            return;

        if (e.OffsetDelta != default)
        {
            BeginScrollActivity();
            if (e.ExtentDelta == default && e.ViewportDelta == default &&
                _restoredContinuousOffset != ThumbnailScrollViewer.Offset.Y)
                _continuousResizeAnchor = null;
            _restoredContinuousOffset = null;
        }

        if (Math.Abs(e.ViewportDelta.X) >= 0.01 &&
            DataContext is MainWindowViewModel { DisplayMode: ImageDisplayMode.Continuous } &&
            GetContinuousContainerWidth() > 0)
            QueueContinuousGeometryReflow(GetContinuousAnchorIndex());
    }

    private void BeginScrollActivity()
    {
        MemoryPressureMonitor.NotifyInteraction();
        Vm.NotifyGalleryInteraction();
        _lastScrollActivity = Stopwatch.GetTimestamp();
        if (_scrollIdleTimer.IsEnabled)
            return;

        Vm.PageManager.SetScrollActivity(true);
        _scrollIdleTimer.Start();
    }

    private void OnScrollIdleTimerTick(object? sender, EventArgs e)
    {
        if (Stopwatch.GetElapsedTime(_lastScrollActivity).TotalMilliseconds < 350)
            return;
        _scrollIdleTimer.Stop();
        Vm.PageManager.SetScrollActivity(false);
    }

    // ==================== Folder Panel ====================

    private async void BtnAddFolder_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.AddFolderWithPickerAsync();

    private async void BtnRemoveFolder_Click(object? sender, RoutedEventArgs e) =>
        await Vm.RemoveFolderCommand.ExecuteAsync(null);

    private async void LstFolders_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        CloseHoverPreview();
        if (Vm._isProgrammaticFolderSelection) return;
        Vm.ClearSearchHighlight();
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is FolderTreeNode folder)
            await _settingsDialogs.OpenFolderOrRelocateAsync(folder);
    }

    // ==================== Folder Search ====================

    private void TxtFolderSearch_GotFocus(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Vm.FolderSearchText))
            Vm.IsFolderSearchPopupOpen = Vm.FolderSearchSuggestions.Count > 0;
    }

    private void FolderSuggestion_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is FolderTreeNode folder)
            Vm.SelectFolderSuggestionCommand.Execute(folder);
    }

    private async void LstVirtualFolders_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_virtualAndCards.IsSyncingVirtualTreeSelection || e.AddedItems.Count == 0) return;
        if (e.AddedItems[0] is not VirtualFolderTreeNode { Id: > 0 } node)
        {
            await _virtualAndCards.SyncVirtualTreeSelectionAsync();
            return;
        }
        CloseHoverPreview();
        await _virtualAndCards.NavigateToVirtualFolderAsync(node.Id);
    }

    private void OnFolderTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None ||
            e.Key is not (Key.Left or Key.Right) ||
            UsesOwnFolderNavigationInput(e.Source) ||
            UsesOwnFolderNavigationInput(FocusManager?.GetFocusedElement()) ||
            LstFolders.SelectedItem is not ViewModels.FolderTreeNode node)
            return;

        e.Handled = true;
        if (e.Key == Key.Right)
        {
            if (!node.IsExpanded && node.HasExpander)
            {
                node.IsExpanded = true;
                return;
            }

            if (node.IsExpanded &&
                node.Children.FirstOrDefault(c => !ViewModels.FolderTreeNode.IsPlaceholderNode(c)) is { } firstChild)
            {
                LstFolders.SelectedItem = firstChild;
                ScrollTreeItemIntoViewAndFocus(LstFolders, firstChild);
            }
            return;
        }

        if (node.IsExpanded)
        {
            node.IsExpanded = false;
            return;
        }

        if (node.Depth > 0 &&
            FindParentInFlattenedTree(Vm.FlattenedFolderTree, node, n => n.Depth) is { } parent)
        {
            LstFolders.SelectedItem = parent;
            ScrollTreeItemIntoViewAndFocus(LstFolders, parent);
        }
    }

    private void OnVirtualFolderTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None ||
            e.Key is not (Key.Left or Key.Right) ||
            UsesOwnFolderNavigationInput(e.Source) ||
            UsesOwnFolderNavigationInput(FocusManager?.GetFocusedElement()) ||
            LstVirtualFolders.SelectedItem is not VirtualFolderTreeNode node)
            return;

        e.Handled = true;
        if (e.Key == Key.Right)
        {
            if (!node.IsExpanded && node.HasExpander)
            {
                node.IsExpanded = true;
                return;
            }

            if (node.IsExpanded &&
                node.Children.FirstOrDefault(c => !c.IsPlaceholder) is { } firstChild)
            {
                LstVirtualFolders.SelectedItem = firstChild;
                ScrollTreeItemIntoViewAndFocus(LstVirtualFolders, firstChild);
            }
            return;
        }

        if (node.IsExpanded)
        {
            node.IsExpanded = false;
            return;
        }

        if (node.Depth > 0 &&
            FindParentInFlattenedTree(Vm.FlattenedVirtualFolderTree, node, n => n.Depth) is { } parent)
        {
            LstVirtualFolders.SelectedItem = parent;
            ScrollTreeItemIntoViewAndFocus(LstVirtualFolders, parent);
        }
    }

    private static TNode? FindParentInFlattenedTree<TNode>(
        IReadOnlyList<TNode> nodes,
        TNode target,
        Func<TNode, int> getDepth) where TNode : class
    {
        var targetDepth = getDepth(target);
        if (targetDepth <= 0) return null;

        var index = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (ReferenceEquals(nodes[i], target))
            {
                index = i;
                break;
            }
        }

        for (var i = index - 1; i >= 0; i--)
        {
            if (getDepth(nodes[i]) == targetDepth - 1)
                return nodes[i];
        }
        return null;
    }

    private static void ScrollTreeItemIntoViewAndFocus(ListBox listBox, object item)
    {
        listBox.ScrollIntoView(item);
        listBox.UpdateLayout();
        var container = listBox.ContainerFromItem(item);
        container?.BringIntoView();
        container?.Focus();
    }

    private void CollapseFolderBranch_Click(object? sender, RoutedEventArgs e)
    {
        if (GetContextMenuFolder(sender) is not { } node) return;
        VirtualFolderAndCardController.CollapseBranch(node, n => n.Children, n => n.IsExpanded = false);
    }

    private void VirtualFolderContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu) _virtualAndCards.VirtualFolderContextMenuOpened(menu);
    }

    private void CollapseVirtualFolderBranch_Click(object? sender, RoutedEventArgs e) =>
        _virtualAndCards.CollapseVirtualFolderBranch(sender);

    private async void CreateVirtualRoot_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.CreateVirtualFolderAsync(this, null);

    private async void CreateVirtualChild_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.CreateVirtualChildAsync(sender);

    private async void RenameVirtualFolder_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.RenameVirtualFolderAsync(sender);

    private async void DeleteVirtualFolder_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.DeleteVirtualFolderAsync(sender);

    private void LstFolders_DragOver(object? sender, Avalonia.Input.DragEventArgs e) =>
        _virtualAndCards.OnFoldersDragOver(sender, e);

    private async void LstFolders_Drop(object? sender, Avalonia.Input.DragEventArgs e) =>
        await _virtualAndCards.OnFoldersDropAsync(sender, e);

    private IReadOnlyCollection<MediaReference>? GetInternalDragSelection(DragEventArgs e) =>
        _internalMediaDragKey != null && e.DataTransfer.TryGetValue(InternalMediaDragFormat) == _internalMediaDragKey
            ? _internalMediaDragSelection : null;

    // ==================== Toolbar Buttons ====================

    private async void BtnSelectFolder_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.SelectAndLoadFolderAsync();

    private void BtnSaveData_Click(object? sender, RoutedEventArgs e) =>
        _ = Vm.SaveSettingsAsync();

    private async void MenuDetectDuplicates_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.SelectAndDetectDuplicatesAsync();

    // ==================== Menu Handlers ====================

    private async void MenuSetMainSize_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowMainSizeSettingsAsync();

    private async void MenuSetPreviewSize_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowPreviewSizeSettingsAsync();

    private void MenuAiRecommend_Click(object? sender, RoutedEventArgs e) =>
        _settingsDialogs.ShowAiRecommend();

    private int FindActiveFileIndex(string filePath) =>
        Vm.ActiveFileList.FindIndex(path => string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase));

    private void SetLastSelectedIndex(string filePath)
    {
        var index = FindActiveFileIndex(filePath);
        if (index >= 0)
            _lastSelectedIndex = index;
    }

    private IEnumerable<(ImageViewItem Item, Control Container)> GetVisibleThumbnailContainers()
    {
        var panel = Vm.DisplayMode == ImageDisplayMode.Paged
            ? _pagedWaterfallPanel
            : _continuousWaterfallPanel;
        if (panel is null)
            yield break;
        foreach (var container in panel.RealizedControls)
        {
            if (container.DataContext is ImageViewItem item)
                yield return (item, container);
        }
    }

    // ==================== Box Selection ====================

    private bool _isDraggingSelection;
    private Point _selectionStartPoint;

    private FolderViewItem? _selectedFolderCard;

    private void ClearSelectedFolderCard()
    {
        if (_selectedFolderCard == null) return;
        _selectedFolderCard.IsSelected = false;
        _selectedFolderCard = null;
    }

    private void SelectFolderCard(FolderViewItem folder)
    {
        if (ReferenceEquals(_selectedFolderCard, folder)) return;
        ClearSelectedFolderCard();
        _selectedFolderCard = folder;
        folder.IsSelected = true;
        Vm.ReplaceSelectedFiles(Array.Empty<string>());
        if (folder.VirtualFolderId is { } virtualId) Vm.FocusVirtualFolder(virtualId);
        else Vm.FocusDetailFolder(folder.FolderPath);
    }

    private void ImagePanelHost_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        CloseHoverPreview();
        // Only start box selection if clicked on empty area (not on a thumbnail Border)
        var source = e.Source as Avalonia.Controls.Control;
        while (source != null)
        {
            if (source is Avalonia.Controls.Border b &&
                (b.DataContext is ImageViewItem || b.DataContext is FolderViewItem))
                return; // Thumbnail/folder card handlers own their pointer gestures.
            source = source.Parent as Avalonia.Controls.Control;
        }

        // Dismiss tag search popup when clicking on blank area
        Vm.DismissTagSearchSuggestions();
        RootGrid.Focus();

        var point = e.GetCurrentPoint(ImagePanelHost);
        if (!point.Properties.IsLeftButtonPressed) return;

        _isDraggingSelection = true;
        e.Pointer.Capture(ImagePanelHost);
        _selectionStartPoint = e.GetPosition(ImagePanelHost);

        // Clear the canonical selection; recycled continuous items project this on realization.
        Vm.ReplaceSelectedFiles(Array.Empty<string>());
        ClearSelectedFolderCard();

        SelectionRectangle.IsVisible = true;
        SelectionRectangle.Width = 0;
        SelectionRectangle.Height = 0;
        SelectionRectangle.Margin = new Avalonia.Thickness(_selectionStartPoint.X, _selectionStartPoint.Y, 0, 0);
        e.Handled = true;
    }

    private void ImagePanelHost_PointerMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (!_isDraggingSelection) return;

        var current = e.GetPosition(ImagePanelHost);
        double x = Math.Min(_selectionStartPoint.X, current.X);
        double y = Math.Min(_selectionStartPoint.Y, current.Y);
        double w = Math.Abs(current.X - _selectionStartPoint.X);
        double h = Math.Abs(current.Y - _selectionStartPoint.Y);

        SelectionRectangle.Margin = new Avalonia.Thickness(x, y, 0, 0);
        SelectionRectangle.Width = w;
        SelectionRectangle.Height = h;

        var selRect = new Rect(x, y, w, h);

        if (Vm.DisplayMode == ImageDisplayMode.Paged)
        {
            if (_pagedWaterfallPanel is { IsPagedViewportCurrent: true } pagedPanel &&
                ImagePanelHost.TranslatePoint(selRect.TopLeft, pagedPanel) is { } pagedTopLeft)
            {
                var pagedSelection = new Rect(pagedTopLeft, selRect.Size);
                Vm.ReplaceSelectedFiles(pagedPanel.GetPagedItemsIntersecting(pagedSelection).Select(item => item.FilePath));
            }
            e.Handled = true;
            return;
        }

        // Hit-test only realized containers. Do not enumerate the continuous item source.
        var selectedPaths = new List<string>();
        foreach (var (img, container) in GetVisibleThumbnailContainers())
        {
            try
            {
                var transform = container.TransformToVisual(ImagePanelHost);
                if (transform == null) continue;
                var topLeft = transform.Value.Transform(new Point(0, 0));
                var itemRect = new Rect(topLeft, new Size(container.Bounds.Width, container.Bounds.Height));
                bool intersect = selRect.Intersects(itemRect);
                if (intersect)
                    selectedPaths.Add(img.FilePath);
            }
            catch { }
        }
        Vm.ReplaceSelectedFiles(selectedPaths);

        e.Handled = true;
    }

    private void ImagePanelHost_PointerReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (!_isDraggingSelection) return;
        _isDraggingSelection = false;
        e.Pointer.Capture(null);
        SelectionRectangle.IsVisible = false;
        e.Handled = true;
    }

    // ==================== Thumbnail Click / Multi-Select ====================

    private async void Thumbnail_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (sender is not Avalonia.Controls.Border border) return;
        if (border.DataContext is not ImageViewItem item) return;

        ClearSelectedFolderCard();

        CloseHoverPreview();

        // Dismiss tag search popup when clicking on an image
        Vm.DismissTagSearchSuggestions();
        RootGrid.Focus();

        // Store for potential drag-drop initiation
        _dragPressArgs = e;
        _lastClickScreenPos = e.GetPosition(this); // Relative to window for TagEdit positioning

        var point = e.GetCurrentPoint(border);

        // Middle mouse button: open tag editor for this image
        if (point.Properties.IsMiddleButtonPressed)
        {
            var selectedPaths = _mediaActions.GetSelectedFilePaths();
            if (selectedPaths.Count > 1 && Vm.IsFileSelected(item.FilePath))
                await EditTagsForItemsAsync(await _mediaActions.CreateTemporaryImageItemsAsync(selectedPaths, loadTags: true));
            else
                await EditTagForItemAsync(item);
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;

        bool ctrl = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift);

        if (ctrl)
        {
            // Toggle selection
            Vm.SetFileSelected(item.FilePath, !Vm.IsFileSelected(item.FilePath));
            if (Vm.IsFileSelected(item.FilePath))
                Vm.FocusDetailFile(item.FilePath);
            SetLastSelectedIndex(item.FilePath);
        }
        else if (shift && _lastSelectedIndex >= 0)
        {
            // Shift range selection from anchor to clicked item
            int clickedIdx = FindActiveFileIndex(item.FilePath);
            if (clickedIdx < 0) return;
            int start = Math.Min(_lastSelectedIndex, clickedIdx);
            int end = Math.Max(_lastSelectedIndex, clickedIdx);
            Vm.ReplaceSelectedFiles(Vm.ActiveFileList.Skip(start).Take(end - start + 1));
            Vm.FocusDetailFile(item.FilePath);
        }
        else
        {
            bool multiSelected = Vm.SelectedFilePaths.Count > 1;
            if (multiSelected && Vm.IsFileSelected(item.FilePath))
            {
                // Defer single-select to pointer release (allow drag to cancel)
                _pendingClick = item;
            }
            else
            {
                Vm.ReplaceSelectedFiles(new[] { item.FilePath });
                Vm.FocusDetailFile(item.FilePath);
                SetLastSelectedIndex(item.FilePath);
            }
        }
    }

    private void Thumbnail_PointerReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (_pendingClick == null) return;
        if (sender is not Avalonia.Controls.Border border) return;
        if (border.DataContext is not ImageViewItem item) return;
        if (item != _pendingClick) return;

        Vm.ReplaceSelectedFiles(new[] { item.FilePath });
        Vm.FocusDetailFile(item.FilePath);
        SetLastSelectedIndex(item.FilePath);
        _pendingClick = null;
    }

    // ==================== Drag Thumbnail to Explorer / QQ / Browser ====================

    // Store PointerPressedEventArgs for DoDragDropAsync
    private Avalonia.Input.PointerPressedEventArgs? _dragPressArgs;
    private Point? _lastClickScreenPos;
    private ImageViewItem? _lastHoveredItem;
    private ImageViewItem? _pendingClick;
    private int _lastSelectedIndex = -1;

    private void Thumbnail_PointerEntered(object? sender, PointerEventArgs e) =>
        _hoverPreviewController.OnThumbnailPointerEntered(sender, e);

    private void Thumbnail_PointerExited(object? sender, PointerEventArgs e) =>
        _hoverPreviewController.OnThumbnailPointerExited(sender, e);

    private void CloseHoverPreview() => _hoverPreviewController.Close();

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.CurrentLocation) or nameof(MainWindowViewModel.VirtualFolderTree))
            _ = _virtualAndCards.SyncVirtualTreeSelectionAsync();

        if (e.PropertyName == nameof(MainWindowViewModel.Images))
        {
            StopWheelAnimation();
            CloseHoverPreview();
        }

        if (e.PropertyName == nameof(MainWindowViewModel.ContinuousDisplayGeometrySnapshot))
            AttachContinuousWaterfallPanelWhenAvailable();

        if (e.PropertyName == nameof(MainWindowViewModel.DisplayMode) && Vm.IsPagedDisplay)
            _ = ApplyDisplayModeAsync(0);

        if (Vm.DisplayMode == ImageDisplayMode.Continuous &&
            e.PropertyName == nameof(MainWindowViewModel.WaterfallMode))
            _ = ApplyDisplayModeAsync(GetContinuousAnchorIndex());

        if (Vm.DisplayMode == ImageDisplayMode.Continuous &&
            e.PropertyName == nameof(MainWindowViewModel.ThumbnailBaseWidth))
            QueueContinuousGeometryReflow(GetContinuousAnchorIndex());
    }

    private int GetContinuousAnchorIndex() => Math.Max(0, _continuousVisibleRange.StartIndex);

    private IPointer? _detailResizePointer;
    private double _detailDragStartX;
    private double _detailDragStartWidth;
    private double? _detailDragWidth;
    private DetailPaneLayout _workspaceLayout;

    private void ApplyWorkspaceGeometry(double width, double height)
    {
        if (width <= 0 || DataContext is not MainWindowViewModel viewModel)
            return;

        var details = viewModel.DetailsPane;
        var regionSearch = viewModel.IsRegionSearchActive;
        var sidebar = regionSearch ? 0 : width <= 880 ? 184 : 210;
        var layout = DetailPaneLayout.Calculate(width, sidebar, details.IsOpen,
            _detailDragWidth ?? details.PreferredWidth, regionSearch);
        if (Math.Abs(_workspaceLayout.GalleryWidth - layout.GalleryWidth) >= 1)
            CaptureContinuousResizeAnchor();

        _workspaceLayout = layout;
        RootGrid.ColumnDefinitions[0].Width = new GridLength(sidebar);
        RootGrid.ColumnDefinitions[2].Width = new GridLength(layout.SplitterWidth);
        RootGrid.ColumnDefinitions[3].Width = new GridLength(layout.IsOverlay ? 0 : layout.PaneWidth);
        Grid.SetColumn(DetailsPaneView, layout.IsOverlay ? 1 : 3);
        DetailsPaneView.ApplySize(layout.PaneWidth, height, layout.IsOverlay);
        DetailsPaneView.IsVisible = details.IsOpen;
        DetailSplitter.IsVisible = layout.SplitterWidth > 0;
        var regionInputWidth = Math.Min(Math.Clamp(width * .4, 300, 620), layout.GalleryWidth / 2);
        WorkspaceGallery.ColumnDefinitions[0].Width = new GridLength(regionSearch ? regionInputWidth : 0);
        Grid.SetRow(DetailsPaneView, regionSearch ? 2 : 1);
        Grid.SetRowSpan(DetailsPaneView, regionSearch ? 1 : 3);
        Grid.SetRow(DetailSplitter, regionSearch ? 2 : 1);
        Grid.SetRowSpan(DetailSplitter, regionSearch ? 1 : 3);
        AutomationProperties.SetName(DetailSplitter, $"调整预览栏宽度，当前 {layout.PaneWidth:0} DIP");
        var toggleText = details.IsOpen ? "收起预览栏" : "展开预览栏";
        AutomationProperties.SetName(PreviewToggle, toggleText);
        ToolTip.SetTip(PreviewToggle, toggleText);
        AutomationProperties.SetName(RegionPreviewToggle, toggleText);
        ToolTip.SetTip(RegionPreviewToggle, toggleText);
        PreviewToggleLabel.IsVisible = width > 720;

        var searchGutter = Math.Round(Math.Clamp(width * 0.021, 16, 32));
        var narrowGallery = layout.GalleryWidth <= 520;
        var gutter = narrowGallery ? 12 : searchGutter;
        WorkspaceSearchBar.Padding = new Thickness(searchGutter, 10, searchGutter, 10);
        WorkspaceHeader.Padding = new Thickness(gutter, 12, gutter, 8);
        // Both native card templates already contribute 5 DIP of outer margin.
        WorkspaceGallery.Margin = new Thickness(gutter - 5, 0, gutter - 5, 0);
        WorkspaceFooter.Padding = new Thickness(gutter, 0, gutter, 0);
        WorkspaceZoomSlider.Width = narrowGallery ? 52 : 80;
        WorkspaceLoadedInfo.MaxWidth = narrowGallery ? 90 : double.PositiveInfinity;

        Grid.SetColumn(WorkspaceViewActions, narrowGallery ? 0 : 1);
        Grid.SetRow(WorkspaceViewActions, narrowGallery ? 1 : 0);
        WorkspaceViewActions.Margin = narrowGallery ? new Thickness(0, 3, 0, 0) : new Thickness(8, 0, 0, 0);

        var stackSearch = width - sidebar <= 1009;
        SetWorkspaceSearchRows(WorkspaceSearchModesA, WorkspaceSearchBodyA, stackSearch);
    }

    private void OnDetailPanePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DetailPaneViewModel.IsOpen) or nameof(DetailPaneViewModel.PreferredWidth))
            ApplyWorkspaceGeometry(ClientSize.Width, ClientSize.Height);
    }

    private void PreviewToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm.IsRegionSearchActive)
            SetRegionDetailsPaneOpen(!Vm.DetailsPane.IsOpen);
        else
        {
            CloseHoverPreview();
            Vm.SetDetailsPaneOpen(!Vm.DetailsPane.IsOpen);
        }
    }

    private void DetailSplitter_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(DetailSplitter).Properties.IsLeftButtonPressed)
            return;

        DetailSplitter.Focus();
        CloseHoverPreview();
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            Vm.SetDetailsPaneWidth(DetailPaneLayout.DefaultWidth);
            return;
        }

        _detailResizePointer = e.Pointer;
        _detailDragStartX = e.GetPosition(RootGrid).X;
        _detailDragStartWidth = _workspaceLayout.PaneWidth;
        e.Pointer.Capture(DetailSplitter);
    }

    private void DetailSplitter_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(_detailResizePointer, e.Pointer))
            return;

        var delta = _detailDragStartX - e.GetPosition(RootGrid).X;
        if (_detailDragWidth is null && Math.Abs(delta) < 1)
            return;
        _detailDragWidth = DetailPaneLayout.NormalizePreferredWidth(_detailDragStartWidth + delta);
        ApplyWorkspaceGeometry(ClientSize.Width, ClientSize.Height);
        e.Handled = true;
    }

    private void DetailSplitter_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(_detailResizePointer, e.Pointer))
            return;
        CommitDetailResize();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void DetailSplitter_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(_detailResizePointer, e.Pointer))
            CommitDetailResize();
    }

    private void CommitDetailResize()
    {
        _detailResizePointer = null;
        if (_detailDragWidth is not { } width)
            return;
        _detailDragWidth = null;
        CommitDetailPaneWidth(width);
        if (!_windowCloseStarted && Vm.DisplayMode == ImageDisplayMode.Continuous &&
            Vm.ContinuousDisplayGeometryIndex is not null)
            QueueContinuousGeometryReflow(GetContinuousAnchorIndex());
    }

    private void DetailSplitter_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right))
            return;
        var delta = e.Key == Key.Left ? DetailPaneLayout.KeyboardStep : -DetailPaneLayout.KeyboardStep;
        CommitDetailPaneWidth(_workspaceLayout.PaneWidth + delta);
        e.Handled = true;
    }

    private void CommitDetailPaneWidth(double width)
    {
        var regionSearch = Vm.IsRegionSearchActive;
        var sidebar = regionSearch ? 0 : ClientSize.Width <= 880 ? 184 : 210;
        Vm.SetDetailsPaneWidth(DetailPaneLayout.AdjustPreferredWidth(ClientSize.Width,
            sidebar, Vm.DetailsPane.PreferredWidth, width, regionSearch));
    }

    private static void SetWorkspaceSearchRows(Control modes, Control body, bool stacked)
    {
        if (modes.Parent is Grid grid)
            grid.RowSpacing = stacked ? 5 : 0;
        Grid.SetColumnSpan(modes, stacked ? 2 : 1);
        Grid.SetRow(body, stacked ? 1 : 0);
        Grid.SetColumn(body, stacked ? 0 : 1);
        Grid.SetColumnSpan(body, stacked ? 2 : 1);
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ApplyWorkspaceGeometry(e.NewSize.Width, e.NewSize.Height);

    private void QueueContinuousGeometryReflow(int anchorIndex)
    {
        CaptureContinuousResizeAnchor();
        _continuousResizeAnchorIndex = anchorIndex;
        _continuousResizeRequestedWidth = GetContinuousContainerWidth();
        if (!_continuousResizeTimer.IsEnabled)
            _continuousResizeTimer.Start();
    }

    private void OnContinuousResizeTimerTick(object? sender, EventArgs e)
    {
        _continuousResizeTimer.Stop();
        if (_continuousInitialLayoutRunning || _windowCloseStarted ||
            DataContext is not MainWindowViewModel viewModel ||
            viewModel.DisplayMode != ImageDisplayMode.Continuous)
        {
            return;
        }

        var width = _continuousResizeRequestedWidth;
        if (width <= 0)
            width = GetContinuousContainerWidth();
        if (width <= 0)
            return;

        // The in-flight calculation may publish an intermediate width even if
        // the newest request equals the old geometry. Keep its anchor until it finishes.
        if (_continuousReflowCts is not null)
            return;

        if (viewModel.ContinuousDisplayGeometryIndex is { } geometry)
        {
            if (NeedsContinuousGeometryReflow(viewModel, geometry, width))
            {
                // Do not cancel work that is already arranging the previous frame.
                // Constant cancellation while the user drags makes the view appear
                // frozen; when it completes, the latest requested width is queued.
                _continuousReflowCts = new CancellationTokenSource();
                _ = ReflowContinuousDisplayAsync(width, _continuousReflowCts);
            }
            else if (_detailDragWidth is null)
            {
                _continuousResizeAnchor = null;
            }
            return;
        }

        // A resize before first geometry publication still needs the full initial
        // build; all later resize work follows the CPU-only reflow path above.
        _ = ApplyDisplayModeAsync(_continuousResizeAnchorIndex);
    }

    private double GetContinuousContainerWidth()
    {
        var width = ThumbnailScrollViewer.Viewport.Width;
        return width > 0 ? width : ImagePanelHost.Bounds.Width;
    }

    private void CaptureContinuousResizeAnchor()
    {
        if (_continuousResizeAnchor is not null || _wheelMotion.NeedsFrame ||
            Vm.DisplayMode != ImageDisplayMode.Continuous ||
            Vm.ContinuousImageItemSource is not { } source ||
            Vm.ContinuousDisplayGeometrySnapshot is not { } snapshot ||
            Vm.ContinuousDisplayGeometryIndex is not { } geometry ||
            _continuousWaterfallPanel?.TranslatePoint(default, ThumbnailScrollViewer) is not { } panelOrigin)
            return;

        // The panel starts after the folder section inside the same scroll surface.
        // Its position in the viewer also incorporates the current scroll offset.
        var viewportY = -panelOrigin.Y;
        var viewportHeight = ThumbnailScrollViewer.Viewport.Height;
        var range = geometry.QueryViewport(viewportY, viewportHeight);
        for (var index = range.StartIndex; index < range.StartIndex + range.Count && index < snapshot.Paths.Count; index++)
        {
            if (geometry.TryGetItemRect(index, out var rect) &&
                rect.Bottom > viewportY && rect.Y < viewportY + viewportHeight)
            {
                _continuousResizeAnchor = new(source, snapshot.Paths[index], index, rect.Y - viewportY);
                break;
            }
        }
    }

    private void RestoreContinuousResizeAnchor()
    {
        if (_continuousResizeAnchor is not { } anchor ||
            !ReferenceEquals(anchor.Source, Vm.ContinuousImageItemSource) ||
            Vm.ContinuousDisplayGeometrySnapshot is not { Paths.Count: > 0 } snapshot ||
            Vm.ContinuousDisplayGeometryIndex is not { } geometry ||
            _continuousWaterfallPanel?.TranslatePoint(default, ThumbnailScrollViewer) is not { } panelOrigin)
            return;

        var index = Math.Min(anchor.Index, snapshot.Paths.Count - 1);
        if (!StringComparer.OrdinalIgnoreCase.Equals(snapshot.Paths[index], anchor.Path))
        {
            var resolved = FindActiveFileIndex(anchor.Path);
            if ((uint)resolved < (uint)snapshot.Paths.Count &&
                StringComparer.OrdinalIgnoreCase.Equals(snapshot.Paths[resolved], anchor.Path))
                index = resolved;
        }

        if (!geometry.TryGetItemRect(index, out var rect))
            return;

        var viewer = ThumbnailScrollViewer;
        var contentY = panelOrigin.Y + viewer.Offset.Y;
        var targetY = Math.Clamp(contentY + rect.Y - anchor.RelativeY, 0,
            Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
        if (viewer.Offset.Y != targetY)
        {
            _restoredContinuousOffset = targetY;
            viewer.Offset = new Vector(viewer.Offset.X, targetY);
        }
    }

    private async Task ReflowContinuousDisplayAsync(
        double width,
        CancellationTokenSource cts)
    {
        try
        {
            if (!await Vm.ReflowContinuousDisplayGeometryAsync(width, cts.Token) ||
                cts.IsCancellationRequested ||
                Vm.DisplayMode != ImageDisplayMode.Continuous)
            {
                return;
            }

            // Reflow keeps the old source and thumbnail cache alive. Updating layout
            // before scrolling publishes the new extent and prevents offset clamping.
            ContinuousItemsImages.UpdateLayout();
            RestoreContinuousResizeAnchor();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // A later resize superseded this calculation.
        }
        finally
        {
            var completedCurrentReflow = ReferenceEquals(_continuousReflowCts, cts);
            var wasCancelled = cts.IsCancellationRequested;
            if (completedCurrentReflow)
                _continuousReflowCts = null;
            cts.Dispose();

            // Coalesce all size notifications that arrived while this CPU-only
            // layout was running into one follow-up frame at the newest width.
            if (completedCurrentReflow && !wasCancelled)
            {
                if (Vm.DisplayMode == ImageDisplayMode.Continuous &&
                    Vm.ContinuousDisplayGeometryIndex is { } geometry &&
                    NeedsContinuousGeometryReflow(Vm, geometry, GetContinuousContainerWidth()))
                    QueueContinuousGeometryReflow(_continuousResizeAnchorIndex);
                else if (_detailDragWidth is null)
                    _continuousResizeAnchor = null;
            }
        }
    }

    private static bool NeedsContinuousGeometryReflow(
        MainWindowViewModel viewModel,
        ImageDisplayGeometryIndex geometry,
        double containerWidth) =>
        Math.Abs(containerWidth - geometry.Options.ContainerWidth) >= 1 ||
        Math.Abs(viewModel.ThumbnailBaseWidth - geometry.Options.ThumbnailBaseWidth) >= 0.01 ||
        Math.Abs(viewModel.AppSettings.ThumbnailAspectRatio - geometry.Options.GridAspectRatio) >= 0.0001;

    private async Task ApplyDisplayModeAsync(int preferredIndex)
    {
        StopWheelAnimation();
        _continuousResizeAnchor = null;
        _continuousInitialLayoutRunning = false;
        _continuousReflowCts?.Cancel();
        _continuousReflowCts = null;
        _continuousModeCts?.Cancel();
        _continuousModeCts?.Dispose();
        _continuousModeCts = new CancellationTokenSource();
        var token = _continuousModeCts.Token;

        if (Vm.DisplayMode == ImageDisplayMode.Paged)
        {
            _continuousResizeTimer.Stop();
            ContinuousItemsImages.IsVisible = false;
            ItemsImages.IsVisible = true;
            QueuePagedViewportUpdate();
            return;
        }

        _continuousInitialLayoutRunning = true;
        try
        {
            Vm.PageManager.ClearPagedViewport();
            ItemsImages.IsVisible = false;
            _pagedWaterfallPanel?.ResetPagedViewport();
            ContinuousItemsImages.IsVisible = true;
            await Dispatcher.UIThread.InvokeAsync(() => ContinuousItemsImages.UpdateLayout());
            if (token.IsCancellationRequested || Vm.DisplayMode != ImageDisplayMode.Continuous)
                return;
            var width = GetContinuousContainerWidth();
            if (!await Vm.PrepareContinuousDisplayGeometryAsync(width, token) || token.IsCancellationRequested)
                return;

            AttachContinuousWaterfallPanelWhenAvailable();
            // Publish the new scroll extent before setting Offset, otherwise the
            // ScrollViewer clamps a requested anchor to the previous (often zero) extent.
            ContinuousItemsImages.UpdateLayout();
            if (Vm.ActiveFileList.Count > 0)
                _continuousWaterfallPanel?.ScrollToIndex(Math.Clamp(preferredIndex, 0, Vm.ActiveFileList.Count - 1));
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _continuousInitialLayoutRunning = false;
                if (Vm.ContinuousDisplayGeometryIndex is { } geometry &&
                    NeedsContinuousGeometryReflow(Vm, geometry, GetContinuousContainerWidth()))
                    QueueContinuousGeometryReflow(GetContinuousAnchorIndex());
            }
        }
    }

    private void OnPagedItemsImagesLayoutUpdated(object? sender, EventArgs e) =>
        AttachPagedWaterfallPanelWhenAvailable();

    private void OnFolderItemsLayoutUpdated(object? sender, EventArgs e) =>
        AttachFolderGridPanelWhenAvailable();

    private void AttachFolderGridPanelWhenAvailable()
    {
        if (ItemsFolders.ItemsPanelRoot is not ResponsiveFolderGridPanel panel ||
            ReferenceEquals(panel, _folderGridPanel))
            return;

        if (_folderGridPanel is not null)
            _folderGridPanel.ViewportRangeChanged -= OnFolderViewportRangeChanged;

        _folderGridPanel = panel;
        panel.ViewportRangeChanged += OnFolderViewportRangeChanged;
        QueueFolderViewportUpdate();
    }

    private void OnFolderViewportRangeChanged(object? sender, EventArgs e) =>
        QueueFolderViewportUpdate();

    private void QueueFolderViewportUpdate()
    {
        if (_folderViewportUpdatePending || _windowCloseStarted)
            return;

        _folderViewportUpdatePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _folderViewportUpdatePending = false;
            if (_windowCloseStarted || _folderGridPanel is not { } panel || DataContext is not MainWindowViewModel vm)
                return;
            vm.UpdateFolderViewportRange(panel.CurrentVisibleRange, panel.CurrentRetainedRange);
        }, DispatcherPriority.Background);
    }

    private void AttachPagedWaterfallPanelWhenAvailable()
    {
        if (ItemsImages.ItemsPanelRoot is not VirtualizingWaterfallPanel panel || ReferenceEquals(panel, _pagedWaterfallPanel))
            return;
        if (_pagedWaterfallPanel is not null)
            _pagedWaterfallPanel.PagedViewportChanged -= OnPagedViewportChanged;
        _pagedWaterfallPanel = panel;
        panel.PagedViewportChanged += OnPagedViewportChanged;
        QueuePagedViewportUpdate();
    }

    private void OnPagedViewportChanged(object? sender, EventArgs e) => QueuePagedViewportUpdate();

    private void QueuePagedViewportUpdate()
    {
        if (_pagedViewportUpdatePending)
            return;

        _pagedViewportUpdatePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pagedViewportUpdatePending = false;
            UpdatePagedViewport(forceRefresh: false);
        }, DispatcherPriority.Background);
    }

    private bool RefreshPagedViewportThumbnails() => UpdatePagedViewport(forceRefresh: true);

    private bool UpdatePagedViewport(bool forceRefresh)
    {
        if (_pagedWaterfallPanel is not { IsPagedViewportCurrent: true } panel || Vm.DisplayMode != ImageDisplayMode.Paged)
            return false;

        Vm.PageManager.UpdatePagedViewport(Vm.Images, panel.PagedVisibleItems, panel.PagedRetainedItems,
            forceRefresh, prefetchItems: panel.PagedPrefetchItems);
        return true;
    }

    private void AttachContinuousWaterfallPanelWhenAvailable()
    {
        if (_continuousWaterfallPanel != null)
            return;

        if (ContinuousItemsImages.ItemsPanelRoot is not VirtualizingWaterfallPanel panel)
            return;

        _continuousWaterfallPanel = panel;
        panel.VisibleRangeChanged += OnContinuousVisibleRangeChanged;
        panel.RetainedRangeChanged += OnContinuousRetainedRangeChanged;
        ContinuousItemsImages.LayoutUpdated -= OnContinuousItemsImagesLayoutUpdated;
        _continuousVisibleRange = panel.CurrentVisibleRange;
        Vm.UpdateContinuousDisplayViewport(
            panel.CurrentVisibleRange,
            panel.CurrentRetainedRange);
    }

    private void OnContinuousItemsImagesLayoutUpdated(object? sender, EventArgs e) =>
        AttachContinuousWaterfallPanelWhenAvailable();

    private void OnContinuousVisibleRangeChanged(object? sender, ImageDisplayRange range)
    {
        _continuousVisibleRange = range;
        _continuousScrollDirection = _continuousWaterfallPanel?.CurrentScrollDirection
            ?? ContinuousScrollDirection.None;
    }

    private void OnContinuousRetainedRangeChanged(object? sender, ImageDisplayRange range)
    {
        Vm.UpdateContinuousDisplayViewport(_continuousVisibleRange, range, _continuousScrollDirection);
    }

    private void ThumbnailContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        CloseHoverPreview();
        if (sender is ContextMenu menu && (menu.PlacementTarget as Control)?.DataContext is ImageViewItem clicked)
            _mediaActions.UpdateThumbnailContextMenu(menu, clicked);
    }

    private async void Thumbnail_PointerMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (sender is not Avalonia.Controls.Border border) return;
        if (border.DataContext is not ImageViewItem item) return;

        _lastHoveredItem = item;
        _pendingClick = null; // movement cancels deferred single-select
        var point = e.GetCurrentPoint(border);
        var pointer = this.PointToScreen(e.GetPosition(this));
        if (!point.Properties.IsLeftButtonPressed && _mediaActions.IsSourceAvailable(item.FilePath))
            _hoverPreviewController.OnThumbnailPointerMoved(border, item, pointer);

        if (!point.Properties.IsLeftButtonPressed) return;
        CloseHoverPreview();
        if (_dragPressArgs == null || _internalMediaDragKey != null) return;
        var dragPress = _dragPressArgs;
        _dragPressArgs = null;

        // Ensure the dragged item is selected
        if (!Vm.IsFileSelected(item.FilePath))
            Vm.ReplaceSelectedFiles(new[] { item.FilePath });

        var filePaths = _mediaActions.GetSelectedFilePaths();
        if (filePaths.Count == 0 || !_mediaActions.RequireMediaSources(filePaths)) return;
        var dragKey = Guid.NewGuid().ToString("N");
        _internalMediaDragKey = dragKey;

        try
        {
            _internalMediaDragSelection = await Vm.ResolveMediaReferencesAsync(filePaths);
            var dt = new Avalonia.Input.DataTransfer();
            var topLevel = TopLevel.GetTopLevel(border);
            if (topLevel?.StorageProvider != null)
            {
                var storageFiles = new List<IStorageItem>();
                foreach (var path in filePaths)
                {
                    try
                    {
                        var file = await topLevel.StorageProvider.TryGetFileFromPathAsync(path);
                        if (file != null) storageFiles.Add(file);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn($"解析拖拽文件失败: {path}, {ex.Message}");
                    }
                }

                if (storageFiles.Count == 0) return;

                foreach (var file in storageFiles)
                {
                    var dropItem = new Avalonia.Input.DataTransferItem();
                    dropItem.SetFile(file);
                    dt.Add(dropItem);
                }

                var textItem = new Avalonia.Input.DataTransferItem();
                textItem.SetText(string.Join("\r\n", filePaths));
                textItem.Set(InternalMediaDragFormat, dragKey);
                dt.Add(textItem);
            }

            if (dt.Items.Count == 0) return;

            await Avalonia.Input.DragDrop.DoDragDropAsync(dragPress, dt, Avalonia.Input.DragDropEffects.Copy);
        }
        catch (Exception ex) { _virtualAndCards.ReportVirtualFolderError("拖动媒体失败", ex); }
        finally
        {
            _internalMediaDragKey = null;
            _internalMediaDragSelection = null;
            _virtualAndCards.SetVirtualDropTarget(null);
        }
    }

    // ==================== Thumbnail Interaction ====================

    private async void Thumbnail_DoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        CloseHoverPreview();
        if (sender is Avalonia.Controls.Border border && border.DataContext is ImageViewItem item)
            await _mediaActions.OpenMediaFileAsync(item.FilePath);
    }

    // ==================== Context Menu Handlers ====================

    /// <summary>Get ImageViewItem from MenuItem.DataContext (Avalonia inherits from PlacementTarget)</summary>
    private static ImageViewItem? GetCtxItem(object? sender) =>
        (sender as Avalonia.Controls.MenuItem)?.DataContext as ImageViewItem;

    private async void MenuAddToVirtualFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked) await _mediaActions.AddToVirtualFolderAsync(clicked);
    }

    private async void MenuLinkToArtistLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.LinkSelectedImagesToLibraryAsync(clicked, LibraryBuildTarget.Artist);
    }

    private async void MenuLinkToCharacterLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.LinkSelectedImagesToLibraryAsync(clicked, LibraryBuildTarget.Character);
    }

    private async void MenuRemoveVirtualMemberships_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.RemoveVirtualMembershipsAsync(_mediaActions.GetTargetFilePathsForContextMenu(clicked));
    }

    private async void MenuRelinkVirtualMedia_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked) await _mediaActions.RelinkMissingMediaAsync(clicked.FilePath);
    }

    private async void MenuEditTag_Click(object? sender, RoutedEventArgs e)
    {
        var clicked = GetCtxItem(sender);
        if (clicked == null) return;
        var targetPaths = _mediaActions.GetTargetFilePathsForContextMenu(clicked);
        if (targetPaths.Count <= 1)
            await EditTagForItemAsync(clicked);
        else
            await EditTagsForItemsAsync(await _mediaActions.CreateTemporaryImageItemsAsync(targetPaths, loadTags: true));
    }

    private async void MenuRegenerateThumbnail_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.RegenerateThumbnailsForFilesAsync(_mediaActions.GetTargetFilePathsForContextMenu(clicked));
    }

    private async void MenuRegenerateMusicCover_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is not { } clicked) return;
        var paths = _mediaActions.GetTargetFilePathsForContextMenu(clicked)
            .Where(FileTypeConstants.IsMusicFile).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await _mediaActions.RegenerateThumbnailsForFilesAsync(paths, musicCover: true);
    }

    private Task<bool> EditTagForItemAsync(ImageViewItem item, Point? placement = null) =>
        _tagEditDialogs.EditTagForItemAsync(item, placement, _lastClickScreenPos);

    private Task EditTagsForItemsAsync(List<ImageViewItem> items) =>
        _tagEditDialogs.EditTagsForItemsAsync(items);

    private async void MenuClearSelectedTags_Click(object? sender, RoutedEventArgs e) =>
        await _mediaActions.ClearSelectedTagsAsync(msg => _settingsDialogs.ShowConfirmDialogAsync(msg));

    private async void MenuAutoTag_Click(object? sender, RoutedEventArgs e)
    {
        var ctxItem = GetCtxItem(sender);
        var filePaths = ctxItem is null
            ? _mediaActions.GetSelectedFilePaths()
            : _mediaActions.GetTargetFilePathsForContextMenu(ctxItem);
        if (!_mediaActions.RequireMediaSources(filePaths)) return;
        if (filePaths.Count == 0) { Vm.StatusText = "未找到图片"; return; }
        await _folderBatchMenu.RunAutoTagAsync(null, filePaths, false);
    }

    private async void MenuCopyImage_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item) await _mediaActions.CopyImageToClipboardAsync(item.FilePath);
    }

    private async void MenuFindSimilar_Click(object? sender, RoutedEventArgs e)
    {
        var baseItem = GetCtxItem(sender);
        if (baseItem == null) return;
        if (int.TryParse((sender as MenuItem)?.Tag?.ToString(), out var mode) && Enum.IsDefined(typeof(SimilaritySearchMode), mode))
            Vm.SelectSimilarityMode((SimilaritySearchMode)mode);
        await SearchSimilarForFileAsync(baseItem.FilePath);
    }

    private async void MenuRegionSearch_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item && _mediaActions.RequireMediaSources([item.FilePath]))
            await OpenRegionSearchAsync(item.FilePath);
    }

    private async void ExternalRegionSearch_Click(object? sender, RoutedEventArgs e)
    {
        ImageSearchButtonA.Flyout?.Hide();
        await OpenRegionSearchAsync(null);
    }

    private async Task SearchSimilarForFileAsync(string path, SimilaritySearchMode? requestedMode = null)
    {
        if (!_mediaActions.RequireMediaSources([path])) return;
        var version = ++_regionOpenVersion;
        var mode = requestedMode ?? (SimilaritySearchMode)Math.Clamp(Vm.SelectedSimilarityMode, 0, 3);
        ImageSearchButtonA.Flyout?.Hide();
        CloseHoverPreview();
        Vm.PreSearchScrollOffset = ThumbnailScrollViewer.Offset.Y;
        await Vm.SearchWholeImageAsync(path, mode, () => !_windowCloseStarted && version == _regionOpenVersion);
    }

    private async void MenuVectorIndexSettings_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowVectorIndexSettingsAsync();

    private async void MenuSearchOnline_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item)
            await _mediaActions.SearchOnlineAsync(item, (sender as MenuItem)?.Tag as string);
    }

    private void MenuOpenInExplorer_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item && _mediaActions.RequireMediaSources([item.FilePath]) && File.Exists(item.FilePath))
            MediaContextActionCoordinator.OpenInExplorer(item.FilePath);
    }

    private async void MenuDeleteFile_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is not { } clicked) return;
        var filePaths = _mediaActions.GetTargetFilePathsForContextMenu(clicked);
        if (filePaths.Count > 0) await _mediaActions.DeleteSelectedFilesAsync(filePaths);
    }

    private async void MenuCopyFileToFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.TransferFilesToFolderAsync(_mediaActions.GetTargetFilePathsForContextMenu(clicked), move: false);
    }

    private async void MenuMoveFileToFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.TransferFilesToFolderAsync(_mediaActions.GetTargetFilePathsForContextMenu(clicked), move: true);
    }

    private async void OnDetailAction(DetailPaneAction action, string? path)
    {
        if (_windowCloseStarted) return;
        if (action == DetailPaneAction.Collapse)
        {
            if (Vm.IsRegionSearchActive)
            {
                SetRegionDetailsPaneOpen(false);
                RegionPreviewToggle.Focus();
            }
            else
            {
                Vm.SetDetailsPaneOpen(false);
                PreviewToggle.Focus();
            }
            return;
        }
        await _mediaActions.HandleDetailActionAsync(action, path, DetailsPaneView);
    }

    private async void MenuRefreshFolder_Click(object? sender, RoutedEventArgs e)
    {
        try { await Vm.RefreshLocationWithCoversAsync(); }
        catch (Exception ex) { _virtualAndCards.ReportVirtualFolderError("刷新当前位置失败", ex); }
    }

    private async void MenuWallpaperSettings_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowWallpaperSettingsAsync();
    // ==================== Drag External Image into Search Zone ====================

    private void DragSearchZone_DragOver(object? sender, Avalonia.Input.DragEventArgs e)
    {
        e.DragEffects = Avalonia.Input.DragDropEffects.Copy;
        e.Handled = true;
    }

    /// <summary>Extract the first image file path from DragEventArgs</summary>
    internal static string? ExtractFirstImagePath(Avalonia.Input.DragEventArgs e)
    {
        var dt = e.DataTransfer;
        if (dt == null) return null;
        var exts = FileTypeConstants.AllMediaExtensions.ToArray();

        foreach (var item in dt.Items)
        {
            // Method 1: GetText (works for internal drags with SetText)
            try
            {
                var m = item.GetType().GetMethod("GetText");
                if (m != null)
                {
                    var text = m.Invoke(item, null) as string;
                    if (!string.IsNullOrEmpty(text))
                    {
                        foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var t = line.Trim();
                            if (exts.Contains(Path.GetExtension(t).ToLower()) && File.Exists(t))
                                return t;
                        }
                    }
                }
            }
            catch { }

            // Method 2: Try all formats for file paths
            try
            {
                foreach (var fmt in item.Formats)
                {
                    try
                    {
                        var raw = item.TryGetRaw(fmt);
                        if (raw == null) continue;

                        // Single string path
                        if (raw is string s && !string.IsNullOrEmpty(s))
                        {
                            foreach (var line in s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                var t = line.Trim();
                                if (exts.Contains(Path.GetExtension(t).ToLower()) && File.Exists(t))
                                    return t;
                            }
                        }
                        // IEnumerable of strings/paths
                        if (raw is System.Collections.IEnumerable en)
                        {
                            foreach (var obj in en)
                            {
                                var p = obj?.ToString();
                                if (p != null)
                                {
                                    // Could be IStorageItem with Path property
                                    var pathProp = obj?.GetType().GetProperty("Path");
                                    if (pathProp != null)
                                    {
                                        var uri = pathProp.GetValue(obj);
                                        var localPath = uri?.GetType().GetProperty("LocalPath")?.GetValue(uri) as string;
                                        if (localPath != null && exts.Contains(Path.GetExtension(localPath).ToLower()) && File.Exists(localPath))
                                            return localPath;
                                    }
                                    // Plain string path
                                    if (exts.Contains(Path.GetExtension(p).ToLower()) && File.Exists(p))
                                        return p;
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        return null;
    }

    private async void DragSearchZone_Drop(object? sender, Avalonia.Input.DragEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        var firstImage = ExtractFirstImagePath(e);
        if (firstImage != null)
        {
            await HandleImageSearchDropAsync(firstImage);
        }
    }

    // Drag-to-folder handled by ListBox DragDrop events below

    private bool _preserveTagSuggestionModeOnNextFocus;

    private void WorkspaceTagTab_Click(object? sender, RoutedEventArgs e) =>
        TxtTagSearchA.Focus();

    private async void WorkspaceSuggestions_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm.IsTagSearchPopupOpen)
        {
            Vm.IsTagSearchPopupOpen = false;
            return;
        }

        var searchBox = TxtTagSearchA;
        if (searchBox.IsFocused)
            await Vm.OnTagSearchGotFocusAsync();
        else
            searchBox.Focus(); // The original GotFocus handler publishes the suggestions.
    }

    private async void WorkspaceTheme_Click(object? sender, RoutedEventArgs e)
    {
        var dark = string.Equals(Vm.AppSettings.ThemeVariant, "Light", StringComparison.OrdinalIgnoreCase);
        Vm.AppSettings.ThemeVariant = dark ? "Dark" : "Light";
        App.ApplyColors(dark);
        await Vm.SaveSettingsAsync();
    }

    private async void TagSuggestion_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is Core.Models.TagCount tag)
        {
            Vm.PreSearchScrollOffset = ThumbnailScrollViewer.Offset.Y;
            var wasCoTagMode = Vm.IsSuggestionCoTagMode;
            await Vm.SelectTagSuggestionCommand.ExecuteAsync(tag);

            // Update border color only for co-tag cycling; prefix-mode click already removed this button
            if (wasCoTagMode && btn.Content is Border border)
            {
                var state = Vm.GetCoTagState(tag.Name);
                border.Background = state switch
                {
                    1 => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#86D9B0")), // green: AND
                    2 => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#8CB8E8")), // blue: AND-each
                    3 => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E8A0A0")), // red: NOT
                    _ => null // default
                };
            }

            // Return focus to search box so Enter triggers search, not another cycle
            var searchBox = TxtTagSearchA;
            _preserveTagSuggestionModeOnNextFocus = true;
            searchBox.Focus();
            searchBox.CaretIndex = searchBox.Text?.Length ?? 0;
        }
    }

    private void TxtTagSearch_GotFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox searchBox)
            return;

        var preserveCurrentMode = _preserveTagSuggestionModeOnNextFocus;
        _preserveTagSuggestionModeOnNextFocus = false;
        Dispatcher.UIThread.Post(() =>
        {
            if (searchBox.IsFocused)
                _ = Vm.OnTagSearchGotFocusAsync(preserveCurrentMode);
        }, DispatcherPriority.Background);
    }

    private async void TxtTagSearch_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox textBox && !IsImeComposing(textBox))
        {
            Vm.PreSearchScrollOffset = ThumbnailScrollViewer.Offset.Y;
            await Vm.SearchByTagCommand.ExecuteAsync(null);
            RootGrid.Focus();
            e.Handled = true;
        }
    }

    private static bool IsImeComposing(TextBox textBox) =>
        textBox.GetVisualDescendants()
            .OfType<Avalonia.Controls.Presenters.TextPresenter>()
            .Any(presenter => !string.IsNullOrEmpty(presenter.PreeditText));

    private void BtnStopSearch_Click(object? sender, RoutedEventArgs e)
    {
        Vm.StopSearchCommand.Execute(null);
    }

    // ==================== Folder Context Menu ====================

    private void LstFolders_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        var pt = e.GetCurrentPoint(LstFolders);
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item is not { DataContext: ViewModels.FolderTreeNode fi })
            return;

        if (pt.Properties.IsRightButtonPressed) return; // handled in Tunnel

        if (pt.Properties.IsLeftButtonPressed) _rightClickedFolder = null;

        // Left-click on a folder that needs relocation — trigger dialog even if already selected
        if (pt.Properties.IsLeftButtonPressed && Vm.NeedsRelocation(fi))
        {
            LstFolders.SelectedItem = fi;
            _ = _settingsDialogs.OpenFolderOrRelocateAsync(fi);
        }
    }

    private ViewModels.FolderTreeNode? _rightClickedFolder;

    private async void FolderCard_DoubleTapped(object? sender, TappedEventArgs e) =>
        await _virtualAndCards.FolderCardDoubleTappedAsync(sender, e);

    private void FolderCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control) return;
        var point = e.GetCurrentPoint(control);
        var folder = _virtualAndCards.CaptureFolderCard(sender);
        if (folder == null) return;

        if (point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed)
            SelectFolderCard(folder);
    }

    private async void FolderBreadcrumb_NavigateRequested(object? sender, BreadcrumbNavigationEventArgs e)
    {
        if (e.VirtualFolderId is { } id) await _virtualAndCards.NavigateToVirtualFolderAsync(id);
        else await _virtualAndCards.TryOpenFolderPathAsync(e.Path);
    }

    private async void WorkspaceFolderTitle_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.TryOpenFolderPathAsync(Vm.CurrentFolder);

    private void FolderCardContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
            _virtualAndCards.FolderCardContextMenuOpened(menu, SelectFolderCard);
    }

    private void FolderCardClearTags_Click(object? sender, RoutedEventArgs e)
    {
        _virtualAndCards.CaptureFolderCard(sender);
        if (_rightClickedFolder == null) return;
        MenuClearFolderTags_Click(sender, e);
    }

    private async void FolderCardRegenerateThumbnail_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.RegenerateFolderCardThumbnailsAsync(sender);

    private void FolderCardOpenInExplorer_Click(object? sender, RoutedEventArgs e) =>
        _virtualAndCards.OpenFolderCardInExplorer(sender);

    private async void FolderCardDelete_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.DeleteFolderCardAsync(sender);

    private async void FolderCardCopy_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.CopyFolderCardAsync(sender);

    private async void FolderCardMove_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.MoveFolderCardAsync(sender);

    private ViewModels.FolderTreeNode? GetContextMenuFolder(object? sender) =>
        _rightClickedFolder ?? LstFolders.SelectedItem as ViewModels.FolderTreeNode;

    private void FolderContextMenu_Opened(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.RefreshFolderMenuState();

    private async void MenuRenameFolder_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.RenameFolderAsync();

    private async void MenuArchiveFolder_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ArchiveFolderAsync(LstFolders);

    private async void MenuArchivedFolders_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowArchivedFoldersAsync();

    private async void MenuComputeAutoTags_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ComputeAutoTagsForFolderAsync();

    private async void MenuComputeHashes_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ComputeHashesForFolderAsync();

    private async void MenuClearFolderTags_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ClearFolderTagsAsync();

    private async void MenuMatchCharacterEmbeddingsRecursive_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.MatchCharacterEmbeddingsRecursiveAsync();

    private async void MenuMatchArtistsRecursive_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.MatchArtistsRecursiveAsync();

    private async void MenuMatchAllArtists_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.MatchAllArtistsAsync();

    private void MenuStopArtistMatch_Click(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.StopArtistMatch();

    private void MenuReleaseKaloscopeSession_Click(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.ReleaseKaloscopeSession();

    private void MenuStopVideoOriginalFrames_Click(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.StopVideoOriginalFrames();

    private void MenuStopPrewarmMediaThumbnails_Click(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.StopPrewarmMediaThumbnails();

    private async void MenuPrewarmMediaThumbnails_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.PrewarmMediaThumbnailsAsync();

    private async void MenuComputeVideoOriginalFramesRecursive_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ComputeVideoOriginalFramesRecursiveAsync();

    // ==================== Tag Settings ====================

    private void MenuTagSettings_Click(object? sender, RoutedEventArgs e) =>
        _settingsDialogs.CycleTagSuggestionCount();

    private async void MenuAppearanceSettings_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowAppearanceSettingsAsync();

    private async void MenuSearchSettings_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowSearchSettingsAsync();

    private void OnScrollRestore()
    {
        _continuousResizeAnchor = null;
        StopWheelAnimation();
        ThumbnailScrollViewer.Offset = new Vector(0, Vm.PreSearchScrollOffset);
    }

    private void OnScrollSearchResultsToTop()
    {
        _continuousResizeAnchor = null;
        StopWheelAnimation();
        ThumbnailScrollViewer.Offset = new Vector(0, 0);
    }

    private void OnScrollToSelected()
    {
        _continuousResizeAnchor = null;
        StopWheelAnimation();
        if (Vm.DisplayMode == ImageDisplayMode.Continuous)
        {
            var selectedPath = Vm.SelectedFilePaths.FirstOrDefault();
            var index = selectedPath is null ? -1 : Vm.ActiveFileList.FindIndex(path =>
                string.Equals(path, selectedPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && _continuousWaterfallPanel?.ScrollToIndex(index) == true)
                return;

            System.Diagnostics.Debug.WriteLine("[ImageScroll] FAILED continuous target unavailable");
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (Vm.DisplayMode != ImageDisplayMode.Paged)
                return;

            var selected = Vm.GetSelectedRealizedItems().FirstOrDefault();
            var index = selected is null ? -1 : Vm.Images.IndexOf(selected);
            if (index < 0)
                return;
            ThumbnailScrollViewer.UpdateLayout();
            AttachPagedWaterfallPanelWhenAvailable();
            _pagedWaterfallPanel?.ScrollToIndex(index);
        }, DispatcherPriority.Loaded);
    }

    private void OnTreeScrollToNode(ViewModels.FolderTreeNode node)
    {
        if (_windowCloseStarted) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnTreeScrollToNode(node));
            return;
        }
        LstFolders.UpdateLayout();
        LstFolders.ScrollIntoView(node);
        LstFolders.UpdateLayout();
        LstFolders.ContainerFromItem(node)?.BringIntoView();
    }

    // ==================== Window Closing ====================

    private async void Window_Closing(object? sender, Avalonia.Controls.WindowClosingEventArgs e)
    {
        if (_windowCloseReady || DataContext is not MainWindowViewModel)
            return;

        e.Cancel = true;
        if (_windowCloseStarted)
            return;

        _windowCloseStarted = true;
        _virtualAndCards.CancelVirtualTreeSelection();
        ++_regionOpenVersion;
        RegionSearchEditor.CancelInteraction();
        Vm.SuspendRegionSearch();
        CommitDetailResize();
        DetailsPaneView.ActionRequested -= OnDetailAction;
        Vm.DetailsPane.PropertyChanged -= OnDetailPanePropertyChanged;
        Vm.CancelActiveBackgroundTasks();
        _folderBatchMenu.CancelActiveBatches();
        StopWheelAnimation();
        _scrollIdleTimer.Stop();
        ThumbnailScrollViewer.ScrollChanged -= OnThumbnailScrollChanged;
        Vm.PageManager.ThumbnailRefreshRequested -= RefreshPagedViewportThumbnails;
        Vm.PageManager.ClearPagedViewport();
        ItemsImages.LayoutUpdated -= OnPagedItemsImagesLayoutUpdated;
        ItemsFolders.LayoutUpdated -= OnFolderItemsLayoutUpdated;
        if (_folderGridPanel is not null)
        {
            _folderGridPanel.ViewportRangeChanged -= OnFolderViewportRangeChanged;
            _folderGridPanel = null;
        }
        if (_pagedWaterfallPanel is not null)
        {
            _pagedWaterfallPanel.PagedViewportChanged -= OnPagedViewportChanged;
            _pagedWaterfallPanel = null;
        }
        _continuousModeCts?.Cancel();
        _continuousModeCts?.Dispose();
        _continuousModeCts = null;
        _continuousReflowCts?.Cancel();
        _continuousReflowCts = null;
        _continuousResizeTimer.Stop();
        SizeChanged -= OnWindowSizeChanged;
        Vm.PageManager.SetScrollActivity(false);
        Vm.PropertyChanged -= OnViewModelPropertyChanged;
        Vm.ContinuousDisplayRefreshRequested -= ApplyDisplayModeAsync;
        ContinuousItemsImages.LayoutUpdated -= OnContinuousItemsImagesLayoutUpdated;
        if (_continuousWaterfallPanel != null)
        {
            _continuousWaterfallPanel.VisibleRangeChanged -= OnContinuousVisibleRangeChanged;
            _continuousWaterfallPanel.RetainedRangeChanged -= OnContinuousRetainedRangeChanged;
            _continuousWaterfallPanel = null;
            _continuousVisibleRange = default;
        }
        CloseHoverPreview();
        _hoverPreviewController.ReleasePopup();
        Vm.ScrollRestoreRequested -= OnScrollRestore;
        Vm.ScrollToSelectedRequested -= OnScrollToSelected;
        Vm.ScrollSearchResultsToTopRequested -= OnScrollSearchResultsToTop;
        Vm.TreeScrollToNodeRequested -= OnTreeScrollToNode;
        Vm.ShutdownBackgroundWork();
        try { await Vm.BackgroundTasks.WaitForArtistMatchShutdownAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { AppLogger.Warn($"等待画师识别停止超时或失败: {ex.Message}"); }
        try { await Vm.FlushFolderTreeCacheAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) { AppLogger.Warn($"保存目录树缓存超时或失败: {ex.Message}"); }
        App.ReleasePreviewServices();
        try
        {
            if (!await App.ShutdownMediaProcessesAsync(TimeSpan.FromSeconds(5)))
                AppLogger.Warn("部分媒体提取进程未能在关闭等待期内退出");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"等待媒体提取进程退出失败: {ex.Message}");
        }
        try
        {
            await Task.Run(App.ReleaseInferenceSessions).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            AppLogger.Warn("退出时模型仍在释放，结束等待。");
        }
        try
        {
            await Vm.FlushDetailsPaneSettingsAsync();
            await Vm.SaveSettingsAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"关闭时保存设置失败: {ex.Message}");
        }
        finally
        {
            await Task.Yield();
            _windowCloseReady = true;
            Close();
        }
    }

    private async void MenuThumbnailSettings_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowThumbnailSettingsAsync();

    private async void MenuMemorySettings_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowMemorySettingsAsync();

    private async void MenuShortcutSettings_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowShortcutSettingsAsync();

    private async void MenuArtistDbBuilder_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.OpenCustomLibraryManagerAsync(LibraryBuildTarget.Artist);

    private async void MenuCharacterDbBuilder_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.OpenCustomLibraryManagerAsync(LibraryBuildTarget.Character);

    private async void MenuTagManage_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowTagManageAsync();

    private async void MenuHelp_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowHelpAsync();

    // ==================== Sort Menu Handlers ====================

    private async void SortFileNameAsc_Click(object? sender, RoutedEventArgs e) =>
        await Vm.SortImagesAsync(ImageSortOrder.FileNameAsc);
    private async void SortFileNameDesc_Click(object? sender, RoutedEventArgs e) =>
        await Vm.SortImagesAsync(ImageSortOrder.FileNameDesc);
    private async void SortModifiedAsc_Click(object? sender, RoutedEventArgs e) =>
        await Vm.SortImagesAsync(ImageSortOrder.ModifiedAsc);
    private async void SortModifiedDesc_Click(object? sender, RoutedEventArgs e) =>
        await Vm.SortImagesAsync(ImageSortOrder.ModifiedDesc);
    private async void SortFileSizeAsc_Click(object? sender, RoutedEventArgs e) =>
        await Vm.SortImagesAsync(ImageSortOrder.FileSizeAsc);
    private async void SortFileSizeDesc_Click(object? sender, RoutedEventArgs e) =>
        await Vm.SortImagesAsync(ImageSortOrder.FileSizeDesc);
    private async void SortResolutionAsc_Click(object? sender, RoutedEventArgs e) =>
        await Vm.SortImagesAsync(ImageSortOrder.ResolutionAsc);
    private async void SortResolutionDesc_Click(object? sender, RoutedEventArgs e) =>
        await Vm.SortImagesAsync(ImageSortOrder.ResolutionDesc);
}
