using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ImageManager.App.Controls;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;

namespace ImageManager.App.Gallery;

/// <summary>
/// 打包视口同步控制器所需的画廊滚动、宿主与列表控件引用。
/// </summary>
internal sealed record GalleryViewportControls(
    ScrollViewer ThumbnailScrollViewer,
    Control ImagePanelHost,
    ItemsControl ItemsFolders,
    ItemsControl ItemsImages,
    ItemsControl ContinuousItemsImages);

/// <summary>
/// 协调主画廊的分页/连续流瀑布流视口同步、Panel 挂载、尺寸自适应重排与锚点保持。
/// </summary>
internal sealed class GalleryViewportController
{
    private sealed record ContinuousResizeAnchor(
        ContinuousImageItemSource Source, string Path, int Index, double RelativeY);

    private readonly GalleryViewportControls _controls;
    private readonly Func<MainWindowViewModel?> _getVm;
    private readonly Func<MainWindowViewModel> _requireVm;
    private readonly Func<bool> _getWindowCloseStarted;
    private readonly Func<bool> _isWheelAnimating;
    private readonly Func<double?> _getDetailDragWidth;
    private readonly Action<string> _stopWheelAnimation;
    private readonly Func<string, int> _findActiveFileIndex;

    private readonly DispatcherTimer _continuousResizeTimer;
    private readonly GalleryScrollAnchorCoordinator _scrollAnchor = new();
    private readonly ContinuousReflowOscillationGuard _reflowOscillationGuard = new();
    private readonly long _clockStart = Stopwatch.GetTimestamp();
    private MainWindowViewModel? _attachedFolderEventsVm;
    private CancellationTokenSource? _continuousModeCts;
    private CancellationTokenSource? _continuousReflowCts;
    private VirtualizingWaterfallPanel? _continuousWaterfallPanel;
    private VirtualizingWaterfallPanel? _pagedWaterfallPanel;
    private ResponsiveFolderGridPanel? _folderGridPanel;
    private bool _pagedViewportUpdatePending;
    private bool _folderViewportUpdatePending;
    private ImageDisplayRange _continuousVisibleRange;
    private ContinuousScrollDirection _continuousScrollDirection;
    private int _continuousResizeAnchorIndex;
    private double _continuousResizeRequestedWidth;
    private ContinuousResizeAnchor? _continuousResizeAnchor;
    private ContinuousRefreshAnchor? _inPlaceGeometryAnchor;
    private double? _restoredContinuousOffset;
    private bool _continuousInitialLayoutRunning;
    private int _lastObservedContinuousSnapshotCount = -1;

