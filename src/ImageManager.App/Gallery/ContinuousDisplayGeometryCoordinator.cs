using System.Collections.Concurrent;
using System.Diagnostics;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Gallery;

/// <summary>
/// 连续展示模式下的几何快照构建、窗口缩放重排、增量删除与视频尺寸后台修复协作者。
/// </summary>
public sealed class ContinuousDisplayGeometryCoordinator
{
    private readonly IImageMetaRepository _metaRepo;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IVideoService? _videoService;
    private readonly IDispatcher _dispatcher;
    private readonly Func<IReadOnlyList<string>> _getActiveFileList;
    private readonly Func<string[], IReadOnlyDictionary<string, (int Width, int Height)>> _getKnownSortDimensions;
    private readonly Func<long> _getDisplayFilterVersion;
    private readonly Func<string> _getWaterfallMode;
    private readonly Func<double> _getThumbnailBaseWidth;
    private readonly Func<double> _getGridAspectRatio;
    private readonly Func<ImageDisplayMode> _getDisplayMode;
    private readonly Func<int> _getVisibleRangeStartIndex;
    private readonly Func<ContinuousDisplayGeometrySnapshot?> _getSnapshot;
    private readonly Action<ContinuousDisplayGeometrySnapshot?> _setSnapshot;
    private readonly Action<ImageDisplayGeometryIndex?> _setGeometryIndex;
    private readonly Func<ContinuousImageItemSource?> _getItemSource;
    private readonly Action<ContinuousImageItemSource?> _setItemSource;
    private readonly Action<bool> _setIsBuilding;
    private readonly Action _cancelViewportThumbnailLoad;
    private readonly Action _invalidateContinuousThumbnailRanges;
    private readonly Func<string, List<string>> _getTagsForFile;
    private readonly Action<ImageViewItem> _populateMediaIdentity;
    private readonly Func<string?, bool> _isFileSelected;
    private readonly Func<Func<int, Task>?> _getRefreshRequested;

    private readonly ContinuousDisplayGeometryBuilder _builder = new();
    private CancellationTokenSource? _geometryCts;
    private CancellationTokenSource? _dimensionRepairCts;
    private readonly ConcurrentDictionary<string, (int Width, int Height)> _resolvedDimensions =
        new(StringComparer.OrdinalIgnoreCase);
    private int _version;

    public ContinuousDisplayGeometryCoordinator(
        IImageMetaRepository metaRepo,
        IThumbnailCacheService thumbCache,
        IVideoService? videoService,
        IDispatcher dispatcher,
        Func<IReadOnlyList<string>> getActiveFileList,
        Func<string[], IReadOnlyDictionary<string, (int Width, int Height)>> getKnownSortDimensions,
        Func<long> getDisplayFilterVersion,
        Func<string> getWaterfallMode,
        Func<double> getThumbnailBaseWidth,
        Func<double> getGridAspectRatio,
        Func<ImageDisplayMode> getDisplayMode,
        Func<int> getVisibleRangeStartIndex,
        Func<ContinuousDisplayGeometrySnapshot?> getSnapshot,
        Action<ContinuousDisplayGeometrySnapshot?> setSnapshot,
        Action<ImageDisplayGeometryIndex?> setGeometryIndex,
        Func<ContinuousImageItemSource?> getItemSource,
        Action<ContinuousImageItemSource?> setItemSource,
        Action<bool> setIsBuilding,
        Action cancelViewportThumbnailLoad,
        Action invalidateContinuousThumbnailRanges,
        Func<string, List<string>> getTagsForFile,
        Action<ImageViewItem> populateMediaIdentity,
        Func<string?, bool> isFileSelected,
        Func<Func<int, Task>?> getRefreshRequested)
    {
        _metaRepo = metaRepo;
        _thumbCache = thumbCache;
        _videoService = videoService;
        _dispatcher = dispatcher;
        _getActiveFileList = getActiveFileList;
        _getKnownSortDimensions = getKnownSortDimensions;
        _getDisplayFilterVersion = getDisplayFilterVersion;
        _getWaterfallMode = getWaterfallMode;
        _getThumbnailBaseWidth = getThumbnailBaseWidth;
        _getGridAspectRatio = getGridAspectRatio;
        _getDisplayMode = getDisplayMode;
        _getVisibleRangeStartIndex = getVisibleRangeStartIndex;
        _getSnapshot = getSnapshot;
        _setSnapshot = setSnapshot;
        _setGeometryIndex = setGeometryIndex;
        _getItemSource = getItemSource;
        _setItemSource = setItemSource;
        _setIsBuilding = setIsBuilding;
        _cancelViewportThumbnailLoad = cancelViewportThumbnailLoad;
        _invalidateContinuousThumbnailRanges = invalidateContinuousThumbnailRanges;
        _getTagsForFile = getTagsForFile;
        _populateMediaIdentity = populateMediaIdentity;
        _isFileSelected = isFileSelected;
        _getRefreshRequested = getRefreshRequested;
    }

