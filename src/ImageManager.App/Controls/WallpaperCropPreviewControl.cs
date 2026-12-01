using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using ImageManager.Common.Constants;
using ImageManager.Core.Models;

namespace ImageManager.App.Controls;

/// <summary>
/// 网易云风格动态壁纸交互裁切预览控件：
/// 1) 内部安全框严格对应 16:9 主窗口视口，与 SkiaWallpaperSkinService 烘焙坐标 1:1 映射；
/// 2) 支持左键拖拽构图、滚轮平滑缩放（1.0x~2.6x）以及本地图片文件直接拖入；
/// 3) 自动根据当前缩放和图片宽高比限制拖拽范围，杜绝黑边露底。
/// </summary>
public sealed class WallpaperCropPreviewControl : Border
{
    public static readonly StyledProperty<Bitmap?> PreviewImageProperty =
        AvaloniaProperty.Register<WallpaperCropPreviewControl, Bitmap?>(nameof(PreviewImage));

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<WallpaperCropPreviewControl, double>(
            nameof(Zoom), 1.0, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> OffsetXPercentProperty =
        AvaloniaProperty.Register<WallpaperCropPreviewControl, double>(
            nameof(OffsetXPercent), 0.0, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> OffsetYPercentProperty =
        AvaloniaProperty.Register<WallpaperCropPreviewControl, double>(
            nameof(OffsetYPercent), 0.0, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> BlurRadiusProperty =
        AvaloniaProperty.Register<WallpaperCropPreviewControl, double>(nameof(BlurRadius), 0.0);

    public Bitmap? PreviewImage
    {
        get => GetValue(PreviewImageProperty);
        set => SetValue(PreviewImageProperty, value);
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public double OffsetXPercent
    {
        get => GetValue(OffsetXPercentProperty);
        set => SetValue(OffsetXPercentProperty, value);
    }

    public double OffsetYPercent
    {
        get => GetValue(OffsetYPercentProperty);
        set => SetValue(OffsetYPercentProperty, value);
    }

    public double BlurRadius
    {
        get => GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    public event EventHandler<string>? ImageFileDropped;

    private readonly Canvas _imageCanvas;
    private readonly Image _image;
    private readonly SafeFrameOverlay _safeFrameOverlay;
    private readonly StackPanel _emptyPlaceholder;
    private readonly Border _hintPill;
    private readonly Border _dropOverlay;

    private bool _isDragging;
    private Point _dragStartPoint;
    private double _dragStartOffsetX;
    private double _dragStartOffsetY;
    private Rect _safeRect;

    static WallpaperCropPreviewControl()
    {
        PreviewImageProperty.Changed.AddClassHandler<WallpaperCropPreviewControl>((c, _) => c.OnVisualInputChanged(reclampOffsets: true));
        ZoomProperty.Changed.AddClassHandler<WallpaperCropPreviewControl>((c, _) => c.OnVisualInputChanged(reclampOffsets: true));
        OffsetXPercentProperty.Changed.AddClassHandler<WallpaperCropPreviewControl>((c, _) => c.OnVisualInputChanged(reclampOffsets: false));
        OffsetYPercentProperty.Changed.AddClassHandler<WallpaperCropPreviewControl>((c, _) => c.OnVisualInputChanged(reclampOffsets: false));
        BlurRadiusProperty.Changed.AddClassHandler<WallpaperCropPreviewControl>((c, _) => c.UpdateBlurEffect());
    }

    public WallpaperCropPreviewControl()
    {
        CornerRadius = new CornerRadius(8);
        ClipToBounds = true;
        BorderThickness = new Thickness(1);
        Background = new SolidColorBrush(Color.Parse("#181920"));
        DragDrop.SetAllowDrop(this, true);

        _image = new Image
        {
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.HighQuality);

        _imageCanvas = new Canvas
        {
            ClipToBounds = true,
            IsHitTestVisible = false
        };
        _imageCanvas.Children.Add(_image);

        _safeFrameOverlay = new SafeFrameOverlay
        {
            IsHitTestVisible = false,
            IsVisible = false
        };

        _emptyPlaceholder = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 6,
            IsHitTestVisible = false,
            Children =
            {
                new TextBlock
                {
                    Text = "\uEB9F",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 26,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Opacity = 0.55
                },
                new TextBlock
                {
                    Text = "点击“浏览…”或将图片直接拖入此处",
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Opacity = 0.72
                },
                new TextBlock
                {
                    Text = "导入后可自动提取主题色，并自由拖拽调整主窗口构图",
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Opacity = 0.5
                }
            }
        };

        _hintPill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(10, 3),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.Parse("#8C12131A")),
            IsHitTestVisible = false,
            IsVisible = false,
            Child = new TextBlock
            {
                Text = "拖拽移动构图 · 滚轮缩放 · 支持直接拖入新图片",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.Parse("#E6F4F4FA"))
            }
        };

        _dropOverlay = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#661E1F2A")),
            BorderBrush = new SolidColorBrush(Color.Parse("#CCFFFFFF")),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(7),
            IsVisible = false,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "松开鼠标以设为动态壁纸",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var root = new Grid();
        root.Children.Add(_imageCanvas);
        root.Children.Add(_safeFrameOverlay);
        root.Children.Add(_emptyPlaceholder);
        root.Children.Add(_hintPill);
        root.Children.Add(_dropOverlay);
        Child = root;

        SizeChanged += (_, _) => UpdateImageLayout(reclampOffsets: false);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (PreviewImage is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _isDragging = true;
        _dragStartPoint = e.GetPosition(this);
        _dragStartOffsetX = OffsetXPercent;
        _dragStartOffsetY = OffsetYPercent;
        e.Pointer.Capture(this);
        Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isDragging || PreviewImage is null || _safeRect.Width <= 1 || _safeRect.Height <= 1)
            return;

        var pos = e.GetPosition(this);
        var dx = pos.X - _dragStartPoint.X;
        var dy = pos.Y - _dragStartPoint.Y;

        var rawX = _dragStartOffsetX + dx / _safeRect.Width * 100.0;
        var rawY = _dragStartOffsetY + dy / _safeRect.Height * 100.0;
        var (maxX, maxY) = ComputeMaxOffsetPercent(PreviewImage, _safeRect, Zoom);

        SetCurrentValue(OffsetXPercentProperty, Math.Round(Math.Clamp(rawX, -maxX, maxX), 2));
        SetCurrentValue(OffsetYPercentProperty, Math.Round(Math.Clamp(rawY, -maxY, maxY), 2));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isDragging)
        {
            _isDragging = false;
            e.Pointer.Capture(null);
            Cursor = PreviewImage is not null ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isDragging = false;
        Cursor = PreviewImage is not null ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (PreviewImage is null || Math.Abs(e.Delta.Y) < 1e-4)
            return;

        var step = e.Delta.Y > 0 ? 0.08 : -0.08;
        var nextZoom = Math.Round(Math.Clamp(Zoom + step, 1.0, 2.6), 2);
        SetCurrentValue(ZoomProperty, nextZoom);
        e.Handled = true;
    }

    private void OnVisualInputChanged(bool reclampOffsets)
    {
        var hasImage = PreviewImage is not null;
        _image.Source = PreviewImage;
        _image.IsVisible = hasImage;
        _safeFrameOverlay.IsVisible = hasImage;
        _emptyPlaceholder.IsVisible = !hasImage;
        _hintPill.IsVisible = hasImage;
        Cursor = hasImage
            ? (_isDragging ? new Cursor(StandardCursorType.SizeAll) : new Cursor(StandardCursorType.Hand))
            : Cursor.Default;

        UpdateBlurEffect();
        UpdateImageLayout(reclampOffsets);
    }

    private void UpdateBlurEffect()
    {
        var r = Math.Clamp(BlurRadius, 0.0, 24.0);
        if (PreviewImage is not null && r > 0.1)
        {
            var previewRadius = WallpaperBlurMath.ComputePreviewBoxBlurEffectRadius(r, _safeRect.Width);
            if (_image.Effect is not BlurEffect existing || Math.Abs(existing.Radius - previewRadius) > 0.08)
                _image.Effect = new BlurEffect { Radius = previewRadius };
        }
        else if (_image.Effect is not null)
        {
            _image.Effect = null;
        }
    }

    private void UpdateImageLayout(bool reclampOffsets)
    {
        var boxW = Bounds.Width;
        var boxH = Bounds.Height;
        if (boxW <= 4 || boxH <= 4)
            return;

        _safeRect = ComputeSafeRect(boxW, boxH);
        _safeFrameOverlay.UpdateSafeRect(_safeRect);
        UpdateBlurEffect();

        var bmp = PreviewImage;
        if (bmp is null || bmp.PixelSize.Width <= 0 || bmp.PixelSize.Height <= 0)
            return;

        var zoom = Math.Clamp(Zoom, 1.0, 2.6);
        var (maxX, maxY) = ComputeMaxOffsetPercent(bmp, _safeRect, zoom);

        var offsetX = OffsetXPercent;
        var offsetY = OffsetYPercent;
        if (reclampOffsets)
        {
            var clampedX = Math.Round(Math.Clamp(offsetX, -maxX, maxX), 2);
            var clampedY = Math.Round(Math.Clamp(offsetY, -maxY, maxY), 2);
            if (Math.Abs(clampedX - offsetX) > 0.01)
                SetCurrentValue(OffsetXPercentProperty, clampedX);
            if (Math.Abs(clampedY - offsetY) > 0.01)
                SetCurrentValue(OffsetYPercentProperty, clampedY);
            offsetX = clampedX;
            offsetY = clampedY;
        }
        else
        {
            offsetX = Math.Clamp(offsetX, -maxX, maxX);
            offsetY = Math.Clamp(offsetY, -maxY, maxY);
        }

        var (drawW, drawH) = ComputeDrawSize(bmp, _safeRect, zoom);
        var tx = offsetX / 100.0 * _safeRect.Width;
        var ty = offsetY / 100.0 * _safeRect.Height;
        var left = _safeRect.X + (_safeRect.Width - drawW) * 0.5 + tx;
        var top = _safeRect.Y + (_safeRect.Height - drawH) * 0.5 + ty;

        _image.Width = drawW;
        _image.Height = drawH;
        Canvas.SetLeft(_image, left);
        Canvas.SetTop(_image, top);
    }

    private static Rect ComputeSafeRect(double boxW, double boxH)
    {
        const double targetRatio = 16.0 / 9.0;
        const double insetX = 20.0;
        const double insetY = 14.0;
        var availW = Math.Max(40, boxW - insetX * 2);
        var availH = Math.Max(40, boxH - insetY * 2);

        double safeW, safeH;
        if (availW / availH > targetRatio)
        {
            safeH = availH;
            safeW = availH * targetRatio;
        }
        else
        {
            safeW = availW;
            safeH = availW / targetRatio;
        }

        return new Rect((boxW - safeW) * 0.5, (boxH - safeH) * 0.5, safeW, safeH);
    }

    private static (double DrawW, double DrawH) ComputeDrawSize(Bitmap bmp, Rect safeRect, double zoom)
    {
        var srcRatio = (double)bmp.PixelSize.Width / bmp.PixelSize.Height;
        var dstRatio = safeRect.Width / Math.Max(1.0, safeRect.Height);
        double baseW, baseH;
        if (srcRatio > dstRatio)
        {
            baseH = safeRect.Height;
            baseW = safeRect.Height * srcRatio;
        }
        else
        {
            baseW = safeRect.Width;
            baseH = safeRect.Width / srcRatio;
        }

        return (baseW * zoom, baseH * zoom);
    }

    private static (double MaxXPercent, double MaxYPercent) ComputeMaxOffsetPercent(Bitmap bmp, Rect safeRect, double zoom)
    {
        if (safeRect.Width <= 1 || safeRect.Height <= 1)
            return (60.0, 60.0);

        var (drawW, drawH) = ComputeDrawSize(bmp, safeRect, Math.Clamp(zoom, 1.0, 2.6));
        var maxX = Math.Min(60.0, Math.Max(0.0, (drawW - safeRect.Width) * 0.5 / safeRect.Width * 100.0));
        var maxY = Math.Min(60.0, Math.Max(0.0, (drawH - safeRect.Height) * 0.5 / safeRect.Height * 100.0));
        return (maxX, maxY);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var canDrop = e.DataTransfer.Formats.Contains(DataFormat.File);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        _dropOverlay.IsVisible = canDrop;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        _dropOverlay.IsVisible = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        _dropOverlay.IsVisible = false;

        var imagePath = e.DataTransfer.TryGetFiles()?
            .OfType<IStorageFile>()
            .Select(f => f.TryGetLocalPath())
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && FileTypeConstants.IsImageFile(path));

        if (!string.IsNullOrWhiteSpace(imagePath))
            ImageFileDropped?.Invoke(this, imagePath);
    }

