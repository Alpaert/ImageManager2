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
        // MinInnerImageHeight (80) + KeepPadding chrome (10 margin + 2 border + 6 padding = 18) = 98
        Assert.Equal(new ImageDisplayItemRect(0, 98, 170, 98), card);
        Assert.Equal(196, geometry.ExtentHeight);
        Assert.Equal([2], geometry.QueryPagedViewport(98, 1));
    }

    [Fact]
    public void VerticalViewportDoesNotRetainInterveningCardsBehindTallCard()
    {
        var sizes = new ImageDisplayItemSize[] { new(1, 10_000), default, new(100, 100), new(100, 100), new(100, 100) };
        var geometry = ImageDisplayGeometryIndex.BuildPaged(sizes,
            new(ImageDisplayLayoutMode.Vertical, 320, 160, 1), double.NaN, keepPadding: false);

        Assert.True(geometry.TryGetItemRect(0, out var tallCard));
        // ColumnWidth 160 - chrome 10 = innerWidth 150 -> 150 / (1/10000) + 10 = 1_500_010
        Assert.Equal(1_500_010, tallCard.Height);
        Assert.True(geometry.TryGetItemRect(1, out var unknownCard));
        Assert.Equal(new ImageDisplayItemRect(160, 0, 160, 160), unknownCard);
        // Column 1 items are each 160px tall: [0,160), [160,320), [320,480), [480,640) -> [330,430) hits only [0, 3]
        Assert.Equal([0, 3], geometry.QueryPagedViewport(330, 100));
    }

    [Fact]
    public void HorizontalFinalRowInheritsPriorInnerHeightAndPreservesExactChrome()
    {
        var geometry = ImageDisplayGeometryIndex.BuildPaged([new(100, 100), new(100, 100), default],
            new(ImageDisplayLayoutMode.Horizontal, 400, 160, 1), double.NaN, keepPadding: false);

        // Row 0 has 2 squares (aspectSum=2) with chrome=10 -> innerHeight = (400 - 20)/2 = 190, rowHeight = 200
        Assert.True(geometry.TryGetItemRect(0, out var firstCard));
        Assert.Equal(200, firstCard.Width, precision: 10);
        Assert.Equal(200, firstCard.Height, precision: 10);
        Assert.True(geometry.TryGetItemRect(2, out var finalCard));
        Assert.Equal(200, finalCard.Y, precision: 10);
        Assert.Equal(200, finalCard.Height, precision: 10);
        // Final card fallback aspect 0.75 -> width = 190 * 0.75 + 10 = 152.5
        Assert.Equal(152.5, finalCard.Width, precision: 10);
        Assert.Equal(400, geometry.ExtentHeight, precision: 10);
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

    [Fact]
    public void BorderedWaterfallAndGrid_PreserveExactInnerAspectRatiosWithZeroExtraWhiteBars()
    {
        const double chrome = ImageDisplayGeometryOptions.ItemGap + ImageDisplayGeometryOptions.BorderAndPaddingChrome; // 18px
        var mixedSizes = new ImageDisplayItemSize[]
        {
            new(1600, 900), // 16:9 wide
            new(800, 1200), // 2:3 portrait
            new(1000, 1000), // 1:1 square
            new(1200, 900), // 4:3
            new(900, 1200), // 3:4
            new(1920, 1080) // 16:9 wide
        };

        // 1. Vertical waterfall (both Paged and Continuous) with KeepPadding = true
        var verticalPaged = ImageDisplayGeometryIndex.BuildPaged(
            mixedSizes, new(ImageDisplayLayoutMode.Vertical, 900, 160, 1, KeepPadding: true), double.NaN, keepPadding: true);
        var verticalCont = ImageDisplayGeometryIndex.Build(
            mixedSizes, new(ImageDisplayLayoutMode.Vertical, 900, 160, 1, KeepPadding: true));

        for (int i = 0; i < mixedSizes.Length; i++)
        {
            var expectedAspect = mixedSizes[i].Width / mixedSizes[i].Height;
            Assert.True(verticalPaged.TryGetItemRect(i, out var vp));
            Assert.True(verticalCont.TryGetItemRect(i, out var vc));
            Assert.Equal(expectedAspect, (vp.Width - chrome) / (vp.Height - chrome), 6);
            Assert.Equal(expectedAspect, (vc.Width - chrome) / (vc.Height - chrome), 6);
        }

        // 2. Horizontal waterfall (both Paged and Continuous) with KeepPadding = true
        var horizontalPaged = ImageDisplayGeometryIndex.BuildPaged(
            mixedSizes, new(ImageDisplayLayoutMode.Horizontal, 900, 160, 1, KeepPadding: true), double.NaN, keepPadding: true);
        var horizontalCont = ImageDisplayGeometryIndex.Build(
            mixedSizes, new(ImageDisplayLayoutMode.Horizontal, 900, 160, 1, KeepPadding: true));

        for (int i = 0; i < mixedSizes.Length; i++)
        {
            var expectedAspect = mixedSizes[i].Width / mixedSizes[i].Height;
            Assert.True(horizontalPaged.TryGetItemRect(i, out var hp));
            Assert.True(horizontalCont.TryGetItemRect(i, out var hc));
            Assert.Equal(expectedAspect, (hp.Width - chrome) / (hp.Height - chrome), 6);
            Assert.Equal(expectedAspect, (hc.Width - chrome) / (hc.Height - chrome), 6);
        }

        // Full row 0 in horizontal waterfall reaches exact container right edge (900px)
        var row0LastIndex = Enumerable.Range(0, mixedSizes.Length)
            .Last(i => horizontalPaged.TryGetItemRect(i, out var r) && r.Y == 0);
        Assert.True(horizontalPaged.TryGetItemRect(row0LastIndex, out var row0Last));
        Assert.Equal(900d, row0Last.Right, 6);

        // 3. Regular grid with KeepPadding = true keeps exact 1:1 outer and inner squares
        var gridPaged = ImageDisplayGeometryIndex.BuildPaged(
            mixedSizes, new(ImageDisplayLayoutMode.None, 900, 160, 1, KeepPadding: true), 160, keepPadding: true);
        var gridCont = ImageDisplayGeometryIndex.Build(
            mixedSizes, new(ImageDisplayLayoutMode.None, 900, 160, 1, KeepPadding: true));
        Assert.True(gridPaged.TryGetItemRect(0, out var gp));
        Assert.True(gridCont.TryGetItemRect(0, out var gc));
        Assert.Equal(180d, gp.Width, 6);
        Assert.Equal(180d, gp.Height, 6);
        Assert.Equal(180d, gc.Width, 6);
        Assert.Equal(180d, gc.Height, 6);
    }
}
