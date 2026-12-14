using ImageManager.App.Models;

namespace ImageManager.App.Services;

/// <summary>
/// Layout modes understood by the logical, UI-independent display geometry index.
/// </summary>
public enum ImageDisplayLayoutMode
{
    None,
    Vertical,
    Horizontal
}

/// <summary>
/// Lightweight source dimensions. These values deliberately do not own an image,
/// a thumbnail, or an Avalonia control.
/// </summary>
public readonly record struct ImageDisplayItemSize(double Width, double Height);

/// <summary>
/// A UI-independent item rectangle in logical display coordinates.
/// </summary>
public readonly record struct ImageDisplayItemRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IsValid => double.IsFinite(X) && double.IsFinite(Y)
        && double.IsFinite(Width) && double.IsFinite(Height) && Width > 0 && Height > 0;
}

/// <summary>
/// Inputs for computing a complete logical result extent. Card chrome matches the
/// thumbnail template: a 5px outer margin on each side (10px per axis), plus 1px
/// border + 3px inner padding on each side (8px per axis) when <see cref="KeepPadding"/> is enabled.
/// </summary>
public readonly record struct ImageDisplayGeometryOptions(
    ImageDisplayLayoutMode Mode,
    double ContainerWidth,
    double ThumbnailBaseWidth,
    double GridAspectRatio,
    bool KeepPadding = false)
{
    public const double ItemGap = 10;
    public const double BorderAndPaddingChrome = 8;
    public const double MinInnerImageHeight = 80;
    public const double DefaultContainerWidth = 1000;
    public const double DefaultThumbnailBaseWidth = 160;
    public const double DefaultAspectRatio = 1;

    public static double GetCardChrome(bool keepPadding)
        => ItemGap + (keepPadding ? BorderAndPaddingChrome : 0);

    public static ImageDisplayGeometryOptions Default => new(
        ImageDisplayLayoutMode.None,
        DefaultContainerWidth,
        DefaultThumbnailBaseWidth,
        DefaultAspectRatio);
}

/// <summary>
/// Immutable geometry for the complete logical result set. It exists so continuous
/// display can virtualize controls while still reporting the full scroll extent.
/// Item rectangles use struct storage only. Viewport lookup is O(log N) via a
/// top-sorted lookup table, prefix maximum bottoms, and an index range tree. It
/// returns a continuous candidate range, which may conservatively include a few
/// non-intersecting masonry items.
/// </summary>
public sealed class ImageDisplayGeometryIndex
{
    private const double FallbackImageAspectRatio = 4d / 3d;
    private const double MinAspectRatio = 0.05;
    private const double MaxAspectRatio = 20;
    private const double MaxContainerWidth = 10_000_000;
    private const double MaxBaseWidth = 100_000;

    private readonly ImageDisplayItemRect[] _rectangles;
    private readonly double[] _itemTops;
    private readonly double[] _prefixMaxBottoms;
    private readonly int[] _lookupIndexes;
    private readonly int[] _rangeMinimumIndexes;
    private readonly int[] _rangeMaximumIndexes;
    private readonly double[]? _rangeMaximumBottoms;
    private readonly int _rangeTreeLeafCount;

