using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Search;
using SkiaSharp;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class ScreenCaptureGeometryTests
{
    [Fact]
    public void BuildSelectionRect_HandlesReverseDragAndClampsToCanvas()
    {
        var rect = ScreenCaptureGeometry.BuildSelectionRect(
            new CapturePointD(400, 300),
            new CapturePointD(-20, 120),
            1280,
            720);

        Assert.Equal(0, rect.X, 4);
        Assert.Equal(120, rect.Y, 4);
        Assert.Equal(400, rect.Width, 4);
        Assert.Equal(180, rect.Height, 4);
    }

    [Fact]
    public void MoveSelectionRect_ClampsWithinCanvasBounds()
    {
        var initial = new CaptureRectD(100, 100, 300, 200);

        var movedBottomRight = ScreenCaptureGeometry.MoveSelectionRect(initial, 1200, 900, 1000, 800);
        Assert.Equal(700, movedBottomRight.X, 4);
        Assert.Equal(600, movedBottomRight.Y, 4);
        Assert.Equal(300, movedBottomRight.Width, 4);
        Assert.Equal(200, movedBottomRight.Height, 4);

        var movedTopLeft = ScreenCaptureGeometry.MoveSelectionRect(initial, -500, -500, 1000, 800);
        Assert.Equal(0, movedTopLeft.X, 4);
        Assert.Equal(0, movedTopLeft.Y, 4);
    }

    [Fact]
    public void ResizeSelectionRect_SupportsCrossOverFlipAndMinimumSpan()
    {
        var initial = new CaptureRectD(200, 200, 100, 100);

        // 右边框向左跨过左边框：自动翻转到左边框左侧
        var flipped = ScreenCaptureGeometry.ResizeSelectionRect(
            initial,
            CaptureResizeHandle.East,
            deltaX: -160,
            deltaY: 0,
            canvasWidth: 1000,
            canvasHeight: 800,
            minSizeDip: 12);

        Assert.Equal(140, flipped.Left, 4);
        Assert.Equal(200, flipped.Right, 4);
        Assert.Equal(60, flipped.Width, 4);

        // 缩到极限时保持最小边长保护
        var clampedMin = ScreenCaptureGeometry.ResizeSelectionRect(
            initial,
            CaptureResizeHandle.East,
            deltaX: -98,
            deltaY: 0,
            canvasWidth: 1000,
            canvasHeight: 800,
            minSizeDip: 12);

        Assert.True(clampedMin.Width >= 12 - 1e-6);
    }

    [Fact]
    public void FindResizeHandle_DetectsCornersMidpointsAndEdges()
    {
        var selection = new CaptureRectD(100, 100, 200, 160);

        Assert.Equal(
            CaptureResizeHandle.North | CaptureResizeHandle.West,
            ScreenCaptureGeometry.FindResizeHandle(selection, new CapturePointD(102, 101)));

        Assert.Equal(
            CaptureResizeHandle.South | CaptureResizeHandle.East,
            ScreenCaptureGeometry.FindResizeHandle(selection, new CapturePointD(299, 258)));

        // 非中点处的左边线也能直接拖动
        Assert.Equal(
            CaptureResizeHandle.West,
            ScreenCaptureGeometry.FindResizeHandle(selection, new CapturePointD(101, 140)));

        // 选区正中心不命中缩放手柄
        Assert.Equal(
            CaptureResizeHandle.None,
            ScreenCaptureGeometry.FindResizeHandle(selection, new CapturePointD(200, 180)));
    }

    [Fact]
    public void ToPhysicalRegion_MapsHighDpiCoordinatesAccurately()
    {
        // 150% 缩放：逻辑画布 1280×720 对应物理 1920×1080
        var region = ScreenCaptureGeometry.ToPhysicalRegion(
            new CaptureRectD(100, 200, 400, 300),
            canvasWidth: 1280,
            canvasHeight: 720,
            framePixelWidth: 1920,
            framePixelHeight: 1080);

        Assert.Equal(new ImageRegion(150, 300, 600, 450), region);
        Assert.True(ScreenCaptureGeometry.IsValidSelection(region));
        Assert.False(ScreenCaptureGeometry.IsValidSelection(new ImageRegion(10, 10, 4, 4)));
    }

    [Fact]
    public void ComputeActionBarPosition_FallsBackAboveAndInsideWhenNearEdges()
    {
        // 常规位置：选区右下角下方
        var normal = ScreenCaptureGeometry.ComputeActionBarPosition(
            new CaptureRectD(200, 200, 400, 250), 180, 38, 1280, 720);
        Assert.Equal(420, normal.X, 4);
        Assert.Equal(458, normal.Y, 4);

        // 贴近底部：翻转到选区上方
        var above = ScreenCaptureGeometry.ComputeActionBarPosition(
            new CaptureRectD(200, 500, 400, 200), 180, 38, 1280, 720);
        Assert.Equal(454, above.Y, 4);

        // 全屏选区：收入选区右下角内部且不越界
        var inside = ScreenCaptureGeometry.ComputeActionBarPosition(
            new CaptureRectD(0, 0, 1280, 720), 180, 38, 1280, 720);
        Assert.InRange(inside.X, 8, 1280 - 180 - 8);
        Assert.InRange(inside.Y, 8, 720 - 38 - 8);
    }

    [Fact]
    public void ComputeSizeBadgePosition_MovesInsideSelectionWhenNearTop()
    {
        var above = ScreenCaptureGeometry.ComputeSizeBadgePosition(
            new CaptureRectD(100, 80, 200, 150), 90, 24, 1280, 720);
        Assert.Equal(50, above.Y, 4);

        var inside = ScreenCaptureGeometry.ComputeSizeBadgePosition(
            new CaptureRectD(100, 5, 200, 150), 90, 24, 1280, 720);
        Assert.True(inside.Y >= 6);
    }

    [Fact]
    public void ComputeMagnifierPosition_FlipsAwayFromRightAndBottomEdges()
    {
        var normal = ScreenCaptureGeometry.ComputeMagnifierPosition(
            new CapturePointD(200, 200), 140, 148, 1280, 720);
        Assert.Equal(218, normal.X, 4);
        Assert.Equal(222, normal.Y, 4);

        var nearCorner = ScreenCaptureGeometry.ComputeMagnifierPosition(
            new CapturePointD(1250, 700), 140, 148, 1280, 720);
        Assert.True(nearCorner.X < 1250 - 140);
        Assert.True(nearCorner.Y < 700 - 148);
        Assert.InRange(nearCorner.X, 8, 1280 - 140 - 8);
        Assert.InRange(nearCorner.Y, 8, 720 - 148 - 8);
    }

    [Fact]
    public void CapturedDisplayFrame_ReadsPixelRgbAndRejectsOutOfRange()
    {
        const int w = 4;
        const int h = 3;
        var pixels = new byte[w * h * 4];
        // (2, 1) -> B=30, G=120, R=210, A=255
        var offset = (1 * w + 2) * 4;
        pixels[offset] = 30;
        pixels[offset + 1] = 120;
        pixels[offset + 2] = 210;
        pixels[offset + 3] = 255;

        using var frame = new CapturedDisplayFrame(new ScreenPixelRect(0, 0, w, h), 1.0, w * 4, pixels);
        Assert.True(frame.TryGetPixelRgb(2, 1, out var r, out var g, out var b));
        Assert.Equal((210, 120, 30), (r, g, b));
        Assert.False(frame.TryGetPixelRgb(-1, 0, out _, out _, out _));
        Assert.False(frame.TryGetPixelRgb(w, 0, out _, out _, out _));
    }

    [Fact]
    public void CapturedDisplayFrame_ReferenceCountingDefersNativeReleaseUntilLastLeaseEnds()
    {
        const int w = 4;
        const int h = 2;
        var pixels = new byte[w * h * 4];
        pixels[0] = 45;
        pixels[1] = 90;
        pixels[2] = 180;
        pixels[3] = 255;

        var frame = new CapturedDisplayFrame(new ScreenPixelRect(0, 0, w, h), 1.0, w * 4, pixels);
        Assert.False(frame.IsBufferReleased);
        Assert.NotEqual(IntPtr.Zero, frame.PixelBufferPointer);

        Assert.True(frame.TryAddRef());
        // 拥有者 Dispose 两次必须幂等，且不能在活跃引用未归还前提前释放原生缓冲区
        frame.Dispose();
        frame.Dispose();
        Assert.False(frame.IsBufferReleased);
        Assert.True(frame.TryGetPixelRgb(0, 0, out var r, out var g, out var b));
        Assert.Equal((180, 90, 45), (r, g, b));

        frame.Release();
        Assert.True(frame.IsBufferReleased);
        Assert.Equal(IntPtr.Zero, frame.PixelBufferPointer);
        Assert.False(frame.TryAddRef());
        Assert.False(frame.TryGetPixelRgb(0, 0, out _, out _, out _));
    }

    [Fact]
    public void CapturedDisplayFrame_AllocateCreatesNativeBufferAndReleasesOnDispose()
    {
        var frame = CapturedDisplayFrame.Allocate(new ScreenPixelRect(0, 0, 8, 6), 1.25, 32);
        Assert.Equal(8 * 6 * 4, frame.ByteLength);
        Assert.False(frame.IsBufferReleased);
        Assert.NotEqual(IntPtr.Zero, frame.PixelBufferPointer);

        frame.Dispose();
        Assert.True(frame.IsBufferReleased);
        Assert.Equal(IntPtr.Zero, frame.PixelBufferPointer);
    }

    [Fact]
    public async Task SaveCroppedRegionAsync_CropsExactPhysicalPixelsToPng()
    {
        const int w = 20;
        const int h = 16;
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = (y * w + x) * 4;
                var inTarget = x >= 4 && x < 14 && y >= 3 && y < 11;
                pixels[idx] = inTarget ? (byte)64 : (byte)10;     // B
                pixels[idx + 1] = inTarget ? (byte)128 : (byte)20; // G
                pixels[idx + 2] = inTarget ? (byte)220 : (byte)30; // R
                pixels[idx + 3] = 255;                             // A
            }
        }

        using var frame = new CapturedDisplayFrame(new ScreenPixelRect(-1920, 0, w, h), 1.5, w * 4, pixels);
        var service = new WindowsScreenCaptureService();
        var savedPath = await service.SaveCroppedRegionAsync(frame, new ImageRegion(4, 3, 10, 8));
        try
        {
            Assert.True(File.Exists(savedPath));
            using var decoded = SKBitmap.Decode(savedPath);
            Assert.NotNull(decoded);
            Assert.Equal(10, decoded.Width);
            Assert.Equal(8, decoded.Height);
            var sample = decoded.GetPixel(5, 4);
            Assert.Equal(220, sample.Red);
            Assert.Equal(128, sample.Green);
            Assert.Equal(64, sample.Blue);
        }
        finally
        {
            DeleteTempFileWithRetry(savedPath);
        }
    }

    private static void DeleteTempFileWithRetry(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
            catch (IOException)
            {
                // Transient external indexer/AV handle on temp PNG after assertions already succeeded.
                return;
            }
        }
    }

    [Fact]
    public void FormatInputDisplayName_FormatsTemporaryScreenshotAndKeepsNormalFileName()
    {
        var screenshotName = ScreenCaptureGeometry.BuildTemporaryScreenshotFileName(
            new DateTime(2026, 11, 29, 10, 55, 8), "a1b2c3d4");
        var tempPath = Path.Combine(Path.GetTempPath(), screenshotName);

        Assert.Equal("屏幕截图 10:55:08", ScreenCaptureGeometry.FormatInputDisplayName(tempPath));
        Assert.Equal("sample.png", ScreenCaptureGeometry.FormatInputDisplayName(@"D:\Images\sample.png"));
        Assert.Equal("尚未选择图片", ScreenCaptureGeometry.FormatInputDisplayName(null));
    }
}
