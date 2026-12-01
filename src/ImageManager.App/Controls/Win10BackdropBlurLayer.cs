using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace ImageManager.App.Controls;

/// <summary>
/// Windows 10 独立玻璃子窗口底层预模糊后景投影控件：
/// - 放置在 PART_WindowFrame（CornerRadius="8", ClipToBounds="True"）最底层，叠加在 ChildWindowGlassTintBrush 之下；
/// - 挂接 WM_WINDOWPOSCHANGED 第一时间获取窗口最新物理像素坐标，拖动/缩放期间零抓帧、零重算模糊，
///   仅做 O(1) 单次 GPU 硬件双线性纹理 UV 裁切绘制；
/// - 非 Win10 或非 .win10-custom-glass 窗口完全隐藏、零开销。
/// </summary>
public sealed class Win10BackdropBlurLayer : Control
{
    private const uint WmWindowPosChanged = 0x0047;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;

    private Window? _ownerWindow;
    private bool _hasWndProcPos;
    private int _latestPhysX;
    private int _latestPhysY;

    public Win10BackdropBlurLayer()
    {
        IsHitTestVisible = false;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (!OperatingSystem.IsWindows() || OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        var window = this.FindAncestorOfType<Window>();
        if (window is null || !window.Classes.Contains(WindowRoundedCornersHelper.Win10CustomGlassClass))
            return;

        AttachToWindow(window);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachFromWindow();
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachToWindow(Window window)
    {
        if (ReferenceEquals(_ownerWindow, window))
            return;

        DetachFromWindow();
        _ownerWindow = window;
        _hasWndProcPos = false;

        Win32Properties.AddWndProcHookCallback(window, OnWndProc);
        window.PositionChanged += OnWindowPositionChanged;
        window.SizeChanged += OnWindowSizeChanged;
        window.Closed += OnOwnerClosed;

        Win10BackdropBlurService.RegisterLayer(this, window);
        InvalidateVisual();
    }

    private void DetachFromWindow()
    {
        if (_ownerWindow is null)
            return;

        var window = _ownerWindow;
        _ownerWindow = null;
        _hasWndProcPos = false;

        Win32Properties.RemoveWndProcHookCallback(window, OnWndProc);
        window.PositionChanged -= OnWindowPositionChanged;
        window.SizeChanged -= OnWindowSizeChanged;
        window.Closed -= OnOwnerClosed;
        Win10BackdropBlurService.UnregisterLayer(this);
    }

    private void OnOwnerClosed(object? sender, EventArgs e)
    {
        DetachFromWindow();
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (_ownerWindow is null)
            return;

        _latestPhysX = e.Point.X;
        _latestPhysY = e.Point.Y;
        _hasWndProcPos = true;
        InvalidateVisual();
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_ownerWindow is not null)
            InvalidateVisual();
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmWindowPosChanged && lParam != IntPtr.Zero && _ownerWindow is not null)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            var moved = (wp.flags & SwpNoMove) == 0;
            var resized = (wp.flags & SwpNoSize) == 0;
            if (moved)
            {
                _latestPhysX = wp.x;
                _latestPhysY = wp.y;
                _hasWndProcPos = true;
            }

            if (moved || resized)
                InvalidateVisual();
        }

        return IntPtr.Zero;
    }

    public override void Render(DrawingContext context)
    {
        var owner = _ownerWindow;
        if (owner is null || !IsVisible)
            return;

        var snapshot = Win10BackdropBlurService.CurrentSnapshot;
        if (snapshot is null)
            return;

        var bounds = Bounds;
        if (bounds.Width <= 0.5 || bounds.Height <= 0.5)
            return;

        var dpiScale = owner.RenderScaling > 0 ? owner.RenderScaling : 1.0;
        var winPhysX = _hasWndProcPos ? _latestPhysX : owner.Position.X;
        var winPhysY = _hasWndProcPos ? _latestPhysY : owner.Position.Y;
        var offsetInWindowDip = this.TranslatePoint(default, owner) ?? default;

        var layerPhysX = winPhysX + offsetInWindowDip.X * dpiScale;
        var layerPhysY = winPhysY + offsetInWindowDip.Y * dpiScale;
        var layerPhysW = bounds.Width * dpiScale;
        var layerPhysH = bounds.Height * dpiScale;

        var projection = Win10BackdropBlurEngine.ComputeProjectionRects(
            layerPhysX,
            layerPhysY,
            layerPhysW,
            layerPhysH,
            bounds.Width,
            bounds.Height,
            snapshot.VirtualBounds,
            snapshot.PixelWidth,
            snapshot.PixelHeight);

        if (projection.IsEmpty)
            return;

        context.DrawImage(snapshot.Bitmap, projection.SourceRect, projection.DestRect);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }
}
