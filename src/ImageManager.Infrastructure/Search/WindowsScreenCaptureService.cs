using System.Runtime.InteropServices;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using SkiaSharp;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 基于 Windows GDI BitBlt 与 SkiaSharp 的多显示器无损屏幕采集及选区裁剪服务（原生堆直写，零托管 LOH 分配）。
/// </summary>
public sealed class WindowsScreenCaptureService : IScreenCaptureService
{
    private const uint DibRgbColors = 0;
    private const uint BiRgb = 0;
    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;

    public bool IsSupported => OperatingSystem.IsWindows();

    public Task<IReadOnlyList<CapturedDisplayFrame>> CaptureDisplaysAsync(
        IReadOnlyList<ScreenCaptureDisplayRequest> displays,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(displays);

        if (!IsSupported)
            throw new PlatformNotSupportedException("当前系统暂不支持桌面截图功能。");

        if (displays.Count == 0)
            return Task.FromResult<IReadOnlyList<CapturedDisplayFrame>>([]);

        return Task.Run<IReadOnlyList<CapturedDisplayFrame>>(() => CaptureDisplaysCore(displays, ct), ct);
    }

    public Task<string> SaveCroppedRegionAsync(
        CapturedDisplayFrame frame,
        ImageRegion region,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(region);

        return Task.Run(() => SaveCroppedRegionCore(frame, region, ct), ct);
    }

    private static List<CapturedDisplayFrame> CaptureDisplaysCore(
        IReadOnlyList<ScreenCaptureDisplayRequest> displays,
        CancellationToken ct)
    {
        var results = new List<CapturedDisplayFrame>(displays.Count);
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new InvalidOperationException("无法获取桌面显示设备上下文（GetDC 失败）。");

        try
        {
            foreach (var display in displays)
            {
                ct.ThrowIfCancellationRequested();
                if (display.Bounds.Width <= 0 || display.Bounds.Height <= 0)
                    continue;

                results.Add(CaptureSingleDisplay(screenDc, display));
            }

            return results;
        }
        catch
        {
            foreach (var captured in results)
                captured.Dispose();
            throw;
        }
        finally
        {
            _ = ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static unsafe CapturedDisplayFrame CaptureSingleDisplay(
        IntPtr screenDc,
        ScreenCaptureDisplayRequest display)
    {
        var bounds = display.Bounds;
        var width = bounds.Width;
        var height = bounds.Height;
        var stride = checked(width * 4);
        var byteLength = checked(stride * height);

        var memDc = CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero)
            throw new InvalidOperationException("无法创建内存绘图上下文（CreateCompatibleDC 失败）。");

        IntPtr dibBitmap = IntPtr.Zero;
        IntPtr previousObject = IntPtr.Zero;
        CapturedDisplayFrame? frame = null;
        try
        {
            var header = new BitmapInfoHeader
            {
                BiSize = (uint)sizeof(BitmapInfoHeader),
                BiWidth = width,
                BiHeight = -height, // Top-down BGRA32，行序与 SkiaSharp 完全一致
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = BiRgb,
                BiSizeImage = (uint)byteLength
            };

            dibBitmap = CreateDIBSection(memDc, ref header, DibRgbColors, out var bitsPtr, IntPtr.Zero, 0);
            if (dibBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                throw new InvalidOperationException($"无法分配 {width}×{height} 抓屏位图缓冲区。");

            previousObject = SelectObject(memDc, dibBitmap);
            if (previousObject == IntPtr.Zero)
                throw new InvalidOperationException("无法选定抓屏位图到内存上下文。");

            if (!BitBlt(memDc, 0, 0, width, height, screenDc, bounds.X, bounds.Y, SrcCopy | CaptureBlt))
            {
                var error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"屏幕像素拷贝失败（BitBlt 错误码 {error}）。");
            }

            frame = CapturedDisplayFrame.Allocate(bounds, display.Scaling, stride);
            var srcUint = (uint*)bitsPtr;
            var dstUint = (uint*)frame.PixelBufferPointer;
            var pixelCount = width * height;
            // GDI BitBlt 输出的 32 位 DIB 的 Alpha 通道通常为 0，统一补齐 0xFF 确保完全不透明。
            for (var i = 0; i < pixelCount; i++)
                dstUint[i] = srcUint[i] | 0xFF000000u;

            var completed = frame;
            frame = null;
            return completed;
        }
        finally
        {
            frame?.Dispose();
            if (previousObject != IntPtr.Zero)
                _ = SelectObject(memDc, previousObject);
            if (dibBitmap != IntPtr.Zero)
                _ = DeleteObject(dibBitmap);
            _ = DeleteDC(memDc);
        }
    }

    private static unsafe string SaveCroppedRegionCore(
        CapturedDisplayFrame frame,
        ImageRegion region,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!frame.TryAddRef())
            throw new ObjectDisposedException(nameof(CapturedDisplayFrame), "截屏帧已释放，无法裁剪保存。");

        try
        {
            var srcPtr = frame.PixelBufferPointer;
            if (srcPtr == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(CapturedDisplayFrame), "截屏像素缓冲区无效。");

            var x = Math.Clamp(region.X, 0, frame.PixelWidth - 1);
            var y = Math.Clamp(region.Y, 0, frame.PixelHeight - 1);
            var width = Math.Clamp(region.Width, 1, frame.PixelWidth - x);
            var height = Math.Clamp(region.Height, 1, frame.PixelHeight - y);

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var cropped = new SKBitmap(info);
            var dstPixels = cropped.GetPixels();
            if (dstPixels == IntPtr.Zero)
                throw new InvalidOperationException("无法分配裁剪输出位图。");

            var dstRowBytes = cropped.RowBytes;
            var copyRowBytes = width * 4;
            var srcBase = (byte*)srcPtr;
            var dstBase = (byte*)dstPixels;
            for (var row = 0; row < height; row++)
            {
                ct.ThrowIfCancellationRequested();
                var srcRow = srcBase + (long)(y + row) * frame.Stride + (long)x * 4;
                var dstRow = dstBase + (long)row * dstRowBytes;
                Buffer.MemoryCopy(srcRow, dstRow, dstRowBytes, copyRowBytes);
            }

            ct.ThrowIfCancellationRequested();

            var fileName = ScreenCaptureGeometry.BuildTemporaryScreenshotFileName(
                DateTime.Now,
                Guid.NewGuid().ToString("N")[..8]);
            var outputPath = Path.Combine(Path.GetTempPath(), fileName);

            try
            {
                using var image = SKImage.FromBitmap(cropped);
                using var encoded = image.Encode(SKEncodedImageFormat.Png, 100)
                    ?? throw new InvalidOperationException("截图 PNG 编码失败。");
                ct.ThrowIfCancellationRequested();
                using var stream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                encoded.SaveTo(stream);
                return outputPath;
            }
            catch (Exception ex)
            {
                TryDeleteQuietly(outputPath);
                if (ex is not OperationCanceledException)
                    AppLogger.Warn($"[ScreenCapture] 裁剪保存失败: {ex.Message}");
                throw;
            }
        }
        finally
        {
            frame.Release();
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ScreenCapture] 清理临时截图失败 ({path}): {ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int width,
        int height,
        IntPtr hdcSrc,
        int xSrc,
        int ySrc,
        uint rop);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BitmapInfoHeader pbmi,
        uint iUsage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint dwOffset);
}
