using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using Xunit;

namespace DisplayFilters.UnitTests;

/// <summary>
/// 迁移自原 DisplayFilters.Tests 控制台回归程序的全部 15 项回归用例。
/// </summary>
public sealed class DisplayFileFilterRegressionTests
{
    private static Task<DisplayFilterResult> ApplyAsync(
        IReadOnlyList<string> source,
        DisplayFilterOptions options,
        Func<List<string>, CancellationToken, Task<Dictionary<string, (int Width, int Height)>>>? load = null,
        Func<string, (int Width, int Height)>? fallback = null,
        Func<List<string>, CancellationToken, Task<Dictionary<string, int>>>? ratings = null,
        CancellationToken token = default) =>
        DisplayFileFilter.ApplyAsync(
            source,
            options,
            load ?? ((_, _) => Task.FromResult(new Dictionary<string, (int, int)>())),
            ratings ?? ((_, _) => Task.FromResult(new Dictionary<string, int>())),
            fallback ?? (_ => throw new InvalidOperationException("unexpected image header read")),
            token);

    [Fact]
    public async Task ClassifiesExtensionsCaseInsensitivelyAndExcludesUnsupportedFiles()
    {
        var source = new[] { "A.JPG", "b.Mp4", "c.txt", "d.PNG", "e.bin", "f.FlAc" };
        var result = await ApplyAsync(source, new());
        Assert.Equal(["A.JPG", "b.Mp4", "d.PNG", "f.FlAc"], result.Files);
        Assert.Equal(0, result.UnknownDimensionsCount);
    }

    [Fact]
    public async Task MusicTypeFiltersWithoutMetadataIoAndIgnoresOrientation()
    {
        var loadCalls = 0;
        var result = await ApplyAsync(
            ["song.MP3", "cover.jpg", "other.flac"],
            new("music"),
            (_, _) =>
            {
                loadCalls++;
                throw new InvalidOperationException("music type filtering must not load dimensions");
            });
        Assert.Equal(["song.MP3", "other.flac"], result.Files);
        Assert.Equal(0, loadCalls);

        var orientationResult = await ApplyAsync(
            ["song.mp3", "wide.jpg"],
            new(null, MediaOrientation.Landscape, true),
            (_, _) => Task.FromResult(new Dictionary<string, (int, int)> { ["wide.jpg"] = (4, 2) }));
        Assert.Equal(["wide.jpg"], orientationResult.Files);
        Assert.Equal(0, orientationResult.UnknownDimensionsCount);
    }

