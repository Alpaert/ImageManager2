using Avalonia;
using Avalonia.Controls;

namespace ImageManager.App.Controls;

/// <summary>
/// Responsive equal-column card grid that fills the available width with zero right-edge gap,
/// aligns cards to equal height per row, keeps partial last rows left-aligned at single-column width,
/// and propagates a proportional <see cref="ImageHeightProperty"/> to card preview boxes.
/// </summary>
public sealed class ResponsiveCardGridPanel : Panel
{
    public static readonly StyledProperty<double> MinItemWidthProperty =
        AvaloniaProperty.Register<ResponsiveCardGridPanel, double>(nameof(MinItemWidth), 150d);

    public static readonly StyledProperty<double> ItemSpacingProperty =
        AvaloniaProperty.Register<ResponsiveCardGridPanel, double>(nameof(ItemSpacing), 8d);

    public static readonly StyledProperty<double> ImageAspectRatioProperty =
        AvaloniaProperty.Register<ResponsiveCardGridPanel, double>(nameof(ImageAspectRatio), 1.25d);

    public static readonly StyledProperty<double> ImageHorizontalInsetProperty =
        AvaloniaProperty.Register<ResponsiveCardGridPanel, double>(nameof(ImageHorizontalInset), 14d);

    public static readonly StyledProperty<double> MinImageHeightProperty =
        AvaloniaProperty.Register<ResponsiveCardGridPanel, double>(nameof(MinImageHeight), 80d);

    public static readonly StyledProperty<double> MaxImageHeightProperty =
        AvaloniaProperty.Register<ResponsiveCardGridPanel, double>(nameof(MaxImageHeight), 320d);

    public static readonly AttachedProperty<double> ImageHeightProperty =
        AvaloniaProperty.RegisterAttached<ResponsiveCardGridPanel, Control, double>("ImageHeight", 110d, inherits: true);

    private double _lastMeasuredItemWidth = double.NaN;

    static ResponsiveCardGridPanel()
    {
        AffectsMeasure<ResponsiveCardGridPanel>(
            MinItemWidthProperty,
            ItemSpacingProperty,
            ImageAspectRatioProperty,
            ImageHorizontalInsetProperty,
            MinImageHeightProperty,
            MaxImageHeightProperty);
    }

