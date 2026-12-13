using ImageManager.App.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class PagedGeometryTests
{
    [Fact]
    public void GridSlotIncludesImageMinimumHeightAndTemplateChrome()
    {
        var geometry = ImageDisplayGeometryIndex.BuildPaged(
            [new(100, 100), new(100, 100), new(100, 100)],
            new(ImageDisplayLayoutMode.None, 340, 160, 1), 40, keepPadding: true);

        Assert.True(geometry.TryGetItemRect(2, out var card));
        Assert.Equal(new ImageDisplayItemRect(0, 96, 170, 96), card);
        Assert.Equal(192, geometry.ExtentHeight);
        Assert.Equal([2], geometry.QueryPagedViewport(96, 1));
    }

    [Fact]
    public void VerticalViewportDoesNotRetainInterveningCardsBehindTallCard()
    {
        var sizes = new ImageDisplayItemSize[] { new(1, 10_000), default, new(100, 100), new(100, 100), new(100, 100) };
        var geometry = ImageDisplayGeometryIndex.BuildPaged(sizes,
            new(ImageDisplayLayoutMode.Vertical, 320, 160, 1), double.NaN, keepPadding: false);

        Assert.True(geometry.TryGetItemRect(0, out var tallCard));
        Assert.Equal(1_600_042, tallCard.Height);
        Assert.True(geometry.TryGetItemRect(1, out var unknownCard));
        Assert.Equal(new ImageDisplayItemRect(160, 0, 160, 202), unknownCard);
        Assert.Equal([0, 3], geometry.QueryPagedViewport(410, 100));
    }

    [Fact]
    public void HorizontalFinalRowUsesPriorHeightAndLegacyMeasuredExtent()
    {
        var geometry = ImageDisplayGeometryIndex.BuildPaged([new(100, 100), new(100, 100), default],
            new(ImageDisplayLayoutMode.Horizontal, 400, 160, 1), double.NaN, keepPadding: false);

        var firstRowHeight = 180d * 400 / 380;
        Assert.True(geometry.TryGetItemRect(0, out var firstCard));
        Assert.Equal(200, firstCard.Width, precision: 10);
        Assert.Equal(firstRowHeight, firstCard.Height, precision: 10);
        Assert.True(geometry.TryGetItemRect(2, out var finalCard));
        Assert.Equal(firstRowHeight, finalCard.Y, precision: 10);
        Assert.Equal(firstRowHeight, finalCard.Height, precision: 10);
        Assert.Equal(firstRowHeight * 0.75, finalCard.Width, precision: 10);
        Assert.Equal(firstRowHeight + 180d * 400 / 135, geometry.ExtentHeight, precision: 10);
    }

    [Fact]
    public void RegularGrid_BothPagedAndContinuous_FillFullWidthScaleHeightProportionallyAndKeepPartialLastRowLeftAligned()
    {
        // Width = 1660, BaseWidth = 160 -> minCellWidth = 170 -> 9 columns, cellWidth = 1660 / 9
        var items = Enumerable.Repeat(new ImageDisplayItemSize(800, 600), 12).ToArray(); // 9 + 3 partial last row
        var continuous = ImageDisplayGeometryIndex.Build(
            items, new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.None, 1660, 160, 1));
        var paged = ImageDisplayGeometryIndex.BuildPaged(
            items, new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.None, 1660, 160, 1), 160, keepPadding: false);

        var expectedCell = 1660d / 9d;
        Assert.True(continuous.TryGetItemRect(0, out var c0));
        Assert.True(continuous.TryGetItemRect(8, out var c8));
        Assert.True(continuous.TryGetItemRect(9, out var c9));
        Assert.True(continuous.TryGetItemRect(11, out var c11));

        Assert.Equal(expectedCell, c0.Width, 6);
        Assert.Equal(expectedCell, c0.Height, 6); // 1:1 square scales proportionally with width
        Assert.Equal(1660d, c8.Right, 6);        // Full row reaches exact right edge with zero blank strip
        Assert.Equal(0d, c9.X, 6);               // Partial last row starts at left edge
        Assert.Equal(expectedCell, c11.Width, 6); // Partial last row keeps single-column width, never stretched
        Assert.Equal(expectedCell * 3, c11.Right, 6);

        Assert.True(paged.TryGetItemRect(0, out var p0));
        Assert.True(paged.TryGetItemRect(8, out var p8));
        Assert.True(paged.TryGetItemRect(11, out var p11));
        Assert.Equal(c0.Width, p0.Width, 6);
        Assert.Equal(c0.Height, p0.Height, 6);
        Assert.Equal(1660d, p8.Right, 6);
        Assert.Equal(expectedCell, p11.Width, 6);

        // Non-square 4:3 aspect ratio scales image height proportionally with filled image width (cellWidth - 10)
        const double aspect43 = 4d / 3d;
        var paged43 = ImageDisplayGeometryIndex.BuildPaged(
            items, new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.None, 900, 160, aspect43),
            160d / aspect43, keepPadding: false);
        var continuous43 = ImageDisplayGeometryIndex.Build(
            items, new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.None, 900, 160, aspect43));

        // Width = 900 -> 5 cols -> cellWidth = 180, imageWidth = 170, imageHeight = 170 / (4/3) = 127.5, cellHeight = 137.5
        Assert.True(paged43.TryGetItemRect(0, out var p43));
        Assert.True(continuous43.TryGetItemRect(0, out var c43));
        Assert.Equal(180d, p43.Width, 6);
        Assert.Equal(137.5, p43.Height, 6);
        Assert.Equal(180d, c43.Width, 6);
        Assert.Equal(137.5, c43.Height, 6);
    }
}
