using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace ImageManager.App.Controls;

/// <summary>
/// 窗口圆角与玻璃外观适配辅助行为：
/// - Windows 11 (Build ≥ 22000)：保留系统非客户区扩展，通过 DWMWA_WINDOW_CORNER_PREFERENCE 启用原生平滑圆角、贴合阴影与原生 AcrylicBlur；
/// - Windows 10 (Build &lt; 22000)：全部圆角窗口统一采用纯无框透明窗（WindowDecorations.None）+ 8px 抗锯齿圆角外壳与圆角软阴影，
///   彻底消除 Win10 DWM 1px 直角外框与 8px 外部模糊毛边，并补齐八方向边缘缩放与标题栏拖动/双击最大化；
///   其中玻璃子窗口同时启用 <see cref="Win10BackdropBlurService"/> 自研预模糊后景投影算法，实现居中模糊深度与移动/静止完全一致的丝滑质感。
/// </summary>
public static class WindowRoundedCornersHelper
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    internal const string Win10FramelessClass = "win10-frameless-rounded";
    internal const string Win10CustomGlassClass = "win10-custom-glass";
    private const string MainRoundedChromeClass = "main-rounded-chrome";
    private const string OpaqueChromeClass = "opaque-chrome";
    private const string FramelessOverlayClass = "frameless-overlay";
    private const double ResizeInnerLip = 2.0;
    private const double ResizeCornerGrab = 14.0;
    private const double MaxDragRestoreThreshold = 6.0;

    private static readonly ConditionalWeakTable<Window, Win10FramelessChromeBehavior> AttachedBehaviors = new();

    public static readonly AttachedProperty<bool> EnableRoundedCornersProperty =
        AvaloniaProperty.RegisterAttached<Window, bool>("EnableRoundedCorners", typeof(WindowRoundedCornersHelper));

    static WindowRoundedCornersHelper()
    {
        EnableRoundedCornersProperty.Changed.AddClassHandler<Window>(OnEnableRoundedCornersChanged);
    }

    public static bool GetEnableRoundedCorners(Window element) => element.GetValue(EnableRoundedCornersProperty);
    public static void SetEnableRoundedCorners(Window element, bool value) => element.SetValue(EnableRoundedCornersProperty, value);

    internal static WindowEdge? ResolveResizeEdge(
        Point pointInWindow,
        Rect frameBounds,
        bool canResize,
        WindowState windowState)
    {
        if (!canResize || windowState != WindowState.Normal || frameBounds.Width <= 20 || frameBounds.Height <= 20)
            return null;

        var nearLeft = pointInWindow.X <= frameBounds.Left + ResizeInnerLip;
        var nearRight = pointInWindow.X >= frameBounds.Right - ResizeInnerLip;
        var nearTop = pointInWindow.Y <= frameBounds.Top + ResizeInnerLip;
        var nearBottom = pointInWindow.Y >= frameBounds.Bottom - ResizeInnerLip;

        if (!nearLeft && !nearRight && !nearTop && !nearBottom)
            return null;

        var cornerLeft = pointInWindow.X <= frameBounds.Left + ResizeCornerGrab;
        var cornerRight = pointInWindow.X >= frameBounds.Right - ResizeCornerGrab;
        var cornerTop = pointInWindow.Y <= frameBounds.Top + ResizeCornerGrab;
        var cornerBottom = pointInWindow.Y >= frameBounds.Bottom - ResizeCornerGrab;

        if (cornerTop && cornerLeft) return WindowEdge.NorthWest;
        if (cornerTop && cornerRight) return WindowEdge.NorthEast;
        if (cornerBottom && cornerLeft) return WindowEdge.SouthWest;
        if (cornerBottom && cornerRight) return WindowEdge.SouthEast;
        if (nearLeft) return WindowEdge.West;
        if (nearRight) return WindowEdge.East;
        if (nearTop) return WindowEdge.North;
        if (nearBottom) return WindowEdge.South;
        return null;
    }

    internal static bool ShouldUseWin10CustomGlass(IEnumerable<string> windowClasses)
    {
        foreach (var cls in windowClasses)
        {
            if (string.Equals(cls, MainRoundedChromeClass, StringComparison.Ordinal)
                || string.Equals(cls, OpaqueChromeClass, StringComparison.Ordinal)
                || string.Equals(cls, FramelessOverlayClass, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void OnEnableRoundedCornersChanged(Window window, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true)
            return;

        if (!OperatingSystem.IsWindows())
            return;

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            if (window.IsVisible)
                ApplyWin11NativeCornerPreference(window);
            else
                window.Opened += OnWindowOpenedOnce;
            return;
        }

        // Windows 10：全部窗口统一使用无框 8px 抗锯齿圆角壳；玻璃子窗口同时激活自研预模糊后景投影层
        ConfigureWin10FramelessRoundedChrome(window);
        if (ShouldUseWin10CustomGlass(window.Classes))
            ConfigureWin10CustomGlassBackdrop(window);
    }

    private static void ConfigureWin10CustomGlassBackdrop(Window window)
    {
        if (!window.Classes.Contains(Win10CustomGlassClass))
            window.Classes.Add(Win10CustomGlassClass);

        Win10BackdropBlurService.PrepareForOpeningWindow(window);
    }

    private static void ConfigureWin10FramelessRoundedChrome(Window window)
    {
        if (window.WindowDecorations != WindowDecorations.None)
            window.WindowDecorations = WindowDecorations.None;
        if (window.ExtendClientAreaToDecorationsHint)
            window.ExtendClientAreaToDecorationsHint = false;
        window.TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        if (!window.Classes.Contains(Win10FramelessClass))
            window.Classes.Add(Win10FramelessClass);

        if (!AttachedBehaviors.TryGetValue(window, out _))
        {
            var behavior = new Win10FramelessChromeBehavior(window);
            AttachedBehaviors.Add(window, behavior);
        }
    }

    private static void OnWindowOpenedOnce(object? sender, EventArgs e)
    {
        if (sender is not Window window)
            return;
        window.Opened -= OnWindowOpenedOnce;
        ApplyWin11NativeCornerPreference(window);
    }

    private static void ApplyWin11NativeCornerPreference(Window window)
    {
        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
            return;

        var preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref preference, sizeof(int));
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private sealed class Win10FramelessChromeBehavior
    {
        private readonly Window _window;
        private Border? _frame;
        private bool _appliedResizeCursor;
        private bool _pendingMaximizedDrag;
        private Point _maximizedDragStart;
        private PointerPressedEventArgs? _maximizedDragPressEvent;

        public Win10FramelessChromeBehavior(Window window)
        {
            _window = window;
            _window.TemplateApplied += OnTemplateApplied;
            _window.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
            _window.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
            _window.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
            _window.AddHandler(InputElement.PointerExitedEvent, OnPointerExited, RoutingStrategies.Tunnel);
        }

        private void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e)
        {
            _frame = e.NameScope.Find<Border>("PART_WindowFrame");
        }

        private Rect GetFrameBoundsInWindow()
        {
            if (_frame is { Bounds.Width: > 20, Bounds.Height: > 20 } frame)
            {
                var origin = frame.TranslatePoint(default, _window);
                if (origin.HasValue)
                    return new Rect(origin.Value, frame.Bounds.Size);
            }

            return new Rect(0, 0, _window.Bounds.Width, _window.Bounds.Height);
        }

        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            var pos = e.GetPosition(_window);

            if (_pendingMaximizedDrag && _window.WindowState == WindowState.Maximized)
            {
                if (!e.GetCurrentPoint(_window).Properties.IsLeftButtonPressed)
                {
                    _pendingMaximizedDrag = false;
                    _maximizedDragPressEvent = null;
                }
                else if (Math.Abs(pos.X - _maximizedDragStart.X) >= MaxDragRestoreThreshold
                      || Math.Abs(pos.Y - _maximizedDragStart.Y) >= MaxDragRestoreThreshold)
                {
                    var pressArgs = _maximizedDragPressEvent;
                    _pendingMaximizedDrag = false;
                    _maximizedDragPressEvent = null;
                    var screenPt = _window.PointToScreen(pos);
                    var ratioX = _window.Bounds.Width > 1 ? Math.Clamp(pos.X / _window.Bounds.Width, 0.1, 0.9) : 0.5;
                    _window.WindowState = WindowState.Normal;
                    var scale = _window.RenderScaling > 0 ? _window.RenderScaling : 1.0;
                    var restoredWidth = _window.Bounds.Width > 100 ? _window.Bounds.Width : _window.Width;
                    if (double.IsFinite(restoredWidth) && restoredWidth > 100)
                    {
                        var targetX = (int)Math.Round(screenPt.X - restoredWidth * ratioX * scale);
                        var targetY = (int)Math.Round(screenPt.Y - 18 * scale);
                        _window.Position = new PixelPoint(targetX, targetY);
                    }
                    if (pressArgs is not null)
                        _window.BeginMoveDrag(pressArgs);
                    return;
                }
            }

            var edge = ResolveResizeEdge(pos, GetFrameBoundsInWindow(), _window.CanResize, _window.WindowState);
            if (edge.HasValue)
            {
                _window.Cursor = GetResizeCursor(edge.Value);
                _appliedResizeCursor = true;
            }
            else if (_appliedResizeCursor)
            {
                _window.Cursor = Cursor.Default;
                _appliedResizeCursor = false;
            }
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(_window).Properties.IsLeftButtonPressed)
                return;

            var pos = e.GetPosition(_window);
            var edge = ResolveResizeEdge(pos, GetFrameBoundsInWindow(), _window.CanResize, _window.WindowState);
            if (edge.HasValue)
            {
                _window.BeginResizeDrag(edge.Value, e);
                e.Handled = true;
                return;
            }

            if (IsTitleBarSource(e.Source as Visual))
            {
                if (e.ClickCount == 2 && _window.CanResize && _window.CanMaximize)
                {
                    _pendingMaximizedDrag = false;
                    _maximizedDragPressEvent = null;
                    _window.WindowState = _window.WindowState == WindowState.Maximized
                        ? WindowState.Normal
                        : WindowState.Maximized;
                    e.Handled = true;
                    return;
                }

                if (_window.WindowState == WindowState.Maximized)
                {
                    _pendingMaximizedDrag = true;
                    _maximizedDragStart = pos;
                    _maximizedDragPressEvent = e;
                }
                else
                {
                    _window.BeginMoveDrag(e);
                    e.Handled = true;
                }
            }
        }

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _pendingMaximizedDrag = false;
            _maximizedDragPressEvent = null;
        }

        private void OnPointerExited(object? sender, PointerEventArgs e)
        {
            if (_appliedResizeCursor)
            {
                _window.Cursor = Cursor.Default;
                _appliedResizeCursor = false;
            }
        }

        private static bool IsTitleBarSource(Visual? source)
        {
            for (var current = source; current is not null; current = current.GetVisualParent())
            {
                if (current is Button or TextBox or MenuItem or Slider or ComboBox or WindowCaptionButtons)
                    return false;

                if (WindowDecorationProperties.GetElementRole(current) == WindowDecorationsElementRole.TitleBar)
                    return true;
            }
            return false;
        }

        private static readonly Cursor CursorSizeWE = new(StandardCursorType.SizeWestEast);
        private static readonly Cursor CursorSizeNS = new(StandardCursorType.SizeNorthSouth);
        private static readonly Cursor CursorSizeNW = new(StandardCursorType.TopLeftCorner);
        private static readonly Cursor CursorSizeNE = new(StandardCursorType.TopRightCorner);
        private static readonly Cursor CursorSizeSW = new(StandardCursorType.BottomLeftCorner);
        private static readonly Cursor CursorSizeSE = new(StandardCursorType.BottomRightCorner);

        private static Cursor GetResizeCursor(WindowEdge edge) => edge switch
        {
            WindowEdge.West or WindowEdge.East => CursorSizeWE,
            WindowEdge.North or WindowEdge.South => CursorSizeNS,
            WindowEdge.NorthWest => CursorSizeNW,
            WindowEdge.SouthEast => CursorSizeSE,
            WindowEdge.NorthEast => CursorSizeNE,
            WindowEdge.SouthWest => CursorSizeSW,
            _ => Cursor.Default
        };
    }
}