    private ImageDisplayGeometryIndex(
        ImageDisplayGeometryOptions options,
        ImageDisplayItemRect[] rectangles,
        double extentWidth,
        double extentHeight,
        bool exactViewport = false)
    {
        Options = options;
        _rectangles = rectangles;
        ExtentWidth = extentWidth;
        ExtentHeight = extentHeight;
        _itemTops = new double[rectangles.Length];
        _prefixMaxBottoms = new double[rectangles.Length];
        _lookupIndexes = Enumerable.Range(0, rectangles.Length).ToArray();
        Array.Sort(_lookupIndexes, (left, right) => rectangles[left].Y.CompareTo(rectangles[right].Y));

        double maxBottom = 0;
        for (var position = 0; position < _lookupIndexes.Length; position++)
        {
            var index = _lookupIndexes[position];
            var rect = rectangles[index];
            _itemTops[position] = rect.Y;
            maxBottom = Math.Max(maxBottom, rect.Bottom);
            _prefixMaxBottoms[position] = maxBottom;
        }

        _rangeTreeLeafCount = 1;
        while (_rangeTreeLeafCount < rectangles.Length)
            _rangeTreeLeafCount <<= 1;
        _rangeMinimumIndexes = new int[_rangeTreeLeafCount * 2];
        _rangeMaximumIndexes = new int[_rangeTreeLeafCount * 2];
        if (exactViewport)
            _rangeMaximumBottoms = new double[_rangeTreeLeafCount * 2];
        Array.Fill(_rangeMinimumIndexes, int.MaxValue);
        Array.Fill(_rangeMaximumIndexes, int.MinValue);
        for (var position = 0; position < _lookupIndexes.Length; position++)
        {
            var leaf = _rangeTreeLeafCount + position;
            _rangeMinimumIndexes[leaf] = _lookupIndexes[position];
            _rangeMaximumIndexes[leaf] = _lookupIndexes[position];
            if (_rangeMaximumBottoms is not null)
                _rangeMaximumBottoms[leaf] = rectangles[_lookupIndexes[position]].Bottom;
        }
        for (var node = _rangeTreeLeafCount - 1; node > 0; node--)
        {
            _rangeMinimumIndexes[node] = Math.Min(_rangeMinimumIndexes[node * 2], _rangeMinimumIndexes[node * 2 + 1]);
            _rangeMaximumIndexes[node] = Math.Max(_rangeMaximumIndexes[node * 2], _rangeMaximumIndexes[node * 2 + 1]);
            if (_rangeMaximumBottoms is not null)
                _rangeMaximumBottoms[node] = Math.Max(_rangeMaximumBottoms[node * 2], _rangeMaximumBottoms[node * 2 + 1]);
        }
    }

    public ImageDisplayGeometryOptions Options { get; }
    public int Count => _rectangles.Length;
    public double ExtentWidth { get; }
    public double ExtentHeight { get; }

    public static ImageDisplayGeometryIndex Build(
        IReadOnlyList<ImageDisplayItemSize> items,
        ImageDisplayGeometryOptions options)
    {
        ArgumentNullException.ThrowIfNull(items);

        var normalized = Normalize(options);
        if (items.Count == 0)
            return new ImageDisplayGeometryIndex(normalized, Array.Empty<ImageDisplayItemRect>(), normalized.ContainerWidth, 0);

        ImageDisplayItemRect[] rectangles;
        double height;
        switch (normalized.Mode)
        {
            case ImageDisplayLayoutMode.Vertical:
                rectangles = BuildVertical(items, normalized, out height);
                break;
            case ImageDisplayLayoutMode.Horizontal:
                rectangles = BuildHorizontal(items, normalized, out height);
                break;
            default:
                rectangles = BuildGrid(items.Count, normalized, out height);
                break;
        }
        // A narrow viewport can be smaller than a stable grid cell. The logical
        // extent must still cover every item rectangle rather than reporting a
        // width that clips its right edge.
        var extentWidth = normalized.ContainerWidth;
        foreach (var rectangle in rectangles)
            extentWidth = Math.Max(extentWidth, rectangle.Right);
        return new ImageDisplayGeometryIndex(normalized, rectangles, extentWidth, height);
    }

    public bool TryGetItemRect(int index, out ImageDisplayItemRect rect)
    {
        if ((uint)index < (uint)_rectangles.Length)
        {
            rect = _rectangles[index];
            return true;
        }

        rect = default;
        return false;
    }

