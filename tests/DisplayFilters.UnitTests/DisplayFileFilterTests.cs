using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using Xunit;

namespace DisplayFilters.UnitTests;

public sealed class DisplayFileFilterTests
{
    [Fact]
    public async Task TypeFilterIsCaseInsensitiveAndPreservesOrder()
    {
        var result = await DisplayFileFilter.ApplyAsync(
            new[] { "a.JPG", "b.mp4", "c.txt", "d.PNG" },
            new DisplayFilterOptions("image"),
            (_, _) => Task.FromResult(new Dictionary<string, (int Width, int Height)>()),
            (_, _) => Task.FromResult(new Dictionary<string, int>()),
            _ => throw new InvalidOperationException("image header should not be read"));

        Assert.Equal(new[] { "a.JPG", "d.PNG" }, result.Files);
    }

    [Fact]
    public async Task PersonalRatingComposesWithOtherCriteriaAndPreservesSourceOrder()
    {
        var result = await DisplayFileFilter.ApplyAsync(
            ["last.jpg", "equal.jpg", "missing.jpg", "unrated.jpg", "wrong-rating.jpg", "wrong-direction.jpg", "wrong-type.mp4", "first.jpg"],
            new("image", MediaOrientation.Landscape, ContentRatings: ContentRatingFilter.General, PersonalRatingGreaterThan: 3),
            (paths, _) => Task.FromResult(paths.ToDictionary(path => path,
                path => path == "wrong-direction.jpg" ? (9, 16) : (16, 9))),
            (paths, _) => Task.FromResult(paths.ToDictionary(path => path, path => path == "wrong-rating.jpg" ? 1 : 0)),
            _ => throw new InvalidOperationException("image header should not be read"),
            personalRatings: new Dictionary<string, int?>
            {
                ["last.jpg"] = 4,
                ["first.jpg"] = 5,
                ["equal.jpg"] = 3,
                ["unrated.jpg"] = null,
                ["wrong-rating.jpg"] = 5,
                ["wrong-direction.jpg"] = 5,
                ["wrong-type.mp4"] = 5
            });

        Assert.Equal(new[] { "last.jpg", "first.jpg" }, result.Files);
    }

    [Fact]
    public async Task OrientationFilterReportsUnknownDimensions()
    {
        var result = await DisplayFileFilter.ApplyAsync(
            new[] { "unknown.jpg", "landscape.jpg", "portrait.jpg" },
            new DisplayFilterOptions(null, MediaOrientation.Landscape, IncludeUnknownDimensions: false),
            (_, _) => Task.FromResult(new Dictionary<string, (int Width, int Height)>
            {
                ["unknown.jpg"] = (0, 0),
                ["landscape.jpg"] = (16, 9),
                ["portrait.jpg"] = (9, 16)
            }),
            (_, _) => Task.FromResult(new Dictionary<string, int>()),
            _ => (0, 0));

        Assert.Equal(new[] { "landscape.jpg" }, result.Files);
        Assert.Equal(1, result.UnknownDimensionsCount);
    }
}
