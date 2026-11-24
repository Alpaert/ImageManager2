using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class ContinuousSelectionRestorationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScrollingAwayAndBackRestoresSelectionAndCtrlCanDeselect(bool regionResults)
    {
        using var context = new MainWindowTestContext();
        context.PageManager.UseViewportLoading = true;
        var view = context.ViewModel;
        await view.LoadFolderAsync(context.CreateTempFolderWithImages(160));
        var paths = view.ActiveFileList.ToArray();
        if (regionResults)
        {
            context.RegionService.Handler = new RegionResults(paths);
            view.BeginRegionSearchSession(0);
            await view.QueueRegionSearchAsync(paths[0], null, RegionSearchMode.FindOriginal, immediate: true);
        }
        await view.TrySetDisplayModeAsync(ImageDisplayMode.Continuous);
        Assert.True(await view.PrepareContinuousDisplayGeometryAsync(800));
        var source = view.ContinuousImageItemSource!;
        var first = Assert.IsType<ImageViewItem>(source[0]);
        var second = Assert.IsType<ImageViewItem>(source[1]);
        view.ReplaceSelectedFiles([]);
        view.SetFileSelected(first.FilePath, true);
        view.SetFileSelected(second.FilePath, true);
        Assert.True(first.IsSelected);

        var last = source.Count - 1;
        _ = source[last];
        view.UpdateContinuousDisplayViewport(new(last, 1), new(last, 1));
        Assert.False(source.TryGetCachedItem(0, out _));
        Assert.Equal(2, view.GetValidSelectedFilePaths().Count);

        var restored = Assert.IsType<ImageViewItem>(source[0]);
        Assert.NotSame(first, restored);
        Assert.True(restored.IsSelected);
        Assert.True(Assert.IsType<ImageViewItem>(source[1]).IsSelected);
        Assert.False(Assert.IsType<ImageViewItem>(source[2]).IsSelected);

        // Use the same toggle as the Ctrl-click handler; bulk actions read this set.
        view.SetFileSelected(restored.FilePath, !view.IsFileSelected(restored.FilePath));
        Assert.False(restored.IsSelected);
        Assert.Equal(second.FilePath, Assert.Single(view.GetValidSelectedFilePaths()));

        view.UpdateContinuousDisplayViewport(new(0, 3), new(0, 3));
        view.UpdateContinuousDisplayViewport(new(last, 1), new(last, 1));
        Assert.False(source.TryGetCachedItem(0, out _));
        Assert.False(Assert.IsType<ImageViewItem>(source[0]).IsSelected);
        Assert.True(Assert.IsType<ImageViewItem>(source[1]).IsSelected);
    }

    [Fact]
    public async Task GeometryRebuildUsesCurrentSelectionWhenItemsAreMaterialized()
    {
        using var context = new MainWindowTestContext();
        context.PageManager.UseViewportLoading = true;
        var view = context.ViewModel;
        await view.LoadFolderAsync(context.CreateTempFolderWithImages(3));
        await view.TrySetDisplayModeAsync(ImageDisplayMode.Continuous);
        Assert.True(await view.PrepareContinuousDisplayGeometryAsync(800));
        var oldSource = view.ContinuousImageItemSource!;
        var path = Assert.IsType<ImageViewItem>(oldSource[0]).FilePath;
        view.SetFileSelected(path, true);
        Assert.True(await view.PrepareContinuousDisplayGeometryAsync(600));
        var newSource = view.ContinuousImageItemSource!;
        Assert.NotSame(oldSource, newSource);
        Assert.Equal(0, newSource.CachedItemCount);
        Assert.True(Assert.IsType<ImageViewItem>(newSource[0]).IsSelected);
        view.SetFileSelected(view.ActiveFileList[1], true);
        Assert.True(Assert.IsType<ImageViewItem>(newSource[1]).IsSelected);
        Assert.Equal(2, view.GetValidSelectedFilePaths().Count);
    }

    private sealed class RegionResults(string[] paths) : IRegionSearchService
    {
        public Task<RegionSearchResponse> SearchAsync(string path, ImageRegion? region,
            IReadOnlyCollection<string> candidates, RegionSearchMode mode, int limit,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RegionSearchResponse(
                paths.Select(file => new SimilaritySearchResult(file, .9f)).ToArray(), paths.Length, paths.Length));
    }
}