    public double MinItemWidth
    {
        get => GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    public double ItemSpacing
    {
        get => GetValue(ItemSpacingProperty);
        set => SetValue(ItemSpacingProperty, value);
    }

    public double ImageAspectRatio
    {
        get => GetValue(ImageAspectRatioProperty);
        set => SetValue(ImageAspectRatioProperty, value);
    }

    public double ImageHorizontalInset
    {
        get => GetValue(ImageHorizontalInsetProperty);
        set => SetValue(ImageHorizontalInsetProperty, value);
    }

    public double MinImageHeight
    {
        get => GetValue(MinImageHeightProperty);
        set => SetValue(MinImageHeightProperty, value);
    }

    public double MaxImageHeight
    {
        get => GetValue(MaxImageHeightProperty);
        set => SetValue(MaxImageHeightProperty, value);
    }

    public static double GetImageHeight(Control element) => element.GetValue(ImageHeightProperty);
    public static void SetImageHeight(Control element, double value) => element.SetValue(ImageHeightProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        var (width, columns, spacing, itemWidth, imageHeight) = ComputeMetrics(availableSize.Width);
        UpdateInheritedImageHeight(imageHeight);
        _lastMeasuredItemWidth = itemWidth;

        var visibleChildren = GetVisibleChildren();
        if (visibleChildren.Count == 0)
            return new Size(double.IsFinite(availableSize.Width) ? width : 0, 0);

        double totalHeight = 0;
        double currentRowHeight = 0;
        int col = 0;

        for (int i = 0; i < visibleChildren.Count; i++)
        {
            var child = visibleChildren[i];
            SyncChildImageHeight(child, imageHeight);
            child.Measure(new Size(itemWidth, double.PositiveInfinity));
            currentRowHeight = Math.Max(currentRowHeight, child.DesiredSize.Height);
            col++;

            if (col == columns || i == visibleChildren.Count - 1)
            {
                if (totalHeight > 0)
                    totalHeight += spacing;
                totalHeight += currentRowHeight;
                currentRowHeight = 0;
                col = 0;
            }
        }

        return new Size(width, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (width, columns, spacing, itemWidth, imageHeight) = ComputeMetrics(finalSize.Width);
        var imageHeightChanged = UpdateInheritedImageHeight(imageHeight);

        var visibleChildren = GetVisibleChildren();
        if (visibleChildren.Count == 0)
            return new Size(width, 0);

        // Compute per-row uniform heights so cards in the same row align cleanly.
        var rowCount = (visibleChildren.Count + columns - 1) / columns;
        var rowHeights = new double[rowCount];

        var needsRemeasure = imageHeightChanged
            || double.IsNaN(_lastMeasuredItemWidth)
            || Math.Abs(_lastMeasuredItemWidth - itemWidth) > 0.5;
        if (needsRemeasure)
            _lastMeasuredItemWidth = itemWidth;

        for (int i = 0; i < visibleChildren.Count; i++)
        {
            var child = visibleChildren[i];
            var childImageHeightChanged = SyncChildImageHeight(child, imageHeight);
            if (needsRemeasure || childImageHeightChanged)
                child.Measure(new Size(itemWidth, double.PositiveInfinity));

            int row = i / columns;
            rowHeights[row] = Math.Max(rowHeights[row], child.DesiredSize.Height);
        }

        double y = 0;
        for (int row = 0; row < rowCount; row++)
        {
            double rowHeight = rowHeights[row];
            int start = row * columns;
            int end = Math.Min(visibleChildren.Count, start + columns);
            for (int i = start; i < end; i++)
            {
                int col = i - start;
                double colStart = Math.Floor(col * (itemWidth + spacing));
                double colEnd = col == columns - 1
                    ? width
                    : Math.Floor((col + 1) * (itemWidth + spacing) - spacing);
                double colWidth = Math.Max(1, colEnd - colStart);
                visibleChildren[i].Arrange(new Rect(colStart, y, colWidth, rowHeight));
            }

            y += rowHeight;
            if (row < rowCount - 1)
                y += spacing;
        }

        return new Size(width, Math.Max(y, 0));
    }

    private (double Width, int Columns, double Spacing, double ItemWidth, double ImageHeight) ComputeMetrics(double availableWidth)
    {
        double spacing = Math.Max(0, ItemSpacing);
        double minWidth = Math.Max(1, MinItemWidth);
        double width = double.IsFinite(availableWidth) && availableWidth > 0
            ? availableWidth
            : (Bounds.Width > 0 ? Bounds.Width : minWidth);

        int columns = Math.Max(1, (int)Math.Floor((width + spacing) / (minWidth + spacing)));
        double itemWidth = Math.Max(1, (width - spacing * (columns - 1)) / columns);

        double inset = Math.Max(0, ImageHorizontalInset);
        double ratio = ImageAspectRatio > 0 && double.IsFinite(ImageAspectRatio) ? ImageAspectRatio : 1.25d;
        double rawImageHeight = Math.Max(20, itemWidth - inset) / ratio;
        double minH = Math.Max(20, MinImageHeight);
        double maxH = Math.Max(minH, MaxImageHeight);
        double imageHeight = Math.Clamp(Math.Round(rawImageHeight), minH, maxH);

        return (width, columns, spacing, itemWidth, imageHeight);
    }

    private bool UpdateInheritedImageHeight(double imageHeight)
    {
        if (Math.Abs(GetImageHeight(this) - imageHeight) <= 0.1)
            return false;

        SetImageHeight(this, imageHeight);
        return true;
    }

    private static bool SyncChildImageHeight(Control child, double imageHeight)
    {
        // ItemsControl item containers (ContentPresenter) have ItemsControl as their logical parent,
        // so inherited attached properties set only on the ItemsPanel do not flow into DataTemplates.
        // Mirroring the value onto each direct child container ensures DataTemplate descendants inherit it.
        if (Math.Abs(GetImageHeight(child) - imageHeight) <= 0.1)
            return false;

        SetImageHeight(child, imageHeight);
        return true;
    }

    private List<Control> GetVisibleChildren()
    {
        var list = new List<Control>(Children.Count);
        foreach (var child in Children)
        {
            if (child.IsVisible)
                list.Add(child);
        }

        return list;
    }
}
