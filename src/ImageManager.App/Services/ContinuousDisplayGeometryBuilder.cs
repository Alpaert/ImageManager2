using System.Collections.ObjectModel;

namespace ImageManager.App.Services;

/// <summary>
/// An immutable input and geometry snapshot for a continuous display result set.
/// The paths and dimensions are copied before any asynchronous metadata work starts,
/// so later result-list changes cannot alter an in-flight or completed layout.
/// </summary>
public sealed class ContinuousDisplayGeometrySnapshot
{
    private readonly ReadOnlyCollection<string> _paths;
    private readonly ReadOnlyCollection<ImageDisplayItemSize> _sizes;

    internal ContinuousDisplayGeometrySnapshot(
        string[] paths,
        ImageDisplayItemSize[] sizes,
        ImageDisplayGeometryIndex geometryIndex,
        int dimensionHitCount)
        : this(Array.AsReadOnly(paths), Array.AsReadOnly(sizes), geometryIndex, dimensionHitCount)
    {
    }

    private ContinuousDisplayGeometrySnapshot(
        ReadOnlyCollection<string> paths,
        ReadOnlyCollection<ImageDisplayItemSize> sizes,
        ImageDisplayGeometryIndex geometryIndex,
        int dimensionHitCount)
    {
        _paths = paths;
        _sizes = sizes;
        GeometryIndex = geometryIndex;
        DimensionHitCount = dimensionHitCount;
    }

    internal ContinuousDisplayGeometrySnapshot WithUpdatedGeometry(
        ImageDisplayGeometryIndex geometryIndex) =>
        new(_paths, _sizes, geometryIndex, DimensionHitCount);

    internal ContinuousDisplayGeometrySnapshot WithUpdatedGeometry(
        ImageDisplayItemSize[] sizes,
        ImageDisplayGeometryIndex geometryIndex,
        int dimensionHitCount) =>
        new(_paths, Array.AsReadOnly(sizes), geometryIndex, dimensionHitCount);

    internal bool HasSameData(ContinuousDisplayGeometrySnapshot other) =>
        ReferenceEquals(_paths, other._paths) && ReferenceEquals(_sizes, other._sizes);

    /// <summary>Frozen source paths in display-result order.</summary>
    public IReadOnlyList<string> Paths => _paths;

    /// <summary>
    /// Frozen source dimensions in the same order as <see cref="Paths"/>. Missing
    /// or invalid metadata remains 0x0 so <see cref="ImageDisplayGeometryIndex"/>
    /// can apply its normal fallback aspect ratio.
    /// </summary>
    public IReadOnlyList<ImageDisplayItemSize> Sizes => _sizes;

    /// <summary>The complete logical geometry calculated from <see cref="Sizes"/>.</summary>
    public ImageDisplayGeometryIndex GeometryIndex { get; }

    /// <summary>Number of source entries with usable width and height metadata.</summary>
    public int DimensionHitCount { get; }
}

/// <summary>
/// Builds a continuous display geometry snapshot without depending on UI controls,
/// thumbnails, or a particular metadata repository. Callers provide the batched
/// dimension loader so the service can be tested with an in-memory implementation.
/// </summary>
public sealed class ContinuousDisplayGeometryBuilder
{
    /// <summary>Largest dimension lookup request issued to the supplied loader.</summary>
    public const int BatchSize = 900;

    public async Task<ContinuousDisplayGeometrySnapshot> BuildAsync(
        IReadOnlyList<string> sourcePaths,
        ImageDisplayGeometryOptions options,
        Func<List<string>, CancellationToken, Task<Dictionary<string, (int Width, int Height)>>> loadDimensionsAsync,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, (int Width, int Height)>? knownDimensions = null)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        ArgumentNullException.ThrowIfNull(loadDimensionsAsync);
        cancellationToken.ThrowIfCancellationRequested();

        // Snapshot before the first await: search, filter, and folder changes can
        // replace or mutate the active list while metadata loading is in progress.
        var paths = sourcePaths switch
        {
            string[] sourceArray => (string[])sourceArray.Clone(),
            List<string> sourceList => sourceList.ToArray(),
            _ => sourcePaths.ToArray()
        };
        return await Task.Run(async () =>
        {
            var sizes = new ImageDisplayItemSize[paths.Length];
            var dimensionHitCount = 0;
            for (var batchStart = 0; batchStart < paths.Length; batchStart += BatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var batchEnd = Math.Min(batchStart + BatchSize, paths.Length);
                var missingPaths = new List<string>(batchEnd - batchStart);
                for (var index = batchStart; index < batchEnd; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (knownDimensions is not null &&
                        knownDimensions.TryGetValue(paths[index], out var known) &&
                        known.Width > 0 && known.Height > 0)
                    {
                        sizes[index] = new ImageDisplayItemSize(known.Width, known.Height);
                        dimensionHitCount++;
                    }
                    else
                    {
                        missingPaths.Add(paths[index]);
                    }
                }

                var dimensions = missingPaths.Count == 0
                    ? new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase)
                    : await loadDimensionsAsync(missingPaths, cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The dimension loader returned no result.");
                cancellationToken.ThrowIfCancellationRequested();

                // Read from the frozen snapshot: the loader owns its input for the
                // duration of its call and must not affect filling.
                for (var index = batchStart; index < batchEnd; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (sizes[index].Width > 0 && sizes[index].Height > 0)
                        continue;

                    if (!dimensions.TryGetValue(paths[index], out var dimension)
                        || dimension.Width <= 0
                        || dimension.Height <= 0)
                    {
                        continue;
                    }

                    sizes[index] = new ImageDisplayItemSize(dimension.Width, dimension.Height);
                    dimensionHitCount++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var geometryIndex = ImageDisplayGeometryIndex.Build(sizes, options);
            cancellationToken.ThrowIfCancellationRequested();

            return new ContinuousDisplayGeometrySnapshot(paths, sizes, geometryIndex, dimensionHitCount);
        }, CancellationToken.None).ConfigureAwait(false);
    }
}
