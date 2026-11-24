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
using Avalonia.Media.Imaging;
using System.Runtime.InteropServices;
using ImageManager.App.Controls;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Imaging;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Video;
using Microsoft.Extensions.DependencyInjection;

namespace ImageManager.App.Views;

public partial class MainWindow : Window
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
    private MainWindowViewModel Vm => (MainWindowViewModel)DataContext!;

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
    private Border? _virtualDropTarget;
    private CancellationTokenSource? _virtualTreeSelection;
    private bool _syncingVirtualTreeSelection;
    private bool _folderNavigationShortcutRunning;

    private sealed record ContinuousResizeAnchor(
        ContinuousImageItemSource Source, string Path, int Index, double RelativeY);
    private int _autoTagRunVersion;
    private bool _lastAutoTagRecursive;
    // Accessed only on the UI thread; reserve before the first await and release in finally.
    private FolderOperationScope? _autoTagScope;
    private FolderOperationScope? _characterMatchScope;
    private FolderOperationScope? _artistMatchScope;
    private bool _artistMatchGlobalRunning;
    private FolderOperationScope? _clearTagsScope;
    private string? _videoOriginalFrameTargetName;
    private string? _videoOriginalFrameTargetPath;
    private int _videoOriginalFrameBatchRunning;
    private CancellationTokenSource? _videoOriginalFrameBatchCts;
    private string? _prewarmThumbnailsTargetName;
    private string? _prewarmThumbnailsTargetPath;
    private int _prewarmThumbnailsRunning;
    private CancellationTokenSource? _prewarmThumbnailsCts;

    public MainWindow()
    {
        InitializeComponent();
        InitializeRegionSearch();
        DetailsPaneView.ActionRequested += OnDetailAction;
        _wheelFrameCallback = OnWheelAnimationFrame;
        _hoverPreview = HoverPreviewContent;
        HoverPreviewHost.PlacementTarget = RootGrid;
        _continuousResizeTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16),
            DispatcherPriority.Background,
            OnContinuousResizeTimerTick);
        SizeChanged += OnWindowSizeChanged;
        _hoverPreviewTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(600),
            DispatcherPriority.Background,
            OnHoverPreviewTimerTick);
        CreateHoverPreviewCloseTimer();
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
        LstVirtualFolders.AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetVirtualDropTarget(null));
        Closed += (_, _) => Vm.CancelActiveBackgroundTasks();
    }

    private async Task OpenPreviewForFileAsync(string filePath)
    {
        // The built-in preview only decodes images. Video and music remain in
        // the browser and open through their system-default handlers.
        var fileList = Vm.ActiveFileList.Where(path => FileTypeConstants.IsImageFile(path) && IsSourceAvailable(path)).ToList();
        if (fileList.Count == 0)
            return;
        int index = fileList.FindIndex(f => string.Equals(f, filePath, StringComparison.OrdinalIgnoreCase));
        if (index < 0) index = 0;

        var win = Settings.PreviewWindow.Create(fileList, index);
        if (Vm.AppSettings.PreviewWidth > 0) win.Width = Vm.AppSettings.PreviewWidth;
        if (Vm.AppSettings.PreviewHeight > 0) win.Height = Vm.AppSettings.PreviewHeight;

        win.Closed += (_, _) =>
        {
            var pv = (PreviewViewModel)win.DataContext!;
            Vm.AppSettings.PreviewWidth = win.Width;
            Vm.AppSettings.PreviewHeight = win.Height;
            // Position saved during OnClosing (win.Position is stale in Closed)
            Vm.AppSettings.PreviewLeft = pv.SavedLeft;
            Vm.AppSettings.PreviewTop = pv.SavedTop;
            _ = Vm.SaveSettingsAsync();
        };

        // Set saved position on VM for OnClosing to update
        var pv = (PreviewViewModel)win.DataContext!;
        pv.SavedLeft = Vm.AppSettings.PreviewLeft;
        pv.SavedTop = Vm.AppSettings.PreviewTop;

        win.WindowStartupLocation = WindowStartupLocation.Manual;
        if (!double.IsNaN(pv.SavedLeft))
        {
            win.Position = new PixelPoint((int)pv.SavedLeft, (int)pv.SavedTop);
        }
        else
        {
            var screen = Screens.ScreenFromVisual(this) ?? Screens.Primary;
            var bounds = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            win.Position = new PixelPoint(
                bounds.X + (bounds.Width - (int)win.Width) / 2,
                bounds.Y + (bounds.Height - (int)win.Height) / 2);
        }

        // Use Show instead of ShowDialog to avoid Avalonia bug #19255
        // where ShowDialog ignores Window.Position on Windows.
        win.Show(this);
        var tcs = new TaskCompletionSource<bool>();
        win.Closed += (_, _) => tcs.TrySetResult(true);
        await tcs.Task;
    }

    private async Task DeleteSelectedFilesAsync(IEnumerable<string> filePaths)
    {
        var targets = filePaths.ToArray();
        if (RequireMediaSources(targets)) await Vm.DeleteFilesAsync(targets);
    }

    private async Task CopySelectedImagesToClipboardAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var selectedPaths = GetSelectedFilePaths();
        if (selectedPaths.Count == 0 || !RequireMediaSources(selectedPaths)) return;

        try
        {
            var storageFiles = new List<Avalonia.Platform.Storage.IStorageFile>();
            foreach (var filePath in selectedPaths)
            {
                var sf = await topLevel.StorageProvider.TryGetFileFromPathAsync(filePath);
                if (sf != null)
                    storageFiles.Add(sf);
            }

            if (storageFiles.Count > 0 && topLevel.Clipboard is { } clipboard)
                await clipboard.SetFilesAsync(storageFiles);
        }
        catch { }
    }

    private async Task CopyImageToClipboardAsync(string filePath)
    {
        if (!RequireMediaSources([filePath]) || !File.Exists(filePath)) return;
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var storageFile = await topLevel.StorageProvider.TryGetFileFromPathAsync(filePath);
            if (storageFile == null) return;

            if (topLevel.Clipboard is { } clipboard)
                await clipboard.SetFileAsync(storageFile);
        }
        catch { }
    }

    private static void OpenInExplorer(string filePath)
    {
        try
        {
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{filePath}\"");
        }
        catch { }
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
        await SyncVirtualTreeSelectionAsync();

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

        ApplyWallpaper();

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
            await CopySelectedImagesToClipboardAsync();
            return;
        }

        // Delete key — delete selected images
        if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            var selectedPaths = GetSelectedFilePaths();
            if (selectedPaths.Count > 0)
                await DeleteSelectedFilesAsync(selectedPaths);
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
            var freedMB = (memBefore - memAfter) / 1024.0 / 1024.0;
            var privFreed = privBefore - privAfter;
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
        var target = _lastHoveredItem;
        if (target == null)
            target = CreateTemporaryImageItems(GetSelectedFilePaths()).FirstOrDefault();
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
            ReportVirtualFolderError(goToParent ? "返回上一级失败" : "返回上一位置失败", ex);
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

    private async void BtnAddFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择要加入列表的图片文件夹",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            await Vm.AddFolderCommand.ExecuteAsync(folders[0].Path.LocalPath);
        }
    }

    private async void BtnRemoveFolder_Click(object? sender, RoutedEventArgs e)
    {
        await Vm.RemoveFolderCommand.ExecuteAsync(null);
    }

    private async void LstFolders_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        CloseHoverPreview();
        if (Vm._isProgrammaticFolderSelection) return;
        Vm.ClearSearchHighlight();
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is ViewModels.FolderTreeNode folder)
        {
            await OpenFolderOrRelocateAsync(folder);
        }
    }

    private async Task OpenFolderOrRelocateAsync(ViewModels.FolderTreeNode folder)
    {
        if (Vm.NeedsRelocation(folder))
        {
            var result = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"文件夹路径已变更，请定位到 \"{folder.DisplayName}\" 的新位置",
                AllowMultiple = false
            });
            if (result.Count > 0)
            {
                await Vm.RelocateFolderAsync(folder.DbId, result[0].Path.LocalPath);
                await Vm.SelectFolderAsync(folder);
            }
            else
            {
                Vm.StatusText = $"文件夹路径已变更: {folder.Path}";
            }
            return;
        }
        await Vm.SelectFolderAsync(folder);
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
        if (_syncingVirtualTreeSelection || e.AddedItems.Count == 0) return;
        if (e.AddedItems[0] is not VirtualFolderTreeNode { Id: > 0 } node)
        {
            await SyncVirtualTreeSelectionAsync();
            return;
        }
        CloseHoverPreview();
        await NavigateToVirtualFolderAsync(node.Id);
    }

    private async Task NavigateToVirtualFolderAsync(long id)
    {
        try { await Vm.NavigateToLocationAsync(BrowseLocation.ForVirtual(id)); }
        catch (Exception ex) { ReportVirtualFolderError("打开合集失败", ex); }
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

    private async Task SyncVirtualTreeSelectionAsync()
    {
        _virtualTreeSelection?.Cancel();
        using var request = new CancellationTokenSource();
        _virtualTreeSelection = request;
        var ct = request.Token;
        try
        {
            VirtualFolderTreeNode? node = null;
            if (Vm.CurrentLocation?.VirtualFolderId is { } id && Vm.VirtualFolderRepository is { } repository)
            {
                var ancestors = await repository.GetAncestorsAsync(id, ct);
                node = await VirtualFolderTreeNode.FindAndExpandAsync(Vm.VirtualFolderTree, ancestors, repository, ct);
            }
            ct.ThrowIfCancellationRequested();
            _syncingVirtualTreeSelection = true;
            try { LstVirtualFolders.SelectedItem = node; }
            finally { _syncingVirtualTreeSelection = false; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { ReportVirtualFolderError("定位合集失败", ex); }
        finally
        {
            if (ReferenceEquals(_virtualTreeSelection, request)) _virtualTreeSelection = null;
        }
    }

    private static VirtualFolderTreeNode? GetClickedVirtualFolder(object? sender) =>
        sender is MenuItem { DataContext: VirtualFolderTreeNode { Id: > 0 } node } ? node : null;

    // Only visit materialized nodes: unloaded descendants have no expansion state to clear.
    private static IEnumerable<T> EnumerateTreeBranch<T>(T root, Func<T, IEnumerable<T>> children)
    {
        var pending = new Stack<T>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            yield return node;
            foreach (var child in children(node)) pending.Push(child);
        }
    }

    private void CollapseFolderBranch_Click(object? sender, RoutedEventArgs e)
    {
        if (GetContextMenuFolder(sender) is not { } node) return;
        foreach (var descendant in EnumerateTreeBranch(node, n => n.Children).Reverse())
            descendant.IsExpanded = false;
    }

    private void VirtualFolderContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Classes.Contains("collapse-branch")))
            item.IsEnabled = GetClickedVirtualFolder(item) is { } node &&
                EnumerateTreeBranch(node, n => n.Children).Any(n => n.IsExpanded);
    }

    private void CollapseVirtualFolderBranch_Click(object? sender, RoutedEventArgs e)
    {
        if (GetClickedVirtualFolder(sender) is not { } node) return;
        foreach (var descendant in EnumerateTreeBranch(node, n => n.Children).Reverse())
            descendant.IsExpanded = false;
    }

    private async void CreateVirtualRoot_Click(object? sender, RoutedEventArgs e) =>
        await CreateVirtualFolderAsync(this, null);

    private async void CreateVirtualChild_Click(object? sender, RoutedEventArgs e)
    {
        if (GetClickedVirtualFolder(sender) is { } parent)
            await CreateVirtualFolderAsync(this, parent);
    }

    private async Task<bool> CreateVirtualFolderAsync(Window owner, VirtualFolderTreeNode? parent)
    {
        if (Vm.VirtualFolderRepository == null) return false;
        return await ShowVirtualFolderNameDialogAsync(owner, parent == null ? "新建合集" : "新建子合集",
            parent?.FullPath, null, async name => { await Vm.CreateVirtualFolderAsync(parent?.Id, name); });
    }

    private async void RenameVirtualFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetClickedVirtualFolder(sender) is { } node)
            await ShowVirtualFolderNameDialogAsync(this, "重命名合集", node.FullPath,
                node.Name, name => Vm.RenameVirtualFolderAsync(node.Id, name));
    }

    private async Task<bool> ShowVirtualFolderNameDialogAsync(Window owner, string title, string? path,
        string? initialName, Func<string, Task> saveAsync)
    {
        var window = new Window
        {
            Title = title, Width = 410, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var name = new TextBox { Text = initialName, PlaceholderText = "输入合集名称" };
        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
        var save = new Button { Content = "保存", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(20) };
        if (path != null) body.Children.Add(new TextBlock { Text = path, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        body.Children.Add(name);
        body.Children.Add(error);
        body.Children.Add(new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, save }
        });
        window.Content = body;
        window.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        window.Closing += (_, args) => { if (!save.IsEnabled) args.Cancel = true; };
        cancel.Click += (_, _) => window.Close(false);
        save.Click += async (_, _) =>
        {
            save.IsEnabled = cancel.IsEnabled = name.IsEnabled = false;
            error.IsVisible = false;
            var saved = false;
            try
            {
                await saveAsync(name.Text ?? string.Empty);
                saved = true;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"{title}失败：{ex}");
                error.Text = MainWindowViewModel.DescribeVirtualFolderError(ex);
                error.IsVisible = true;
            }
            finally { save.IsEnabled = cancel.IsEnabled = name.IsEnabled = true; }
            if (saved) window.Close(true);
            else name.Focus();
        };
        return await window.ShowDialog<bool>(owner);
    }

    private async void DeleteVirtualFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetClickedVirtualFolder(sender) is not { } node || Vm.VirtualFolderRepository is not { } repository) return;
        try
        {
            var changed = false;
            while (!_windowCloseStarted)
            {
                var ancestors = await repository.GetAncestorsAsync(node.Id);
                var plan = await repository.PreviewDeleteAsync(node.Id);
                var description = $"将删除此合集、{plan.DescendantCount} 个子合集和 {plan.MembershipCount} 条关联，涉及 {plan.MediaCount} 项媒体。源文件会保留。";
                if (changed) description = $"删除范围已变化，请重新确认。\n{description}";
                if (!await Settings.FolderActionDialog.ShowConfirmAsync(this, "删除合集", "确认删除",
                        string.Join(" / ", ancestors.Select(folder => folder.Name)), description, "删除合集")) return;
                try
                {
                    await Vm.DeleteVirtualFolderAsync(node.Id, plan.SnapshotToken,
                        ancestors.Where(folder => folder.Id != node.Id).Select(folder => folder.Id).ToArray());
                    return;
                }
                catch (VirtualFolderOperationException ex) when (ex.Code == VirtualFolderError.ScopeChanged)
                {
                    changed = true;
                }
            }
        }
        catch (Exception ex) { ReportVirtualFolderError("删除合集失败", ex); }
    }

    private void ReportVirtualFolderError(string operation, Exception ex)
    {
        AppLogger.Error($"{operation}：{ex}");
        if (!_windowCloseStarted) Vm.StatusText = $"{operation}：{MainWindowViewModel.DescribeVirtualFolderError(ex)}";
    }

    private void LstFolders_DragOver(object? sender, Avalonia.Input.DragEventArgs e)
    {
        if (ReferenceEquals(sender, LstVirtualFolders))
        {
            var row = GetVirtualDropRow(e);
            var canDrop = row?.DataContext is VirtualFolderTreeNode { Id: > 0 } && GetInternalDragSelection(e) != null;
            SetVirtualDropTarget(canDrop ? row : null);
            e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        }
        else
        {
            SetVirtualDropTarget(null);
            e.DragEffects = GetPhysicalDropNode(e) is { Path.Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void LstFolders_Drop(object? sender, Avalonia.Input.DragEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (ReferenceEquals(sender, LstVirtualFolders))
            {
                var target = GetVirtualDropRow(e)?.DataContext as VirtualFolderTreeNode;
                var selection = GetInternalDragSelection(e);
                SetVirtualDropTarget(null);
                if (target is { Id: > 0 } && selection is not null)
                    await Vm.AddToVirtualFolderAsync(target.Id, selection);
                return;
            }

            var targetFolder = GetPhysicalDropNode(e)?.Path;
            if (string.IsNullOrEmpty(targetFolder)) return;
            var filePaths = ExtractAllFilePaths(e);
            if (filePaths.Count == 0) return;

            var copied = await Task.Run(() =>
            {
                if (!Directory.Exists(targetFolder)) return 0;
                var count = 0;
                foreach (var sourcePath in filePaths)
                {
                    if (!File.Exists(sourcePath)) continue;
                    try
                    {
                        var destPath = Common.Helpers.PathHelper.GetNonConflictingPath(
                            Path.Combine(targetFolder, Path.GetFileName(sourcePath)));
                        File.Copy(sourcePath, destPath);
                        count++;
                    }
                    catch (Exception ex) { AppLogger.Warn($"复制文件失败：{sourcePath}，{ex.Message}"); }
                }
                return count;
            });

            if (IsFolderWithinCurrentView(targetFolder))
                await Vm.RefreshCurrentFolderFromDiskAsync("folder-drop");

            Vm.StatusText = copied == filePaths.Count
                ? $"已复制 {copied} 个文件到目标文件夹"
                : $"已复制 {copied} 个文件，{filePaths.Count - copied} 个文件未能复制。";
        }
        catch (Exception ex) { ReportVirtualFolderError("添加或复制媒体失败", ex); }
    }

    private FolderTreeNode? GetPhysicalDropNode(DragEventArgs e) =>
        (LstFolders.InputHitTest(e.GetPosition(LstFolders)) as Visual)?
            .FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FolderTreeNode;

    private Border? GetVirtualDropRow(DragEventArgs e)
    {
        var hit = LstVirtualFolders.InputHitTest(e.GetPosition(LstVirtualFolders)) as Visual;
        for (var element = hit; element != null && !ReferenceEquals(element, LstVirtualFolders); element = element.GetVisualParent())
        {
            if (element is Border border && border.Classes.Contains("virtual-folder-row"))
                return border;
            if (element is ListBoxItem item)
                return item.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(border => border.Classes.Contains("virtual-folder-row"));
        }
        return null;
    }

    private IReadOnlyCollection<MediaReference>? GetInternalDragSelection(DragEventArgs e) =>
        _internalMediaDragKey != null && e.DataTransfer.TryGetValue(InternalMediaDragFormat) == _internalMediaDragKey
            ? _internalMediaDragSelection : null;

    private void SetVirtualDropTarget(Border? border)
    {
        if (ReferenceEquals(_virtualDropTarget, border)) return;
        _virtualDropTarget?.Classes.Remove("virtual-drop-target");
        _virtualDropTarget = border;
        _virtualDropTarget?.Classes.Add("virtual-drop-target");
    }

    private bool IsFolderWithinCurrentView(string targetFolder)
    {
        if (string.IsNullOrWhiteSpace(Vm.CurrentFolder)) return false;
        try
        {
            var target = Path.GetFullPath(targetFolder).TrimEnd('\\', '/');
            var current = Path.GetFullPath(Vm.CurrentFolder).TrimEnd('\\', '/');
            if (string.Equals(target, current, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!Vm.ShowAllSubfolders)
                return false;
            return target.StartsWith(current + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || target.StartsWith(current + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Extract ALL file paths from DragEventArgs (not just images)</summary>
    private static List<string> ExtractAllFilePaths(Avalonia.Input.DragEventArgs e)
    {
        var data = e.DataTransfer;
        var storagePaths = data.TryGetFiles()?.Select(item => item.TryGetLocalPath()).OfType<string>() ?? [];
        var textPaths = data.TryGetText()?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        return storagePaths.Concat(textPaths).Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ==================== Toolbar Buttons ====================

    private async void BtnSelectFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择图片文件夹",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            await Vm.LoadFolderAsync(folders[0].Path.LocalPath);
        }
    }

    private void BtnSaveData_Click(object? sender, RoutedEventArgs e)
    {
        _ = Vm.SaveSettingsAsync();
    }

    private async void MenuDetectDuplicates_Click(object? sender, RoutedEventArgs e)
    {
        AppLogger.Info("Menu.Tool.DetectDuplicates.Open");
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择重复图片存放的目标文件夹",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            var target = folders[0].Path.LocalPath;
            AppLogger.Info($"Menu.Tool.DetectDuplicates.Target path={target}");
            try
            {
                await Vm.DetectDuplicatesCommand.ExecuteAsync(target);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Menu.Tool.DetectDuplicates.Error type={ex.GetType().FullName} message={ex.Message}");
                throw;
            }
        }
    }

    // ==================== Menu Handlers ====================

    private async void MenuSetMainSize_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new SizeSettingViewModel(
            Vm.AppSettings.StartupWidth > 0 ? Vm.AppSettings.StartupWidth : Width,
            Vm.AppSettings.StartupHeight > 0 ? Vm.AppSettings.StartupHeight : Height,
            "设置主界面默认大小",
            (w, h) =>
            {
                Vm.AppSettings.StartupWidth = w;
                Vm.AppSettings.StartupHeight = h;
                _ = Vm.SaveSettingsAsync();
            });

        var win = new Settings.SizeSettingWindow { DataContext = vm };
        await win.ShowDialog(this);
    }

    private async void MenuSetPreviewSize_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new SizeSettingViewModel(
            Vm.AppSettings.PreviewWidth > 0 ? Vm.AppSettings.PreviewWidth : 800,
            Vm.AppSettings.PreviewHeight > 0 ? Vm.AppSettings.PreviewHeight : 600,
            "设置预览窗口默认大小",
            (w, h) =>
            {
                Vm.AppSettings.PreviewWidth = w;
                Vm.AppSettings.PreviewHeight = h;
                _ = Vm.SaveSettingsAsync();
            });

        var win = new Settings.SizeSettingWindow { DataContext = vm };
        await win.ShowDialog(this);
    }

    private void MenuAiRecommend_Click(object? sender, RoutedEventArgs e)
    {
        var vm = Vm.CreateAiRecommendViewModel();
        var win = new Settings.AiRecommendWindow { DataContext = vm };
        win.Show(this);
    }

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
            var selectedPaths = GetSelectedFilePaths();
            if (selectedPaths.Count > 1 && Vm.IsFileSelected(item.FilePath))
                await EditTagsForItemsAsync(await CreateTemporaryImageItemsAsync(selectedPaths, loadTags: true));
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

    // Hover preview state is UI-thread confined. The request version makes a
    // completed background decode harmless after the pointer has moved away.
    private readonly DispatcherTimer _hoverPreviewTimer;
    private DispatcherTimer _hoverPreviewCloseTimer = null!;
    private HoverPreviewPopup _hoverPreview = null!;
    private CancellationTokenSource? _hoverPreviewCts;
    private ImageViewItem? _hoverPreviewCandidate;
    private Border? _hoverPreviewSource;
    private PixelRect? _hoverPreviewSourceRect;
    private PixelPoint _hoverPreviewAnchor;
    private PixelPoint? _hoverPreviewLastPointerScreen;
    private int _hoverPreviewRequestVersion;
    private int _hoverPreviewCloseGeneration;

    private void ReleaseHoverPreviewPopup()
    {
        var popup = _hoverPreview;
        HoverPreviewHost.IsOpen = false;
        popup.ResetPreviewSurface();
    }

    private void CreateHoverPreviewCloseTimer()
    {
        var generation = ++_hoverPreviewCloseGeneration;
        _hoverPreviewCloseTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(220),
            DispatcherPriority.Background,
            (_, _) =>
            {
                if (generation == _hoverPreviewCloseGeneration)
                    CloseHoverPreviewIfPointerLeftHoverSession();
            });
    }

    private void StopHoverPreviewCloseTimer()
    {
        _hoverPreviewCloseGeneration++;
        _hoverPreviewCloseTimer.Stop();
    }

    private int GetHoverPreviewMaxSize() =>
        Vm.AppSettings.HoverPreviewMaxSize > 0
            ? Vm.AppSettings.HoverPreviewMaxSize
            : HoverPreviewPopup.DefaultMaxPreviewWidth;

    private void Thumbnail_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Border border || border.DataContext is not ImageViewItem item)
            return;
        if (!IsSourceAvailable(item.FilePath) || !FileTypeConstants.IsImageFile(item.FilePath) || !File.Exists(item.FilePath))
            return;

        var pointer = this.PointToScreen(e.GetPosition(this));
        _hoverPreviewLastPointerScreen = pointer;
        BeginHoverPreview(border, item, pointer);
    }

    private void Thumbnail_PointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Border border && border.DataContext == _hoverPreviewCandidate)
            ScheduleHoverPreviewClose();
    }

    private void BeginHoverPreview(Border source, ImageViewItem item, PixelPoint anchor)
    {
        StopHoverPreviewCloseTimer();
        if (_hoverPreviewCandidate == item && ReferenceEquals(_hoverPreviewSource, source))
            return;

        CloseHoverPreview();
        _hoverPreviewCandidate = item;
        _hoverPreviewSource = source;
        _hoverPreviewSourceRect = GetScreenRect(source);
        _hoverPreviewAnchor = anchor;
        _hoverPreviewLastPointerScreen = anchor;
        _hoverPreviewTimer.Start();
    }

    private void UpdatePendingHoverPreviewAnchor(Border source, ImageViewItem item, PixelPoint anchor)
    {
        if (_hoverPreviewCandidate != item || !ReferenceEquals(_hoverPreviewSource, source) ||
            HoverPreviewHost.IsOpen)
            return;

        _hoverPreviewAnchor = anchor;
        _hoverPreviewLastPointerScreen = anchor;
        _hoverPreviewSourceRect = GetScreenRect(source);
        _hoverPreviewTimer.Stop();

        // Movement during an in-flight decode starts a fresh stillness session.
        // The completed old request is discarded by the request version check.
        var cts = _hoverPreviewCts;
        _hoverPreviewCts = null;
        if (cts != null)
        {
            _hoverPreviewRequestVersion++;
            cts.Cancel();
        }

        _hoverPreviewTimer.Start();
    }

    private void OnHoverPreviewTimerTick(object? sender, EventArgs e)
    {
        _hoverPreviewTimer.Stop();
        if (_hoverPreviewCandidate is not { } item || !FileTypeConstants.IsImageFile(item.FilePath))
            return;

        var cts = new CancellationTokenSource();
        _hoverPreviewCts = cts;
        var requestVersion = ++_hoverPreviewRequestVersion;
        _ = ShowHoverPreviewAsync(item, _hoverPreviewAnchor, requestVersion, cts);
    }

    private async Task ShowHoverPreviewAsync(
        ImageViewItem item,
        PixelPoint anchor,
        int requestVersion,
        CancellationTokenSource cts)
    {
        try
        {
            var maxPreviewSize = GetHoverPreviewMaxSize();
            var result = await Task.Run(() =>
            {
                cts.Token.ThrowIfCancellationRequested();
                var (width, height) = ThumbnailGenerator.GetDimensions(item.FilePath);
                if (width <= 0 || height <= 0)
                    return (Pixels: (byte[]?)null, DecodedWidth: 0, DecodedHeight: 0, OriginalWidth: 0, OriginalHeight: 0, FileSize: 0L);

                var scale = Math.Min(1d, Math.Min(maxPreviewSize / (double)width, maxPreviewSize / (double)height));
                var decodeWidth = Math.Max(1, (int)Math.Round(width * scale));
                var (pixels, decodedWidth, decodedHeight) = ThumbnailGenerator.DecodeRawPixels(item.FilePath, decodeWidth);
                cts.Token.ThrowIfCancellationRequested();
                long fileSize = new FileInfo(item.FilePath).Length;
                return (Pixels: pixels, DecodedWidth: decodedWidth, DecodedHeight: decodedHeight,
                    OriginalWidth: width, OriginalHeight: height, FileSize: fileSize);
            }, cts.Token);

            if (cts.Token.IsCancellationRequested || requestVersion != _hoverPreviewRequestVersion ||
                _hoverPreviewCandidate != item || result.Pixels == null)
                return;

            var popup = _hoverPreview;

            popup.MaxPreviewWidth = maxPreviewSize;
            popup.MaxPreviewHeight = maxPreviewSize;
            var sourceRect = GetScreenRect(_hoverPreviewSource!);
            _hoverPreviewSourceRect = sourceRect;
            var popupPosition = popup.Present(
                result.Pixels,
                result.DecodedWidth,
                result.DecodedHeight,
                item.FileName,
                result.OriginalWidth,
                result.OriginalHeight,
                result.FileSize,
                this,
                anchor,
                sourceRect);
            if (popupPosition is not { } position)
                return;

            var clientPosition = RootGrid.PointToClient(position);
            HoverPreviewHost.PlacementRect = new Rect(clientPosition, new Size(1, 1));
            HoverPreviewHost.IsOpen = true;
            Dispatcher.UIThread.Post(popup.RefreshActualScreenRect, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException)
        {
            // Pointer movement and view changes intentionally cancel pending reads.
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"悬停预览加载失败: {Path.GetFileName(item.FilePath)}: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_hoverPreviewCts, cts))
                _hoverPreviewCts = null;
            cts.Dispose();
        }
    }

    private PixelRect GetScreenRect(Border source)
    {
        var topLeft = source.PointToScreen(new Point(0, 0));
        var bottomRight = source.PointToScreen(new Point(source.Bounds.Width, source.Bounds.Height));
        return new PixelRect(
            topLeft.X,
            topLeft.Y,
            Math.Max(1, bottomRight.X - topLeft.X),
            Math.Max(1, bottomRight.Y - topLeft.Y));
    }

    private bool TryGetCursorScreenPoint(out PixelPoint point)
    {
        if (OperatingSystem.IsWindows() && GetCursorPos(out var nativePoint))
        {
            point = new PixelPoint(nativePoint.X, nativePoint.Y);
            _hoverPreviewLastPointerScreen = point;
            return true;
        }

        if (_hoverPreviewLastPointerScreen is { } lastPoint)
        {
            point = lastPoint;
            return true;
        }

        point = default;
        return false;
    }

    private bool IsCursorInActiveHoverSession()
    {
        if (_hoverPreviewCandidate == null || !TryGetCursorScreenPoint(out var cursor))
            return false;

        var sourceRect = _hoverPreviewSource != null
            ? GetScreenRect(_hoverPreviewSource)
            : _hoverPreviewSourceRect;
        if (sourceRect is { } source && cursor.X >= source.X && cursor.X < source.Right &&
            cursor.Y >= source.Y && cursor.Y < source.Bottom)
            return true;

        return false;
    }

    private void ScheduleHoverPreviewClose()
    {
        _hoverPreviewTimer.Stop();
        StopHoverPreviewCloseTimer();
        CreateHoverPreviewCloseTimer();
        _hoverPreviewCloseTimer.Start();
    }

    private void CloseHoverPreviewIfPointerLeftHoverSession()
    {
        if (IsCursorInActiveHoverSession())
        {
            StopHoverPreviewCloseTimer();
            return;
        }

        CloseHoverPreview();
    }

    private void CloseHoverPreview()
    {
        _hoverPreviewTimer.Stop();
        StopHoverPreviewCloseTimer();
        _hoverPreviewCandidate = null;
        _hoverPreviewSource = null;
        _hoverPreviewSourceRect = null;
        _hoverPreviewLastPointerScreen = null;
        _hoverPreviewRequestVersion++;

        var cts = _hoverPreviewCts;
        _hoverPreviewCts = null;
        if (cts != null)
        {
            cts.Cancel();
        }
        HoverPreviewHost.IsOpen = false;
        _hoverPreview.ResetPreviewSurface();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.CurrentLocation) or nameof(MainWindowViewModel.VirtualFolderTree))
            _ = SyncVirtualTreeSelectionAsync();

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
        if (sender is not ContextMenu menu ||
            (menu.PlacementTarget as Control)?.DataContext is not ImageViewItem clicked) return;

        var selection = GetTargetFilePathsForContextMenu(clicked);
        var missing = GetAvailability(clicked.FilePath) == MediaAvailability.Missing;
        var scoped = Vm.TryCaptureVirtualMembershipScope(out _, out _);
        var canOperateOnSelection = selection.All(IsSourceAvailable);
        var unavailableMessage = selection.Select(SourceUnavailableMessage).FirstOrDefault(message => message != null);
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            var needsSource = item.Classes.Contains("needs-source");
            var needsSelectionSources = item.Classes.Contains("needs-selection-sources");
            if (needsSource || needsSelectionSources)
            {
                item.IsEnabled = needsSource ? IsSourceAvailable(clicked.FilePath) : canOperateOnSelection;
                ToolTip.SetTip(item, needsSource ? SourceUnavailableMessage(clicked.FilePath) : unavailableMessage);
                ToolTip.SetShowOnDisabled(item, true);
            }
            if (item.Classes.Contains("virtual-add")) item.IsVisible = Vm.VirtualFolderRepository != null;
            if (item.Classes.Contains("recog-link")) item.IsVisible = Vm.RecognitionLibraryRepository != null;
            if (item.Classes.Contains("virtual-remove"))
            {
                item.IsVisible = scoped;
                item.Header = missing ? "移除失效关联…" : "从合集中移除…";
            }
            if (item.Classes.Contains("virtual-relink")) item.IsVisible = missing && Vm.GetMediaId(clicked.FilePath) != null;
        }
    }

    private async void Thumbnail_PointerMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (sender is not Avalonia.Controls.Border border) return;
        if (border.DataContext is not ImageViewItem item) return;

        _lastHoveredItem = item;
        _pendingClick = null; // movement cancels deferred single-select
        var point = e.GetCurrentPoint(border);
        var pointer = this.PointToScreen(e.GetPosition(this));
        if (!point.Properties.IsLeftButtonPressed && IsSourceAvailable(item.FilePath))
        {
            if (_hoverPreviewCandidate != item || !ReferenceEquals(_hoverPreviewSource, border))
                BeginHoverPreview(border, item, pointer);
            else
                UpdatePendingHoverPreviewAnchor(border, item, pointer);
        }

        if (!point.Properties.IsLeftButtonPressed) return;
        CloseHoverPreview();
        if (_dragPressArgs == null || _internalMediaDragKey != null) return;
        var dragPress = _dragPressArgs;
        _dragPressArgs = null;

        // Ensure the dragged item is selected
        if (!Vm.IsFileSelected(item.FilePath))
        {
            Vm.ReplaceSelectedFiles(new[] { item.FilePath });
        }

        var filePaths = GetSelectedFilePaths();
        if (filePaths.Count == 0 || !RequireMediaSources(filePaths)) return;
        var dragKey = Guid.NewGuid().ToString("N");
        _internalMediaDragKey = dragKey;

        try
        {
            _internalMediaDragSelection = await Vm.ResolveMediaReferencesAsync(filePaths);
            var dt = new Avalonia.Input.DataTransfer();
            var topLevel = TopLevel.GetTopLevel(border);
            if (topLevel?.StorageProvider != null)
            {
                // Batch-resolve all selected files to IStorageFile
                var storageFiles = new List<IStorageItem>();
                foreach (var path in filePaths)
                {
                    try
                    {
                        var file = await topLevel.StorageProvider.TryGetFileFromPathAsync(path);
                        if (file != null) storageFiles.Add(file);
                    }
                    catch { }
                }

                if (storageFiles.Count == 0) return;

                // One DataTransferItem per file (for external apps: Explorer, QQ, browser upload)
                foreach (var file in storageFiles)
                {
                    var dropItem = new Avalonia.Input.DataTransferItem();
                    dropItem.SetFile(file);
                    dt.Add(dropItem);
                }

                // One text item with all paths (for internal handlers: search zone, folder list)
                var textItem = new Avalonia.Input.DataTransferItem();
                textItem.SetText(string.Join("\r\n", filePaths));
                textItem.Set(InternalMediaDragFormat, dragKey);
                dt.Add(textItem);
            }

            if (dt.Items.Count == 0) return;

            await Avalonia.Input.DragDrop.DoDragDropAsync(
                dragPress, dt,
                Avalonia.Input.DragDropEffects.Copy);
        }
        catch (Exception ex) { ReportVirtualFolderError("拖动媒体失败", ex); }
        finally
        {
            _internalMediaDragKey = null;
            _internalMediaDragSelection = null;
            SetVirtualDropTarget(null);
        }
    }

    // ==================== Thumbnail Interaction ====================

    private async void Thumbnail_DoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        CloseHoverPreview();
        if (sender is not Avalonia.Controls.Border border) return;
        if (border.DataContext is not ImageViewItem item) return;
        await OpenMediaFileAsync(item.FilePath);
    }

    private async Task OpenMediaFileAsync(string filePath)
    {
        if (!RequireMediaSources([filePath]) || !File.Exists(filePath)) return;

        // Video and music: open with their system-default player.
        if (FileTypeConstants.IsVideoFile(filePath) || FileTypeConstants.IsMusicFile(filePath))
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = filePath,
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Failed to open media file: {ex.Message}");
            }
        }
        else
        {
            // Image: use built-in preview window
            await OpenPreviewForFileAsync(filePath);
        }
    }

    // ==================== Context Menu Handlers ====================

    /// <summary>Get ImageViewItem from MenuItem.DataContext (Avalonia inherits from PlacementTarget)</summary>
    private static ImageViewItem? GetCtxItem(object? sender) =>
        (sender as Avalonia.Controls.MenuItem)?.DataContext as ImageViewItem;

    private List<string> GetSelectedFilePaths() =>
        Vm.GetValidSelectedFilePaths()
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Creates lightweight items only for APIs that still require ImageViewItem.
    /// This deliberately never walks ContinuousImageItemSource, whose uncached
    /// entries must remain unmaterialized in continuous mode.
    /// </summary>
    private List<ImageViewItem> CreateTemporaryImageItems(IEnumerable<string> filePaths) =>
        filePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new ImageViewItem
            {
                FilePath = path,
                FileName = Path.GetFileName(path)
            })
            .ToList();

    private async Task<List<ImageViewItem>> CreateTemporaryImageItemsAsync(
        IEnumerable<string> filePaths, bool loadTags)
    {
        var items = CreateTemporaryImageItems(filePaths);
        if (!loadTags || items.Count == 0)
            return items;

        var tagsByPath = await Vm.EnsureTagsLoadedAsync(items.Select(item => item.FilePath).ToList());
        foreach (var item in items)
        {
            if (tagsByPath.TryGetValue(item.FilePath, out var tags))
                item.Tags = new List<string>(tags);
        }

        return items;
    }

    /// <summary>If the right-clicked item is in a multi-selection, operate on all selected paths; otherwise just the clicked path.</summary>
    private List<string> GetTargetFilePathsForContextMenu(ImageViewItem clickedItem)
    {
        var selectedPaths = GetSelectedFilePaths();
        return selectedPaths.Count > 1 && Vm.IsFileSelected(clickedItem.FilePath)
            ? selectedPaths
            : new List<string> { clickedItem.FilePath };
    }

    private MediaAvailability GetAvailability(string path) => Vm.GetMediaAvailability(path);

    private bool IsSourceAvailable(string path) => GetAvailability(path) is MediaAvailability.Available or MediaAvailability.Unknown;

    private string? SourceUnavailableMessage(string path) => GetAvailability(path) switch
    {
        MediaAvailability.Missing => $"源文件缺失：{path}",
        MediaAvailability.Unreadable => $"无法读取源文件：{path}",
        _ => null
    };

    private bool RequireMediaSources(IEnumerable<string> paths)
    {
        var message = paths.Select(SourceUnavailableMessage).FirstOrDefault(error => error != null);
        if (message == null) return true;
        Vm.StatusText = message;
        return false;
    }

    private async void MenuAddToVirtualFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is not { } clicked || Vm.VirtualFolderRepository is not { } repository) return;
        var paths = GetTargetFilePathsForContextMenu(clicked);
        if (!RequireMediaSources(paths)) return;
        try
        {
            var selection = await Vm.ResolveMediaReferencesAsync(paths);
            using var model = new VirtualFolderPickerViewModel(repository, selection.Count,
                (id, ct) => Vm.AddToVirtualFolderAsync(id, selection, ct));
            var window = new VirtualFolderPickerWindow
            {
                DataContext = model, CreateRootAsync = owner => CreateVirtualFolderAsync(owner, null)
            };
            await window.ShowDialog<bool>(this);
        }
        catch (Exception ex) { ReportVirtualFolderError("打开合集选择器失败", ex); }
    }

    private async void MenuLinkToArtistLibrary_Click(object? sender, RoutedEventArgs e)
        => await LinkSelectedImagesToLibraryAsync(sender, LibraryBuildTarget.Artist);

    private async void MenuLinkToCharacterLibrary_Click(object? sender, RoutedEventArgs e)
        => await LinkSelectedImagesToLibraryAsync(sender, LibraryBuildTarget.Character);

    private async Task LinkSelectedImagesToLibraryAsync(object? sender, LibraryBuildTarget target)
    {
        if (GetCtxItem(sender) is not { } clicked || Vm.RecognitionLibraryRepository is not { } repository)
            return;

        var imagePaths = GetTargetFilePathsForContextMenu(clicked)
            .Where(FileTypeConstants.IsImageFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (imagePaths.Count == 0)
        {
            Vm.StatusText = "选中的项目中没有可用于建库的图片文件。";
            return;
        }

        if (!RequireMediaSources(imagePaths))
            return;

        try
        {
            await Vm.EnsureRecognitionStoreSyncedAsync(target);
            var selection = await Vm.ResolveMediaReferencesAsync(imagePaths);
            var model = new RecognitionSamplePickerViewModel(repository, target, selection);
            var window = new Settings.RecognitionSamplePickerWindow { DataContext = model };
            if (await window.ShowDialog<bool>(this) && model.Result is { } res)
            {
                Vm.StatusText = res.AddedCount > 0
                    ? $"已将 {res.AddedCount} 张图片链接到「{res.EntryName}」（请前往自定义识别库管理点击「开始建库」生效）"
                    : $"选中的图片均已在「{res.EntryName}」的样本列表中。";
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"链接建库样本失败: {ex}");
            Vm.StatusText = $"链接建库样本失败: {ex.Message}";
        }
    }

    private async void MenuRemoveVirtualMemberships_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await RemoveVirtualMembershipsAsync(GetTargetFilePathsForContextMenu(clicked));
    }

    private async Task RemoveVirtualMembershipsAsync(IReadOnlyList<string> paths)
    {
        if (Vm.VirtualFolderRepository is not { } repository ||
            !Vm.TryCaptureVirtualMembershipScope(out var root, out var recursive)) return;
        try
        {
            var references = await Vm.ResolveMediaReferencesAsync(paths);
            var mediaPaths = references.Where(reference => reference.ImageMetaId.HasValue)
                .ToLookup(reference => reference.ImageMetaId!.Value, reference => reference.FilePath);
            var mediaIds = mediaPaths.Select(group => group.Key).ToArray();
            var memberships = await repository.GetMembershipsAsync(root, recursive, mediaIds);
            if (memberships.Count == 0)
            {
                Vm.StatusText = "当前范围内已无可移出的关联。";
                return;
            }
            if (recursive)
            {
                var folderPaths = new Dictionary<long, string>();
                foreach (var folderId in memberships.Select(member => member.VirtualFolderId).Distinct())
                {
                    var ancestry = await repository.GetAncestorsAsync(folderId);
                    folderPaths[folderId] = string.Join(" / ", ancestry.Select(folder => folder.Name));
                }
                var candidates = memberships.Select(member => new VirtualMembershipRemovalWindow.Candidate(
                    member, mediaPaths[member.ImageMetaId].First(), folderPaths[member.VirtualFolderId]))
                    .OrderBy(candidate => candidate.FileName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(candidate => candidate.FilePath, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(candidate => candidate.FolderPath, StringComparer.CurrentCultureIgnoreCase).ToArray();
                var window = new VirtualMembershipRemovalWindow(candidates);
                var selected = await window.ShowDialog<VirtualFolderMembership[]?>(this);
                if (selected is not { Length: > 0 }) return;
                memberships = selected;
            }
            await Vm.RemoveVirtualMembershipsAsync(root, recursive, memberships);
        }
        catch (Exception ex) { ReportVirtualFolderError("从合集中移除失败", ex); }
    }

    private async void MenuRelinkVirtualMedia_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await RelinkMissingMediaAsync(clicked.FilePath);
    }

    private async Task RelinkMissingMediaAsync(string path)
    {
        if (GetAvailability(path) != MediaAvailability.Missing || Vm.GetMediaId(path) is not { } id) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"为「{Path.GetFileName(path)}」选择新位置", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("支持的媒体")
                {
                    Patterns = FileTypeConstants.AllMediaExtensions.Select(extension => $"*{extension}").ToArray()
                }]
            });
            if (files.Count == 0) return;
            if (files[0].TryGetLocalPath() is not { } newPath)
            {
                Vm.StatusText = "请选择本地媒体文件。";
                return;
            }
            await Vm.RelinkVirtualMediaAsync(id, path, newPath);
        }
        catch (Exception ex) { ReportVirtualFolderError("重新定位失败", ex); }
    }

    private async void MenuEditTag_Click(object? sender, RoutedEventArgs e)
    {
        var clicked = GetCtxItem(sender);
        if (clicked == null)
            return;

        var targetPaths = GetTargetFilePathsForContextMenu(clicked);
        if (targetPaths.Count <= 1)
        {
            await EditTagForItemAsync(clicked);
        }
        else
        {
            await EditTagsForItemsAsync(await CreateTemporaryImageItemsAsync(targetPaths, loadTags: true));
        }
    }

    private async void MenuRegenerateThumbnail_Click(object? sender, RoutedEventArgs e)
    {
        var clicked = GetCtxItem(sender);
        if (clicked == null) return;

        var paths = GetTargetFilePathsForContextMenu(clicked);
        await RegenerateThumbnailsForFilesAsync(paths);
    }

    private async void MenuRegenerateMusicCover_Click(object? sender, RoutedEventArgs e)
    {
        var clicked = GetCtxItem(sender);
        if (clicked == null) return;

        var paths = GetTargetFilePathsForContextMenu(clicked)
            .Where(FileTypeConstants.IsMusicFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        await RegenerateThumbnailsForFilesAsync(paths, musicCover: true);
    }

    private async Task RegenerateThumbnailsForFilesAsync(IReadOnlyList<string> paths, bool musicCover = false)
    {
        if (!RequireMediaSources(paths)) return;
        if (paths.Count == 0) return;
        var items = CreateTemporaryImageItems(paths);
        items.AddRange(Vm.GetMaterializedThumbnailItems(paths));

        var result = await Vm.PageManager.RegenerateThumbnailsAsync(items);
        Vm.RefreshDetailsForFiles(paths, reloadThumbnail: true);
        Vm.StatusText = $"{(musicCover ? "音乐封面" : "缩略图")}：已生成 {result.Generated} 个" +
            (result.NoArtwork > 0 ? $"，无封面 {result.NoArtwork} 个" : "") +
            (result.Failed > 0 ? $"，失败或取消 {result.Failed} 个" : "") +
            (result.InvalidationNotSaved > 0 ? "；缓存失效状态未保存，重启后可能恢复旧缓存" : "");
    }

    private async Task<bool> EditTagForItemAsync(ImageViewItem item, Point? placement = null)
    {
        var allTags = Vm.GetAllTagCountsSnapshot();

        // ✅ 如果 Tags 为空，主动从数据库加载
        var currentTags = item.Tags;
        if (currentTags.Count == 0)
        {
            var tagsFromDb = await Vm.GetTagsForFileAsync(item.FilePath);
            if (tagsFromDb.Count > 0)
            {
                item.Tags = tagsFromDb;
                item.NotifyAll();
                currentTags = tagsFromDb;
            }
        }

        using var ratingEditor = Vm.CreateSingleRatingEditor(item.FilePath);
        var tagVm = new TagEditViewModel(
            string.Join(", ", currentTags),
            allTags,
            Vm.AppSettings.FavoriteTags,
            Vm.AppSettings.MaxTagSuggestionCount,
            onRenameTag: (oldName, newName) => Vm.RenameTagAsync(oldName, newName),
            onMergeTags: (oldName, newName) => Vm.MergeTagsAsync(oldName, newName))
        {
            RatingEditor = ratingEditor
        };

        var win = new Settings.TagEditWindow { DataContext = tagVm };
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        PixelPoint screenPos;
        if ((placement ?? _lastClickScreenPos) is { } position)
        {
            screenPos = this.PointToScreen(position);
        }
        else
        {
            // Get current mouse cursor position on screen via Win32 API
            POINT pt;
            GetCursorPos(out pt);
            screenPos = new PixelPoint(pt.X, pt.Y);
        }
        // Use the screen that contains the cursor, not always primary
        var screen = Screens.ScreenFromPoint(screenPos) ?? Screens.Primary;
        var bounds = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        int x = (int)screenPos.X;
        int y = (int)screenPos.Y;
        int w = (int)win.Width;
        int h = (int)win.Height;
        if (x + w > bounds.X + bounds.Width)  x = bounds.X + bounds.Width - w;
        if (y + h > bounds.Y + bounds.Height) y = bounds.Y + bounds.Height - h;
        if (x < bounds.X) x = bounds.X;
        if (y < bounds.Y) y = bounds.Y;
        win.Position = new PixelPoint(x, y);
        var result = await win.ShowDialog<bool>(this);

        if (result)
        {
            var newTags = tagVm.ResultText
                .Split(',')
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            await Vm.SetImageTagsAsync(item.FilePath, newTags);
            item.Tags = newTags;
            item.NotifyAll();
            await Vm.RefreshTagCountsAsync(forceRefresh: true);
            await Vm.SaveSettingsAsync();
        }

        return result;
    }

    private async Task EditTagsForItemsAsync(List<ImageViewItem> items)
    {
        var allTags = Vm.GetAllTagCountsSnapshot();

        // ✅ 批量从数据库加载 Tags（如果缓存未命中）
        var filePaths = items.Select(i => i.FilePath).ToList();
        var tagsDict = await Vm.EnsureTagsLoadedAsync(filePaths);

        // 更新 ImageViewItem
        foreach (var item in items)
        {
            if (item.Tags.Count == 0 && tagsDict.TryGetValue(item.FilePath, out var tags) && tags.Count > 0)
            {
                item.Tags = tags;
                item.NotifyAll();
            }
        }

        // 计算交集：所有选中图片共有的 tag
        var tagSets = items.Select(i => new HashSet<string>(i.Tags, StringComparer.OrdinalIgnoreCase)).ToList();
        var intersection = new List<string>();
        if (tagSets.Count > 0)
        {
            foreach (var tag in tagSets[0])
            {
                if (tagSets.Skip(1).All(s => s.Contains(tag)))
                    intersection.Add(tag);
            }
        }

        using var ratingEditor = Vm.CreateBatchRatingEditor(filePaths);
        var tagVm = new TagEditViewModel(
            intersection,
            allTags,
            Vm.AppSettings.FavoriteTags,
            Vm.AppSettings.MaxTagSuggestionCount,
            onAddTagToAll: async tag =>
            {
                foreach (var item in items)
                {
                    if (!item.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                        item.Tags.Add(tag);
                }
                await Vm.AddTagToImagesBatchAsync(
                    items.Select(i => i.FilePath).ToList(), tag);
            },
            onRemoveTagFromAll: async tag =>
            {
                foreach (var item in items)
                    item.Tags.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
                await Vm.RemoveTagFromImagesBatchAsync(
                    items.Select(i => i.FilePath).ToList(), tag);
            },
            onClearAllTags: async () =>
            {
                foreach (var item in items)
                    item.Tags.Clear();
                await Vm.ClearTagsFromImagesBatchAsync(
                    items.Select(i => i.FilePath).ToList());
            })
        {
            RatingEditor = ratingEditor
        };

        var win = new Settings.TagEditWindow { DataContext = tagVm };
        win.Title = $"编辑 Tag — {items.Count} 张图片";
        await win.ShowDialog<bool>(this);

        foreach (var item in items)
            item.NotifyAll();
        await Vm.RefreshTagCountsAsync(forceRefresh: true);
    }

    private async void MenuClearSelectedTags_Click(object? sender, RoutedEventArgs e)
    {
        var selectedPaths = GetSelectedFilePaths();
        if (selectedPaths.Count == 0) { Vm.StatusText = "未选中图片"; return; }

        var ok = await ShowConfirmDialogAsync($"确定要清空 {selectedPaths.Count} 张选中图片的所有标签？");
        if (!ok) return;
        AppLogger.Warn($"ClearSelectedTags confirmed count={selectedPaths.Count}");
        await Vm.ClearTagsFromImagesBatchAsync(selectedPaths);
        AppLogger.Info($"ClearSelectedTags tag counts refreshed count={selectedPaths.Count}");
        Vm.StatusText = $"已清空 {selectedPaths.Count} 张图片的标签";
    }

    private async void MenuAutoTag_Click(object? sender, RoutedEventArgs e)
    {
        var ctxItem = GetCtxItem(sender);
        var filePaths = ctxItem is null
            ? GetSelectedFilePaths()
            : GetTargetFilePathsForContextMenu(ctxItem);
        if (!RequireMediaSources(filePaths)) return;
        if (filePaths.Count == 0)
        {
            Vm.StatusText = "未找到图片";
            return;
        }

        await RunAutoTagAsync(null, filePaths, false);
    }

    private async void MenuCopyImage_Click(object? sender, RoutedEventArgs e)
    {
        var item = GetCtxItem(sender);
        if (item != null)
            await CopyImageToClipboardAsync(item.FilePath);
    }

    private async void MenuFindSimilar_Click(object? sender, RoutedEventArgs e)
    {
        var baseItem = GetCtxItem(sender);
        if (baseItem == null) return;

        if (int.TryParse((sender as MenuItem)?.Tag?.ToString(), out var mode) &&
            Enum.IsDefined(typeof(SimilaritySearchMode), mode))
        {
            Vm.SelectSimilarityMode((SimilaritySearchMode)mode);
        }

        await SearchSimilarForFileAsync(baseItem.FilePath);
    }

    private async void MenuRegionSearch_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item && RequireMediaSources([item.FilePath]))
            await OpenRegionSearchAsync(item.FilePath);
    }

    private async void ExternalRegionSearch_Click(object? sender, RoutedEventArgs e)
    {
        ImageSearchButtonA.Flyout?.Hide();
        await OpenRegionSearchAsync(null);
    }

    private async Task SearchSimilarForFileAsync(string path, SimilaritySearchMode? requestedMode = null)
    {
        if (!RequireMediaSources([path])) return;
        var version = ++_regionOpenVersion;
        var mode = requestedMode ?? (SimilaritySearchMode)Math.Clamp(Vm.SelectedSimilarityMode, 0, 3);
        ImageSearchButtonA.Flyout?.Hide();
        CloseHoverPreview();
        Vm.PreSearchScrollOffset = ThumbnailScrollViewer.Offset.Y;
        await Vm.SearchWholeImageAsync(path, mode,
            () => !_windowCloseStarted && version == _regionOpenVersion);
    }

    private async void MenuVectorIndexSettings_Click(object? sender, RoutedEventArgs e)
    {
        var viewModel = Vm.CreateVectorIndexViewModel();
        var window = new Settings.VectorIndexWindow { DataContext = viewModel };
        await window.ShowDialog(this);
    }

    private async void MenuSearchOnline_Click(object? sender, RoutedEventArgs e)
    {
        var item = GetCtxItem(sender);
        if (item == null || !RequireMediaSources([item.FilePath]) || !File.Exists(item.FilePath)) return;

        var tag = (sender as MenuItem)?.Tag as string;
        if (string.IsNullOrEmpty(tag)) return;

        Vm.StatusText = "正在上传搜图...";
        var ok = await OnlineSearchHelper.SearchAsync(item.FilePath, tag);
        if (!ok)
        {
            OnlineSearchHelper.OpenHomePage(tag);
            Vm.StatusText = "已打开搜图页面，请手动上传图片";
        }
        else
        {
            Vm.StatusText = "搜图结果已打开";
        }
    }

    private void MenuOpenInExplorer_Click(object? sender, RoutedEventArgs e)
    {
        var item = GetCtxItem(sender);
        if (item != null && RequireMediaSources([item.FilePath]) && File.Exists(item.FilePath))
            OpenInExplorer(item.FilePath);
    }

    private async void MenuDeleteFile_Click(object? sender, RoutedEventArgs e)
    {
        var clicked = GetCtxItem(sender);
        if (clicked == null) return;
        var filePaths = GetTargetFilePathsForContextMenu(clicked);
        if (filePaths.Count > 0)
            await DeleteSelectedFilesAsync(filePaths);
    }

    private async void MenuCopyFileToFolder_Click(object? sender, RoutedEventArgs e)
    {
        var clicked = GetCtxItem(sender);
        if (clicked == null) return;
        await TransferFilesToFolderAsync(GetTargetFilePathsForContextMenu(clicked), move: false);
    }

    private async void MenuMoveFileToFolder_Click(object? sender, RoutedEventArgs e)
    {
        var clicked = GetCtxItem(sender);
        if (clicked == null) return;
        await TransferFilesToFolderAsync(GetTargetFilePathsForContextMenu(clicked), move: true);
    }

    private async Task TransferFilesToFolderAsync(IReadOnlyList<string> filePaths, bool move)
    {
        if (!RequireMediaSources(filePaths)) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = move ? "选择要移动到的目标文件夹（剪贴）" : "选择要复制到的目标文件夹",
            AllowMultiple = false
        });
        if (folders.Count == 0) return;

        var targetDir = folders[0].Path.LocalPath;
        if (move)
            await Vm.MoveFilesAsync(filePaths, targetDir);
        else
            await Vm.CopyFilesAsync(filePaths, targetDir);
    }

    private async void OnDetailAction(DetailPaneAction action, string? path)
    {
        if (_windowCloseStarted)
            return;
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

        if (path is null || !Vm.DetailsPane.IsOpen ||
            !StringComparer.OrdinalIgnoreCase.Equals(path, Vm.DetailsPane.CurrentPath) ||
            (!Vm.DetailsPane.IsFolder && FindActiveFileIndex(path) < 0))
            return;

        try
        {
            if (Vm.DetailsPane.IsFolder)
            {
                switch (action)
                {
                    case DetailPaneAction.Open:
                        await TryOpenFolderPathAsync(path);
                        break;
                    case DetailPaneAction.CopyPath when Clipboard is { } folderClipboard:
                        await folderClipboard.SetTextAsync(path);
                        Vm.StatusText = "已复制文件夹路径";
                        break;
                    case DetailPaneAction.Explorer when Directory.Exists(path):
                        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                        break;
                    case DetailPaneAction.RefreshFolder:
                    case DetailPaneAction.RetryPreview:
                        Vm.RefreshFolderDetails(path);
                        break;
                }
                return;
            }
            if (action is not (DetailPaneAction.EditTags or DetailPaneAction.CopyPath or DetailPaneAction.Relink or
                DetailPaneAction.RemoveInvalidMembership) && !RequireMediaSources([path])) return;
            switch (action)
            {
                case DetailPaneAction.Relink:
                    await RelinkMissingMediaAsync(path);
                    break;
                case DetailPaneAction.RemoveInvalidMembership:
                    await RemoveVirtualMembershipsAsync([path]);
                    break;
                case DetailPaneAction.Open:
                    await OpenMediaFileAsync(path);
                    break;
                case DetailPaneAction.EditTags when Vm.DetailsPane.CanEditTags:
                    var item = new ImageViewItem { FilePath = path, FileName = Path.GetFileName(path) };
                    var position = DetailsPaneView.TranslatePoint(new Point(15, 49), this);
                    await EditTagForItemAsync(item, position);
                    break;
                case DetailPaneAction.RegionSearch:
                    await OpenRegionSearchAsync(path);
                    break;
                case DetailPaneAction.SimilarContent:
                    await OpenRegionImageSearchAsync(path);
                    break;
                case DetailPaneAction.Perceptual:
                case DetailPaneAction.Semantic:
                case DetailPaneAction.Atmosphere:
                case DetailPaneAction.Color:
                    if (!FileTypeConstants.IsImageFile(path))
                        break;
                    Vm.SelectSimilarityMode(Enum.Parse<SimilaritySearchMode>(action.ToString()));
                    await SearchSimilarForFileAsync(path);
                    break;
                case DetailPaneAction.CopyPath:
                    if (Clipboard is { } clipboard)
                    {
                        await clipboard.SetTextAsync(path);
                        Vm.StatusText = "已复制当前文件路径";
                    }
                    break;
                case DetailPaneAction.Explorer when File.Exists(path):
                    OpenInExplorer(path);
                    break;
                case DetailPaneAction.CopyToFolder:
                case DetailPaneAction.MoveToFolder:
                    await TransferFilesToFolderAsync([path], move: action == DetailPaneAction.MoveToFolder);
                    break;
                case DetailPaneAction.RegenerateThumbnail:
                    await RegenerateThumbnailsForFilesAsync([path], FileTypeConstants.IsMusicFile(path));
                    break;
                case DetailPaneAction.RetryPreview:
                    Vm.DetailsPane.RetryPreview();
                    break;
                case DetailPaneAction.RetrySave:
                    await Vm.DetailsPane.RetrySaveAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"预览栏操作失败: {ex.Message}");
            Vm.StatusText = $"操作失败：{ex.Message}";
        }
    }

    private async void MenuRefreshFolder_Click(object? sender, RoutedEventArgs e)
    {
        try { await Vm.RefreshLocationWithCoversAsync(); }
        catch (Exception ex) { ReportVirtualFolderError("刷新当前位置失败", ex); }
    }

    private async void MenuWallpaperSettings_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new WallpaperSettingViewModel(Vm.AppSettings, ApplyWallpaper);
        var win = new Settings.WallpaperSettingWindow { DataContext = vm };
        await win.ShowDialog(this);
    }

    private void ApplyWallpaper()
    {
        var path = Vm.AppSettings.WallpaperPath;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            try
            {
                if (Background is Avalonia.Media.ImageBrush { Source: IDisposable oldBitmap })
                    oldBitmap.Dispose();
                var brush = new Avalonia.Media.ImageBrush(
                    new Avalonia.Media.Imaging.Bitmap(path));
                brush.Opacity = Vm.AppSettings.WallpaperOpacity;
                brush.Stretch = Vm.AppSettings.WallpaperStretch switch
                {
                    "None" => Avalonia.Media.Stretch.None,
                    "Fill" => Avalonia.Media.Stretch.Fill,
                    "UniformToFill" => Avalonia.Media.Stretch.UniformToFill,
                    _ => Avalonia.Media.Stretch.Uniform
                };
                // Set alignment
                brush.AlignmentX = Vm.AppSettings.WallpaperAlignment switch
                {
                    "TopLeft" or "BottomLeft" => Avalonia.Media.AlignmentX.Left,
                    "TopRight" or "BottomRight" => Avalonia.Media.AlignmentX.Right,
                    _ => Avalonia.Media.AlignmentX.Center
                };
                brush.AlignmentY = Vm.AppSettings.WallpaperAlignment switch
                {
                    "TopLeft" or "TopRight" => Avalonia.Media.AlignmentY.Top,
                    "BottomLeft" or "BottomRight" => Avalonia.Media.AlignmentY.Bottom,
                    _ => Avalonia.Media.AlignmentY.Center
                };
                Background = brush;
            }
            catch { }
        }
        else
        {
            ClearValue(BackgroundProperty);
        }
        _ = Vm.SaveSettingsAsync();
    }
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
            _ = OpenFolderOrRelocateAsync(fi);
        }
    }

    private ViewModels.FolderTreeNode? _rightClickedFolder;

    // Folder cards are intentionally consumed through a small reflection-based
    // adapter until FolderViewItem and its commands are part of the VM contract.
    private string? _folderCardPath;
    private string? _folderCardName;

    private static string? GetObjectString(object? value, string propertyName)
    {
        if (value == null) return null;
        try
        {
            return value.GetType().GetProperty(propertyName)?.GetValue(value)?.ToString();
        }
        catch { return null; }
    }

    private async Task<bool> TryOpenFolderPathAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        await Vm.OpenFolderFromCardAsync(path);
        return true;
    }

    private FolderViewItem? CaptureFolderCard(object? source)
    {
        var control = source as Control;
        var data = control?.DataContext;
        // Menu items live in a popup, so their DataContext is not the card. Resolve
        // the placement target every time a command is invoked instead of relying on
        // an earlier pointer event (which can be stale after card virtualization).
        for (var ancestor = control; data is not FolderViewItem && ancestor != null; ancestor = ancestor.Parent as Control)
        {
            if (ancestor is ContextMenu contextMenu)
                data = contextMenu.PlacementTarget?.DataContext;
        }

        if (data is not FolderViewItem folder)
            return null;

        _folderCardPath = GetObjectString(data, "Path");
        _folderCardName = GetObjectString(data, "DisplayName") ??
                          (string.IsNullOrWhiteSpace(_folderCardPath) ? null : Path.GetFileName(_folderCardPath));
        if (!string.IsNullOrWhiteSpace(_folderCardPath))
        {
            _rightClickedFolder = new FolderTreeNode
            {
                Path = _folderCardPath,
                DisplayName = _folderCardName ?? _folderCardPath,
                DbId = 0
            };
        }
        return folder;
    }

    private async void FolderCard_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (CaptureFolderCard(sender)?.VirtualFolderId is { } id)
        {
            e.Handled = true;
            await NavigateToVirtualFolderAsync(id);
            return;
        }
        if (await TryOpenFolderPathAsync(_folderCardPath))
            e.Handled = true;
    }

    private void FolderCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control) return;
        var point = e.GetCurrentPoint(control);
        var folder = CaptureFolderCard(sender);
        if (folder == null) return;

        if (point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed)
            SelectFolderCard(folder);
    }

    private async void FolderBreadcrumb_NavigateRequested(object? sender, BreadcrumbNavigationEventArgs e)
    {
        if (e.VirtualFolderId is { } id) await NavigateToVirtualFolderAsync(id);
        else await TryOpenFolderPathAsync(e.Path);
    }

    private async void WorkspaceFolderTitle_Click(object? sender, RoutedEventArgs e) =>
        await TryOpenFolderPathAsync(Vm.CurrentFolder);

    private void FolderCardContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var folder = CaptureFolderCard(menu.PlacementTarget);
        foreach (var item in menu.Items.OfType<Control>())
            item.IsVisible = folder?.VirtualFolderId.HasValue != true;
        if (folder != null)
            SelectFolderCard(folder);
    }

    private void FolderCardClearTags_Click(object? sender, RoutedEventArgs e)
    {
        CaptureFolderCard(sender);
        if (_rightClickedFolder == null) return;
        MenuClearFolderTags_Click(sender, e);
    }

    private async void FolderCardRegenerateThumbnail_Click(object? sender, RoutedEventArgs e)
    {
        CaptureFolderCard(sender);
        if (string.IsNullOrWhiteSpace(_folderCardPath)) return;
        var recursive = await Settings.FolderActionDialog.ShowScopeAsync(
            this, "重新生成缩略图", _folderCardName ?? "文件夹", _folderCardPath,
            "选择要重新生成缩略图的文件夹范围。", "开始生成", true);
        if (recursive == null) return;
        var paths = FolderContentOperations.EnumerateMediaFiles(_folderCardPath, recursive.Value);
        var items = CreateTemporaryImageItems(paths);
        await Vm.PageManager.RegenerateThumbnailsAsync(items);
        Vm.RefreshDetailsForFiles(items.Select(item => item.FilePath), reloadThumbnail: true);
        await Vm.RefreshFolderItemsAsync();
        Vm.StatusText = $"已重新生成 {items.Count} 个缩略图";
    }

    private void FolderCardOpenInExplorer_Click(object? sender, RoutedEventArgs e)
    {
        CaptureFolderCard(sender);
        if (!string.IsNullOrWhiteSpace(_folderCardPath) && Directory.Exists(_folderCardPath))
            OpenInExplorer(_folderCardPath);
    }

    private async void FolderCardDelete_Click(object? sender, RoutedEventArgs e)
    {
        CaptureFolderCard(sender);
        if (string.IsNullOrWhiteSpace(_folderCardPath) || !Directory.Exists(_folderCardPath)) return;
        var ok = await Settings.FolderActionDialog.ShowConfirmAsync(
            this, "删除文件夹", _folderCardName ?? "文件夹", _folderCardPath,
            "将从磁盘删除该文件夹及其中的全部内容，此操作不可撤销。", "删除");
        if (!ok) return;

        var path = _folderCardPath;
        try
        {
            Vm.SuppressDeletedEvent();
            await Task.Run(() => Directory.Delete(path, recursive: true));
            await Vm.HandleLocalFolderDeletedAsync(path);
            if (string.Equals(Vm.CurrentFolder, path, StringComparison.OrdinalIgnoreCase))
                await Vm.LoadFolderAfterDeletionAsync(Path.GetDirectoryName(path) ?? Vm.CurrentFolder);
            else
                await Vm.SyncCurrentFolderAsync();
            Vm.StatusText = $"已删除文件夹：{Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            Vm.StatusText = $"删除文件夹失败：{ex.Message}";
        }
        finally
        {
            Vm.RestoreDeletedEvent();
        }
    }

    private async void FolderCardCopy_Click(object? sender, RoutedEventArgs e)
    {
        CaptureFolderCard(sender);
        if (string.IsNullOrWhiteSpace(_folderCardPath) || !Directory.Exists(_folderCardPath)) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择要复制到的目标文件夹", AllowMultiple = false
        });
        if (folders.Count == 0) return;
        var targetRoot = folders[0].Path.LocalPath;
        if (!FolderContentOperations.IsSafeCopyOrMoveDestination(_folderCardPath, targetRoot))
        {
            Vm.StatusText = "不能复制到文件夹自身或其子文件夹";
            return;
        }
        var destination = Path.Combine(targetRoot, Path.GetFileName(_folderCardPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        try
        {
            await Task.Run(() => CopyDirectory(_folderCardPath, destination));
            await Vm.HandleLocalFolderCreatedOrCopiedAsync(destination);
            Vm.StatusText = $"已复制文件夹到：{targetRoot}";
        }
        catch (Exception ex) { Vm.StatusText = $"复制文件夹失败：{ex.Message}"; }
    }

    private async void FolderCardMove_Click(object? sender, RoutedEventArgs e)
    {
        CaptureFolderCard(sender);
        if (string.IsNullOrWhiteSpace(_folderCardPath) || !Directory.Exists(_folderCardPath)) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择要移动到的目标文件夹", AllowMultiple = false
        });
        if (folders.Count == 0) return;
        var targetRoot = folders[0].Path.LocalPath;
        if (!FolderContentOperations.IsSafeCopyOrMoveDestination(_folderCardPath, targetRoot))
        {
            Vm.StatusText = "不能移动到文件夹自身或其子文件夹";
            return;
        }
        await Vm.MoveDirectoryAsync(_folderCardPath, targetRoot);
    }

    private static void CopyDirectory(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("不支持复制包含目录联接或符号链接的文件夹");
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不支持复制包含目录联接或符号链接的文件夹");
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private async Task ShowFolderScopePlaceholderAsync(string title, string description, string action)
    {
        if (string.IsNullOrWhiteSpace(_folderCardPath)) return;
        var recursive = await Settings.FolderActionDialog.ShowScopeAsync(
            this, title, _folderCardName ?? "文件夹", _folderCardPath, description, action, true);
        if (recursive != null)
            Vm.StatusText = description;
    }

    private ViewModels.FolderTreeNode? GetContextMenuFolder(object? sender)
    {
        return _rightClickedFolder ?? LstFolders.SelectedItem as ViewModels.FolderTreeNode;
    }

    private FolderTreeNode? CaptureContextMenuFolder(object? sender)
    {
        var folder = GetContextMenuFolder(sender);
        return folder == null ? null : new FolderTreeNode
        {
            Path = folder.Path, DisplayName = folder.DisplayName, Alias = folder.Alias, DbId = folder.DbId
        };
    }

    private void FolderContextMenu_Opened(object? sender, RoutedEventArgs e) => RefreshFolderMenuState();

    private void RefreshFolderMenuState()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        FolderCollapseBranchMenu.IsEnabled = GetContextMenuFolder(null) is { } node &&
            EnumerateTreeBranch(node, n => n.Children).Any(n => n.IsExpanded);
        FolderAutoTagMenu.IsEnabled = !vm.IsAutoTagRunning;
        FolderCharacterMenu.IsEnabled = _characterMatchScope == null;
        var artistRunning = _artistMatchScope != null || _artistMatchGlobalRunning;
        FolderArtistMenu.IsEnabled = !artistRunning;
        FolderStopArtistMenu.IsVisible = artistRunning;
        FolderStopArtistMenu.IsEnabled = artistRunning;
        MenuMatchAllArtistsItem.IsEnabled = !artistRunning && _clearTagsScope == null;
        MenuStopAllArtistsItem.IsVisible = artistRunning;
        MenuStopAllArtistsItem.IsEnabled = artistRunning;
        FolderClearTagsMenu.IsEnabled = _clearTagsScope == null;
        var videoRunning = Volatile.Read(ref _videoOriginalFrameBatchRunning) != 0;
        FolderVideoMenu.IsEnabled = !videoRunning;
        FolderStopVideoMenu.IsVisible = videoRunning;
        FolderStopVideoMenu.IsEnabled = _videoOriginalFrameBatchCts?.IsCancellationRequested == false;
        FolderStopVideoMenu.Header = $"停止视频原始帧生成：{_videoOriginalFrameTargetName}";
        ToolTip.SetTip(FolderStopVideoMenu, _videoOriginalFrameTargetPath);
        var prewarmRunning = Volatile.Read(ref _prewarmThumbnailsRunning) != 0;
        FolderPrewarmThumbnailsMenu.IsEnabled = !prewarmRunning;
        FolderStopPrewarmThumbnailsMenu.IsVisible = prewarmRunning;
        FolderStopPrewarmThumbnailsMenu.IsEnabled = _prewarmThumbnailsCts?.IsCancellationRequested == false;
        FolderStopPrewarmThumbnailsMenu.Header = $"停止媒体缩略图预生成：{_prewarmThumbnailsTargetName}";
        ToolTip.SetTip(FolderStopPrewarmThumbnailsMenu, _prewarmThumbnailsTargetPath);
    }

    private bool IsBlockedByTagClear(FolderOperationScope scope)
    {
        if (_clearTagsScope?.Overlaps(scope) != true) return false;
        Vm.StatusText = "目标范围正在清空标签，请等待完成后再开始。";
        return true;
    }

    private async void MenuRenameFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folder = CaptureContextMenuFolder(sender);
        if (folder == null) return;
        var alias = await Settings.FolderActionDialog.ShowAliasAsync(
            this, folder.DisplayName, folder.Path, folder.Alias);
        if (alias == null) return;
        try
        {
            await Vm.UpdateFolderAliasAsync(folder.Path, string.IsNullOrWhiteSpace(alias) ? null : alias);
        }
        catch (Exception ex)
        {
            Vm.StatusText = $"保存显示名称失败：{ex.Message}";
            AppLogger.Error($"Folder alias failed: {ex}");
        }
    }

    private async void MenuArchiveFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folder = GetContextMenuFolder(sender);
        if (folder == null) return;
        if (!await Settings.FolderActionDialog.ShowConfirmAsync(
            this, "归档文件夹", folder.DisplayName, folder.Path,
            "归档后文件夹不会显示在左侧目录中，数据仍会保留，可在设置中恢复显示。", "归档"))
            return;

        LstFolders.SelectedItem = folder;
        await Vm.ArchiveFolderCommand.ExecuteAsync(null);
    }

    private async void MenuArchivedFolders_Click(object? sender, RoutedEventArgs e)
    {
        var window = new Settings.ArchivedFoldersWindow
        {
            DataContext = new ArchivedFoldersViewModel(Vm.FolderRepository)
        };
        await window.ShowDialog(this);
        await Vm.RefreshFolderTreeAsync();
    }

    private async void MenuComputeAutoTags_Click(object? sender, RoutedEventArgs e)
    {
        var folder = CaptureContextMenuFolder(sender);
        if (folder == null || Vm.IsAutoTagRunning) return;
        var recursive = await Settings.FolderActionDialog.ShowScopeAsync(
            this, "自动打标", folder.DisplayName, folder.Path,
            "为所选范围内的图片计算标签，自动跳过已打标图片。", "开始打标", _lastAutoTagRecursive);
        if (recursive == null) return;
        _lastAutoTagRecursive = recursive.Value;
        await RunAutoTagAsync(folder, null, recursive.Value);
    }

    private async void MenuComputeHashes_Click(object? sender, RoutedEventArgs e)
    {
        var folder = CaptureContextMenuFolder(sender);
        if (folder == null) return;
        var failedOnly = await Settings.FolderActionDialog.ShowHashModeAsync(this, folder.DisplayName, folder.Path);
        if (failedOnly == null) return;
        try
        {
            if (failedOnly.Value) await Vm.RecomputeFailedHashesForFolderAsync(folder);
            else await Vm.ComputeHashesIncrementallyForFolderAsync(folder);
        }
        catch (Exception ex)
        {
            Vm.StatusText = $"计算图片指纹失败：{ex.Message}";
            AppLogger.Error($"Folder fingerprints failed: {ex}");
        }
    }

    private async void MenuClearFolderTags_Click(object? sender, RoutedEventArgs e)
    {
        var folder = CaptureContextMenuFolder(sender);
        if (folder == null || _clearTagsScope != null) return;
        var recursive = await Settings.FolderActionDialog.ShowScopeAsync(
            this, "清空标签", folder.DisplayName, folder.Path,
            "将删除所选范围内的全部标签（包括手动和自动标签），并重置打标状态。图片和视频文件不会被删除。此操作无法撤销。",
            "清空标签");
        if (recursive == null) return;
        var scope = FolderOperationScope.ForFolder(folder.Path, recursive.Value);
        if (_clearTagsScope != null || _autoTagScope?.Overlaps(scope) == true || _characterMatchScope?.Overlaps(scope) == true ||
            _artistMatchGlobalRunning || _artistMatchScope?.Overlaps(scope) == true)
        {
            Vm.StatusText = "目标范围正在打标、匹配角色/画师标签或清空标签，请等待完成后重试。";
            return;
        }
        _clearTagsScope = scope;
        RefreshFolderMenuState();
        try
        {
            var files = recursive.Value
                ? await GetImageFilesRecursiveAsync(folder.Path)
                : await GetImageFilesInFolderAsync(folder.Path);
            if (files.Count == 0) { Vm.StatusText = "所选范围内没有图片或视频。"; return; }
            Vm.StatusText = $"正在清空 {files.Count} 个文件的标签…";
            await Vm.ClearFilesTagsAndStatusAsync(files);
            AppLogger.Info($"ClearFolderTags: folder={folder.Path}, recursive={recursive}, files={files.Count}");
            Vm.StatusText = $"已清空 {files.Count} 个文件的标签。";
        }
        catch (Exception ex)
        {
            Vm.StatusText = $"清空标签失败：{ex.Message}";
            AppLogger.Error($"ClearFolderTags failed: {ex}");
        }
        finally
        {
            _clearTagsScope = null;
            RefreshFolderMenuState();
        }
    }

    private async void MenuMatchCharacterEmbeddingsRecursive_Click(object? sender, RoutedEventArgs e)
    {
        var folder = CaptureContextMenuFolder(sender);
        if (folder == null || _characterMatchScope != null) return;
        if (!await Settings.FolderActionDialog.ShowConfirmAsync(
            this, "匹配角色标签", folder.DisplayName, folder.Path,
            "将处理当前文件夹及所有子文件夹，使用已有图片向量与角色库匹配并添加角色标签。缺少向量的图片会跳过；请先准备图片向量和角色库。",
            "开始匹配")) return;
        var scope = FolderOperationScope.ForFolder(folder.Path, true);
        if (_characterMatchScope != null || IsBlockedByTagClear(scope)) return;
        _characterMatchScope = scope;
        RefreshFolderMenuState();
        try { await Vm.RunCharacterMatchAsync(folder.Path); }
        finally
        {
            _characterMatchScope = null;
            RefreshFolderMenuState();
        }
    }

    private string? BuildLegacyArtistStoreWarning() =>
        Vm.HasLegacyArtistStoreDimensionMismatch
            ? $"检测到旧版 {Vm.LoadedArtistStoreDimension} 维 (PixAI) 自训练画师库已停用；本次将跳过自训练库（若已启用兜底仍可使用内置 44k 画师头）。可在「AI → 画师嵌入库构建」中一键重建为 256 维 Kaloscope 3.0 画师库。"
            : null;

    private async void MenuMatchArtistsRecursive_Click(object? sender, RoutedEventArgs e)
    {
        var folder = CaptureContextMenuFolder(sender);
        if (folder == null || _artistMatchScope != null || _artistMatchGlobalRunning) return;

        var warning = BuildLegacyArtistStoreWarning();
        var mode = await Settings.FolderActionDialog.ShowArtistMatchModeAsync(
            this, folder.DisplayName, folder.Path, warning);
        if (mode == null) return;

        var scope = FolderOperationScope.ForFolder(folder.Path, true);
        if (_artistMatchScope != null || _artistMatchGlobalRunning || IsBlockedByTagClear(scope)) return;

        _artistMatchScope = scope;
        RefreshFolderMenuState();
        try
        {
            await Vm.RunArtistMatchAsync(folder.Path, mode.Value, recursive: true);
        }
        finally
        {
            _artistMatchScope = null;
            RefreshFolderMenuState();
        }
    }

    private async void MenuMatchAllArtists_Click(object? sender, RoutedEventArgs e)
    {
        if (_artistMatchScope != null || _artistMatchGlobalRunning || _clearTagsScope != null)
        {
            Vm.StatusText = _clearTagsScope != null
                ? "正在清空标签，请等待完成后再执行全库画师识别。"
                : "已有画师识别任务正在运行。";
            return;
        }

        var warning = BuildLegacyArtistStoreWarning();
        var mode = await Settings.FolderActionDialog.ShowArtistMatchModeAsync(
            this, "全库图片", "全部未归档文件夹", warning);
        if (mode == null) return;

        if (_artistMatchScope != null || _artistMatchGlobalRunning || _clearTagsScope != null)
        {
            Vm.StatusText = _clearTagsScope != null
                ? "正在清空标签，请等待完成后再执行全库画师识别。"
                : "已有画师识别任务正在运行。";
            return;
        }

        _artistMatchGlobalRunning = true;
        RefreshFolderMenuState();
        try
        {
            await Vm.RunArtistMatchAsync(null, mode.Value, recursive: true);
        }
        finally
        {
            _artistMatchGlobalRunning = false;
            RefreshFolderMenuState();
        }
    }

    private void MenuStopArtistMatch_Click(object? sender, RoutedEventArgs e)
    {
        if (_artistMatchScope == null && !_artistMatchGlobalRunning) return;
        Vm.CancelArtistMatch();
        Vm.StatusText = "正在停止 Kaloscope 画师识别…";
    }

    private void MenuReleaseKaloscopeSession_Click(object? sender, RoutedEventArgs e)
    {
        Vm.ReleaseKaloscopeSession();
    }

    private void MenuStopVideoOriginalFrames_Click(object? sender, RoutedEventArgs e)
    {
        var cts = _videoOriginalFrameBatchCts;
        if (_videoOriginalFrameBatchRunning == 0 || cts == null) return;
        cts.Cancel();
        Vm.StatusText = $"正在停止视频原始帧生成：{_videoOriginalFrameTargetName}…";
        RefreshFolderMenuState();
    }

    private void MenuStopPrewarmMediaThumbnails_Click(object? sender, RoutedEventArgs e)
    {
        var cts = _prewarmThumbnailsCts;
        if (_prewarmThumbnailsRunning == 0 || cts == null) return;
        cts.Cancel();
        Vm.StatusText = $"正在停止媒体缩略图预生成：{_prewarmThumbnailsTargetName}…";
        RefreshFolderMenuState();
    }

    private async void MenuPrewarmMediaThumbnails_Click(object? sender, RoutedEventArgs e)
    {
        var folder = CaptureContextMenuFolder(sender);
        if (folder == null || _prewarmThumbnailsRunning != 0) return;
        if (!await Settings.FolderActionDialog.ShowConfirmAsync(
            this, "预生成媒体缩略图", folder.DisplayName, folder.Path,
            "将递归处理当前文件夹及所有子文件夹中的图片、视频和音乐。视频缺少原始帧时会安全跳过；运行中可在文件夹菜单中停止。",
            "开始预生成")) return;
        if (Interlocked.CompareExchange(ref _prewarmThumbnailsRunning, 1, 0) != 0) return;

        var batchCts = new CancellationTokenSource();
        _prewarmThumbnailsCts = batchCts;
        _prewarmThumbnailsTargetName = folder.DisplayName;
        _prewarmThumbnailsTargetPath = folder.Path;
        RefreshFolderMenuState();
        await RunMediaThumbnailPrewarmAsync(folder.Path, batchCts);
    }

    private async Task RunMediaThumbnailPrewarmAsync(string rootPath, CancellationTokenSource batchCts)
    {
        var token = batchCts.Token;
        try
        {
            Vm.StatusText = "正在扫描媒体文件…";
            Vm.BackgroundStatusText = "";
            var paths = await Task.Run(() => FolderContentOperations.EnumerateMediaFiles(rootPath, recursive: true), token);
            token.ThrowIfCancellationRequested();
            if (paths.Count == 0)
            {
                Vm.StatusText = "文件夹及子文件夹中没有支持的媒体文件";
                return;
            }

            Vm.StatusText = $"正在预生成 {paths.Count} 个媒体缩略图…";
            var progress = new Progress<MediaThumbnailPrewarmProgress>(update =>
            {
                Vm.BackgroundStatusText =
                    $"媒体缩略图 {update.Completed}/{update.Total} | 命中 {update.Cached} / 生成 {update.Generated} / 无封面 {update.NoPreview} / 跳过视频 {update.SkippedVideos} / 失败 {update.Failed}";
            });
            var result = await Vm.PrewarmMediaThumbnailsAsync(paths, progress, token);
            if (result.HasValue)
            {
                var val = result.Value;
                Vm.StatusText =
                    $"媒体缩略图预生成完成: 总数 {val.Total}, 命中 {val.Cached}, 生成 {val.Generated}, 无封面 {val.NoPreview}, 跳过视频 {val.SkippedVideos}, 失败 {val.Failed}";
            }
        }
        catch (OperationCanceledException)
        {
            Vm.StatusText = "媒体缩略图预生成已停止";
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Media thumbnail prewarm failed: {ex}");
            Vm.StatusText = $"媒体缩略图预生成失败: {ex.Message}";
        }
        finally
        {
            Vm.BackgroundStatusText = "";
            _prewarmThumbnailsRunning = 0;
            _prewarmThumbnailsCts = null;
            _prewarmThumbnailsTargetName = null;
            _prewarmThumbnailsTargetPath = null;
            batchCts.Dispose();
            RefreshFolderMenuState();
        }
    }

    private async void MenuComputeVideoOriginalFramesRecursive_Click(object? sender, RoutedEventArgs e)
    {
        var folder = CaptureContextMenuFolder(sender);
        if (folder == null || _videoOriginalFrameBatchRunning != 0) return;
        if (!await Settings.FolderActionDialog.ShowConfirmAsync(
            this, "生成视频原始帧", folder.DisplayName, folder.Path,
            "将处理当前文件夹及所有子文件夹中的视频，跳过已有原始帧缓存的视频。运行中可在文件夹菜单中停止。", "开始生成")) return;
        if (Interlocked.CompareExchange(ref _videoOriginalFrameBatchRunning, 1, 0) != 0) return;
        var batchCts = new CancellationTokenSource();
        _videoOriginalFrameBatchCts = batchCts;
        _videoOriginalFrameTargetName = folder.DisplayName;
        _videoOriginalFrameTargetPath = folder.Path;
        RefreshFolderMenuState();
        await RunVideoOriginalFrameBatchAsync(folder.Path, batchCts);
    }

    private async Task RunVideoOriginalFrameBatchAsync(string rootPath, CancellationTokenSource batchCts)
    {
        var token = batchCts.Token;

        try
        {
            await App.UI.InvokeAsync(() =>
            {
                Vm.StatusText = "正在扫描视频文件...";
                Vm.BackgroundStatusText = "";
            });

            var videos = await GetVideoFilesRecursiveAsync(rootPath);
            token.ThrowIfCancellationRequested();

            await Vm.PrewarmVideoOriginalFramesAsync(videos, token);
        }
        catch (OperationCanceledException)
        {
            await App.UI.InvokeAsync(() =>
            {
                Vm.StatusText = "视频原始帧计算已停止";
                Vm.BackgroundStatusText = "";
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error($"VideoOriginalFrames batch error: {ex}");
            await App.UI.InvokeAsync(() =>
            {
                Vm.StatusText = $"视频原始帧计算失败: {ex.Message}";
                Vm.BackgroundStatusText = "";
            });
        }
        finally
        {
            await App.UI.InvokeAsync(() =>
            {
                _videoOriginalFrameBatchRunning = 0;
                _videoOriginalFrameBatchCts = null;
                _videoOriginalFrameTargetName = null;
                _videoOriginalFrameTargetPath = null;
                batchCts.Dispose();
                RefreshFolderMenuState();
            });
        }
    }


    private static async Task<List<string>> GetImageFilesInFolderAsync(string path)
    {
        try
        {
            return await Task.Run(() =>
                Directory.EnumerateFiles(path)
                    .Where(f => FileTypeConstants.IsMediaFile(f))
                    .ToList());
        }
        catch { return new List<string>(); }
    }

    private static async Task<List<string>> GetImageFilesRecursiveAsync(string root)
    {
        try
        {
            return await Task.Run(() =>
            {
                var files = new List<string>();
                var dirs = new Queue<string>();
                dirs.Enqueue(root);
                while (dirs.Count > 0)
                {
                    var dir = dirs.Dequeue();
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(dir))
                            if (FileTypeConstants.IsMediaFile(f))
                                files.Add(f);
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                            dirs.Enqueue(sub);
                    }
                    catch { }
                }
                return files;
            });
        }
        catch { return new List<string>(); }
    }

    private static async Task<List<string>> GetVideoFilesRecursiveAsync(string root)
    {
        try
        {
            return await Task.Run(() =>
            {
                var files = new List<string>();
                var dirs = new Queue<string>();
                dirs.Enqueue(root);
                while (dirs.Count > 0)
                {
                    var dir = dirs.Dequeue();
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(dir))
                            if (FileTypeConstants.IsVideoFile(f))
                                files.Add(f);
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                            dirs.Enqueue(sub);
                    }
                    catch { }
                }
                return files;
            });
        }
        catch { return new List<string>(); }
    }

    private async Task RunAutoTagAsync(ViewModels.FolderTreeNode? folder, List<string>? filePaths, bool recursive)
    {
        if (Vm.IsAutoTagRunning)
        {
            Vm.StatusText = "自动打标正在进行中";
            return;
        }

        var scope = folder != null
            ? FolderOperationScope.ForFolder(folder.Path, recursive)
            : FolderOperationScope.ForFiles(filePaths ?? []);
        if (IsBlockedByTagClear(scope)) return;

        var runVersion = Interlocked.Increment(ref _autoTagRunVersion);
        Vm.IsAutoTagRunning = true;
        _autoTagScope = scope;
        RefreshFolderMenuState();
        try
        {
            await Vm.RunAutoTagAsync(folder?.DbId, folder?.Path, filePaths, recursive);
        }
        catch (Exception ex)
        {
            await App.UI.InvokeAsync(() =>
            {
                Vm.StatusText = $"打标失败: {ex.Message}";
                AppLogger.Error($"AutoTag UI failed: {ex}");
            });
        }
        finally
        {
            await App.UI.InvokeAsync(() =>
            {
                if (runVersion == Volatile.Read(ref _autoTagRunVersion))
                {
                    Vm.IsAutoTagRunning = false;
                    _autoTagScope = null;
                    RefreshFolderMenuState();
                }
            });
        }
    }

    private async Task ShowInfoDialogAsync(string message, Window? owner = null)
    {
        var dialog = new Window
        {
            Title = "诊断信息",
            Width = 500, Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Avalonia.Thickness(16) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var btn = new Button { Content = "确定", Width = 80, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, Margin = new Avalonia.Thickness(0, 12, 0, 0) };
        btn.Click += (_, _) => dialog.Close();
        panel.Children.Add(btn);
        dialog.Content = panel;
        await dialog.ShowDialog(owner ?? this);
    }

    private async Task<bool> ShowConfirmDialogAsync(string message)
    {
        var tcs = new TaskCompletionSource<bool>();
        var dialog = new Window
        {
            Title = "确认",
            Width = 400, Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var panel = new StackPanel { Margin = new Avalonia.Thickness(16) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var btnPanel = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, Margin = new Avalonia.Thickness(0, 12, 0, 0) };
        var yesBtn = new Button { Content = "是", Width = 80, Margin = new Avalonia.Thickness(4) };
        var noBtn = new Button { Content = "否", Width = 80, Margin = new Avalonia.Thickness(4) };
        yesBtn.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
        noBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        btnPanel.Children.Add(yesBtn);
        btnPanel.Children.Add(noBtn);
        panel.Children.Add(btnPanel);
        dialog.Content = panel;

        await dialog.ShowDialog(this);
        return await tcs.Task;
    }

    // ==================== Tag Settings ====================

    private void MenuTagSettings_Click(object? sender, RoutedEventArgs e)
    {
        // Simple: increment suggestion count or reset
        int current = Vm.AppSettings.MaxTagSuggestionCount;
        if (current <= 0) current = 30;
        int newVal = current >= 100 ? 10 : current + 10;
        Vm.AppSettings.MaxTagSuggestionCount = newVal;
        _ = Vm.SaveSettingsAsync();
    }

    private async void MenuAppearanceSettings_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new AppearanceSettingViewModel(
            Vm.AppSettings.ThemeVariant,
            Vm.DisplayMode,
            (theme, displayMode) =>
            {
                Vm.AppSettings.ThemeVariant = theme;
                App.ApplyColors(!string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase));
                _ = ApplyAppearanceDisplayModeAsync(displayMode);
            });

        var win = new Settings.AppearanceSettingWindow { DataContext = vm };
        await win.ShowDialog(this);
    }

    private async Task ApplyAppearanceDisplayModeAsync(ImageDisplayMode displayMode)
    {
        await Vm.TrySetDisplayModeAsync(displayMode);
        Vm.AppSettings.ImageDisplayMode = Vm.DisplayMode.ToString();
        await Vm.SaveSettingsAsync();
    }

    private async void MenuSearchSettings_Click(object? sender, RoutedEventArgs e)
    {
        var viewModel = new SearchSettingViewModel(
            Vm.AppSettings.PerceptualSearchResultMode,
            Vm.AppSettings.SimilaritySearchResultLimit,
            async (mode, resultLimit) =>
            {
                Vm.AppSettings.PerceptualSearchResultMode = mode;
                Vm.AppSettings.SimilaritySearchResultLimit = resultLimit;
                await Vm.SaveSettingsAsync();
                await Vm.RefreshRegionSearchSettingsAsync();
            });
        var window = new Settings.SearchSettingWindow { DataContext = viewModel };
        await window.ShowDialog(this);
    }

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
        _virtualTreeSelection?.Cancel();
        ++_regionOpenVersion;
        RegionSearchEditor.CancelInteraction();
        Vm.SuspendRegionSearch();
        CommitDetailResize();
        DetailsPaneView.ActionRequested -= OnDetailAction;
        Vm.DetailsPane.PropertyChanged -= OnDetailPanePropertyChanged;
        Vm.CancelActiveBackgroundTasks();
        _prewarmThumbnailsCts?.Cancel();
        _videoOriginalFrameBatchCts?.Cancel();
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
        ReleaseHoverPreviewPopup();
        Vm.ScrollRestoreRequested -= OnScrollRestore;
        Vm.ScrollToSelectedRequested -= OnScrollToSelected;
        Vm.ScrollSearchResultsToTopRequested -= OnScrollSearchResultsToTop;
        Vm.TreeScrollToNodeRequested -= OnTreeScrollToNode;
        Vm.ShutdownBackgroundWork();
        try { await Vm.WaitForArtistMatchShutdownAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { AppLogger.Warn($"等待画师识别停止超时或失败: {ex.Message}"); }
        try { await Vm.FlushFolderTreeCacheAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) { AppLogger.Warn($"保存目录树缓存超时或失败: {ex.Message}"); }
        App.ReleasePreviewServices();
        try
        {
            if (!await ImageManager.Infrastructure.Video.FFmpegManager.ShutdownOwnedProcessesAsync(TimeSpan.FromSeconds(5)))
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
    private async void MenuThumbnailSettings_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new ThumbnailSettingViewModel(Vm.AppSettings, () =>
        {
            _ = Vm.ApplyThumbnailSettingsAsync();
            _ = Vm.ClearThumbnailCacheAsync();
        });

        var win = new Settings.ThumbnailSettingWindow { DataContext = vm };
        await win.ShowDialog(this);
    }

    private async void MenuMemorySettings_Click(object? sender, RoutedEventArgs e)
    {
        Settings.MemorySettingWindow? win = null;
        MemorySettingViewModel? memVm = null;
        memVm = new MemorySettingViewModel(
            App.GetConfiguredCacheDirectory(),
            Vm.AppSettings.DeepSeekApiKey,
            Vm.AppSettings.TagMode,
            Vm.AppSettings.EnsembleMaxTagsPerImage,
            Vm.AppSettings.EnsemblePixaiMinConfidence,
            Vm.AppSettings.ArtistMatchThreshold,
            Vm.AppSettings.EnableCharacterRecognition,
            Vm.AppSettings.CharacterMatchThreshold,
            Vm.AppSettings.CharacterMaxMatchesPerImage,
            Vm.AppSettings.SingleModelMinConfidence,
            EstimateDirectoryUsage,
            async pathChanged =>
            {
                if (memVm == null)
                    return false;

                try
                {
                    var selectedCachePath = memVm.CachePath;
                    Vm.AppSettings.DeepSeekApiKey = memVm.DeepSeekApiKey;
                    Vm.AppSettings.TagMode = memVm.TagMode;
                    Vm.AppSettings.EnsembleMaxTagsPerImage = memVm.EnsembleMaxTags;
                    Vm.AppSettings.EnsemblePixaiMinConfidence = memVm.PixaiMinConfidence;
                    Vm.AppSettings.ArtistMatchThreshold = memVm.ArtistMatchThreshold;
                    Vm.AppSettings.EnableCharacterRecognition = memVm.EnableCharacterRecognition;
                    Vm.AppSettings.CharacterMatchThreshold = memVm.CharacterMatchThreshold;
                    Vm.AppSettings.CharacterMaxMatchesPerImage = Math.Clamp(memVm.CharacterMaxMatches, 1, 5);
                    Vm.AppSettings.SingleModelMinConfidence = memVm.SingleModelMinConfidence;
                    Vm.AppSettings.EnableKaloscopeAutoTagIntegration = memVm.EnableKaloscopeAutoTagIntegration;
                    Vm.AppSettings.KaloscopeArtistSimilarityThreshold = memVm.KaloscopeArtistSimilarityThreshold;
                    Vm.AppSettings.KaloscopeArtistMarginThreshold = memVm.KaloscopeArtistMarginThreshold;
                    Vm.AppSettings.KaloscopeEnableBuiltInFallback = memVm.KaloscopeEnableBuiltInFallback;
                    Vm.AppSettings.KaloscopeBuiltInProbThreshold = memVm.KaloscopeBuiltInProbThreshold;
                    Vm.AppSettings.KaloscopeBatchSize = memVm.KaloscopeBatchSize;
                    Vm.AppSettings.KaloscopeGpuMemLimitMb = memVm.KaloscopeGpuMemLimitMb;
                    Vm.AppSettings.KaloscopeAutoReleaseSessionOnIdle = memVm.KaloscopeAutoReleaseSessionOnIdle;
                    await Vm.SaveSettingsAsync();

                    if (pathChanged)
                    {
                        App.RequestCacheDirectoryChange(selectedCachePath);
                        await ShowInfoDialogAsync(
                            "缓存位置已保存。缩略图、视频帧、临时文件和数据库将在重新启动后切换到新目录。", win);
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    await ShowInfoDialogAsync($"无法保存缓存设置：{ex.Message}", win);
                    return false;
                }
            },
            Vm.AppSettings.EnableKaloscopeAutoTagIntegration,
            Vm.AppSettings.KaloscopeArtistSimilarityThreshold,
            Vm.AppSettings.KaloscopeArtistMarginThreshold,
            Vm.AppSettings.KaloscopeEnableBuiltInFallback,
            Vm.AppSettings.KaloscopeBuiltInProbThreshold,
            Vm.AppSettings.KaloscopeBatchSize,
            Vm.AppSettings.KaloscopeGpuMemLimitMb,
            Vm.AppSettings.KaloscopeAutoReleaseSessionOnIdle);

        win = new Settings.MemorySettingWindow { DataContext = memVm };
        await win.ShowDialog(this);
    }

    private static long EstimateDirectoryUsage(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return 0;

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*.jpg", SearchOption.AllDirectories))
            {
                try
                {
                    total = checked(total + new FileInfo(file).Length);
                }
                catch (IOException)
                {
                    // Files can disappear while this informational estimate is running.
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip inaccessible entries rather than failing the settings dialog.
                }
            }

            return total;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private async void MenuShortcutSettings_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new ShortcutSettingViewModel(
            Vm.AppSettings.ShortcutBindings ?? new Dictionary<string, string>(),
            async bindings =>
            {
                Vm.AppSettings.ShortcutBindings = bindings;
                await Vm.SaveSettingsAsync();
            });

        var win = new Settings.ShortcutSettingWindow { DataContext = vm };
        await win.ShowDialog(this);
    }

    private async void MenuArtistDbBuilder_Click(object? sender, RoutedEventArgs e)
        => await OpenCustomLibraryManagerAsync(LibraryBuildTarget.Artist);

    private async void MenuCharacterDbBuilder_Click(object? sender, RoutedEventArgs e)
        => await OpenCustomLibraryManagerAsync(LibraryBuildTarget.Character);

    private async Task OpenCustomLibraryManagerAsync(LibraryBuildTarget initialTab)
    {
        var vm = Vm.CreateCustomLibraryManagerViewModel(initialTab);
        var win = new Settings.CustomLibraryManagerWindow
        {
            DataContext = vm
        };
        await win.ShowDialog(this);
    }

    private async void MenuTagManage_Click(object? sender, RoutedEventArgs e)
    {
        await Vm.RefreshTagCountsAsync(forceRefresh: true);
        var allTags = Vm.GetAllTagCounts();
        var tagVm = new ViewModels.TagManageViewModel(
            allTags,
            onRename: (oldName, newName) => Vm.RenameTagAsync(oldName, newName),
            onMerge: (oldName, newName) => Vm.MergeTagsAsync(oldName, newName),
            onDelete: async (tagName) => await Vm.DeleteTagFromAllImagesAsync(tagName));

        var win = new Settings.TagManageWindow { DataContext = tagVm };
        await win.ShowDialog(this);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    private async void MenuHelp_Click(object? sender, RoutedEventArgs e)
    {
        var win = new Settings.HelpWindow();
        await win.ShowDialog(this);
    }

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
