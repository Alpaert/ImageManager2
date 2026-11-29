using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ImageManager.App.Controls;

public sealed class RegionSearchCanvas : Control
{
    private static readonly IBrush Shade = new SolidColorBrush(Color.FromArgb(120, 17, 16, 25));
    private static readonly IPen Shadow = new Pen(new SolidColorBrush(Color.FromArgb(170, 24, 23, 34)), 3);
    private static readonly IPen Outline = new Pen(Brushes.White, 1);
    private static readonly IPen Guide = new Pen(new SolidColorBrush(Color.FromArgb(102, 255, 255, 255)), 1);
    private Bitmap? _bitmap;
    private Rect _image;
    private Rect? _selection;

    internal void SetScene(Bitmap? bitmap, Rect image, Rect? selection)
    {
        if (ReferenceEquals(_bitmap, bitmap) && _image == image && _selection == selection)
            return;

        _bitmap = bitmap;
        _image = image;
        _selection = selection;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (_bitmap is null || _image.Width <= 0 || _image.Height <= 0)
            return;

        context.DrawImage(_bitmap, _image);
        if (_selection is not { Width: > 0, Height: > 0 } selection)
            return;

        var box = RegionSelectionGeometry.ToViewport(selection, _image);
        context.FillRectangle(Shade, new Rect(_image.Left, _image.Top, _image.Width, Math.Max(0, box.Top - _image.Top)));
        context.FillRectangle(Shade, new Rect(_image.Left, box.Bottom, _image.Width, Math.Max(0, _image.Bottom - box.Bottom)));
        context.FillRectangle(Shade, new Rect(_image.Left, box.Top, Math.Max(0, box.Left - _image.Left), box.Height));
        context.FillRectangle(Shade, new Rect(box.Right, box.Top, Math.Max(0, _image.Right - box.Right), box.Height));
        context.DrawRectangle(null, Shadow, box);
        context.DrawRectangle(null, Outline, box);
        for (var index = 1; index <= 2; index++)
        {
            var x = box.Left + box.Width * index / 3;
            var y = box.Top + box.Height * index / 3;
            context.DrawLine(Guide, new Point(x, box.Top), new Point(x, box.Bottom));
            context.DrawLine(Guide, new Point(box.Left, y), new Point(box.Right, y));
        }

        foreach (var edge in RegionSelectionGeometry.Handles)
        {
            var point = RegionSelectionGeometry.HandlePoint(box, edge);
            context.DrawRectangle(Brushes.White, Shadow, new Rect(point.X - 4, point.Y - 4, 8, 8), 2, 2);
        }
    }
}
