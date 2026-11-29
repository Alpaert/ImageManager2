using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ImageManager.Core.Models;
using ImageManager.Core.Search;

namespace ImageManager.App.Search;

/// <summary>
/// 单台显示器的全屏冻结截图覆盖窗：实现仿 QQ / 微信的拉框、8 控制点/边线微调、平移、方向键精调、双击/Enter 确认与右键撤销。
/// </summary>
public sealed partial class ScreenCaptureOverlayWindow : Window
{
    private enum InteractionMode
    {
        None,
        Drawing,
        Moving,
        Resizing
    }

    private readonly Dictionary<StandardCursorType, Cursor> _cursors = [];
    private CapturedDisplayFrame? _frame;
    private Action<ScreenCaptureOverlayWindow>? _onSelectionStarted;
    private Action<CapturedDisplayFrame, ImageRegion>? _onConfirmed;
    private Action? _onCancelled;

    private InteractionMode _mode;
    private IPointer? _capturedPointer;
    private CapturePointD _dragAnchor;
    private CaptureRectD _dragInitialSelection;
    private CaptureResizeHandle _activeHandle;
    private CaptureRectD? _selection;
    private CapturePointD? _pointer;
    private bool _pointerOverActionBar;
    private bool _disposed;

    public ScreenCaptureOverlayWindow()
    {
        InitializeComponent();
    }

    public ScreenCaptureOverlayWindow(
        CapturedDisplayFrame frame,
        Action<ScreenCaptureOverlayWindow> onSelectionStarted,
        Action<CapturedDisplayFrame, ImageRegion> onConfirmed,
        Action onCancelled)
    {
        _frame = frame;
        _onSelectionStarted = onSelectionStarted;
        _onConfirmed = onConfirmed;
        _onCancelled = onCancelled;

        InitializeComponent();

        Position = new PixelPoint(frame.Bounds.X, frame.Bounds.Y);
        Width = frame.PixelWidth / frame.Scaling;
        Height = frame.PixelHeight / frame.Scaling;

        Opened += Overlay_Opened;
        KeyDown += Overlay_KeyDown;
        PointerEntered += Overlay_PointerEntered;
        ActionBar.SizeChanged += ActionBar_SizeChanged;
        Closed += Overlay_Closed;

        RefreshVisualState();
    }

    internal void ClearSelectionFromPeer()
    {
        if (_disposed)
            return;

        if (_mode == InteractionMode.None && _selection is null && !_pointerOverActionBar)
            return;

        ReleasePointerCapture();
        _mode = InteractionMode.None;
        _selection = null;
        _pointerOverActionBar = false;
        RefreshVisualState();
    }

    private void Overlay_Opened(object? sender, EventArgs e)
    {
        if (_disposed || _frame is null)
            return;

        Position = new PixelPoint(_frame.Bounds.X, _frame.Bounds.Y);
        var scaling = RenderScaling > 0 ? RenderScaling : _frame.Scaling;
        Width = _frame.PixelWidth / scaling;
        Height = _frame.PixelHeight / scaling;
        RefreshVisualState();
    }

    private void Overlay_Closed(object? sender, EventArgs e) => DisposeResources();

    private void ActionBar_SizeChanged(object? sender, SizeChangedEventArgs e) => RepositionActionBar();

    private void Overlay_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (_disposed || _mode != InteractionMode.None)
            return;

