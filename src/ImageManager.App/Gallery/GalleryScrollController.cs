using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;

namespace ImageManager.App.Gallery;

/// <summary>
/// 控制画廊主滚动容器的平滑滚轮动画、滚轮缩放、滚动活跃状态监测与定位恢复。
/// </summary>
internal sealed class GalleryScrollController
{
    private readonly Window _owner;
    private readonly ScrollViewer _thumbnailScrollViewer;
    private readonly SmoothScrollMotion _wheelMotion;
    private readonly Func<bool> _getWheelFramePending;
    private readonly Action<bool> _setWheelFramePending;
    private readonly GalleryViewportController _viewport;
    private readonly Action _closeHoverPreview;
    private readonly Func<MainWindowViewModel?> _getVm;
    private readonly Func<MainWindowViewModel> _requireVm;

    internal static readonly TimeSpan MaxWheelFrameElapsed = TimeSpan.FromMilliseconds(33);
    internal const double WheelStepDistance = 360;
    private const double HighQualityRestoreDelayMs = 200;
    private const double ScrollIdleDelayMs = 350;

    private readonly DispatcherTimer _scrollIdleTimer;
    private readonly WheelAnimationDiagnostics _wheelDiagnostics = WheelAnimationDiagnostics.Create();
    private readonly Action<TimeSpan> _wheelFrameCallback;
    private long _lastScrollActivity;
    private long _wheelMotionTimestamp;
    private bool _scrollQualityDegraded;