    /// <summary>Computes card slots using the paged thumbnail template's layout rules.</summary>
    public static ImageDisplayGeometryIndex BuildPaged(
        IReadOnlyList<ImageDisplayItemSize> items,
        ImageDisplayGeometryOptions options,
        double gridThumbnailHeight,
        bool keepPadding,
        double? measuredGridCellHeight = null)
    {
        options = Normalize(options with { KeepPadding = keepPadding });
        var width = options.ContainerWidth;
        var baseWidth = options.ThumbnailBaseWidth;
        var chrome = ImageDisplayGeometryOptions.GetCardChrome(keepPadding);
        var rectangles = new ImageDisplayItemRect[items.Count];
        var height = 0d;

        if (options.Mode == ImageDisplayLayoutMode.Vertical && items.Count > 0)
        {
            var columns = Math.Max(1, (int)(width / baseWidth));
            var columnWidth = Math.Max(1, width / columns);
            var innerWidth = Math.Max(1, columnWidth - chrome);
            var bottoms = new double[columns];
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                var aspect = HasDimensions(item) ? item.Width / item.Height : 1;
                var innerHeight = Math.Max(ImageDisplayGeometryOptions.MinInnerImageHeight, innerWidth / aspect);
                var cardHeight = innerHeight + chrome;
                var column = 0;
                for (var candidate = 1; candidate < columns; candidate++)
                {
                    if (bottoms[candidate] < bottoms[column])
                        column = candidate;
                }
                var x = column * columnWidth;
                var slotWidth = column == columns - 1 ? Math.Max(1, width - x) : columnWidth;
                rectangles[index] = new ImageDisplayItemRect(x, bottoms[column], slotWidth, cardHeight);
                bottoms[column] += cardHeight;
            }
            height = bottoms.Max();
        }
        else if (options.Mode == ImageDisplayLayoutMode.Horizontal && items.Count > 0)
        {
            height = ComputeHorizontalRows(
                items,
                rectangles,
                width,
                baseWidth,
                chrome,
                static item => HasDimensions(item) ? item.Width / item.Height : 0.75);
        }
        else if (options.Mode == ImageDisplayLayoutMode.None)
        {
            var (columns, cellWidth, imageWidth) = ComputeGridColumnMetrics(width, baseWidth, keepPadding);
            var scaledImageHeight = ComputeScaledGridImageHeight(
                imageWidth, baseWidth, gridThumbnailHeight, options.GridAspectRatio);
            var cellHeight = measuredGridCellHeight is > 0 and < double.PositiveInfinity
                ? measuredGridCellHeight.Value
                : Math.Max(ImageDisplayGeometryOptions.MinInnerImageHeight, scaledImageHeight) + chrome;
            for (var index = 0; index < items.Count; index++)
            {
                var column = index % columns;
                var x = column * cellWidth;
                var slotWidth = column == columns - 1 ? Math.Max(1, width - x) : cellWidth;
                rectangles[index] = new ImageDisplayItemRect(x, index / columns * cellHeight, slotWidth, cellHeight);
            }
            height = Math.Ceiling((double)items.Count / columns) * cellHeight;
        }