        if (!IsActive)
            Activate();
        CaptureCanvas.Focus();
    }

    private void Overlay_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_disposed)
            return;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _onCancelled?.Invoke();
            return;
        }

        if ((e.Key == Key.Enter || e.Key == Key.Space) && _mode == InteractionMode.None &&
            _frame is not null && TryGetValidRegion(out var region))
        {
            e.Handled = true;
            _onConfirmed?.Invoke(_frame, region);
            return;
        }

        if (_mode == InteractionMode.None && _frame is not null && _selection is { IsEmpty: false } current)
        {
            var pixelStep = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10.0 : 1.0;
            var stepDip = pixelStep / Math.Max(0.5, _frame.Scaling);
            var (dx, dy) = e.Key switch
            {
                Key.Left => (-stepDip, 0.0),
                Key.Right => (stepDip, 0.0),
                Key.Up => (0.0, -stepDip),
                Key.Down => (0.0, stepDip),
                _ => (0.0, 0.0)
            };

            if (dx != 0 || dy != 0)
            {
                e.Handled = true;
                _selection = ScreenCaptureGeometry.MoveSelectionRect(current, dx, dy, Bounds.Width, Bounds.Height);
                RefreshVisualState();
            }
        }
    }

    private void Canvas_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_disposed)
            return;

        CaptureCanvas.Focus();
        var point = e.GetCurrentPoint(CaptureCanvas);
        var pos = new CapturePointD(point.Position.X, point.Position.Y);
        _pointer = pos;

        if (point.Properties.IsRightButtonPressed)
        {
            e.Handled = true;
            HandleRightClick();
            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;
        _onSelectionStarted?.Invoke(this);

        if (_selection is { IsEmpty: false } existing)
        {
            var handle = ScreenCaptureGeometry.FindResizeHandle(existing, pos);
            if (handle != CaptureResizeHandle.None)
            {
                BeginDrag(InteractionMode.Resizing, e.Pointer, pos, existing, handle);
                return;
            }

            if (existing.Contains(pos))
            {
                if (e.ClickCount >= 2 && _frame is not null && TryGetValidRegion(out var region))
                {
                    _onConfirmed?.Invoke(_frame, region);
                    return;
                }

                BeginDrag(InteractionMode.Moving, e.Pointer, pos, existing, CaptureResizeHandle.None);
                return;
            }
        }

        _selection = default(CaptureRectD);
        BeginDrag(InteractionMode.Drawing, e.Pointer, pos, default, CaptureResizeHandle.None);
    }

    private void Canvas_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_disposed)
            return;

        var p = e.GetPosition(CaptureCanvas);
        var pos = new CapturePointD(p.X, p.Y);
        _pointer = pos;

        switch (_mode)
        {
            case InteractionMode.Drawing:
                _selection = ScreenCaptureGeometry.BuildSelectionRect(_dragAnchor, pos, Bounds.Width, Bounds.Height);
                RefreshVisualState();
                e.Handled = true;
                return;

            case InteractionMode.Moving:
                _selection = ScreenCaptureGeometry.MoveSelectionRect(
                    _dragInitialSelection,
                    pos.X - _dragAnchor.X,
                    pos.Y - _dragAnchor.Y,
                    Bounds.Width,
                    Bounds.Height);
                RefreshVisualState();
                e.Handled = true;
                return;

            case InteractionMode.Resizing:
                var scaling = _frame?.Scaling ?? 1.0;
                var minDip = ScreenCaptureGeometry.MinimumSelectionPixels / Math.Max(0.5, scaling);
                _selection = ScreenCaptureGeometry.ResizeSelectionRect(
                    _dragInitialSelection,
                    _activeHandle,
                    pos.X - _dragAnchor.X,
                    pos.Y - _dragAnchor.Y,
                    Bounds.Width,
                    Bounds.Height,
                    minDip);
                RefreshVisualState();
                e.Handled = true;
                return;

            default:
                UpdateHoverCursor(pos);
                // 已有确认态选区时放大镜已隐藏，鼠标在画布上划动无需重绘整块全屏画布。
                if (_selection is not { IsEmpty: false })
                    RefreshVisualState();
                break;
        }
    }

    private void Canvas_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_disposed || _mode == InteractionMode.None || e.InitialPressMouseButton != MouseButton.Left)
            return;

        e.Handled = true;
        var p = e.GetPosition(CaptureCanvas);
        var pos = new CapturePointD(p.X, p.Y);
        _pointer = pos;

        var finishedMode = _mode;
        ReleasePointerCapture();
        _mode = InteractionMode.None;

        if (finishedMode == InteractionMode.Drawing && !TryGetValidRegion(out _))
            _selection = null;

        UpdateHoverCursor(pos);
        RefreshVisualState();
    }

    private void Canvas_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_disposed || _mode == InteractionMode.None)
            return;

        _capturedPointer = null;
        _mode = InteractionMode.None;
        if (!TryGetValidRegion(out _))
            _selection = null;
        RefreshVisualState();
    }

    private void Canvas_PointerExited(object? sender, PointerEventArgs e)
    {
        if (_disposed || _mode != InteractionMode.None)
            return;

        _pointer = null;
        if (_selection is not { IsEmpty: false })
            RefreshVisualState();
    }

    private void ActionBar_PointerEntered(object? sender, PointerEventArgs e)
    {
        _pointerOverActionBar = true;
        RefreshVisualState();
    }

    private void ActionBar_PointerExited(object? sender, PointerEventArgs e)
    {
        _pointerOverActionBar = false;
        RefreshVisualState();
    }

    private void Reselect_Click(object? sender, RoutedEventArgs e)
    {
        ReleasePointerCapture();
        _mode = InteractionMode.None;
        _selection = null;
        _pointerOverActionBar = false;
        CaptureCanvas.Focus();
        RefreshVisualState();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => _onCancelled?.Invoke();

    private void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        if (_frame is not null && TryGetValidRegion(out var region))
            _onConfirmed?.Invoke(_frame, region);
    }

    private void HandleRightClick()
    {
        if (_mode != InteractionMode.None || _selection is { IsEmpty: false })
        {
            ReleasePointerCapture();
            _mode = InteractionMode.None;
            _selection = null;
            _pointerOverActionBar = false;
            UpdateHoverCursor(_pointer);
            RefreshVisualState();
            return;
        }

        _onCancelled?.Invoke();
    }

    private void BeginDrag(
        InteractionMode mode,
        IPointer pointer,
        CapturePointD anchor,
        CaptureRectD initialSelection,
        CaptureResizeHandle handle)
    {
        _mode = mode;
        _dragAnchor = anchor;
        _dragInitialSelection = initialSelection;
        _activeHandle = handle;
        _capturedPointer = pointer;
        pointer.Capture(CaptureCanvas);
        UpdateActiveDragCursor();
        RefreshVisualState();
    }

    private void ReleasePointerCapture()
    {
        if (_capturedPointer?.Captured == CaptureCanvas)
            _capturedPointer.Capture(null);
        _capturedPointer = null;
    }

    private bool TryGetValidRegion(out ImageRegion region)
    {
        if (_frame is null || _selection is not { IsEmpty: false } selection)
        {
            region = new ImageRegion(0, 0, 0, 0);
            return false;
        }

        region = ScreenCaptureGeometry.ToPhysicalRegion(
            selection, Bounds.Width, Bounds.Height, _frame.PixelWidth, _frame.PixelHeight);
        return ScreenCaptureGeometry.IsValidSelection(region);
    }

    private void RefreshVisualState()
    {
        var hasValidSelection = _selection is { IsEmpty: false } && TryGetValidRegion(out _);
        var showActionBar = hasValidSelection && _mode == InteractionMode.None;
        var showMagnifier = !_pointerOverActionBar && _pointer is not null && _mode switch
        {
            InteractionMode.Drawing => true,
            InteractionMode.Resizing => true,
            InteractionMode.Moving => false,
            _ => !hasValidSelection
        };
        var showTopHint = !hasValidSelection && _mode == InteractionMode.None;

        CaptureCanvas.SetScene(_frame, _selection, _pointer, showMagnifier, showTopHint);

        ActionBar.IsVisible = showActionBar;
        if (showActionBar)
            RepositionActionBar();
    }

    private void RepositionActionBar()
    {
        if (!ActionBar.IsVisible || _selection is not { IsEmpty: false } selection)
            return;

        if (ActionBar.Bounds.Width <= 0 || ActionBar.Bounds.Height <= 0)
            ActionBar.Measure(Size.Infinity);

        var barWidth = ActionBar.Bounds.Width > 0 ? ActionBar.Bounds.Width : ActionBar.DesiredSize.Width;
        var barHeight = ActionBar.Bounds.Height > 0 ? ActionBar.Bounds.Height : ActionBar.DesiredSize.Height;
        if (barWidth <= 0) barWidth = 188;
        if (barHeight <= 0) barHeight = 38;

        var pos = ScreenCaptureGeometry.ComputeActionBarPosition(
            selection, barWidth, barHeight, Bounds.Width, Bounds.Height);
        Canvas.SetLeft(ActionBar, pos.X);
        Canvas.SetTop(ActionBar, pos.Y);
    }

    private void UpdateActiveDragCursor()
    {
        var cursorType = _mode switch
        {
            InteractionMode.Moving => StandardCursorType.SizeAll,
            InteractionMode.Resizing => CursorForHandle(_activeHandle),
            _ => StandardCursorType.Cross
        };
        CaptureCanvas.Cursor = GetCursor(cursorType);
    }

    private void UpdateHoverCursor(CapturePointD? pos)
    {
        var cursorType = StandardCursorType.Cross;
        if (pos is { } point && _selection is { IsEmpty: false } selection)
        {
            var handle = ScreenCaptureGeometry.FindResizeHandle(selection, point);
            if (handle != CaptureResizeHandle.None)
                cursorType = CursorForHandle(handle);
            else if (selection.Contains(point))
                cursorType = StandardCursorType.SizeAll;
        }

        CaptureCanvas.Cursor = GetCursor(cursorType);
    }

    private static StandardCursorType CursorForHandle(CaptureResizeHandle handle) => handle switch
    {
        CaptureResizeHandle.North or CaptureResizeHandle.South => StandardCursorType.SizeNorthSouth,
        CaptureResizeHandle.West or CaptureResizeHandle.East => StandardCursorType.SizeWestEast,
        CaptureResizeHandle.North | CaptureResizeHandle.West or
            CaptureResizeHandle.South | CaptureResizeHandle.East => StandardCursorType.TopLeftCorner,
        CaptureResizeHandle.North | CaptureResizeHandle.East or
            CaptureResizeHandle.South | CaptureResizeHandle.West => StandardCursorType.TopRightCorner,
        _ => StandardCursorType.Cross
    };

    private Cursor GetCursor(StandardCursorType type)
    {
        if (!_cursors.TryGetValue(type, out var cursor))
        {
            cursor = new Cursor(type);
            _cursors[type] = cursor;
        }

        return cursor;
    }

    private void DisposeResources()
    {
        if (_disposed)
            return;

        _disposed = true;
        Opened -= Overlay_Opened;
        KeyDown -= Overlay_KeyDown;
        PointerEntered -= Overlay_PointerEntered;
        ActionBar.SizeChanged -= ActionBar_SizeChanged;
        Closed -= Overlay_Closed;

        ReleasePointerCapture();
        CaptureCanvas.ReleaseScene();
        CaptureCanvas.Cursor = null;

        _frame = null;
        _onSelectionStarted = null;
        _onConfirmed = null;
        _onCancelled = null;
        _selection = null;
        _pointer = null;

        foreach (var cursor in _cursors.Values)
            cursor.Dispose();
        _cursors.Clear();
    }
}