    public GalleryScrollController(
        Window owner,
        ScrollViewer thumbnailScrollViewer,
        SmoothScrollMotion wheelMotion,
        Func<bool> getWheelFramePending,
        Action<bool> setWheelFramePending,
        GalleryViewportController viewport,
        Action closeHoverPreview,
        Func<MainWindowViewModel?> getVm,
        Func<MainWindowViewModel> requireVm)
    {
        _owner = owner;
        _thumbnailScrollViewer = thumbnailScrollViewer;
        _wheelMotion = wheelMotion;
        _getWheelFramePending = getWheelFramePending;
        _setWheelFramePending = setWheelFramePending;
        _viewport = viewport;
        _closeHoverPreview = closeHoverPreview;
        _getVm = getVm;
        _requireVm = requireVm;

        _wheelFrameCallback = OnWheelAnimationFrame;
        _scrollIdleTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            OnScrollIdleTimerTick);
    }

    public bool IsWheelAnimating => _wheelMotion.NeedsFrame;

    public void Attach()
    {
        _thumbnailScrollViewer.AddHandler(ScrollViewer.PointerWheelChangedEvent,
            OnThumbnailScrollWheel, RoutingStrategies.Tunnel);
        _thumbnailScrollViewer.AddHandler(InputElement.PointerPressedEvent,
            OnThumbnailScrollPointerPressed, RoutingStrategies.Tunnel);
        _thumbnailScrollViewer.ScrollChanged += OnThumbnailScrollChanged;
    }

    public void StopWheelAnimation(string reason = "interrupted")
    {
        var offset = _thumbnailScrollViewer.Offset.Y;
        _wheelMotion.Reset(offset);
        _wheelMotionTimestamp = 0;
        _wheelDiagnostics.Complete(reason, offset, _viewport.CurrentRealizedCount);
    }

    public void OnScrollRestore()
    {
        _viewport.ClearContinuousResizeAnchor();
        StopWheelAnimation();
        _thumbnailScrollViewer.Offset = new Vector(0, _requireVm().PreSearchScrollOffset);
    }

    public void OnScrollSearchResultsToTop()
    {
        _viewport.ClearContinuousResizeAnchor();
        StopWheelAnimation();
        _thumbnailScrollViewer.Offset = new Vector(0, 0);
    }

    public void OnScrollToSelected()
    {
        _viewport.ClearContinuousResizeAnchor();
        StopWheelAnimation();
        var vm = _requireVm();
        if (vm.DisplayMode == ImageDisplayMode.Continuous)
        {
            var selectedPath = vm.SelectedFilePaths.FirstOrDefault();
            var index = selectedPath is null ? -1 : vm.ActiveFileList.FindIndex(path =>
                string.Equals(path, selectedPath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && _viewport.TryScrollContinuousToIndex(index))
                return;

            System.Diagnostics.Debug.WriteLine("[ImageScroll] FAILED continuous target unavailable");
            return;
        }

        _viewport.SchedulePagedScrollToSelected();
    }

    public void Shutdown()
    {
        StopWheelAnimation();
        _scrollIdleTimer.Stop();
        _thumbnailScrollViewer.ScrollChanged -= OnThumbnailScrollChanged;
        _viewport.SetScrollPrefetchSuppressed(false);
        _getVm()?.PageManager.SetScrollActivity(false);
    }

    private void OnThumbnailScrollWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || !double.IsFinite(e.Delta.Y))
            return;

        _closeHoverPreview();
        _viewport.ClearContinuousResizeAnchor();
        BeginScrollActivity();
        // Ctrl+Wheel = zoom
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            StopWheelAnimation("zoom");
            e.Handled = true;
            double step = e.Delta.Y > 0 ? 0.5 : -0.5;
            var vm = _requireVm();
            vm.ZoomTick = Math.Clamp(vm.ZoomTick + step, 1, 10);
            return;
        }

        e.Handled = true;

        var viewer = _thumbnailScrollViewer;
        var maxY = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
        if (maxY <= 0)
        {
            StopWheelAnimation("no-scroll-range");
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_wheelMotion.ObserveExternalOffset(viewer.Offset.Y))
        {
            _wheelDiagnostics.Complete("external-offset", viewer.Offset.Y, _viewport.CurrentRealizedCount);
            _wheelMotionTimestamp = now;
        }

        AdvanceWheelMotion(now, maxY);
        var distance = -e.Delta.Y * WheelStepDistance;
        _wheelMotion.ScrollBy(distance, maxY);
        _wheelDiagnostics.RecordInput(now, distance);
        if (_wheelMotion.NeedsFrame)
            RequestWheelFrame();
        else
            _wheelDiagnostics.Complete("at-boundary", viewer.Offset.Y, _viewport.CurrentRealizedCount);
    }

    private void OnThumbnailScrollPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source ||
            (source is not ScrollBar && source.FindAncestorOfType<ScrollBar>() is null))
            return;

        StopWheelAnimation("scrollbar");
        _viewport.ClearContinuousResizeAnchor();
        BeginScrollActivity();
    }

    private void RequestWheelFrame()
    {
        if (_getWheelFramePending())
            return;

        _setWheelFramePending(true);
        _owner.RequestAnimationFrame(_wheelFrameCallback);
    }

    private void OnWheelAnimationFrame(TimeSpan _)
    {
        _setWheelFramePending(false);
        var viewer = _thumbnailScrollViewer;
        var before = viewer.Offset.Y;
        if (_wheelMotion.ObserveExternalOffset(before))
        {
            _wheelDiagnostics.Complete("external-offset", before, _viewport.CurrentRealizedCount);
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
        _wheelDiagnostics.RecordFrame(now, applied - before);

        if (_wheelMotion.NeedsFrame)
            RequestWheelFrame();
        else
            _wheelDiagnostics.Complete("settled", applied, _viewport.CurrentRealizedCount);
    }

    internal static TimeSpan ClampWheelElapsed(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero)
            return TimeSpan.Zero;
        return elapsed > MaxWheelFrameElapsed ? MaxWheelFrameElapsed : elapsed;
    }

    private void AdvanceWheelMotion(long now, double maximumOffset)
    {
        var elapsed = _wheelMotionTimestamp == 0
            ? TimeSpan.Zero
            : ClampWheelElapsed(Stopwatch.GetElapsedTime(_wheelMotionTimestamp, now));
        _wheelMotionTimestamp = now;
        _wheelMotion.Advance(elapsed, maximumOffset);
    }

    private void OnThumbnailScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, _thumbnailScrollViewer))
            return;

        if (e.OffsetDelta != default)
            BeginScrollActivity();

        _viewport.OnScrollViewerChanged(e);
    }

    private void BeginScrollActivity()
    {
        MemoryPressureMonitor.NotifyInteraction();
        var vm = _requireVm();
        vm.NotifyGalleryInteraction();
        _lastScrollActivity = Stopwatch.GetTimestamp();
        if (!_scrollQualityDegraded)
        {
            _scrollQualityDegraded = true;
            _viewport.SetScrollInterpolationQuality(scrolling: true);
        }
        if (_scrollIdleTimer.IsEnabled)
            return;

        vm.PageManager.SetScrollActivity(true);
        _viewport.SetScrollPrefetchSuppressed(true);
        _scrollIdleTimer.Start();
    }

    private void OnScrollIdleTimerTick(object? sender, EventArgs e)
    {
        var idleMs = Stopwatch.GetElapsedTime(_lastScrollActivity).TotalMilliseconds;
        if (_scrollQualityDegraded && idleMs >= HighQualityRestoreDelayMs && !IsWheelAnimating)
        {
            _scrollQualityDegraded = false;
            _viewport.SetScrollInterpolationQuality(scrolling: false);
        }
        if (idleMs < ScrollIdleDelayMs)
            return;
        _scrollIdleTimer.Stop();
        if (_scrollQualityDegraded)
        {
            _scrollQualityDegraded = false;
            _viewport.SetScrollInterpolationQuality(scrolling: false);
        }
        _requireVm().PageManager.SetScrollActivity(false);
        _viewport.RefreshViewportAfterScrollIdle();
    }
}