        return new ImageDisplayGeometryIndex(options, rectangles, width, height, exactViewport: true);
    }

    private static bool HasDimensions(ImageDisplayItemSize item) => IsUsable(item.Width) && IsUsable(item.Height);

    public int[] QueryPagedViewport(double viewportY, double viewportHeight)
    {
        if (_rangeMaximumBottoms is null || viewportHeight <= 0 || !double.IsFinite(viewportY))
            return [];

        var end = LowerBound(_itemTops, viewportY + viewportHeight);
        var indexes = new List<int>();
        CollectIntersectingIndexes(1, 0, _rangeTreeLeafCount, end, viewportY, indexes);
        indexes.Sort();
        return indexes.ToArray();
    }

    private void CollectIntersectingIndexes(int node, int start, int end, int limit, double y, List<int> indexes)
    {
        if (start >= limit || _rangeMaximumBottoms![node] <= y)
            return;
        if (end - start == 1)
        {
            indexes.Add(_lookupIndexes[start]);
            return;
        }

        var middle = (start + end) / 2;
        CollectIntersectingIndexes(node * 2, start, middle, limit, y, indexes);
        CollectIntersectingIndexes(node * 2 + 1, middle, end, limit, y, indexes);
    }

    /// <summary>
    /// Returns a bounded continuous candidate range for a Y viewport. This is an
    /// O(log N) lookup; Vertical mode can include intervening items in other columns.
    /// </summary>
    public ImageDisplayRange QueryViewport(double viewportY, double viewportHeight)
    {
        if (_rectangles.Length == 0 || !double.IsFinite(viewportY) || double.IsNaN(viewportHeight) || viewportHeight <= 0)
            return default;

        var viewportBottom = double.IsPositiveInfinity(viewportHeight)
            ? double.PositiveInfinity
            : viewportY + viewportHeight;
        if (double.IsNaN(viewportBottom) || viewportBottom <= viewportY)
            return default;

        // First prefix whose maximum bottom is strictly beyond the viewport top.
        var start = UpperBound(_prefixMaxBottoms, viewportY);
        // First item whose top is at or after the viewport bottom cannot intersect.
        var end = LowerBound(_itemTops, viewportBottom);
        if (end <= start)
            return default;

        var (minimumIndex, maximumIndex) = GetIndexBounds(start, end);
        return minimumIndex > maximumIndex
            ? default
            : new ImageDisplayRange(minimumIndex, maximumIndex - minimumIndex + 1);
    }

    /// <summary>
    /// Returns all item indexes whose layout rectangle intersects the given selection
    /// rectangle in panel coordinates without materializing any UI containers.
    /// </summary>
    public IReadOnlyList<int> QueryIntersectingIndices(double left, double top, double width, double height)
    {
        if (_rectangles.Length == 0 ||
            !double.IsFinite(left) || !double.IsFinite(top) ||
            !double.IsFinite(width) || !double.IsFinite(height) ||
            width < 0 || height < 0 ||
            (width <= 0 && height <= 0))
        {
            return Array.Empty<int>();
        }

        var right = left + width;
        var bottom = top + height;
        var range = QueryViewport(top, Math.Max(height, 1e-6));
        if (range.IsEmpty)
            return Array.Empty<int>();

        var result = new List<int>();
        for (var i = range.StartIndex; i < range.EndExclusive; i++)
        {
            var rect = _rectangles[i];
            if (rect.X < right && left < rect.Right && rect.Y < bottom && top < rect.Bottom)
                result.Add(i);
        }

        return result;
    }

    private static ImageDisplayGeometryOptions Normalize(ImageDisplayGeometryOptions options)
    {
        var width = IsUsable(options.ContainerWidth)
            ? Math.Clamp(options.ContainerWidth, 1, MaxContainerWidth)
            : ImageDisplayGeometryOptions.DefaultContainerWidth;
        var baseWidth = IsUsable(options.ThumbnailBaseWidth)
            ? Math.Clamp(options.ThumbnailBaseWidth, 1, MaxBaseWidth)
            : ImageDisplayGeometryOptions.DefaultThumbnailBaseWidth;
        var gridAspect = IsUsable(options.GridAspectRatio)
            ? Math.Clamp(options.GridAspectRatio, MinAspectRatio, MaxAspectRatio)
            : ImageDisplayGeometryOptions.DefaultAspectRatio;
        return options with { ContainerWidth = width, ThumbnailBaseWidth = baseWidth, GridAspectRatio = gridAspect };
    }

    /// <summary>
    /// Computes responsive equal-column metrics for regular grid (<see cref="ImageDisplayLayoutMode.None"/>)
    /// so full rows span the entire container width without leaving a right-edge blank strip.
    /// </summary>
    public static (int Columns, double CellWidth, double ImageWidth) ComputeGridColumnMetrics(
        double containerWidth,
        double thumbnailBaseWidth,
        bool keepPadding = false)
    {
        var width = IsUsable(containerWidth)
            ? Math.Clamp(containerWidth, 1, MaxContainerWidth)
            : ImageDisplayGeometryOptions.DefaultContainerWidth;
        var baseWidth = IsUsable(thumbnailBaseWidth)
            ? Math.Clamp(thumbnailBaseWidth, 1, MaxBaseWidth)
            : ImageDisplayGeometryOptions.DefaultThumbnailBaseWidth;
        var minCellWidth = baseWidth + ImageDisplayGeometryOptions.ItemGap;
        var columns = Math.Max(1, (int)Math.Floor(width / minCellWidth));
        var cellWidth = Math.Max(1, width / columns);
        var chrome = ImageDisplayGeometryOptions.GetCardChrome(keepPadding);
        var imageWidth = Math.Max(1, cellWidth - chrome);
        return (columns, cellWidth, imageWidth);
    }

    /// <summary>
    /// Scales regular-grid thumbnail image height proportionally with the responsive filled column width
    /// so configured aspect ratios (e.g. 1:1, 4:3, 3:4) are preserved cleanly.
    /// </summary>
    public static double ComputeScaledGridImageHeight(
        double imageWidth,
        double thumbnailBaseWidth,
        double gridThumbnailHeight,
        double gridAspectRatio)
    {
        var baseWidth = IsUsable(thumbnailBaseWidth)
            ? Math.Clamp(thumbnailBaseWidth, 1, MaxBaseWidth)
            : ImageDisplayGeometryOptions.DefaultThumbnailBaseWidth;
        var aspect = IsUsable(gridAspectRatio)
            ? Math.Clamp(gridAspectRatio, MinAspectRatio, MaxAspectRatio)
            : ImageDisplayGeometryOptions.DefaultAspectRatio;
        return IsUsable(gridThumbnailHeight)
            ? gridThumbnailHeight * (imageWidth / baseWidth)
            : imageWidth / aspect;
    }

    private static ImageDisplayItemRect[] BuildGrid(int count, ImageDisplayGeometryOptions options, out double extentHeight)
    {
        // Fill full rows across ContainerWidth (matching Vertical waterfall), while scaling
        // image height proportionally to preserve the user's configured GridAspectRatio.
        var chrome = ImageDisplayGeometryOptions.GetCardChrome(options.KeepPadding);
        var (columns, cellWidth, imageWidth) = ComputeGridColumnMetrics(
            options.ContainerWidth, options.ThumbnailBaseWidth, options.KeepPadding);
        var innerHeight = Math.Max(ImageDisplayGeometryOptions.MinInnerImageHeight, imageWidth / options.GridAspectRatio);
        var cellHeight = innerHeight + chrome;
        var result = new ImageDisplayItemRect[count];
        for (var index = 0; index < count; index++)
        {
            var row = index / columns;
            var column = index % columns;
            var x = column * cellWidth;
            var slotWidth = column == columns - 1 ? Math.Max(1, options.ContainerWidth - x) : cellWidth;
            result[index] = new ImageDisplayItemRect(x, row * cellHeight, slotWidth, cellHeight);
        }

        extentHeight = ((count + columns - 1) / columns) * cellHeight;
        return result;
    }

    private static ImageDisplayItemRect[] BuildVertical(
        IReadOnlyList<ImageDisplayItemSize> items,
        ImageDisplayGeometryOptions options,
        out double extentHeight)
    {
        var chrome = ImageDisplayGeometryOptions.GetCardChrome(options.KeepPadding);
        var columns = Math.Max(1, (int)Math.Floor(options.ContainerWidth / options.ThumbnailBaseWidth));
        var columnWidth = Math.Max(1, options.ContainerWidth / columns);
        var innerWidth = Math.Max(1, columnWidth - chrome);
        var heights = new double[columns];
        var result = new ImageDisplayItemRect[items.Count];

        for (var index = 0; index < items.Count; index++)
        {
            var column = 0;
            for (var candidate = 1; candidate < columns; candidate++)
            {
                if (heights[candidate] < heights[column])
                    column = candidate;
            }

            var innerHeight = Math.Max(
                ImageDisplayGeometryOptions.MinInnerImageHeight,
                innerWidth / GetImageAspectRatio(items[index]));
            var itemHeight = innerHeight + chrome;
            var x = column * columnWidth;
            var slotWidth = column == columns - 1 ? Math.Max(1, options.ContainerWidth - x) : columnWidth;
            result[index] = new ImageDisplayItemRect(x, heights[column], slotWidth, itemHeight);
            heights[column] += itemHeight;
        }

        extentHeight = Math.Max(0, heights.Max());
        return result;
    }

    private static ImageDisplayItemRect[] BuildHorizontal(
        IReadOnlyList<ImageDisplayItemSize> items,
        ImageDisplayGeometryOptions options,
        out double extentHeight)
    {
        var chrome = ImageDisplayGeometryOptions.GetCardChrome(options.KeepPadding);
        var result = new ImageDisplayItemRect[items.Count];
        extentHeight = Math.Max(0, ComputeHorizontalRows(
            items,
            result,
            options.ContainerWidth,
            options.ThumbnailBaseWidth,
            chrome,
            GetImageAspectRatio));
        return result;
    }

    /// <summary>
    /// Computes exact justified horizontal rows where every card's inner box
    /// (after subtracting symmetric <paramref name="chrome"/>) matches its image's exact aspect ratio.
    /// </summary>
    private static double ComputeHorizontalRows(
        IReadOnlyList<ImageDisplayItemSize> items,
        ImageDisplayItemRect[] result,
        double containerWidth,
        double baseWidth,
        double chrome,
        Func<ImageDisplayItemSize, double> getAspect)
    {
        if (items.Count == 0)
            return 0;

        var targetInnerHeight = Math.Max(
            ImageDisplayGeometryOptions.MinInnerImageHeight,
            baseWidth * 180d / 160d - chrome);
        var aspects = new double[items.Count];
        var targetWidths = new double[items.Count];
        for (var index = 0; index < items.Count; index++)
        {
            var aspect = getAspect(items[index]);
            aspects[index] = aspect;
            targetWidths[index] = targetInnerHeight * aspect + chrome;
        }

        var rowStart = 0;
        var rowTargetWidth = 0d;
        var y = 0d;
        var previousInnerHeight = 0d;

        for (var index = 0; index < items.Count; index++)
        {
            if (index > rowStart && rowTargetWidth + targetWidths[index] > containerWidth)
            {
                var nextY = FlushExactHorizontalRow(
                    result, aspects, rowStart, index, y, containerWidth, chrome, out previousInnerHeight);
                y = nextY;
                rowStart = index;
                rowTargetWidth = 0;
            }
            rowTargetWidth += targetWidths[index];
        }

        var finalCount = items.Count - rowStart;
        var finalAspectSum = 0d;
        for (var index = rowStart; index < items.Count; index++)
            finalAspectSum += aspects[index];

        var finalInnerHeight = previousInnerHeight > 0 ? previousInnerHeight : targetInnerHeight;
        var finalTotalWidth = finalInnerHeight * finalAspectSum + finalCount * chrome;
        if (finalTotalWidth > containerWidth && finalAspectSum > 0)
            finalInnerHeight = Math.Max(1, (containerWidth - finalCount * chrome) / finalAspectSum);

        var finalRowHeight = Math.Max(ImageDisplayGeometryOptions.MinInnerImageHeight, finalInnerHeight) + chrome;
        var x = 0d;
        for (var index = rowStart; index < items.Count; index++)
        {
            var cardWidth = Math.Max(1, finalInnerHeight * aspects[index] + chrome);
            result[index] = new ImageDisplayItemRect(x, y, cardWidth, finalRowHeight);
            x += cardWidth;
        }

        return y + finalRowHeight;
    }

    private static double FlushExactHorizontalRow(
        ImageDisplayItemRect[] result,
        double[] aspects,
        int start,
        int endExclusive,
        double y,
        double containerWidth,
        double chrome,
        out double innerHeight)
    {
        var count = endExclusive - start;
        var aspectSum = 0d;
        for (var index = start; index < endExclusive; index++)
            aspectSum += aspects[index];

        if (count <= 0 || aspectSum <= 0)
        {
            innerHeight = ImageDisplayGeometryOptions.MinInnerImageHeight;
            return y;
        }

        var availableImageWidth = Math.Max(1, containerWidth - count * chrome);
        innerHeight = availableImageWidth / aspectSum;
        var rowHeight = Math.Max(ImageDisplayGeometryOptions.MinInnerImageHeight, innerHeight) + chrome;

        var x = 0d;
        for (var index = start; index < endExclusive; index++)
        {
            var width = index == endExclusive - 1
                ? Math.Max(1, containerWidth - x)
                : Math.Max(1, innerHeight * aspects[index] + chrome);
            result[index] = new ImageDisplayItemRect(x, y, width, rowHeight);
            x += width;
        }

        return y + rowHeight;
    }

    private static double GetImageAspectRatio(ImageDisplayItemSize item)
    {
        if (!IsUsable(item.Width) || !IsUsable(item.Height))
            return FallbackImageAspectRatio;

        return Math.Clamp(item.Width / item.Height, MinAspectRatio, MaxAspectRatio);
    }

    private static bool IsUsable(double value) => double.IsFinite(value) && value > 0;

    private static int LowerBound(double[] values, double value)
    {
        var low = 0;
        var high = values.Length;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (values[middle] < value) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static int UpperBound(double[] values, double value)
    {
        var low = 0;
        var high = values.Length;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (values[middle] <= value) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private (int MinimumIndex, int MaximumIndex) GetIndexBounds(int start, int endExclusive)
    {
        var minimumIndex = int.MaxValue;
        var maximumIndex = int.MinValue;
        var left = start + _rangeTreeLeafCount;
        var right = endExclusive + _rangeTreeLeafCount;
        while (left < right)
        {
            if ((left & 1) != 0)
            {
                minimumIndex = Math.Min(minimumIndex, _rangeMinimumIndexes[left]);
                maximumIndex = Math.Max(maximumIndex, _rangeMaximumIndexes[left]);
                left++;
            }
            if ((right & 1) != 0)
            {
                right--;
                minimumIndex = Math.Min(minimumIndex, _rangeMinimumIndexes[right]);
                maximumIndex = Math.Max(maximumIndex, _rangeMaximumIndexes[right]);
            }
            left >>= 1;
            right >>= 1;
        }
        return (minimumIndex, maximumIndex);
    }
}
