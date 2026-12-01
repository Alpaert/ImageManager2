using Avalonia;
using Avalonia.Controls;
using ImageManager.App.Controls;
using SkiaSharp;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class WindowCaptionButtonsTests
{
    [Fact]
    public void ComputeVisibility_RespectsWindowCapabilitiesAndModalDialogRules()
    {
        // 标准可缩放主窗口 / 工作台窗口：显示最小化 + 最大化
        Assert.Equal((true, true), WindowCaptionButtons.ComputeVisibility(
            canMinimize: true, canMaximize: true, canResize: true, showInTaskbar: true));

        // 可缩放但不上任务栏的对话框（如合集选择器）：保留最小化与最大化
        Assert.Equal((true, true), WindowCaptionButtons.ComputeVisibility(
            canMinimize: true, canMaximize: true, canResize: true, showInTaskbar: false));

        // 不可缩放但上任务栏的窗口（如启动缓存设置、帮助）：保留最小化、隐藏最大化
        Assert.Equal((true, false), WindowCaptionButtons.ComputeVisibility(
            canMinimize: true, canMaximize: true, canResize: false, showInTaskbar: true));

        // 不可缩放且不上任务栏的紧凑模态弹窗（如新建/重命名合集）：仅显示关闭按钮
        Assert.Equal((false, false), WindowCaptionButtons.ComputeVisibility(
            canMinimize: true, canMaximize: true, canResize: false, showInTaskbar: false));

        // 显式禁用最小化或最大化时严格隐藏
        Assert.Equal((false, false), WindowCaptionButtons.ComputeVisibility(
            canMinimize: false, canMaximize: false, canResize: true, showInTaskbar: true));
    }

    [Fact]
    public void ResolveResizeEdge_DetectsAllEightEdgesAndIgnoresInteriorAndMaximized()
    {
        var frame = new Rect(8, 8, 1200, 700);

        Assert.Equal(WindowEdge.NorthWest, WindowRoundedCornersHelper.ResolveResizeEdge(new Point(4, 4), frame, true, WindowState.Normal));
        Assert.Equal(WindowEdge.NorthEast, WindowRoundedCornersHelper.ResolveResizeEdge(new Point(1210, 4), frame, true, WindowState.Normal));
        Assert.Equal(WindowEdge.SouthWest, WindowRoundedCornersHelper.ResolveResizeEdge(new Point(4, 710), frame, true, WindowState.Normal));
        Assert.Equal(WindowEdge.SouthEast, WindowRoundedCornersHelper.ResolveResizeEdge(new Point(1210, 710), frame, true, WindowState.Normal));
        Assert.Equal(WindowEdge.West, WindowRoundedCornersHelper.ResolveResizeEdge(new Point(3, 350), frame, true, WindowState.Normal));
        Assert.Equal(WindowEdge.East, WindowRoundedCornersHelper.ResolveResizeEdge(new Point(1211, 350), frame, true, WindowState.Normal));
        Assert.Equal(WindowEdge.North, WindowRoundedCornersHelper.ResolveResizeEdge(new Point(600, 3), frame, true, WindowState.Normal));
        Assert.Equal(WindowEdge.South, WindowRoundedCornersHelper.ResolveResizeEdge(new Point(600, 711), frame, true, WindowState.Normal));

        // 内部区域与右上角关闭按钮中心不应误触边缘缩放
        Assert.Null(WindowRoundedCornersHelper.ResolveResizeEdge(new Point(600, 350), frame, true, WindowState.Normal));
        Assert.Null(WindowRoundedCornersHelper.ResolveResizeEdge(new Point(1185, 22), frame, true, WindowState.Normal));

        // 最大化或禁止缩放时关闭边缘缩放
        Assert.Null(WindowRoundedCornersHelper.ResolveResizeEdge(new Point(4, 4), frame, true, WindowState.Maximized));
        Assert.Null(WindowRoundedCornersHelper.ResolveResizeEdge(new Point(4, 4), frame, false, WindowState.Normal));
    }

    [Fact]
    public void LiquidGlassFlyoutHelper_EnablesOverlayLayerAndGlassPresenterClass()
    {
        var flyout = new Flyout();
        Assert.False(LiquidGlassFlyoutHelper.GetEnableLiquidGlass(flyout));

        LiquidGlassFlyoutHelper.SetEnableLiquidGlass(flyout, true);

        Assert.True(LiquidGlassFlyoutHelper.GetEnableLiquidGlass(flyout));
        Assert.True(flyout.Popup.ShouldUseOverlayLayer);
        Assert.Contains(LiquidGlassFlyoutHelper.LiquidGlassPresenterClass, flyout.FlyoutPresenterClasses);
    }

    [Fact]
    public void Win10BackdropBlurEngine_ComputesDualMonitorNegativeOriginAndOffScreenClampingWithoutStretch()
    {
        // 双屏负坐标虚拟桌面：(-1920, -412) 4480x2280 -> 1/4 纹理 1120x570
        var virtualBounds = new Win10BackdropBlurEngine.VirtualScreenBounds(-1920, -412, 4480, 2280);

        // 1) 位于左侧副屏（负坐标）的 800x600 窗口（125% DPI => 物理 1000x750）
        var secondary = Win10BackdropBlurEngine.ComputeProjectionRects(
            layerPhysX: -1520, layerPhysY: -12,
            layerPhysW: 1000, layerPhysH: 750,
            layerDipW: 800, layerDipH: 600,
            virtualBounds, bitmapPixelW: 1120, bitmapPixelH: 570);

        Assert.False(secondary.IsEmpty);
        Assert.Equal(100.0, secondary.SourceRect.X, precision: 3);
        Assert.Equal(100.0, secondary.SourceRect.Y, precision: 3);
        Assert.Equal(250.0, secondary.SourceRect.Width, precision: 3);
        Assert.Equal(187.5, secondary.SourceRect.Height, precision: 3);
        Assert.Equal(new Rect(0, 0, 800, 600), secondary.DestRect);

        // 2) 向左拖出虚拟桌面一半（500px 在屏外，500px 在屏内），目标绘制区域应按等比例右移至 400..800，绝不拉伸
        var halfOffLeft = Win10BackdropBlurEngine.ComputeProjectionRects(
            layerPhysX: -2420, layerPhysY: 0,
            layerPhysW: 1000, layerPhysH: 750,
            layerDipW: 800, layerDipH: 600,
            virtualBounds, bitmapPixelW: 1120, bitmapPixelH: 570);

        Assert.False(halfOffLeft.IsEmpty);
        Assert.Equal(0.0, halfOffLeft.SourceRect.X, precision: 3);
        Assert.Equal(125.0, halfOffLeft.SourceRect.Width, precision: 3);
        Assert.Equal(400.0, halfOffLeft.DestRect.X, precision: 3);
        Assert.Equal(400.0, halfOffLeft.DestRect.Width, precision: 3);

        // 3) 完全拖出屏幕外时返回空投影
        var completelyOut = Win10BackdropBlurEngine.ComputeProjectionRects(
            layerPhysX: 5000, layerPhysY: 0,
            layerPhysW: 800, layerPhysH: 600,
            layerDipW: 800, layerDipH: 600,
            virtualBounds, bitmapPixelW: 1120, bitmapPixelH: 570);
        Assert.True(completelyOut.IsEmpty);
    }

    [Fact]
    public void Win10BackdropBlurEngine_BlursSharpTransitionAndPreservesVividColor()
    {
        Assert.Equal(Win10BackdropBlurEngine.DefaultBlurSigmaDip / 4f, Win10BackdropBlurEngine.ComputeQuarterSigma(1.0), precision: 3);
        Assert.True(Win10BackdropBlurEngine.ComputeQuarterSigma(1.5) > Win10BackdropBlurEngine.ComputeQuarterSigma(1.0));

        // 左半红、右半蓝的锐利边界图，经预模糊与色彩提纯后：边界应平滑过渡，且两侧保留鲜艳色相而非灰白
        using var raw = new SKBitmap(new SKImageInfo(80, 40, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var c = new SKCanvas(raw))
        {
            using var redPaint = new SKPaint { Color = new SKColor(220, 60, 70) };
            using var bluePaint = new SKPaint { Color = new SKColor(50, 140, 235) };
            c.DrawRect(0, 0, 40, 40, redPaint);
            c.DrawRect(40, 0, 40, 40, bluePaint);
        }

        using var blurred = Win10BackdropBlurEngine.BlurQuarterBitmap(raw, quarterSigma: 4.0f);
        Assert.Equal(80, blurred.Width);
        Assert.Equal(40, blurred.Height);

        var leftColor = blurred.GetPixel(10, 20);
        var midColor = blurred.GetPixel(40, 20);
        var rightColor = blurred.GetPixel(70, 20);

        Assert.True(leftColor.Red > leftColor.Blue + 80, $"左侧应保持鲜艳红色，实际={leftColor}");
        Assert.True(rightColor.Blue > rightColor.Red + 80, $"右侧应保持鲜艳蓝色，实际={rightColor}");
        Assert.True(midColor.Red > 80 && midColor.Blue > 80, $"中线应产生平滑色彩过渡，实际={midColor}");
    }

    [Fact]
    public void WindowRoundedCornersHelper_RoutesWin10CustomGlassOnlyToGlassChildWindows()
    {
        Assert.True(WindowRoundedCornersHelper.ShouldUseWin10CustomGlass([]));
        Assert.True(WindowRoundedCornersHelper.ShouldUseWin10CustomGlass(["sidebar-chrome"]));

        Assert.False(WindowRoundedCornersHelper.ShouldUseWin10CustomGlass(["workspace-window", "sidebar-chrome", "main-rounded-chrome"]));
        Assert.False(WindowRoundedCornersHelper.ShouldUseWin10CustomGlass(["opaque-chrome"]));
        Assert.False(WindowRoundedCornersHelper.ShouldUseWin10CustomGlass(["frameless-overlay"]));
    }
}
