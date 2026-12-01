using System.Runtime.InteropServices;
using Avalonia;
using ImageManager.Common.Helpers;
using SkiaSharp;

namespace ImageManager.App.Controls;

/// <summary>
/// Windows 10 独立窗口自研液态毛玻璃核心引擎：
/// - 基于虚拟桌面全局物理坐标（支持多屏与负坐标原点）通过零拷贝 DIB 视图完成一次性抓帧；
/// - 采用 2 级渐进 1/4 降采样（1x → 1/2 → 1/4）+ 等效居中模糊半径（默认 sigma=15.5 DIP）+
///   1.35× 色彩提纯（Vibrancy），在 ~6-14ms 内生成全屏共享预模糊纹理（单屏 ~0.9MB / 双屏 ~2.4MB）；
/// - 提供精确的高 DPI 与屏幕越界防拉伸 UV 投影计算，供拖动期间 O(1) 单次 GPU 贴图绘制。
/// </summary>
internal static class Win10BackdropBlurEngine
{
    internal const int DownsampleFactor = 4;
    // 居中模糊半径（逻辑 DIP）：位于 Win10 BlurBehind(~10px 偏浅) 与 Acrylic(~30px 偏重) 正中间
    internal const float DefaultBlurSigmaDip = 15.5f;
    // 与 Tag 联想框一致的色彩提纯强度，保留后方壁纸与缩略图的鲜活色相，避免发灰
    internal const float DefaultVibrancy = 1.34f;
    private const double MainWindowWin10ShadowInsetDip = 8.0;
    private const double MainWindowCornerRadiusDip = 8.0;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const uint SrcCopy = 0x00CC0020;
    private const uint PwRenderFullContent = 0x00000002;

    internal readonly record struct VirtualScreenBounds(int X, int Y, int Width, int Height)
    {
        public bool IsValid => Width > 0 && Height > 0;
    }

    internal readonly record struct BackdropProjectionRects(Rect SourceRect, Rect DestRect, bool IsEmpty)
    {
        public static BackdropProjectionRects Empty => new(default, default, IsEmpty: true);
    }

    internal static VirtualScreenBounds GetVirtualScreenBounds()
    {
        if (!OperatingSystem.IsWindows())
            return default;

        return new VirtualScreenBounds(
            GetSystemMetrics(SmXVirtualScreen),
            GetSystemMetrics(SmYVirtualScreen),
            GetSystemMetrics(SmCxVirtualScreen),
            GetSystemMetrics(SmCyVirtualScreen));
    }

