using Avalonia;
using Avalonia.Controls;
using ImageManager.App.Controls;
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
}