    public GalleryViewportController(
        GalleryViewportControls controls,
        Func<MainWindowViewModel?> getVm,
        Func<MainWindowViewModel> requireVm,
        Func<bool> getWindowCloseStarted,
        Func<bool> isWheelAnimating,
        Func<double?> getDetailDragWidth,
        Action<string> stopWheelAnimation,
        Func<string, int> findActiveFileIndex)
    {
        _controls = controls;
        _getVm = getVm;
        _requireVm = requireVm;
        _getWindowCloseStarted = getWindowCloseStarted;
        _isWheelAnimating = isWheelAnimating;
        _getDetailDragWidth = getDetailDragWidth;
        _stopWheelAnimation = stopWheelAnimation;
        _findActiveFileIndex = findActiveFileIndex;

        _continuousResizeTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Background, OnContinuousResizeTimerTick);
    }

    public int GetContinuousAnchorIndex() => Math.Max(0, _continuousVisibleRange.StartIndex);

    public void ClearContinuousResizeAnchor() => _continuousResizeAnchor = null;

    public bool TryScrollContinuousToIndex(int index) =>
        _continuousWaterfallPanel?.ScrollToIndex(index) == true;

    public bool RefreshPagedViewportThumbnails() => UpdatePagedViewport(forceRefresh: true);

    public void SetScrollInterpolationQuality(bool scrolling)
    {
        // LowQuality uses GPU hardware bilinear without triggering Skia mipmap pyramid
        // allocations/generation stalls; HighQuality restores 200 ms after scroll settles.
        var desired = scrolling ? BitmapInterpolationMode.LowQuality : BitmapInterpolationMode.HighQuality;
        if (RenderOptions.GetBitmapInterpolationMode(_controls.ItemsImages) != desired)
        {
            RenderOptions.SetBitmapInterpolationMode(_controls.ItemsImages, desired);
            if (_controls.ItemsImages.IsVisible)
                _controls.ItemsImages.InvalidateVisual();
        }
        if (RenderOptions.GetBitmapInterpolationMode(_controls.ContinuousItemsImages) != desired)
        {
            RenderOptions.SetBitmapInterpolationMode(_controls.ContinuousItemsImages, desired);
            if (_controls.ContinuousItemsImages.IsVisible)
                _controls.ContinuousItemsImages.InvalidateVisual();
        }
    }

    public int CurrentRealizedCount =>
        _getVm()?.DisplayMode == ImageDisplayMode.Continuous
            ? _continuousWaterfallPanel?.RealizedCount ?? 0
            : _pagedWaterfallPanel?.RealizedCount ?? 0;

    public void SetScrollPrefetchSuppressed(bool suppress) =>
        _pagedWaterfallPanel?.SetSuppressPrefetch(suppress);

    public void AttachLayoutListeners()
    {
        _controls.ItemsImages.LayoutUpdated += OnPagedItemsImagesLayoutUpdated;
        _controls.ItemsFolders.LayoutUpdated += OnFolderItemsLayoutUpdated;
        _controls.ContinuousItemsImages.LayoutUpdated += OnContinuousItemsImagesLayoutUpdated;
    }

    public void AttachPanelsOnLoaded()
    {
        EnsureFolderItemEventsAttached();
        AttachContinuousWaterfallPanelWhenAvailable();
        AttachPagedWaterfallPanelWhenAvailable();
        AttachFolderGridPanelWhenAvailable();
    }

    private void EnsureFolderItemEventsAttached()
    {
        var vm = _getVm();
        if (vm is null || ReferenceEquals(_attachedFolderEventsVm, vm))
            return;

        DetachFolderItemEvents();
        _attachedFolderEventsVm = vm;
        vm.FolderItemsWillReplace += OnFolderItemsWillReplace;
        vm.FolderItemsReplaced += OnFolderItemsReplaced;
        vm.ContinuousGeometryWillUpdateInPlace += OnContinuousGeometryWillUpdateInPlace;
        vm.ContinuousGeometryUpdatedInPlace += OnContinuousGeometryUpdatedInPlace;
    }

    private void DetachFolderItemEvents()
    {
        if (_attachedFolderEventsVm is null)
            return;

        _attachedFolderEventsVm.FolderItemsWillReplace -= OnFolderItemsWillReplace;
        _attachedFolderEventsVm.FolderItemsReplaced -= OnFolderItemsReplaced;
        _attachedFolderEventsVm.ContinuousGeometryWillUpdateInPlace -= OnContinuousGeometryWillUpdateInPlace;
        _attachedFolderEventsVm.ContinuousGeometryUpdatedInPlace -= OnContinuousGeometryUpdatedInPlace;
        _attachedFolderEventsVm = null;
        _scrollAnchor.ClearPendingFolderAnchor();
        _inPlaceGeometryAnchor = null;
    }

    private void OnContinuousGeometryWillUpdateInPlace()
    {
        _inPlaceGeometryAnchor = null;
        if (_getWindowCloseStarted() || _getVm() is not { DisplayMode: ImageDisplayMode.Continuous } vm)
            return;

        AttachContinuousWaterfallPanelWhenAvailable();
        _inPlaceGeometryAnchor = GalleryScrollAnchorCoordinator.CaptureContinuousRefreshAnchor(
            _controls.ThumbnailScrollViewer,
            _continuousWaterfallPanel,
            vm.ContinuousDisplayGeometrySnapshot,
            vm.ContinuousDisplayGeometryIndex);
    }

    private void OnContinuousGeometryUpdatedInPlace()
    {
        var anchor = _inPlaceGeometryAnchor;
        _inPlaceGeometryAnchor = null;
        if (anchor is null || _getWindowCloseStarted() || _getVm() is not { DisplayMode: ImageDisplayMode.Continuous } vm)
            return;

        AttachContinuousWaterfallPanelWhenAvailable();
        _controls.ContinuousItemsImages.UpdateLayout();
        GalleryScrollAnchorCoordinator.TryRestoreContinuousRefreshAnchor(
            _controls.ThumbnailScrollViewer,
            _continuousWaterfallPanel,
            vm.ContinuousDisplayGeometrySnapshot,
            vm.ContinuousDisplayGeometryIndex,
            anchor.Value);
    }

    private void OnFolderItemsWillReplace()
    {
        if (_getWindowCloseStarted() || _getVm() is not { } vm)
            return;

        AttachFolderGridPanelWhenAvailable();
        var activeMedia = vm.DisplayMode == ImageDisplayMode.Continuous
            ? _controls.ContinuousItemsImages
            : _controls.ItemsImages;
        _scrollAnchor.CaptureBeforeFolderItemsReplace(
            _controls.ThumbnailScrollViewer, _folderGridPanel, activeMedia, vm.FolderItems);
    }

    private void OnFolderItemsReplaced()
    {
        if (_getWindowCloseStarted() || _getVm() is not { } vm)
            return;

        _controls.ThumbnailScrollViewer.UpdateLayout();
        AttachFolderGridPanelWhenAvailable();
        var activeMedia = vm.DisplayMode == ImageDisplayMode.Continuous
            ? _controls.ContinuousItemsImages
            : _controls.ItemsImages;
        _scrollAnchor.RestoreAfterFolderItemsReplace(
            _controls.ThumbnailScrollViewer, _folderGridPanel, activeMedia, vm.FolderItems);
        if (_folderGridPanel is not null)
        {
            _folderGridPanel.SyncViewportFromScrollViewer(_controls.ThumbnailScrollViewer);
            vm.UpdateFolderViewportRange(_folderGridPanel.CurrentVisibleRange, _folderGridPanel.CurrentRetainedRange);
        }
    }

    public IEnumerable<(ImageViewItem Item, Control Container)> GetVisibleThumbnailContainers()
    {
        var panel = _requireVm().DisplayMode == ImageDisplayMode.Paged
            ? _pagedWaterfallPanel : _continuousWaterfallPanel;
        if (panel is null) yield break;
        foreach (var container in panel.RealizedControls)
        {
            if (container.DataContext is ImageViewItem item) yield return (item, container);
        }
    }

    public event Action? ScrollOffsetChanged;

    public bool TryGetPagedIntersectingPaths(Rect hostSelectionRect, out IEnumerable<string> paths)
    {
        if (_pagedWaterfallPanel is { IsPagedViewportCurrent: true } pagedPanel &&
            _controls.ImagePanelHost.TranslatePoint(hostSelectionRect.TopLeft, pagedPanel) is { } pagedTopLeft)
        {
            paths = pagedPanel.GetPagedItemsIntersecting(new Rect(pagedTopLeft, hostSelectionRect.Size))
                .Select(item => item.FilePath);
            return true;
        }
        paths = [];
        return false;
    }

    public bool TryGetContinuousIntersectingPaths(Rect hostSelectionRect, out IReadOnlyList<string> paths)
    {
        var vm = _getVm();
        if (vm is
            {
                DisplayMode: ImageDisplayMode.Continuous,
                ContinuousDisplayGeometrySnapshot: { } snapshot,
                ContinuousDisplayGeometryIndex: { } geometry
            } &&
            _continuousWaterfallPanel is { IsEffectivelyVisible: true } panel &&
            _controls.ImagePanelHost.TranslatePoint(hostSelectionRect.TopLeft, panel) is { } panelTopLeft)
        {
            var indices = geometry.QueryIntersectingIndices(
                panelTopLeft.X, panelTopLeft.Y, hostSelectionRect.Width, hostSelectionRect.Height);
            if (indices.Count == 0)
            {
                paths = Array.Empty<string>();
                return true;
            }

            var result = new List<string>(indices.Count);
            for (var i = 0; i < indices.Count; i++)
            {
                var idx = indices[i];
                if ((uint)idx < (uint)snapshot.Paths.Count)
                    result.Add(snapshot.Paths[idx]);
            }

            paths = result;
            return true;
        }

        paths = Array.Empty<string>();
        return false;
    }

    public void SchedulePagedScrollToSelected()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var vm = _requireVm();
            if (vm.DisplayMode != ImageDisplayMode.Paged) return;
            var selected = vm.GetSelectedRealizedItems().FirstOrDefault();
            var index = selected is null ? -1 : vm.Images.IndexOf(selected);
            if (index < 0) return;
            _controls.ThumbnailScrollViewer.UpdateLayout();
            AttachPagedWaterfallPanelWhenAvailable();
            _pagedWaterfallPanel?.ScrollToIndex(index);
        }, DispatcherPriority.Loaded);
    }

    public void OnScrollViewerChanged(ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta != default)
        {
            if (e.ExtentDelta == default && e.ViewportDelta == default &&
                _restoredContinuousOffset != _controls.ThumbnailScrollViewer.Offset.Y)
                _continuousResizeAnchor = null;
            _restoredContinuousOffset = null;
            ScrollOffsetChanged?.Invoke();
        }

        if (Math.Abs(e.ViewportDelta.X) >= 0.01 &&
            _getVm() is { DisplayMode: ImageDisplayMode.Continuous } &&
            GetContinuousContainerWidth() > 0)
            QueueContinuousGeometryReflow(GetContinuousAnchorIndex());
    }

    public void OnViewModelPropertyChanged(string? propertyName)
    {
        var vm = _requireVm();
        if (propertyName == nameof(MainWindowViewModel.ContinuousDisplayGeometrySnapshot))
        {
            AttachContinuousWaterfallPanelWhenAvailable();
            var snapshot = vm.ContinuousDisplayGeometrySnapshot;
            var previousCount = _lastObservedContinuousSnapshotCount;
            _lastObservedContinuousSnapshotCount = snapshot?.Paths.Count ?? -1;
            if (snapshot is not null &&
                previousCount >= 0 &&
                snapshot.Paths.Count != previousCount &&
                vm.DisplayMode == ImageDisplayMode.Continuous &&
                !_continuousInitialLayoutRunning &&
                _continuousReflowCts is null)
            {
                var width = GetContinuousContainerWidth();
                if (width > 0 && NeedsContinuousGeometryReflow(vm, snapshot.GeometryIndex, width))
                    QueueContinuousGeometryReflow(GetContinuousAnchorIndex());
            }
        }
        if (propertyName == nameof(MainWindowViewModel.DisplayMode) && vm.IsPagedDisplay)
            _ = ApplyDisplayModeAsync(0);
        if (vm.DisplayMode == ImageDisplayMode.Continuous &&
            propertyName == nameof(MainWindowViewModel.WaterfallMode))
            _ = ApplyDisplayModeAsync(GetContinuousAnchorIndex());
        if (vm.DisplayMode == ImageDisplayMode.Continuous &&
            propertyName is nameof(MainWindowViewModel.ThumbnailBaseWidth) or nameof(MainWindowViewModel.KeepPadding))
        {
            _reflowOscillationGuard.Reset();
            QueueContinuousGeometryReflow(GetContinuousAnchorIndex());
        }
    }

    public void QueueContinuousGeometryReflow(int anchorIndex)
    {
        CaptureContinuousResizeAnchor();
        _continuousResizeAnchorIndex = anchorIndex;
        _continuousResizeRequestedWidth = GetContinuousContainerWidth();
        if (!_continuousResizeTimer.IsEnabled)
            _continuousResizeTimer.Start();
    }

    public void CaptureContinuousResizeAnchor()
    {
        var vm = _requireVm();
        if (_continuousResizeAnchor is not null || _isWheelAnimating() ||
            vm.DisplayMode != ImageDisplayMode.Continuous ||
            vm.ContinuousImageItemSource is not { } source ||
            vm.ContinuousDisplayGeometrySnapshot is not { } snapshot ||
            vm.ContinuousDisplayGeometryIndex is not { } geometry ||
            _continuousWaterfallPanel?.TranslatePoint(default, _controls.ThumbnailScrollViewer) is not { } panelOrigin)
            return;

        // The panel starts after the folder section inside the same scroll surface.
        var viewportY = -panelOrigin.Y;
        var viewportHeight = _controls.ThumbnailScrollViewer.Viewport.Height;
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

    public async Task ApplyDisplayModeAsync(int preferredIndex)
    {
        var vm = _requireVm();
        EnsureFolderItemEventsAttached();
        var preserveAnchor = vm.ConsumePreserveContinuousScrollAnchor();
        ContinuousRefreshAnchor? refreshAnchor = preserveAnchor && vm.DisplayMode == ImageDisplayMode.Continuous
            ? GalleryScrollAnchorCoordinator.CaptureContinuousRefreshAnchor(
                _controls.ThumbnailScrollViewer,
                _continuousWaterfallPanel,
                vm.ContinuousDisplayGeometrySnapshot,
                vm.ContinuousDisplayGeometryIndex)
            : null;
        if (!preserveAnchor || refreshAnchor is { KeepCurrentOffset: false })
            _stopWheelAnimation("interrupted");
        _continuousResizeAnchor = null;
        _reflowOscillationGuard.Reset();
        _continuousInitialLayoutRunning = false;
        _continuousReflowCts?.Cancel();
        _continuousReflowCts = null;
        _continuousModeCts?.Cancel();
        _continuousModeCts?.Dispose();
        _continuousModeCts = new CancellationTokenSource();
        var token = _continuousModeCts.Token;

        if (vm.DisplayMode == ImageDisplayMode.Paged)
        {
            _continuousResizeTimer.Stop();
            _controls.ContinuousItemsImages.IsVisible = false;
            _controls.ItemsImages.IsVisible = true;
            QueuePagedViewportUpdate();
            return;
        }

        _continuousInitialLayoutRunning = true;
        try
        {
            vm.PageManager.ClearPagedViewport();
            _controls.ItemsImages.IsVisible = false;
            _pagedWaterfallPanel?.ResetPagedViewport();
            _controls.ContinuousItemsImages.IsVisible = true;
            await Dispatcher.UIThread.InvokeAsync(() => _controls.ContinuousItemsImages.UpdateLayout());
            if (token.IsCancellationRequested || vm.DisplayMode != ImageDisplayMode.Continuous) return;
            var width = GetContinuousContainerWidth();
            if (!await vm.PrepareContinuousDisplayGeometryAsync(width, token, preserveExistingUntilReady: preserveAnchor) ||
                token.IsCancellationRequested)
                return;

            AttachContinuousWaterfallPanelWhenAvailable();
            // Publish the new scroll extent before setting Offset, otherwise ScrollViewer clamps to old extent.
            _controls.ContinuousItemsImages.UpdateLayout();
            if (refreshAnchor is { } anchor)
            {
                GalleryScrollAnchorCoordinator.TryRestoreContinuousRefreshAnchor(
                    _controls.ThumbnailScrollViewer,
                    _continuousWaterfallPanel,
                    vm.ContinuousDisplayGeometrySnapshot,
                    vm.ContinuousDisplayGeometryIndex,
                    anchor);
            }
            else if (vm.ActiveFileList.Count > 0)
            {
                _continuousWaterfallPanel?.ScrollToIndex(Math.Clamp(preferredIndex, 0, vm.ActiveFileList.Count - 1));
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _continuousInitialLayoutRunning = false;
                if (vm.ContinuousDisplayGeometryIndex is { } geometry &&
                    NeedsContinuousGeometryReflow(vm, geometry, GetContinuousContainerWidth()))
                    QueueContinuousGeometryReflow(GetContinuousAnchorIndex());
            }
        }
    }

    public void Shutdown()
    {
        DetachFolderItemEvents();
        if (_getVm() is { } vm)
        {
            vm.PageManager.ThumbnailRefreshRequested -= RefreshPagedViewportThumbnails;
            vm.PageManager.ClearPagedViewport();
        }
        _controls.ItemsImages.LayoutUpdated -= OnPagedItemsImagesLayoutUpdated;
        _controls.ItemsFolders.LayoutUpdated -= OnFolderItemsLayoutUpdated;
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
        _controls.ContinuousItemsImages.LayoutUpdated -= OnContinuousItemsImagesLayoutUpdated;
        if (_continuousWaterfallPanel != null)
        {
            _continuousWaterfallPanel.VisibleRangeChanged -= OnContinuousVisibleRangeChanged;
            _continuousWaterfallPanel.RetainedRangeChanged -= OnContinuousRetainedRangeChanged;
            _continuousWaterfallPanel = null;
            _continuousVisibleRange = default;
        }
    }

    private void OnContinuousResizeTimerTick(object? sender, EventArgs e)
    {
        _continuousResizeTimer.Stop();
        if (_continuousInitialLayoutRunning || _getWindowCloseStarted() ||
            _getVm() is not { DisplayMode: ImageDisplayMode.Continuous } viewModel)
            return;

        var width = _continuousResizeRequestedWidth > 0 ? _continuousResizeRequestedWidth : GetContinuousContainerWidth();
        if (width <= 0 || _continuousReflowCts is not null) return;

        if (viewModel.ContinuousDisplayGeometryIndex is { } geometry)
        {
            var widthChanged = Math.Abs(width - geometry.Options.ContainerWidth) >= 1;
            var nonWidthChanged = HasNonWidthGeometryChange(viewModel, geometry);
            if (widthChanged || nonWidthChanged)
            {
                if (nonWidthChanged || _getDetailDragWidth() is not null)
                {
                    _reflowOscillationGuard.Reset();
                }
                else if (!_reflowOscillationGuard.TryAllowWidthOnlyReflow(
                             geometry.Options.ContainerWidth,
                             width,
                             Stopwatch.GetElapsedTime(_clockStart),
                             out var justTripped))
                {
                    if (justTripped)
                    {
                        AppLogger.Warn(
                            $"Continuous geometry reflow oscillation damped between {geometry.Options.ContainerWidth:F1} and {width:F1} DIP.");
                    }
                    _continuousResizeAnchor = null;
                    return;
                }

                _continuousReflowCts = new CancellationTokenSource();
                _ = ReflowContinuousDisplayAsync(width, _continuousReflowCts);
            }
            else if (_getDetailDragWidth() is null)
                _continuousResizeAnchor = null;
            return;
        }

        _ = ApplyDisplayModeAsync(_continuousResizeAnchorIndex);
    }

    private double GetContinuousContainerWidth()
    {
        var width = _controls.ThumbnailScrollViewer.Viewport.Width;
        return width > 0 ? width : _controls.ImagePanelHost.Bounds.Width;
    }

    private void RestoreContinuousResizeAnchor()
    {
        var vm = _requireVm();
        var viewer = _controls.ThumbnailScrollViewer;
        if (_continuousResizeAnchor is not { } anchor ||
            !ReferenceEquals(anchor.Source, vm.ContinuousImageItemSource) ||
            vm.ContinuousDisplayGeometrySnapshot is not { Paths.Count: > 0 } snapshot ||
            vm.ContinuousDisplayGeometryIndex is not { } geometry ||
            _continuousWaterfallPanel?.TranslatePoint(default, viewer) is not { } panelOrigin)
            return;

        var index = Math.Min(anchor.Index, snapshot.Paths.Count - 1);
        if (!StringComparer.OrdinalIgnoreCase.Equals(snapshot.Paths[index], anchor.Path))
        {
            var resolved = _findActiveFileIndex(anchor.Path);
            if ((uint)resolved < (uint)snapshot.Paths.Count &&
                StringComparer.OrdinalIgnoreCase.Equals(snapshot.Paths[resolved], anchor.Path))
                index = resolved;
        }

        if (!geometry.TryGetItemRect(index, out var rect)) return;
        var contentY = panelOrigin.Y + viewer.Offset.Y;
        var targetY = Math.Clamp(contentY + rect.Y - anchor.RelativeY, 0,
            Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
        if (viewer.Offset.Y != targetY)
        {
            _restoredContinuousOffset = targetY;
            viewer.Offset = new Vector(viewer.Offset.X, targetY);
        }
    }

    private async Task ReflowContinuousDisplayAsync(double width, CancellationTokenSource cts)
    {
        var vm = _requireVm();
        try
        {
            if (!await vm.ReflowContinuousDisplayGeometryAsync(width, cts.Token) ||
                cts.IsCancellationRequested || vm.DisplayMode != ImageDisplayMode.Continuous)
                return;

            // Updating layout before scrolling publishes the new extent and prevents offset clamping.
            _controls.ContinuousItemsImages.UpdateLayout();
            RestoreContinuousResizeAnchor();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally
        {
            var completedCurrentReflow = ReferenceEquals(_continuousReflowCts, cts);
            var wasCancelled = cts.IsCancellationRequested;
            if (completedCurrentReflow) _continuousReflowCts = null;
            cts.Dispose();

            if (completedCurrentReflow && !wasCancelled)
            {
                if (vm.DisplayMode == ImageDisplayMode.Continuous &&
                    vm.ContinuousDisplayGeometryIndex is { } geometry &&
                    NeedsContinuousGeometryReflow(vm, geometry, GetContinuousContainerWidth()))
                    QueueContinuousGeometryReflow(_continuousResizeAnchorIndex);
                else if (_getDetailDragWidth() is null)
                    _continuousResizeAnchor = null;
            }
        }
    }

    private static bool NeedsContinuousGeometryReflow(
        MainWindowViewModel viewModel, ImageDisplayGeometryIndex geometry, double containerWidth) =>
        Math.Abs(containerWidth - geometry.Options.ContainerWidth) >= 1 ||
        HasNonWidthGeometryChange(viewModel, geometry);

    private static bool HasNonWidthGeometryChange(
        MainWindowViewModel viewModel, ImageDisplayGeometryIndex geometry) =>
        Math.Abs(viewModel.ThumbnailBaseWidth - geometry.Options.ThumbnailBaseWidth) >= 0.01 ||
        Math.Abs(viewModel.AppSettings.ThumbnailAspectRatio - geometry.Options.GridAspectRatio) >= 0.0001 ||
        viewModel.KeepPadding != geometry.Options.KeepPadding;

    private void OnPagedItemsImagesLayoutUpdated(object? sender, EventArgs e) => AttachPagedWaterfallPanelWhenAvailable();
    private void OnFolderItemsLayoutUpdated(object? sender, EventArgs e) => AttachFolderGridPanelWhenAvailable();
    private void OnFolderViewportRangeChanged(object? sender, EventArgs e) => QueueFolderViewportUpdate();
    private void OnPagedViewportChanged(object? sender, EventArgs e) => QueuePagedViewportUpdate();
    private void OnContinuousItemsImagesLayoutUpdated(object? sender, EventArgs e) => AttachContinuousWaterfallPanelWhenAvailable();

    private void AttachFolderGridPanelWhenAvailable()
    {
        if (_controls.ItemsFolders.ItemsPanelRoot is not ResponsiveFolderGridPanel panel ||
            ReferenceEquals(panel, _folderGridPanel))
            return;
        if (_folderGridPanel is not null) _folderGridPanel.ViewportRangeChanged -= OnFolderViewportRangeChanged;
        _folderGridPanel = panel;
        panel.ViewportRangeChanged += OnFolderViewportRangeChanged;
        QueueFolderViewportUpdate();
    }

    private void QueueFolderViewportUpdate()
    {
        if (_folderViewportUpdatePending || _getWindowCloseStarted()) return;
        _folderViewportUpdatePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _folderViewportUpdatePending = false;
            if (_getWindowCloseStarted() || _folderGridPanel is not { } panel || _getVm() is not { } vm) return;
            vm.UpdateFolderViewportRange(panel.CurrentVisibleRange, panel.CurrentRetainedRange);
        }, DispatcherPriority.Background);
    }

    private void AttachPagedWaterfallPanelWhenAvailable()
    {
        if (_controls.ItemsImages.ItemsPanelRoot is not VirtualizingWaterfallPanel panel ||
            ReferenceEquals(panel, _pagedWaterfallPanel))
            return;
        if (_pagedWaterfallPanel is not null) _pagedWaterfallPanel.PagedViewportChanged -= OnPagedViewportChanged;
        _pagedWaterfallPanel = panel;
        panel.PagedViewportChanged += OnPagedViewportChanged;
        QueuePagedViewportUpdate();
    }

    private void QueuePagedViewportUpdate()
    {
        if (_pagedViewportUpdatePending) return;
        _pagedViewportUpdatePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pagedViewportUpdatePending = false;
            UpdatePagedViewport(forceRefresh: false);
        }, DispatcherPriority.Background);
    }

    private bool UpdatePagedViewport(bool forceRefresh)
    {
        var vm = _requireVm();
        if (_pagedWaterfallPanel is not { IsPagedViewportCurrent: true } panel || vm.DisplayMode != ImageDisplayMode.Paged)
            return false;
        vm.PageManager.UpdatePagedViewport(vm.Images, panel.PagedVisibleItems, panel.PagedRetainedItems,
            forceRefresh, prefetchItems: panel.PagedPrefetchItems);
        return true;
    }

    public void RefreshViewportAfterScrollIdle()
    {
        SetScrollPrefetchSuppressed(false);
        var vm = _getVm();
        if (vm is null || _getWindowCloseStarted())
            return;

        if (vm.DisplayMode == ImageDisplayMode.Paged)
            UpdatePagedViewport(forceRefresh: false);
        else if (vm.DisplayMode == ImageDisplayMode.Continuous && _continuousWaterfallPanel is { } panel)
            vm.UpdateContinuousDisplayViewport(
                panel.CurrentVisibleRange,
                panel.CurrentRetainedRange,
                panel.CurrentScrollDirection,
                resumeFromScrollIdle: true);
    }

    private void AttachContinuousWaterfallPanelWhenAvailable()
    {
        if (_continuousWaterfallPanel != null ||
            _controls.ContinuousItemsImages.ItemsPanelRoot is not VirtualizingWaterfallPanel panel)
            return;
        _continuousWaterfallPanel = panel;
        panel.VisibleRangeChanged += OnContinuousVisibleRangeChanged;
        panel.RetainedRangeChanged += OnContinuousRetainedRangeChanged;
        _controls.ContinuousItemsImages.LayoutUpdated -= OnContinuousItemsImagesLayoutUpdated;
        _continuousVisibleRange = panel.CurrentVisibleRange;
        _requireVm().UpdateContinuousDisplayViewport(panel.CurrentVisibleRange, panel.CurrentRetainedRange);
    }

    private void OnContinuousVisibleRangeChanged(object? sender, ImageDisplayRange range)
    {
        _continuousVisibleRange = range;
        _continuousScrollDirection = _continuousWaterfallPanel?.CurrentScrollDirection ?? ContinuousScrollDirection.None;
    }

    private void OnContinuousRetainedRangeChanged(object? sender, ImageDisplayRange range) =>
        _requireVm().UpdateContinuousDisplayViewport(_continuousVisibleRange, range, _continuousScrollDirection);
}