    /// <summary>
    /// 按当前显示器 DPI 计算 1/4 降采样空间的等效高斯模糊 sigma（确保 100%/125%/150% DPI 观感一致）。
    /// </summary>
    internal static float ComputeQuarterSigma(double dpiScale, float baseSigmaDip = DefaultBlurSigmaDip)
    {
        var clampedScale = double.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 0.75, 4.0) : 1.0;
        var clampedDip = float.IsFinite(baseSigmaDip) ? Math.Clamp(baseSigmaDip, 4.0f, 40.0f) : DefaultBlurSigmaDip;
        return (float)(clampedDip * clampedScale / DownsampleFactor);
    }

    /// <summary>
    /// 将子窗口玻璃层在虚拟桌面物理像素坐标系中的矩形，无失真地投影到预模糊纹理源区域与目标绘制区域。
    /// 支持多屏负坐标原点，并在窗口部分拖出屏幕边界时按等比例裁剪，杜绝拉伸变形。
    /// </summary>
    internal static BackdropProjectionRects ComputeProjectionRects(
        double layerPhysX,
        double layerPhysY,
        double layerPhysW,
        double layerPhysH,
        double layerDipW,
        double layerDipH,
        VirtualScreenBounds virtualBounds,
        int bitmapPixelW,
        int bitmapPixelH)
    {
        if (!virtualBounds.IsValid
            || bitmapPixelW <= 0
            || bitmapPixelH <= 0
            || layerPhysW <= 0.5
            || layerPhysH <= 0.5
            || layerDipW <= 0.5
            || layerDipH <= 0.5)
        {
            return BackdropProjectionRects.Empty;
        }

        var scaleX = bitmapPixelW / (double)virtualBounds.Width;
        var scaleY = bitmapPixelH / (double)virtualBounds.Height;

        var rawSrcLeft = (layerPhysX - virtualBounds.X) * scaleX;
        var rawSrcTop = (layerPhysY - virtualBounds.Y) * scaleY;
        var rawSrcRight = rawSrcLeft + layerPhysW * scaleX;
        var rawSrcBottom = rawSrcTop + layerPhysH * scaleY;

        var clampedLeft = Math.Max(0.0, rawSrcLeft);
        var clampedTop = Math.Max(0.0, rawSrcTop);
        var clampedRight = Math.Min(bitmapPixelW, rawSrcRight);
        var clampedBottom = Math.Min(bitmapPixelH, rawSrcBottom);

        if (clampedRight <= clampedLeft + 0.01 || clampedBottom <= clampedTop + 0.01)
            return BackdropProjectionRects.Empty;

        var totalSrcW = rawSrcRight - rawSrcLeft;
        var totalSrcH = rawSrcBottom - rawSrcTop;

        var dstLeft = ((clampedLeft - rawSrcLeft) / totalSrcW) * layerDipW;
        var dstTop = ((clampedTop - rawSrcTop) / totalSrcH) * layerDipH;
        var dstWidth = ((clampedRight - clampedLeft) / totalSrcW) * layerDipW;
        var dstHeight = ((clampedBottom - clampedTop) / totalSrcH) * layerDipH;

        return new BackdropProjectionRects(
            new Rect(clampedLeft, clampedTop, clampedRight - clampedLeft, clampedBottom - clampedTop),
            new Rect(dstLeft, dstTop, dstWidth, dstHeight),
            IsEmpty: false);
    }

    internal static bool IsHandleVisibleOnScreen(IntPtr hwnd)
    {
        return OperatingSystem.IsWindows() && hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
    }

    /// <summary>
    /// 一次性抓取当前虚拟桌面画面并直接渐进降采样为 1/4 分辨率原始位图（零大数组托管分配）。
    /// </summary>
    internal static SKBitmap? CaptureVirtualDesktopQuarter(out VirtualScreenBounds bounds)
    {
        bounds = GetVirtualScreenBounds();
        if (!OperatingSystem.IsWindows() || !bounds.IsValid)
            return null;

        var screenDc = IntPtr.Zero;
        var memDc = IntPtr.Zero;
        var dib = IntPtr.Zero;
        var oldObj = IntPtr.Zero;

        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return null;

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                return null;

            var bmi = CreateTopDownBmi(bounds.Width, bounds.Height);
            dib = CreateDIBSection(memDc, ref bmi, 0, out var bitsPtr, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                return null;

            oldObj = SelectObject(memDc, dib);
            if (!BitBlt(memDc, 0, 0, bounds.Width, bounds.Height, screenDc, bounds.X, bounds.Y, SrcCopy))
                return null;

            return DownsampleRawPointerToQuarter(bitsPtr, bounds.Width, bounds.Height);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Win10BackdropBlurEngine: 捕获虚拟桌面失败 ({ex.Message})");
            return null;
        }
        finally
        {
            if (memDc != IntPtr.Zero && oldObj != IntPtr.Zero)
                SelectObject(memDc, oldObj);
            if (dib != IntPtr.Zero)
                DeleteObject(dib);
            if (memDc != IntPtr.Zero)
                DeleteDC(memDc);
            if (screenDc != IntPtr.Zero)
                ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// 通过 PrintWindow(PW_RENDERFULLCONTENT) 仅抓取指定窗口（主窗口）的 GPU 合成画面，
    /// 即使上方盖有子窗口也不会拍进子窗口，且完全不影响系统截屏/录屏软件。
    /// </summary>
    internal static SKBitmap? CaptureWindowQuarter(
        IntPtr hwnd,
        out int windowLeft,
        out int windowTop,
        out int windowWidth,
        out int windowHeight)
    {
        windowLeft = windowTop = windowWidth = windowHeight = 0;
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || !IsWindowVisible(hwnd))
            return null;

        if (!GetWindowRect(hwnd, out var rect))
            return null;

        windowLeft = rect.Left;
        windowTop = rect.Top;
        windowWidth = rect.Right - rect.Left;
        windowHeight = rect.Bottom - rect.Top;
        if (windowWidth <= 16 || windowHeight <= 16)
            return null;

        var screenDc = IntPtr.Zero;
        var memDc = IntPtr.Zero;
        var dib = IntPtr.Zero;
        var oldObj = IntPtr.Zero;

        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return null;

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                return null;

            var bmi = CreateTopDownBmi(windowWidth, windowHeight);
            dib = CreateDIBSection(memDc, ref bmi, 0, out var bitsPtr, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                return null;

            oldObj = SelectObject(memDc, dib);
            if (!PrintWindow(hwnd, memDc, PwRenderFullContent))
                return null;

            return DownsampleRawPointerToQuarter(bitsPtr, windowWidth, windowHeight);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Win10BackdropBlurEngine: PrintWindow 捕获主窗口失败 ({ex.Message})");
            return null;
        }
        finally
        {
            if (memDc != IntPtr.Zero && oldObj != IntPtr.Zero)
                SelectObject(memDc, oldObj);
            if (dib != IntPtr.Zero)
                DeleteObject(dib);
            if (memDc != IntPtr.Zero)
                DeleteDC(memDc);
            if (screenDc != IntPtr.Zero)
                ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// 将主窗口 1/4 分辨率最新快照按圆角框精准合成到虚拟桌面 1/4 底图上（避开无框 8px 透明阴影边防止黑边渗入）。
    /// </summary>
    internal static SKBitmap CompositeMainWindowOntoQuarter(
        SKBitmap? baseDesktopQuarter,
        VirtualScreenBounds virtualBounds,
        SKBitmap mainWindowQuarter,
        int mainLeft,
        int mainTop,
        int mainWidth,
        int mainHeight,
        double mainDpiScale,
        bool isMainMaximized,
        SKColor fallbackFillColor)
    {
        var texW = Math.Max(1, virtualBounds.Width / DownsampleFactor);
        var texH = Math.Max(1, virtualBounds.Height / DownsampleFactor);
        var result = new SKBitmap(new SKImageInfo(texW, texH, SKColorType.Bgra8888, SKAlphaType.Opaque));

        using var canvas = new SKCanvas(result);
        var linearSampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);

        if (baseDesktopQuarter is not null)
        {
            using var baseImg = SKImage.FromBitmap(baseDesktopQuarter);
            canvas.DrawImage(baseImg, new SKRect(0, 0, texW, texH), linearSampling);
        }
        else
        {
            canvas.Clear(fallbackFillColor);
        }

        var scaleX = texW / (double)virtualBounds.Width;
        var scaleY = texH / (double)virtualBounds.Height;

        var insetPhys = isMainMaximized ? 0.0 : MainWindowWin10ShadowInsetDip * Math.Max(1.0, mainDpiScale);
        var cornerPhys = isMainMaximized ? 0.0 : MainWindowCornerRadiusDip * Math.Max(1.0, mainDpiScale);

        var framePhysLeft = mainLeft + insetPhys;
        var framePhysTop = mainTop + insetPhys;
        var framePhysW = Math.Max(1.0, mainWidth - insetPhys * 2.0);
        var framePhysH = Math.Max(1.0, mainHeight - insetPhys * 2.0);

        var dstRect = new SKRect(
            (float)((framePhysLeft - virtualBounds.X) * scaleX),
            (float)((framePhysTop - virtualBounds.Y) * scaleY),
            (float)((framePhysLeft + framePhysW - virtualBounds.X) * scaleX),
            (float)((framePhysTop + framePhysH - virtualBounds.Y) * scaleY));

        var srcScaleX = mainWindowQuarter.Width / (double)Math.Max(1, mainWidth);
        var srcScaleY = mainWindowQuarter.Height / (double)Math.Max(1, mainHeight);
        var srcRect = new SKRect(
            (float)(insetPhys * srcScaleX),
            (float)(insetPhys * srcScaleY),
            (float)((mainWidth - insetPhys) * srcScaleX),
            (float)((mainHeight - insetPhys) * srcScaleY));

        canvas.Save();
        if (cornerPhys > 0.5)
        {
            using var clipRRect = new SKRoundRect(
                dstRect,
                (float)(cornerPhys * scaleX),
                (float)(cornerPhys * scaleY));
            canvas.ClipRoundRect(clipRRect, SKClipOperation.Intersect, antialias: true);
        }
        else
        {
            canvas.ClipRect(dstRect);
        }

        using var mainImg = SKImage.FromBitmap(mainWindowQuarter);
        canvas.DrawImage(mainImg, srcRect, dstRect, linearSampling);
        canvas.Restore();

        return result;
    }

    /// <summary>
    /// 对 1/4 分辨率原始位图执行高斯模糊与色彩提纯，生成供所有子窗口共享的预模糊纹理。
    /// </summary>
    internal static SKBitmap BlurQuarterBitmap(
        SKBitmap rawQuarter,
        float quarterSigma,
        float vibrancy = DefaultVibrancy)
    {
        var w = Math.Max(1, rawQuarter.Width);
        var h = Math.Max(1, rawQuarter.Height);
        var output = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));

        using var canvas = new SKCanvas(output);
        using var srcImg = SKImage.FromBitmap(rawQuarter);
        using var blurFilter = SKImageFilter.CreateBlur(quarterSigma, quarterSigma, SKShaderTileMode.Clamp);
        using var vibrancyFilter = CreateVibrancyColorFilter(vibrancy);
        using var paint = new SKPaint
        {
            ImageFilter = blurFilter,
            ColorFilter = vibrancyFilter
        };

        canvas.Clear(SKColors.Black);
        canvas.DrawImage(srcImg, 0, 0, paint);
        return output;
    }

    private static SKBitmap DownsampleRawPointerToQuarter(IntPtr bitsPtr, int width, int height)
    {
        var halfW = Math.Max(1, width / 2);
        var halfH = Math.Max(1, height / 2);
        var quarterW = Math.Max(1, width / DownsampleFactor);
        var quarterH = Math.Max(1, height / DownsampleFactor);

        var srcInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var zeroCopySrc = SKImage.FromPixels(srcInfo, bitsPtr, width * 4);
        var linear = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);

        // 两级渐进 2× 降采样，彻底避免单步 4× 缩小的锯齿混叠
        using var halfSurface = SKSurface.Create(new SKImageInfo(halfW, halfH, SKColorType.Bgra8888, SKAlphaType.Opaque));
        halfSurface.Canvas.DrawImage(zeroCopySrc, new SKRect(0, 0, halfW, halfH), linear);
        using var halfImg = halfSurface.Snapshot();

        var quarterBmp = new SKBitmap(new SKImageInfo(quarterW, quarterH, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var quarterCanvas = new SKCanvas(quarterBmp);
        quarterCanvas.DrawImage(halfImg, new SKRect(0, 0, quarterW, quarterH), linear);
        return quarterBmp;
    }

    private static SKColorFilter CreateVibrancyColorFilter(float saturation)
    {
        var s = float.IsFinite(saturation) ? Math.Clamp(saturation, 0.5f, 2.0f) : 1.0f;
        var sr = (1f - s) * 0.2126f;
        var sg = (1f - s) * 0.7152f;
        var sb = (1f - s) * 0.0722f;
        return SKColorFilter.CreateColorMatrix(
        [
            sr + s, sg,     sb,     0f, 0f,
            sr,     sg + s, sb,     0f, 0f,
            sr,     sg,     sb + s, 0f, 0f,
            0f,     0f,     0f,     1f, 0f
        ]);
    }

    private static BITMAPINFO CreateTopDownBmi(int width, int height) => new()
    {
        bmiHeader = new BITMAPINFOHEADER
        {
            biSize = 40,
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0
        }
    };

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }
}
