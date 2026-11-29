using System.Globalization;
using ImageManager.Core.Models;

namespace ImageManager.Core.Search;

/// <summary>
/// 截图逻辑坐标点（DIP）。
/// </summary>
public readonly record struct CapturePointD(double X, double Y);

/// <summary>
/// 截图逻辑坐标矩形（DIP）。
/// </summary>
public readonly record struct CaptureRectD(double X, double Y, double Width, double Height)
{
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double CenterX => X + Width / 2;
    public double CenterY => Y + Height / 2;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(CapturePointD point) =>
        !IsEmpty && point.X >= Left && point.X <= Right && point.Y >= Top && point.Y <= Bottom;
}

[Flags]
public enum CaptureResizeHandle
{
    None = 0,
    West = 1,
    East = 2,
    North = 4,
    South = 8
}

/// <summary>
/// 桌面截图选区几何、控制点命中、放大镜与悬浮工具条定位的纯业务算法。
/// </summary>
public static class ScreenCaptureGeometry
{
    public const string ScreenshotFilePrefix = "ImageManager-screenshot-";
    public const int MinimumSelectionPixels = 8;

    public static readonly CaptureResizeHandle[] Handles =
    [
        CaptureResizeHandle.North | CaptureResizeHandle.West,
        CaptureResizeHandle.North,
        CaptureResizeHandle.North | CaptureResizeHandle.East,
        CaptureResizeHandle.East,
        CaptureResizeHandle.South | CaptureResizeHandle.East,
        CaptureResizeHandle.South,
        CaptureResizeHandle.South | CaptureResizeHandle.West,
        CaptureResizeHandle.West
    ];

