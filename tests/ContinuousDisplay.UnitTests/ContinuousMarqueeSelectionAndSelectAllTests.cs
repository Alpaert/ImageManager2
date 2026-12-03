using ImageManager.App.Gallery;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class ContinuousMarqueeSelectionAndSelectAllTests
{
    [Theory]
    [InlineData(ImageDisplayLayoutMode.None)]
    [InlineData(ImageDisplayLayoutMode.Vertical)]
    [InlineData(ImageDisplayLayoutMode.Horizontal)]
    public void QueryIntersectingIndices_MatchesAllItemsAcrossTallMultiScreenMarquee(ImageDisplayLayoutMode mode)
    {
        // Build 300 items across many vertical screens (far beyond ViewportBuffer = 800 DIP).
        var sizes = Enumerable.Range(0, 300)
            .Select(i => new ImageDisplayItemSize(i % 2 == 0 ? 300 : 200, i % 3 == 0 ? 400 : 250))
            .ToArray();
        var options = new ImageDisplayGeometryOptions(mode, ContainerWidth: 1000, ThumbnailBaseWidth: 180, GridAspectRatio: 1.0);
        var geometry = ImageDisplayGeometryIndex.Build(sizes, options);

        Assert.True(geometry.ExtentHeight > 4000, $"Expected multi-screen height, got {geometry.ExtentHeight}");
        Assert.True(geometry.TryGetItemRect(0, out var firstRect));
        Assert.True(geometry.TryGetItemRect(250, out var deepRect));

        // Full-width marquee from top item down past item 250.
        var top = firstRect.Y + 5;
        var bottom = deepRect.Bottom - 5;
        var expected = new List<int>();
        for (var i = 0; i < geometry.Count; i++)
        {
            geometry.TryGetItemRect(i, out var r);
            if (r.X < 1000 && 0 < r.Right && r.Y < bottom && top < r.Bottom)
                expected.Add(i);
        }

        var actual = geometry.QueryIntersectingIndices(0, top, 1000, bottom - top);
        Assert.Equal(expected, actual);
        Assert.Contains(0, actual);
        Assert.Contains(250, actual);
        Assert.True(actual.Count > 200);
    }

    [Fact]
    public void QueryIntersectingIndices_RespectsStrictColumnBoundariesAndNegativeTopDrag()
    {
        var sizes = Enumerable.Repeat(new ImageDisplayItemSize(200, 200), 20).ToArray();
        var options = new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.None, ContainerWidth: 800, ThumbnailBaseWidth: 160, GridAspectRatio: 1.0);
        var geometry = ImageDisplayGeometryIndex.Build(sizes, options);

        Assert.True(geometry.TryGetItemRect(0, out var col0));
        Assert.True(geometry.TryGetItemRect(1, out var col1));

        // Flush right against col1.X must NOT select col1.
        var flushBeforeCol1 = geometry.QueryIntersectingIndices(col0.X, col0.Y, col1.X - col0.X, col0.Height);
        Assert.Contains(0, flushBeforeCol1);
        Assert.DoesNotContain(1, flushBeforeCol1);

        // Dragging from above media panel (negative Y, e.g., folder section header) into row 0.
        var negativeTopHits = geometry.QueryIntersectingIndices(col0.X, -200, col1.Right - col0.X, 200 + col0.Height / 2);
        Assert.Contains(0, negativeTopHits);
        Assert.Contains(1, negativeTopHits);

        // Zero-area selection selects nothing.
        Assert.Empty(geometry.QueryIntersectingIndices(col0.X + 10, col0.Y + 10, 0, 0));
    }

    [Fact]
    public void ContinuousItemSource_RestoresSelectionAfterOffscreenEvictionAndReMaterialization()
    {
        var paths = Enumerable.Range(0, 200).Select(i => $@"E:\gallery\img_{i:D3}.png").ToArray();
        var sizes = paths.Select(_ => new ImageDisplayItemSize(200, 200)).ToArray();
        var selected = new HashSet<string>(paths.Take(160), StringComparer.OrdinalIgnoreCase);

        var source = new ContinuousImageItemSource(
            paths,
            sizes,
            _ => new List<string>(),
            item => item.IsSelected = selected.Contains(item.FilePath));

        // Initial viewport around item 0..20.
        var topItem = (ImageViewItem)source[0]!;
        Assert.True(topItem.IsSelected);

        // Simulate scrolling far down: item 0 is evicted from the retained cache.
        source.UpdateRetainedRange(new ImageDisplayRange(140, 40));
        Assert.False(source.TryGetCachedItem(0, out _));

        // Scroll back to top: newly materialized item 0 still projects IsSelected = true.
        var rematerializedTop = (ImageViewItem)source[0]!;
        Assert.NotSame(topItem, rematerializedTop);
        Assert.True(rematerializedTop.IsSelected);

        // Item outside selection remains unselected.
        var outsideItem = (ImageViewItem)source[180]!;
        Assert.False(outsideItem.IsSelected);
    }

    [Fact]
    public async Task TrySelectAllGalleryItems_RespectsPagedBehaviorAndContinuousSafeLimit()
    {
        using var ctx = new MainWindowTestContext();
        var folder = ctx.CreateTempFolderWithImages(imageCount: 6, prefix: "SelectAll");
        await ctx.ViewModel.LoadFolderAsync(folder);

        // 1. Paged mode: selects only current page (vm.Images).
        ctx.ViewModel.DisplayMode = ImageDisplayMode.Paged;
        ctx.ViewModel.Images = [new ImageViewItem { FilePath = ctx.ViewModel.ActiveFileList[0] }];
        Assert.True(MainWindowKeyboardAndTreeNavController.TrySelectAllGalleryItems(ctx.ViewModel));
        Assert.Single(ctx.ViewModel.SelectedFilePaths);
        Assert.Contains(ctx.ViewModel.ActiveFileList[0], ctx.ViewModel.SelectedFilePaths);

        // 2. Continuous mode within limit (<= 2000): selects all ActiveFileList.
        ctx.ViewModel.DisplayMode = ImageDisplayMode.Continuous;
        ctx.ViewModel.Images = [];
        Assert.True(MainWindowKeyboardAndTreeNavController.TrySelectAllGalleryItems(ctx.ViewModel));
        Assert.Equal(6, ctx.ViewModel.SelectedFilePaths.Count);
        Assert.Contains("已全选 6 个文件", ctx.ViewModel.StatusText);

        // 3. Continuous mode over limit (> 2000): refuses select-all and preserves existing selection.
        var hugeList = Enumerable.Range(0, MainWindowKeyboardAndTreeNavController.ContinuousSelectAllLimit + 1)
            .Select(i => Path.Combine(folder, $"virtual_{i}.png"))
            .ToList();
        var field = typeof(MainWindowViewModel).GetField("_displayFilteredFiles",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        field.SetValue(ctx.ViewModel, hugeList);
        ctx.ViewModel.ReplaceSelectedFiles([hugeList[0], hugeList[1]]);

        Assert.False(MainWindowKeyboardAndTreeNavController.TrySelectAllGalleryItems(ctx.ViewModel));
        Assert.Equal(2, ctx.ViewModel.SelectedFilePaths.Count);
        Assert.Contains("超过 2000 张全选上限", ctx.ViewModel.StatusText);
    }
}