    private sealed class SafeFrameOverlay : Control
    {
        private static readonly IBrush VignetteBrush = new ImmutableSolidColorBrush(Color.Parse("#6E0C0D12"));
        private static readonly IPen FramePen = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#CCFFFFFF")), 1.2);
        private Rect _safeRect;

        public void UpdateSafeRect(Rect safeRect)
        {
            _safeRect = safeRect;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var w = Bounds.Width;
            var h = Bounds.Height;
            if (w <= 0 || h <= 0 || _safeRect.Width <= 0 || _safeRect.Height <= 0)
                return;

            // 四周裁切区轻暗角遮罩，清晰呈现主窗安全框构图边界
            if (_safeRect.Y > 0)
                context.FillRectangle(VignetteBrush, new Rect(0, 0, w, _safeRect.Y));
            if (_safeRect.Bottom < h)
                context.FillRectangle(VignetteBrush, new Rect(0, _safeRect.Bottom, w, h - _safeRect.Bottom));
            if (_safeRect.X > 0)
                context.FillRectangle(VignetteBrush, new Rect(0, _safeRect.Y, _safeRect.X, _safeRect.Height));
            if (_safeRect.Right < w)
                context.FillRectangle(VignetteBrush, new Rect(_safeRect.Right, _safeRect.Y, w - _safeRect.Right, _safeRect.Height));

            context.DrawRectangle(FramePen, _safeRect);
        }
    }
}