    public Task<bool> PrepareAsync(double containerWidth, CancellationToken cancellationToken = default)
        => _dispatcher.InvokeAsync(() => PrepareCoreAsync(containerWidth, cancellationToken));

    /// <summary>
    /// Reflows an already published continuous result for a new viewport width.
    /// Reuses frozen paths, sizes, and item source without clearing visible thumbnails or querying SQLite.
    /// </summary>
    public async Task<bool> ReflowAsync(double containerWidth, CancellationToken cancellationToken = default)
    {
        var snapshot = _getSnapshot();
        var source = _getItemSource();
        if (snapshot is null || source is null || !double.IsFinite(containerWidth) || containerWidth <= 0)
            return false;

        var options = snapshot.GeometryIndex.Options with
        {
            ContainerWidth = containerWidth,
            ThumbnailBaseWidth = _getThumbnailBaseWidth(),
            GridAspectRatio = _getGridAspectRatio()
        };
        var geometry = await Task.Run(
            () => ImageDisplayGeometryIndex.Build(snapshot.Sizes, options), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        return await _dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(snapshot, _getSnapshot()) ||
                !ReferenceEquals(source, _getItemSource()))
            {
                return false;
            }

            _setGeometryIndex(geometry);
            return true;
        });
    }

    public void Invalidate()
    {
        ++_version;
        _geometryCts?.Cancel();
        _geometryCts = null;
        _dimensionRepairCts?.Cancel();
        _dimensionRepairCts = null;
        _cancelViewportThumbnailLoad();
        _setIsBuilding(false);

        _getItemSource()?.ClearCache();
        _setItemSource(null);
        _setSnapshot(null);
        _setGeometryIndex(null);
    }

    public void CancelWorkPreservingSource()
    {
        ++_version;
        _geometryCts?.Cancel();
        _geometryCts = null;
        _dimensionRepairCts?.Cancel();
        _dimensionRepairCts = null;
        _setIsBuilding(false);
    }

    public async Task<bool> ApplyDeletionAsync(
        ContinuousImageItemSource source,
        ContinuousDisplayGeometrySnapshot snapshot,
        HashSet<string> deletedPaths)
    {
        var activeFiles = _getActiveFileList();
        var remainingPaths = snapshot.Paths
            .Where(path => !deletedPaths.Contains(path))
            .ToArray();
        var remainingSizes = snapshot.Paths
            .Select((path, index) => (path, index))
            .Where(entry => !deletedPaths.Contains(entry.path))
            .Select(entry => snapshot.Sizes[entry.index])
            .ToArray();

        if (snapshot.Paths.Count != source.Count || remainingPaths.Length != remainingSizes.Length ||
            !remainingPaths.SequenceEqual(activeFiles, StringComparer.OrdinalIgnoreCase))
            return false;

        var requestVersion = _version;
        var options = snapshot.GeometryIndex.Options;
        var geometry = await Task.Run(
            () => ImageDisplayGeometryIndex.Build(remainingSizes, options));

        if (requestVersion != _version ||
            !ReferenceEquals(snapshot, _getSnapshot()) ||
            !ReferenceEquals(source, _getItemSource()) ||
            !ReferenceEquals(activeFiles, _getActiveFileList()) ||
            _getDisplayMode() != ImageDisplayMode.Continuous)
            return false;

        source.RemovePaths(deletedPaths);
        if (source.Count != remainingPaths.Length)
            return false;

        _invalidateContinuousThumbnailRanges();

        var dimensionHitCount = remainingSizes.Count(size => size.Width > 1 && size.Height > 1);
        _setSnapshot(new ContinuousDisplayGeometrySnapshot(remainingPaths, remainingSizes, geometry, dimensionHitCount));
        _setGeometryIndex(geometry);
        return true;
    }

    private async Task<bool> PrepareCoreAsync(double containerWidth, CancellationToken cancellationToken)
    {
        Invalidate();
        var activeFiles = _getActiveFileList();
        if (activeFiles.Count == 0 || !double.IsFinite(containerWidth) || containerWidth <= 0)
            return false;

        var requestVersion = _version;
        var displayFilterVersion = _getDisplayFilterVersion();
        var sourcePaths = activeFiles.ToArray();
        var sortDimensions = _getKnownSortDimensions(sourcePaths);
        var options = new ImageDisplayGeometryOptions(
            ToImageDisplayLayoutMode(_getWaterfallMode()),
            containerWidth,
            _getThumbnailBaseWidth(),
            _getGridAspectRatio());
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _geometryCts = cts;
        _setIsBuilding(true);
        var cachedDimensionRepairs = new ConcurrentDictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
        var unresolvedVideoPaths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var geometryStopwatch = Stopwatch.StartNew();
            var snapshot = await _builder.BuildAsync(
                sourcePaths,
                options,
                (paths, token) => LoadMissingDimensionsAsync(paths, cachedDimensionRepairs, unresolvedVideoPaths, token),
                cts.Token,
                sortDimensions).ConfigureAwait(false);

            if (cts.IsCancellationRequested
                || requestVersion != _version
                || displayFilterVersion != _getDisplayFilterVersion())
            {
                return false;
            }

            var published = await _dispatcher.InvokeAsync(() =>
            {
                if (cts.IsCancellationRequested
                    || requestVersion != _version
                    || displayFilterVersion != _getDisplayFilterVersion())
                {
                    return false;
                }

                var previousSource = _getItemSource();
                _setSnapshot(snapshot);
                _setGeometryIndex(snapshot.GeometryIndex);
                _setItemSource(new ContinuousImageItemSource(
                    snapshot.Paths,
                    snapshot.Sizes,
                    _getTagsForFile,
                    item =>
                    {
                        _populateMediaIdentity(item);
                        item.IsSelected = _isFileSelected(item.FilePath);
                    }));
                previousSource?.ClearCache();
                return true;
            }).ConfigureAwait(false);

            if (!published)
                return false;

            PerfLogger.Log(
                $"[SortPerf] continuous_geometry_ms={geometryStopwatch.ElapsedMilliseconds} count={snapshot.Paths.Count} known_dimensions={sortDimensions.Count}");

            if (cachedDimensionRepairs.Count > 0)
                _ = PersistCachedDimensionsAsync(cachedDimensionRepairs);

            if (unresolvedVideoPaths.Count > 0)
            {
                var repairPaths = unresolvedVideoPaths.Keys.ToArray();
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!cts.IsCancellationRequested
                        && requestVersion == _version
                        && displayFilterVersion == _getDisplayFilterVersion()
                        && _getDisplayMode() == ImageDisplayMode.Continuous)
                    {
                        StartVideoDimensionRepair(repairPaths, requestVersion, displayFilterVersion);
                    }
                }).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Continuous display geometry build failed: {ex}");
            return false;
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(_geometryCts, cts) && requestVersion == _version)
                {
                    _geometryCts = null;
                    _setIsBuilding(false);
                }
            }).ConfigureAwait(false);

            cts.Dispose();
        }
    }

    private async Task<Dictionary<string, (int Width, int Height)>> LoadMissingDimensionsAsync(
        IReadOnlyList<string> paths,
        ConcurrentDictionary<string, (int Width, int Height)> cachedDimensionRepairs,
        ConcurrentDictionary<string, byte> unresolvedVideoPaths,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dimensions = await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            var result = await _metaRepo.GetDimensionsByPathsAsync(paths.ToList()).ConfigureAwait(false);
            foreach (var path in paths.Where(path => result.TryGetValue(path, out var size) && !HasUsableDimensions(size)).ToArray())
                result.Remove(path);

            foreach (var path in paths)
            {
                if ((!result.TryGetValue(path, out var existing) || !HasUsableDimensions(existing))
                    && _resolvedDimensions.TryGetValue(path, out var resolvedSize)
                    && HasUsableDimensions(resolvedSize))
                {
                    result[path] = resolvedSize;
                }
            }

            var missingPaths = paths
                .Where(path => !result.TryGetValue(path, out var size) || !HasUsableDimensions(size))
                .ToArray();
            if (missingPaths.Length > 0)
            {
                var cachedDimensions = await _thumbCache
                    .GetCachedDimensionsAsync(missingPaths, token)
                    .ConfigureAwait(false);
                foreach (var (path, size) in cachedDimensions.Where(pair => HasUsableDimensions(pair.Value)))
                {
                    result[path] = size;
                    cachedDimensionRepairs[path] = size;
                }

                foreach (var path in missingPaths)
                {
                    if (!FileTypeConstants.IsVideoFile(path))
                        continue;
                    if (result.TryGetValue(path, out var size) && HasUsableDimensions(size))
                        continue;
                    unresolvedVideoPaths.TryAdd(path, 0);
                }
            }

            token.ThrowIfCancellationRequested();
            return result;
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return dimensions;
    }

    private async Task PersistCachedDimensionsAsync(IReadOnlyDictionary<string, (int Width, int Height)> dimensions)
    {
        try
        {
            await _metaRepo.UpdateDimensionsByPathsAsync(dimensions).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Cached dimension persistence failed: {ex.Message}");
        }
    }

    private void StartVideoDimensionRepair(IReadOnlyCollection<string> paths, long requestVersion, long displayFilterVersion)
    {
        _dimensionRepairCts?.Cancel();
        var cts = new CancellationTokenSource();
        _dimensionRepairCts = cts;
        _ = RepairVideoDimensionsAsync(paths, requestVersion, displayFilterVersion, cts);
    }

    private async Task RepairVideoDimensionsAsync(
        IReadOnlyCollection<string> paths,
        long requestVersion,
        long displayFilterVersion,
        CancellationTokenSource cts)
    {
        if (_videoService == null)
            return;

        try
        {
            var videoService = _videoService;
            var resolved = new ConcurrentDictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
            await Parallel.ForEachAsync(
                paths,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cts.Token },
                async (path, token) =>
                {
                    var size = await videoService.TryGetDisplayDimensionsAsync(path, token).ConfigureAwait(false);
                    if (size is { Width: > 1, Height: > 1 })
                        resolved[path] = size.Value;
                }).ConfigureAwait(false);

            if (resolved.Count == 0 || cts.IsCancellationRequested)
                return;

            foreach (var (path, size) in resolved)
                _resolvedDimensions[path] = size;

            await _metaRepo.UpdateDimensionsByPathsAsync(resolved).ConfigureAwait(false);
            if (cts.IsCancellationRequested ||
                requestVersion != _version ||
                displayFilterVersion != _getDisplayFilterVersion() ||
                _getDisplayMode() != ImageDisplayMode.Continuous)
            {
                return;
            }

            await _dispatcher.InvokeAsync(async () =>
            {
                if (cts.IsCancellationRequested ||
                    requestVersion != _version ||
                    displayFilterVersion != _getDisplayFilterVersion() ||
                    _getDisplayMode() != ImageDisplayMode.Continuous)
                {
                    return;
                }

                if (_getRefreshRequested() is { } refresh)
                    await refresh(Math.Max(0, _getVisibleRangeStartIndex())).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Continuous video dimension repair failed: {ex}");
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(_dimensionRepairCts, cts))
                    _dimensionRepairCts = null;
            }).ConfigureAwait(false);
            cts.Dispose();
        }
    }

    private static bool HasUsableDimensions((int Width, int Height) size) =>
        size.Width > 1 && size.Height > 1;

    private static ImageDisplayLayoutMode ToImageDisplayLayoutMode(string? waterfallMode) =>
        waterfallMode switch
        {
            "Vertical" => ImageDisplayLayoutMode.Vertical,
            "Horizontal" => ImageDisplayLayoutMode.Horizontal,
            _ => ImageDisplayLayoutMode.None
        };
}