    public static CaptureRectD BuildSelectionRect(
        CapturePointD anchor,
        CapturePointD current,
        double canvasWidth,
        double canvasHeight)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0)
            return default;

        var x1 = Math.Clamp(anchor.X, 0, canvasWidth);
        var y1 = Math.Clamp(anchor.Y, 0, canvasHeight);
        var x2 = Math.Clamp(current.X, 0, canvasWidth);
        var y2 = Math.Clamp(current.Y, 0, canvasHeight);

        return new CaptureRectD(
            Math.Min(x1, x2),
            Math.Min(y1, y2),
            Math.Abs(x2 - x1),
            Math.Abs(y2 - y1));
    }

    public static CaptureRectD MoveSelectionRect(
        CaptureRectD selection,
        double deltaX,
        double deltaY,
        double canvasWidth,
        double canvasHeight)
    {
        if (selection.IsEmpty || canvasWidth <= 0 || canvasHeight <= 0)
            return default;

        var width = Math.Min(selection.Width, canvasWidth);
        var height = Math.Min(selection.Height, canvasHeight);
        var x = Math.Clamp(selection.X + deltaX, 0, Math.Max(0, canvasWidth - width));
        var y = Math.Clamp(selection.Y + deltaY, 0, Math.Max(0, canvasHeight - height));
        return new CaptureRectD(x, y, width, height);
    }

    /// <summary>
    /// 拖拽 8 个控制点或边线调整选区尺寸；支持向对边反向拉动自动翻转，同时保留最小边长保护。
    /// </summary>
    public static CaptureRectD ResizeSelectionRect(
        CaptureRectD initialSelection,
        CaptureResizeHandle handle,
        double deltaX,
        double deltaY,
        double canvasWidth,
        double canvasHeight,
        double minSizeDip)
    {
        if (initialSelection.IsEmpty || handle == CaptureResizeHandle.None || canvasWidth <= 0 || canvasHeight <= 0)
            return initialSelection;

        var minWidth = Math.Min(Math.Max(1.0, minSizeDip), canvasWidth);
        var minHeight = Math.Min(Math.Max(1.0, minSizeDip), canvasHeight);

        var (left, right) = AdjustAxis(
            initialSelection.Left,
            initialSelection.Right,
            handle.HasFlag(CaptureResizeHandle.West),
            handle.HasFlag(CaptureResizeHandle.East),
            deltaX,
            canvasWidth,
            minWidth);

        var (top, bottom) = AdjustAxis(
            initialSelection.Top,
            initialSelection.Bottom,
            handle.HasFlag(CaptureResizeHandle.North),
            handle.HasFlag(CaptureResizeHandle.South),
            deltaY,
            canvasHeight,
            minHeight);

        return new CaptureRectD(left, top, right - left, bottom - top);
    }

    private static (double Start, double End) AdjustAxis(
        double initialStart,
        double initialEnd,
        bool moveStart,
        bool moveEnd,
        double delta,
        double maxBound,
        double minSpan)
    {
        if (!moveStart && !moveEnd)
            return (Math.Clamp(initialStart, 0, maxBound), Math.Clamp(initialEnd, 0, maxBound));

        double fixedEdge;
        double activeEdge;
        if (moveStart)
        {
            fixedEdge = Math.Clamp(initialEnd, 0, maxBound);
            activeEdge = Math.Clamp(initialStart + delta, 0, maxBound);
        }
        else
        {
            fixedEdge = Math.Clamp(initialStart, 0, maxBound);
            activeEdge = Math.Clamp(initialEnd + delta, 0, maxBound);
        }

        if (Math.Abs(activeEdge - fixedEdge) < minSpan)
        {
            var preferNegative = activeEdge < fixedEdge || (Math.Abs(activeEdge - fixedEdge) < 1e-6 && moveStart);
            if (preferNegative)
            {
                activeEdge = fixedEdge - minSpan;
                if (activeEdge < 0)
                {
                    activeEdge = 0;
                    fixedEdge = Math.Min(maxBound, minSpan);
                }
            }
            else
            {
                activeEdge = fixedEdge + minSpan;
                if (activeEdge > maxBound)
                {
                    activeEdge = maxBound;
                    fixedEdge = Math.Max(0, maxBound - minSpan);
                }
            }
        }

        return (Math.Min(fixedEdge, activeEdge), Math.Max(fixedEdge, activeEdge));
    }

    public static CapturePointD GetHandlePoint(CaptureRectD selection, CaptureResizeHandle handle)
    {
        var x = handle.HasFlag(CaptureResizeHandle.West) ? selection.Left :
            handle.HasFlag(CaptureResizeHandle.East) ? selection.Right : selection.CenterX;
        var y = handle.HasFlag(CaptureResizeHandle.North) ? selection.Top :
            handle.HasFlag(CaptureResizeHandle.South) ? selection.Bottom : selection.CenterY;
        return new CapturePointD(x, y);
    }

    /// <summary>
    /// 优先命中四角控制点，其次命中四边中点，最后命中四条边线（仿 QQ/微信 任意边线拖拽微调）。
    /// </summary>
    public static CaptureResizeHandle FindResizeHandle(
        CaptureRectD selection,
        CapturePointD pointer,
        double cornerHitRadius = 9.0,
        double edgeHitTolerance = 5.0)
    {
        if (selection.IsEmpty)
            return CaptureResizeHandle.None;

        var hitRadiusSq = cornerHitRadius * cornerHitRadius;
        var bestHandle = CaptureResizeHandle.None;
        var bestDistanceSq = hitRadiusSq;

        foreach (var handle in Handles)
        {
            var pt = GetHandlePoint(selection, handle);
            var dx = pointer.X - pt.X;
            var dy = pointer.Y - pt.Y;
            var distSq = dx * dx + dy * dy;
            if (distSq <= bestDistanceSq)
            {
                bestDistanceSq = distSq;
                bestHandle = handle;
            }
        }

        if (bestHandle != CaptureResizeHandle.None)
            return bestHandle;

        var withinX = pointer.X >= selection.Left - edgeHitTolerance && pointer.X <= selection.Right + edgeHitTolerance;
        var withinY = pointer.Y >= selection.Top - edgeHitTolerance && pointer.Y <= selection.Bottom + edgeHitTolerance;

        if (withinY && Math.Abs(pointer.X - selection.Left) <= edgeHitTolerance)
            return CaptureResizeHandle.West;
        if (withinY && Math.Abs(pointer.X - selection.Right) <= edgeHitTolerance)
            return CaptureResizeHandle.East;
        if (withinX && Math.Abs(pointer.Y - selection.Top) <= edgeHitTolerance)
            return CaptureResizeHandle.North;
        if (withinX && Math.Abs(pointer.Y - selection.Bottom) <= edgeHitTolerance)
            return CaptureResizeHandle.South;

        return CaptureResizeHandle.None;
    }

    /// <summary>
    /// 将画布逻辑坐标选区精确映射为帧内物理像素区域。
    /// </summary>
    public static ImageRegion ToPhysicalRegion(
        CaptureRectD selectionDip,
        double canvasWidth,
        double canvasHeight,
        int framePixelWidth,
        int framePixelHeight)
    {
        if (selectionDip.IsEmpty || canvasWidth <= 0 || canvasHeight <= 0 ||
            framePixelWidth <= 0 || framePixelHeight <= 0)
            return new ImageRegion(0, 0, 0, 0);

        var scaleX = framePixelWidth / canvasWidth;
        var scaleY = framePixelHeight / canvasHeight;

        var left = Math.Clamp((int)Math.Round(selectionDip.Left * scaleX), 0, framePixelWidth - 1);
        var top = Math.Clamp((int)Math.Round(selectionDip.Top * scaleY), 0, framePixelHeight - 1);
        var right = Math.Clamp((int)Math.Round(selectionDip.Right * scaleX), left + 1, framePixelWidth);
        var bottom = Math.Clamp((int)Math.Round(selectionDip.Bottom * scaleY), top + 1, framePixelHeight);
        return new ImageRegion(left, top, right - left, bottom - top);
    }

    public static bool IsValidSelection(ImageRegion region, int minPixels = MinimumSelectionPixels) =>
        region.Width >= minPixels && region.Height >= minPixels;

    /// <summary>
    /// 计算悬浮确认工具条位置：默认选区右下外侧下方；下方不足时翻转到右上外侧上方；均不足时收入选区右下内侧。
    /// </summary>
    public static CapturePointD ComputeActionBarPosition(
        CaptureRectD selection,
        double barWidth,
        double barHeight,
        double canvasWidth,
        double canvasHeight,
        double gap = 8.0,
        double margin = 8.0)
    {
        var maxX = Math.Max(margin, canvasWidth - barWidth - margin);
        var x = Math.Clamp(selection.Right - barWidth, margin, maxX);

        var belowY = selection.Bottom + gap;
        if (belowY + barHeight + margin <= canvasHeight)
            return new CapturePointD(x, belowY);

        var aboveY = selection.Top - barHeight - gap;
        if (aboveY >= margin)
            return new CapturePointD(x, aboveY);

        var insideY = Math.Clamp(selection.Bottom - barHeight - gap, margin, Math.Max(margin, canvasHeight - barHeight - margin));
        var insideX = Math.Clamp(selection.Right - barWidth - gap, margin, maxX);
        return new CapturePointD(insideX, insideY);
    }

    /// <summary>
    /// 计算选区尺寸胶囊位置：默认选区左上外侧上方；贴顶时自动移入选区左上内侧。
    /// </summary>
    public static CapturePointD ComputeSizeBadgePosition(
        CaptureRectD selection,
        double badgeWidth,
        double badgeHeight,
        double canvasWidth,
        double canvasHeight,
        double gap = 6.0,
        double margin = 6.0)
    {
        var maxX = Math.Max(margin, canvasWidth - badgeWidth - margin);
        var x = Math.Clamp(selection.Left, margin, maxX);

        var aboveY = selection.Top - badgeHeight - gap;
        if (aboveY >= margin)
            return new CapturePointD(x, aboveY);

        var insideY = Math.Clamp(selection.Top + gap, margin, Math.Max(margin, canvasHeight - badgeHeight - margin));
        var insideX = Math.Clamp(selection.Left + gap, margin, maxX);
        return new CapturePointD(insideX, insideY);
    }

    /// <summary>
    /// 计算光标旁局部放大镜位置：默认光标右下方；靠右/靠底自动翻转到光标左侧或上方，确保完整在屏幕内。
    /// </summary>
    public static CapturePointD ComputeMagnifierPosition(
        CapturePointD pointer,
        double boxWidth,
        double boxHeight,
        double canvasWidth,
        double canvasHeight,
        double offsetX = 18.0,
        double offsetY = 22.0,
        double margin = 8.0)
    {
        var x = pointer.X + offsetX;
        if (x + boxWidth + margin > canvasWidth)
            x = pointer.X - boxWidth - offsetX;

        var y = pointer.Y + offsetY;
        if (y + boxHeight + margin > canvasHeight)
            y = pointer.Y - boxHeight - offsetY;

        var clampedX = Math.Clamp(x, margin, Math.Max(margin, canvasWidth - boxWidth - margin));
        var clampedY = Math.Clamp(y, margin, Math.Max(margin, canvasHeight - boxHeight - margin));
        return new CapturePointD(clampedX, clampedY);
    }

    public static string BuildTemporaryScreenshotFileName(DateTime localNow, string uniqueSuffix) =>
        $"{ScreenshotFilePrefix}{localNow:yyyyMMdd-HHmmss}-{uniqueSuffix}.png";

    /// <summary>
    /// 将本程序生成的临时截图文件名格式化为更友好的中文标题（如“屏幕截图 10:55:00”）。
    /// </summary>
    public static string FormatInputDisplayName(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return "尚未选择图片";

        var fileName = Path.GetFileName(filePath);
        if (fileName.StartsWith(ScreenshotFilePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var stampPart = fileName.AsSpan(ScreenshotFilePrefix.Length);
            if (stampPart.Length >= 15 &&
                DateTime.TryParseExact(
                    stampPart[..15],
                    "yyyyMMdd-HHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var capturedAt))
            {
                return $"屏幕截图 {capturedAt:HH:mm:ss}";
            }

            return "屏幕截图";
        }

        return fileName;
    }
}
