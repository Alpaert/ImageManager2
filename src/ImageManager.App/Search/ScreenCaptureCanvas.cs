using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using SkiaSharp;

namespace ImageManager.App.Search;

/// <summary>
/// 全屏桌面截图画布：直接通过零拷贝 Skia 包装单份原生像素帧渲染底图与 4× 局部放大镜，避免全屏 Bitmap 二次拷贝与热路径对象分配。
/// </summary>
public sealed class ScreenCaptureCanvas : Control
{
    private const double MagnifierWidth = 140;
    private const double MagnifierPreviewHeight = 96;
    private const double MagnifierInfoHeight = 52;
    private const double MagnifierTotalHeight = MagnifierPreviewHeight + MagnifierInfoHeight;
    private const double MagnifierZoom = 4.0;

    private static readonly IBrush MaskBrush = new SolidColorBrush(Color.FromArgb(118, 10, 12, 18));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.FromRgb(74, 144, 226));
    private static readonly IPen SelectionOuterPen = new Pen(new SolidColorBrush(Color.FromArgb(165, 10, 12, 18)), 3.0);
    private static readonly IPen SelectionInnerPen = new Pen(AccentBrush, 1.5);
    private static readonly IPen HandleBorderPen = new Pen(AccentBrush, 1.4);
    private static readonly IBrush BadgeBackgroundBrush = new SolidColorBrush(Color.FromArgb(218, 22, 24, 30));
    private static readonly IPen BadgeBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1.0);
    private static readonly IBrush MagnifierBackdropBrush = new SolidColorBrush(Color.FromRgb(26, 28, 34));
    private static readonly IPen CrosshairShadowPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 2.5);
    private static readonly IPen CrosshairLinePen = new Pen(new SolidColorBrush(Color.FromArgb(220, 92, 168, 255)), 1.0);
    private static readonly IPen CenterPixelPen = new Pen(Brushes.White, 1.0);
    private static readonly IBrush MutedTextBrush = new SolidColorBrush(Color.FromRgb(176, 182, 194));
    private static readonly Typeface UiTypeface = new("Microsoft YaHei UI", FontStyle.Normal, FontWeight.Normal);
    private static readonly Typeface UiMediumTypeface = new("Microsoft YaHei UI", FontStyle.Normal, FontWeight.SemiBold);
    private static readonly SKSamplingOptions BackgroundSampling = new(SKFilterMode.Linear, SKMipmapMode.None);
    private static readonly SKSamplingOptions MagnifierSampling = new(SKFilterMode.Nearest, SKMipmapMode.None);

    // 静态持有跨非托管回调委托，防止 Skia 回调触发前委托实例被 GC 回收。
    private static readonly SKImageRasterReleaseDelegate ReleaseFrameCallback =
        static (_, ctx) => (ctx as CapturedDisplayFrame)?.Release();

    private readonly SolidColorBrush _swatchBrush = new(Colors.Black);
    private NativeSkiaImageLease? _imageLease;
    private CapturedDisplayFrame? _frame;
    private CaptureRectD? _selection;
    private CapturePointD? _pointer;
    private bool _showMagnifier;
    private bool _showTopHint;

    internal void SetScene(
        CapturedDisplayFrame? frame,
        CaptureRectD? selection,
        CapturePointD? pointer,
        bool showMagnifier,
        bool showTopHint)
    {
        if (!ReferenceEquals(_frame, frame))
        {
            _imageLease?.Dispose();
            _imageLease = null;
            _frame = frame;
            if (frame is not null)
                _imageLease = NativeSkiaImageLease.TryCreate(frame);
        }

        _selection = selection;
        _pointer = pointer;
        _showMagnifier = showMagnifier;
        _showTopHint = showTopHint;
        InvalidateVisual();
    }

    internal void ReleaseScene()
    {
        _imageLease?.Dispose();
        _imageLease = null;
        _frame = null;
        _selection = null;
        _pointer = null;
        _showMagnifier = false;
        _showTopHint = false;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        var fullRect = new Rect(0, 0, width, height);
        if (_imageLease is { } lease && _frame is not null && lease.TryAddRef())
        {
            var srcRect = new SKRect(0, 0, _frame.PixelWidth, _frame.PixelHeight);
            var dstRect = new SKRect(0, 0, (float)width, (float)height);
            context.Custom(new NativeFrameDrawOperation(lease, fullRect, srcRect, dstRect, BackgroundSampling));
        }
        else
        {
            context.FillRectangle(Brushes.Black, fullRect);
        }

        if (_selection is { IsEmpty: false } selection)
        {
            DrawSelectionMaskAndFrame(context, selection, width, height);
        }
        else
        {
            context.FillRectangle(MaskBrush, fullRect);
            if (_showTopHint)
                DrawTopHint(context, width);
        }

        if (_showMagnifier && _imageLease is not null && _frame is not null && _pointer is { } pointer)
            DrawMagnifier(context, _imageLease, _frame, pointer, _selection, width, height);
    }

    private void DrawSelectionMaskAndFrame(
        DrawingContext context,
        CaptureRectD selection,
        double canvasWidth,
        double canvasHeight)
    {
        var box = new Rect(selection.X, selection.Y, selection.Width, selection.Height);

        if (box.Top > 0)
            context.FillRectangle(MaskBrush, new Rect(0, 0, canvasWidth, box.Top));
        if (box.Bottom < canvasHeight)
            context.FillRectangle(MaskBrush, new Rect(0, box.Bottom, canvasWidth, canvasHeight - box.Bottom));
        if (box.Left > 0)
            context.FillRectangle(MaskBrush, new Rect(0, box.Top, box.Left, box.Height));
        if (box.Right < canvasWidth)
            context.FillRectangle(MaskBrush, new Rect(box.Right, box.Top, canvasWidth - box.Right, box.Height));

        context.DrawRectangle(null, SelectionOuterPen, box);
        context.DrawRectangle(null, SelectionInnerPen, box);

        const double handleHalf = 3.5;
        foreach (var handle in ScreenCaptureGeometry.Handles)
        {
            var pt = ScreenCaptureGeometry.GetHandlePoint(selection, handle);
            var handleRect = new Rect(pt.X - handleHalf, pt.Y - handleHalf, handleHalf * 2, handleHalf * 2);
            context.DrawRectangle(Brushes.White, HandleBorderPen, handleRect, 1.5, 1.5);
        }

        if (_frame is not null)
        {
            var region = ScreenCaptureGeometry.ToPhysicalRegion(
                selection, canvasWidth, canvasHeight, _frame.PixelWidth, _frame.PixelHeight);
            DrawSizeBadge(context, selection, region, canvasWidth, canvasHeight);
        }
    }

    private static void DrawSizeBadge(
        DrawingContext context,
        CaptureRectD selection,
        ImageRegion region,
        double canvasWidth,
        double canvasHeight)
    {
        var text = CreateText($"{region.Width} × {region.Height}", 11.5, Brushes.White, UiMediumTypeface);
        var badgeWidth = Math.Ceiling(text.Width) + 16;
        var badgeHeight = Math.Ceiling(text.Height) + 8;
        var pos = ScreenCaptureGeometry.ComputeSizeBadgePosition(
            selection, badgeWidth, badgeHeight, canvasWidth, canvasHeight);

        var rect = new Rect(pos.X, pos.Y, badgeWidth, badgeHeight);
        context.DrawRectangle(BadgeBackgroundBrush, BadgeBorderPen, rect, 4, 4);
        context.DrawText(text, new Point(rect.X + 8, rect.Y + 4));
    }

    private static void DrawTopHint(DrawingContext context, double canvasWidth)
    {
        var text = CreateText("拖动鼠标框选区域以搜图  ·  右键或 Esc 取消", 12.5, Brushes.White, UiMediumTypeface);
        var pillWidth = Math.Ceiling(text.Width) + 28;
        var pillHeight = Math.Ceiling(text.Height) + 14;
        var rect = new Rect((canvasWidth - pillWidth) / 2, 18, pillWidth, pillHeight);
        context.DrawRectangle(BadgeBackgroundBrush, BadgeBorderPen, rect, 16, 16);
        context.DrawText(text, new Point(rect.X + 14, rect.Y + 7));
    }

    private void DrawMagnifier(
        DrawingContext context,
        NativeSkiaImageLease lease,
        CapturedDisplayFrame frame,
        CapturePointD pointer,
        CaptureRectD? selection,
        double canvasWidth,
        double canvasHeight)
    {
        var pos = ScreenCaptureGeometry.ComputeMagnifierPosition(
            pointer, MagnifierWidth, MagnifierTotalHeight, canvasWidth, canvasHeight);

        var containerRect = new Rect(pos.X, pos.Y, MagnifierWidth, MagnifierTotalHeight);
        var previewRect = new Rect(pos.X + 1, pos.Y + 1, MagnifierWidth - 2, MagnifierPreviewHeight - 1);
        var infoRect = new Rect(pos.X + 1, pos.Y + MagnifierPreviewHeight, MagnifierWidth - 2, MagnifierInfoHeight - 1);

        context.DrawRectangle(BadgeBackgroundBrush, BadgeBorderPen, containerRect, 6, 6);
        context.FillRectangle(MagnifierBackdropBrush, previewRect);

        var pixelX = Math.Clamp((int)Math.Floor(pointer.X * frame.PixelWidth / canvasWidth), 0, frame.PixelWidth - 1);
        var pixelY = Math.Clamp((int)Math.Floor(pointer.Y * frame.PixelHeight / canvasHeight), 0, frame.PixelHeight - 1);

        var sampleCols = previewRect.Width / MagnifierZoom;
        var sampleRows = previewRect.Height / MagnifierZoom;
        var rawLeft = pixelX + 0.5 - sampleCols / 2.0;
        var rawTop = pixelY + 0.5 - sampleRows / 2.0;
        var rawRight = rawLeft + sampleCols;
        var rawBottom = rawTop + sampleRows;

        var clampedLeft = Math.Clamp(rawLeft, 0, frame.PixelWidth);
        var clampedTop = Math.Clamp(rawTop, 0, frame.PixelHeight);
        var clampedRight = Math.Clamp(rawRight, 0, frame.PixelWidth);
        var clampedBottom = Math.Clamp(rawBottom, 0, frame.PixelHeight);

        if (clampedRight > clampedLeft && clampedBottom > clampedTop && lease.TryAddRef())
        {
            var srcRect = new SKRect((float)clampedLeft, (float)clampedTop, (float)clampedRight, (float)clampedBottom);
            var dstRect = new SKRect(
                (float)(previewRect.X + (clampedLeft - rawLeft) * MagnifierZoom),
                (float)(previewRect.Y + (clampedTop - rawTop) * MagnifierZoom),
                (float)(previewRect.X + (clampedRight - rawLeft) * MagnifierZoom),
                (float)(previewRect.Y + (clampedBottom - rawTop) * MagnifierZoom));

            using (context.PushClip(previewRect))
            {
                context.Custom(new NativeFrameDrawOperation(lease, previewRect, srcRect, dstRect, MagnifierSampling));
            }
        }

        var cx = previewRect.Center.X;
        var cy = previewRect.Center.Y;
        context.DrawLine(CrosshairShadowPen, new Point(previewRect.Left, cy), new Point(previewRect.Right, cy));
        context.DrawLine(CrosshairShadowPen, new Point(cx, previewRect.Top), new Point(cx, previewRect.Bottom));
        context.DrawLine(CrosshairLinePen, new Point(previewRect.Left, cy), new Point(previewRect.Right, cy));
        context.DrawLine(CrosshairLinePen, new Point(cx, previewRect.Top), new Point(cx, previewRect.Bottom));
        context.DrawRectangle(
            null,
            CenterPixelPen,
            new Rect(cx - MagnifierZoom / 2.0, cy - MagnifierZoom / 2.0, MagnifierZoom, MagnifierZoom));

        context.DrawLine(BadgeBorderPen, new Point(infoRect.Left, infoRect.Top), new Point(infoRect.Right, infoRect.Top));

        string primaryLabel;
        if (selection is { IsEmpty: false } activeSelection)
        {
            var region = ScreenCaptureGeometry.ToPhysicalRegion(
                activeSelection, canvasWidth, canvasHeight, frame.PixelWidth, frame.PixelHeight);
            primaryLabel = $"尺寸 {region.Width} × {region.Height}";
        }
        else
        {
            primaryLabel = $"坐标 ({pixelX}, {pixelY})";
        }

        var line1 = CreateText(primaryLabel, 11, Brushes.White, UiMediumTypeface);
        context.DrawText(line1, new Point(infoRect.X + 8, infoRect.Y + 5));

        frame.TryGetPixelRgb(pixelX, pixelY, out var r, out var g, out var b);
        var swatchColor = Color.FromRgb(r, g, b);
        if (_swatchBrush.Color != swatchColor)
            _swatchBrush.Color = swatchColor;

        var swatchRect = new Rect(infoRect.X + 8, infoRect.Y + 23, 10, 10);
        context.DrawRectangle(_swatchBrush, BadgeBorderPen, swatchRect, 2, 2);
        var hexText = CreateText($"#{r:X2}{g:X2}{b:X2}  ({r},{g},{b})", 10.5, MutedTextBrush, UiTypeface);
        context.DrawText(hexText, new Point(infoRect.X + 23, infoRect.Y + 21));

        var hintText = CreateText("松手微调 · Esc 取消", 9.8, MutedTextBrush, UiTypeface);
        context.DrawText(hintText, new Point(infoRect.X + 8, infoRect.Y + 36));
    }

    private static FormattedText CreateText(string text, double size, IBrush brush, Typeface typeface) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, brush);

    /// <summary>
    /// 零拷贝包装单份原生帧为唯一 SKImage 并以原子引用计数保护跨渲染线程生命周期。
    /// </summary>
    private sealed class NativeSkiaImageLease : IDisposable
    {
        private SKImage? _image;
        private int _refCount;
        private int _ownerDisposed;

        private NativeSkiaImageLease(SKImage image)
        {
            _image = image;
            _refCount = 1;
        }

        public static NativeSkiaImageLease? TryCreate(CapturedDisplayFrame frame)
        {
            if (!frame.TryAddRef())
                return null;

            var ptr = frame.PixelBufferPointer;
            if (ptr == IntPtr.Zero)
            {
                frame.Release();
                return null;
            }

            var info = new SKImageInfo(frame.PixelWidth, frame.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var pixmap = new SKPixmap(info, ptr, frame.Stride);
            var image = SKImage.FromPixels(pixmap, ReleaseFrameCallback, frame);
            if (image is null)
            {
                frame.Release();
                return null;
            }

            return new NativeSkiaImageLease(image);
        }

        public SKImage? Image => Volatile.Read(ref _image);

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0)
                    return false;

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return true;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                Interlocked.Exchange(ref _image, null)?.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ownerDisposed, 1) == 0)
                Release();
        }
    }

    private sealed class NativeFrameDrawOperation(
        NativeSkiaImageLease lease,
        Rect bounds,
        SKRect source,
        SKRect destination,
        SKSamplingOptions sampling) : ICustomDrawOperation
    {
        private NativeSkiaImageLease? _lease = lease;
        private readonly SKRect _source = source;
        private readonly SKRect _destination = destination;
        private readonly SKSamplingOptions _sampling = sampling;

        public Rect Bounds { get; } = bounds;

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

        public void Render(ImmediateDrawingContext context)
        {
            var image = _lease?.Image;
            if (image is null)
                return;

            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null)
                return;

            using var skiaLease = feature.Lease();
            skiaLease.SkCanvas.DrawImage(image, _source, _destination, _sampling);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _lease, null)?.Release();
        }
    }
}