    [Fact]
    public async Task TypeOnlyFilteringDoesNotLoadDimensionsOrImageHeaders()
    {
        var loadCalls = 0;
        var fallbackCalls = 0;
        var result = await ApplyAsync(
            ["a.jpg", "b.mp4"],
            new("image"),
            (_, _) => { loadCalls++; throw new InvalidOperationException("metadata should not be read"); },
            _ => { fallbackCalls++; throw new InvalidOperationException("header should not be read"); });
        Assert.Equal(["a.jpg"], result.Files);
        Assert.Equal(0, loadCalls);
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public async Task TypeIsAppliedBeforeDimensionsAreRequested()
    {
        List<string>? requested = null;
        var result = await ApplyAsync(
            ["video.mp4", "image.jpg", "other.png"],
            new("image", MediaOrientation.Landscape),
            (paths, _) =>
            {
                requested = paths;
                return Task.FromResult(new Dictionary<string, (int, int)>
                {
                    ["image.jpg"] = (4, 2),
                    ["other.png"] = (2, 4)
                });
            });
        Assert.Equal(["image.jpg"], result.Files);
        Assert.Equal(["image.jpg", "other.png"], requested);
    }

    [Fact]
    public async Task OrientationIntersectionPreservesSourceOrder()
    {
        var source = new[] { "p.jpg", "l.mp4", "l2.jpg", "u.png", "p2.jpg" };
        var result = await ApplyAsync(
            source,
            new(null, MediaOrientation.Landscape, false),
            (_, _) => Task.FromResult(new Dictionary<string, (int, int)>
            {
                ["p.jpg"] = (2, 4),
                ["l.mp4"] = (9, 3),
                ["l2.jpg"] = (8, 2),
                ["u.png"] = (0, 0),
                ["p2.jpg"] = (3, 7)
            }));
        Assert.Equal(["l.mp4", "l2.jpg"], result.Files);
        Assert.Equal(1, result.UnknownDimensionsCount);
    }

    [Fact]
    public async Task SquareOrientationIsDistinct()
    {
        var result = await ApplyAsync(
            ["land.jpg", "square.png", "port.mp4"],
            new(null, MediaOrientation.Square),
            (_, _) => Task.FromResult(new Dictionary<string, (int, int)>
            {
                ["land.jpg"] = (3, 2),
                ["square.png"] = (5, 5),
                ["port.mp4"] = (2, 3)
            }));
        Assert.Equal(["square.png"], result.Files);
    }

    [Fact]
    public async Task DimensionsRequirePositiveWidthAndHeight()
    {
        var result = await ApplyAsync(
            ["zero.jpg", "neg.mp4", "valid.png"],
            new(null, MediaOrientation.Portrait, false),
            (_, _) => Task.FromResult(new Dictionary<string, (int, int)>
            {
                ["zero.jpg"] = (0, 2),
                ["neg.mp4"] = (-1, 4),
                ["valid.png"] = (2, 4)
            }),
            _ => throw new InvalidOperationException("no image header available"));
        Assert.Equal(["valid.png"], result.Files);
        Assert.Equal(2, result.UnknownDimensionsCount);
    }

    [Fact]
    public async Task ImageFallbackIsUsedButVideoFallbackIsNot()
    {
        var fallbackPaths = new List<string>();
        var result = await ApplyAsync(
            ["unknown.jpg", "unknown.mp4", "known.png"],
            new(null, MediaOrientation.Landscape, false),
            (_, _) => Task.FromResult(new Dictionary<string, (int, int)>
            {
                ["unknown.jpg"] = (0, 0),
                ["unknown.mp4"] = (0, 0),
                ["known.png"] = (4, 2)
            }),
            path =>
            {
                fallbackPaths.Add(path);
                return path == "unknown.jpg" ? (8, 2) : throw new InvalidOperationException();
            });
        Assert.Equal(["unknown.jpg", "known.png"], result.Files);
        Assert.Equal(["unknown.jpg"], fallbackPaths);
        Assert.Equal(1, result.UnknownDimensionsCount);
    }

    [Fact]
    public async Task UnknownDimensionsHonorIncludeAndExclude()
    {
        var source = new[] { "unknown.jpg", "known.jpg" };
        static Task<Dictionary<string, (int, int)>> Load(List<string> _, CancellationToken __) =>
            Task.FromResult(new Dictionary<string, (int, int)> { ["unknown.jpg"] = (0, 0), ["known.jpg"] = (2, 4) });

        var included = await ApplyAsync(source, new(null, MediaOrientation.Portrait, true), Load, _ => (0, 0));
        var excluded = await ApplyAsync(source, new(null, MediaOrientation.Portrait, false), Load, _ => (0, 0));
        Assert.Equal(["unknown.jpg", "known.jpg"], included.Files);
        Assert.Equal(["known.jpg"], excluded.Files);
        Assert.Equal(1, included.UnknownDimensionsCount);
        Assert.Equal(1, excluded.UnknownDimensionsCount);
    }

    [Fact]
    public async Task DefaultContentRatingsRetainAllFilesWithoutReadingRatings()
    {
        var ratingCalls = 0;
        var result = await ApplyAsync(
            ["general.jpg", "unknown.jpg"],
            new(),
            ratings: (_, _) =>
            {
                ratingCalls++;
                throw new InvalidOperationException("default ratings should not be read");
            });
        Assert.Equal(["general.jpg", "unknown.jpg"], result.Files);
        Assert.Equal(0, ratingCalls);
    }

    [Fact]
    public async Task ContentRatingSelectionFiltersKnownRatingsAndExcludesUnknown()
    {
        var selected = ContentRatingFilter.General | ContentRatingFilter.Explicit;
        var result = await ApplyAsync(
            ["general.jpg", "sensitive.jpg", "explicit.jpg", "unknown.jpg"],
            new(ContentRatings: selected),
            ratings: (_, _) => Task.FromResult(new Dictionary<string, int>
            {
                ["general.jpg"] = 0,
                ["sensitive.jpg"] = 1,
                ["explicit.jpg"] = 3
            }));
        Assert.Equal(["general.jpg", "explicit.jpg"], result.Files);
    }

    [Fact]
    public async Task ContentRatingIntersectsWithOrientation()
    {
        var result = await ApplyAsync(
            ["general-landscape.jpg", "general-portrait.jpg", "explicit-landscape.jpg"],
            new(null, MediaOrientation.Landscape, true, ContentRatingFilter.General),
            (_, _) => Task.FromResult(new Dictionary<string, (int, int)>
            {
                ["general-landscape.jpg"] = (4, 2),
                ["general-portrait.jpg"] = (2, 4)
            }),
            ratings: (_, _) => Task.FromResult(new Dictionary<string, int>
            {
                ["general-landscape.jpg"] = 0,
                ["general-portrait.jpg"] = 0,
                ["explicit-landscape.jpg"] = 3
            }));
        Assert.Equal(["general-landscape.jpg"], result.Files);
    }

    [Fact]
    public async Task CancellationBeforeAndDuringMetadataIsDeterministic()
    {
        using var before = new CancellationTokenSource();
        before.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ApplyAsync(["a.jpg"], new("image"), token: before.Token));

        using var during = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = ApplyAsync(["a.jpg"], new(null, MediaOrientation.Landscape), async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return new Dictionary<string, (int, int)> { ["a.jpg"] = (2, 1) };
        }, token: during.Token);
        await entered.Task;
        during.Cancel();
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task CancellationDuringImageFallbackIsObserved()
    {
        using var cts = new CancellationTokenSource();
        var result = ApplyAsync(
            ["a.jpg", "b.jpg"],
            new(null, MediaOrientation.Landscape),
            (_, _) => Task.FromResult(new Dictionary<string, (int, int)> { ["a.jpg"] = (0, 0), ["b.jpg"] = (0, 0) }),
            _ => { cts.Cancel(); throw new InvalidOperationException("fallback failed"); },
            token: cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
    }

    [Fact]
    public async Task EmptySourceReturnsAnEmptyResult()
    {
        var result = await ApplyAsync(Array.Empty<string>(), new(null, MediaOrientation.Portrait));
        Assert.Empty(result.Files);
        Assert.Equal(0, result.UnknownDimensionsCount);
    }
}
