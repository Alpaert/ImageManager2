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
/// 连续展示模式下的几何快照构建、窗口缩放重排、增量删除与图片/视频尺寸修复协作者。
/// </summary>
public sealed class ContinuousDisplayGeometryCoordinator
{
    private readonly IImageMetaRepository _metaRepo;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly ContinuousMediaDimensionProber _dimensionProber;
    private readonly IDispatcher _dispatcher;
    private readonly Func<IReadOnlyList<string>> _getActiveFileList;
    private readonly Func<string[], IReadOnlyDictionary<string, (int Width, int Height)>> _getKnownSortDimensions;
    private readonly Func<long> _getDisplayFilterVersion;
    private readonly Func<string> _getWaterfallMode;
    private readonly Func<double> _getThumbnailBaseWidth;
    private readonly Func<double> _getGridAspectRatio;
    private readonly Func<ImageDisplayMode> _getDisplayMode;
    private readonly Func<ContinuousDisplayGeometrySnapshot?> _getSnapshot;
    private readonly Action<ContinuousDisplayGeometrySnapshot?> _setSnapshot;
    private readonly Func<ImageDisplayGeometryIndex?>? _getGeometryIndex;
    private readonly Action<ImageDisplayGeometryIndex?> _setGeometryIndex;
    private readonly Func<ContinuousImageItemSource?> _getItemSource;
    private readonly Action<ContinuousImageItemSource?> _setItemSource;
    private readonly Action<bool> _setIsBuilding;
    private readonly Action _cancelViewportThumbnailLoad;
    private readonly Action _invalidateContinuousThumbnailRanges;
    private readonly Func<string, List<string>> _getTagsForFile;
    private readonly Action<ImageViewItem> _populateMediaIdentity;
    private readonly Func<string?, bool> _isFileSelected;
    private readonly Action? _onBeforeInPlaceGeometryUpdate;
    private readonly Action? _onAfterInPlaceGeometryUpdate;
    private readonly Func<bool>? _getKeepPadding;

    private readonly ContinuousDisplayGeometryBuilder _builder = new();
    private CancellationTokenSource? _geometryCts;
    private CancellationTokenSource? _dimensionRepairCts;
    private Task? _dimensionRepairTask;
    private readonly ConcurrentDictionary<string, (int Width, int Height)> _resolvedDimensions =
        new(StringComparer.OrdinalIgnoreCase);
    private int _version;

    internal Task? ActiveDimensionRepairTask => _dimensionRepairTask;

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
        Func<Func<int, Task>?> getRefreshRequested,
        Func<ImageDisplayGeometryIndex?>? getGeometryIndex = null,
        Action? onBeforeInPlaceGeometryUpdate = null,
        Action? onAfterInPlaceGeometryUpdate = null,
        int inlineImageProbeLimit = ContinuousMediaDimensionProber.DefaultInlineImageProbeLimit,
        int inlineImageProbeBudgetMs = ContinuousMediaDimensionProber.DefaultInlineImageProbeBudgetMs,
        int backgroundDimensionBatchSize = ContinuousMediaDimensionProber.DefaultBackgroundBatchSize,
        Func<bool>? getKeepPadding = null)
    {
        _metaRepo = metaRepo;
        _thumbCache = thumbCache;
        _dimensionProber = new ContinuousMediaDimensionProber(
            thumbCache, videoService, inlineImageProbeLimit, inlineImageProbeBudgetMs, backgroundDimensionBatchSize);
        _dispatcher = dispatcher;
        _getActiveFileList = getActiveFileList;
        _getKnownSortDimensions = getKnownSortDimensions;
        _getDisplayFilterVersion = getDisplayFilterVersion;
        _getWaterfallMode = getWaterfallMode;
        _getThumbnailBaseWidth = getThumbnailBaseWidth;
        _getGridAspectRatio = getGridAspectRatio;
        _getDisplayMode = getDisplayMode;
        _ = getVisibleRangeStartIndex;
        _getSnapshot = getSnapshot;
        _setSnapshot = setSnapshot;
        _getGeometryIndex = getGeometryIndex;
        _setGeometryIndex = setGeometryIndex;
        _getItemSource = getItemSource;
        _setItemSource = setItemSource;
        _setIsBuilding = setIsBuilding;
        _cancelViewportThumbnailLoad = cancelViewportThumbnailLoad;
        _invalidateContinuousThumbnailRanges = invalidateContinuousThumbnailRanges;
        _getTagsForFile = getTagsForFile;
        _populateMediaIdentity = populateMediaIdentity;
        _isFileSelected = isFileSelected;
        _ = getRefreshRequested;
        _onBeforeInPlaceGeometryUpdate = onBeforeInPlaceGeometryUpdate;
        _onAfterInPlaceGeometryUpdate = onAfterInPlaceGeometryUpdate;
        _getKeepPadding = getKeepPadding;
    }

    public Task<bool> PrepareAsync(
        double containerWidth,
        CancellationToken cancellationToken = default,
        bool preserveExistingUntilReady = false)
        => _dispatcher.InvokeAsync(() => PrepareCoreAsync(containerWidth, cancellationToken, preserveExistingUntilReady));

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
            GridAspectRatio = _getGridAspectRatio(),
            KeepPadding = _getKeepPadding?.Invoke() ?? false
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

            _setSnapshot(snapshot.WithUpdatedGeometry(geometry));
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
        _dimensionRepairTask = null;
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
        _dimensionRepairTask = null;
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
        var currentSnapshot = _getSnapshot();
        if (currentSnapshot is null || !currentSnapshot.HasSameData(snapshot))
            return false;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var options = ResolveCurrentGeometryOptions(currentSnapshot);
            var geometry = await Task.Run(
                () => ImageDisplayGeometryIndex.Build(remainingSizes, options));

            var latestSnapshot = _getSnapshot();
            if (requestVersion != _version ||
                latestSnapshot is null ||
                !latestSnapshot.HasSameData(snapshot) ||
                !ReferenceEquals(source, _getItemSource()) ||
                !ReferenceEquals(activeFiles, _getActiveFileList()) ||
                _getDisplayMode() != ImageDisplayMode.Continuous)
                return false;

            if (ResolveCurrentGeometryOptions(latestSnapshot) != options)
            {
                currentSnapshot = latestSnapshot;
                continue;
            }

            source.RemovePaths(deletedPaths);
            if (source.Count != remainingPaths.Length)
                return false;

            _invalidateContinuousThumbnailRanges();

            var dimensionHitCount = remainingSizes.Count(size => size.Width > 1 && size.Height > 1);
            _setSnapshot(new ContinuousDisplayGeometrySnapshot(remainingPaths, remainingSizes, geometry, dimensionHitCount));
            _setGeometryIndex(geometry);
            return true;
        }

        return false;
    }

    private ImageDisplayGeometryOptions ResolveCurrentGeometryOptions(ContinuousDisplayGeometrySnapshot snapshot)
    {
        var baseOptions = _getGeometryIndex?.Invoke()?.Options ?? snapshot.GeometryIndex.Options;
        return baseOptions with
        {
            ThumbnailBaseWidth = _getThumbnailBaseWidth(),
            GridAspectRatio = _getGridAspectRatio(),
            KeepPadding = _getKeepPadding?.Invoke() ?? false
        };
    }

    private async Task<bool> PrepareCoreAsync(
        double containerWidth,
        CancellationToken cancellationToken,
        bool preserveExistingUntilReady)
    {
        var activeFiles = _getActiveFileList();
        if (!preserveExistingUntilReady || activeFiles.Count == 0)
            Invalidate();
        else
            CancelWorkPreservingSource();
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
            _getGridAspectRatio(),
            _getKeepPadding?.Invoke() ?? false);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _geometryCts = cts;
        _setIsBuilding(true);
        var cachedDimensionRepairs = new ConcurrentDictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
        var unresolvedImagePaths = new ConcurrentQueue<string>();
        var unresolvedVideoPaths = new ConcurrentQueue<string>();
        var inlineProbeSession = new InlineImageProbeSession();
        var needsAspectRatio = options.Mode != ImageDisplayLayoutMode.None;

        try
        {
            var geometryStopwatch = Stopwatch.StartNew();
            var snapshot = await _builder.BuildAsync(
                sourcePaths,
                options,
                (paths, token) => LoadMissingDimensionsAsync(
                    paths,
                    needsAspectRatio,
                    inlineProbeSession,
                    cachedDimensionRepairs,
                    unresolvedImagePaths,
                    unresolvedVideoPaths,
                    token),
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
                Dictionary<string, (byte[] Bytes, string? Version)>? reusableThumbnails = null;
                if (preserveExistingUntilReady && previousSource is not null)
                {
                    foreach (var cachedItem in previousSource.GetAllCachedItems())
                    {
                        if (cachedItem.ThumbnailData is { Length: > 0 } bytes && !cachedItem.IsRefreshingThumbnail)
                        {
                            reusableThumbnails ??= new(StringComparer.OrdinalIgnoreCase);
                            reusableThumbnails.TryAdd(cachedItem.FilePath, (bytes, cachedItem.ThumbnailVersion));
                        }
                    }
                }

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
                        if (reusableThumbnails is not null &&
                            reusableThumbnails.TryGetValue(item.FilePath, out var cached))
                        {
                            item.ThumbnailData = cached.Bytes;
                            item.ThumbnailVersion = cached.Version;
                            item.IsLoaded = true;
                            item.IsLoading = false;
                            item.HasNoPreview = false;
                        }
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

            var imageRepairPaths = unresolvedImagePaths.IsEmpty
                ? Array.Empty<string>()
                : unresolvedImagePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var videoRepairPaths = unresolvedVideoPaths.IsEmpty
                ? Array.Empty<string>()
                : unresolvedVideoPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            if (imageRepairPaths.Length > 0 || videoRepairPaths.Length > 0)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!cts.IsCancellationRequested
                        && requestVersion == _version
                        && displayFilterVersion == _getDisplayFilterVersion()
                        && _getDisplayMode() == ImageDisplayMode.Continuous)
                    {
                        StartMediaDimensionRepair(imageRepairPaths, videoRepairPaths, requestVersion, displayFilterVersion);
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
        bool needsAspectRatio,
        InlineImageProbeSession inlineProbeSession,
        ConcurrentDictionary<string, (int Width, int Height)> cachedDimensionRepairs,
        ConcurrentQueue<string> unresolvedImagePaths,
        ConcurrentQueue<string> unresolvedVideoPaths,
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
                    _resolvedDimensions[path] = size;
                    cachedDimensionRepairs[path] = size;
                }

                if (needsAspectRatio)
                {
                    var candidateImages = new List<string>();
                    foreach (var path in missingPaths)
                    {
                        if (result.TryGetValue(path, out var size) && HasUsableDimensions(size))
                            continue;
                        if (FileTypeConstants.IsImageFile(path))
                            candidateImages.Add(path);
                        else if (FileTypeConstants.IsVideoFile(path) && !_dimensionProber.ShouldSkipFailedProbe(path))
                            unresolvedVideoPaths.Enqueue(path);
                    }

                    if (candidateImages.Count > 0)
                    {
                        _dimensionProber.ProbeImagesInline(
                            candidateImages,
                            inlineProbeSession,
                            result,
                            cachedDimensionRepairs,
                            _resolvedDimensions,
                            unresolvedImagePaths,
                            token);
                    }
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

    private void StartMediaDimensionRepair(
        IReadOnlyList<string> imagePaths,
        IReadOnlyList<string> videoPaths,
        long requestVersion,
        long displayFilterVersion)
    {
        _dimensionRepairCts?.Cancel();
        var cts = new CancellationTokenSource();
        _dimensionRepairCts = cts;
        // Always offload onto the ThreadPool so synchronous image-header probes
        // never run on the UI dispatcher thread before yielding.
        _dimensionRepairTask = Task.Run(
            () => RepairMediaDimensionsAsync(imagePaths, videoPaths, requestVersion, displayFilterVersion, cts),
            CancellationToken.None);
    }

    private async Task RepairMediaDimensionsAsync(
        IReadOnlyList<string> imagePaths,
        IReadOnlyList<string> videoPaths,
        long requestVersion,
        long displayFilterVersion,
        CancellationTokenSource cts)
    {
        try
        {
            var batchSize = _dimensionProber.BackgroundBatchSize;
            for (var start = 0; start < imagePaths.Count; start += batchSize)
            {
                if (!IsRepairStillCurrent(cts, requestVersion, displayFilterVersion))
                    return;

                var chunk = SlicePaths(imagePaths, start, batchSize);
                var resolved = await _dimensionProber
                    .ProbeImagesBackgroundAsync(chunk, cts.Token)
                    .ConfigureAwait(false);
                if (resolved.Count > 0)
                    await PublishRepairedDimensionsAsync(resolved, requestVersion, displayFilterVersion, cts).ConfigureAwait(false);
            }

            for (var start = 0; start < videoPaths.Count; start += batchSize)
            {
                if (!IsRepairStillCurrent(cts, requestVersion, displayFilterVersion))
                    return;

                var chunk = SlicePaths(videoPaths, start, batchSize);
                var resolved = await _dimensionProber
                    .ProbeVideosBackgroundAsync(chunk, cts.Token)
                    .ConfigureAwait(false);
                if (resolved.Count > 0)
                    await PublishRepairedDimensionsAsync(resolved, requestVersion, displayFilterVersion, cts).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Continuous media dimension repair failed: {ex}");
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(_dimensionRepairCts, cts))
                {
                    _dimensionRepairCts = null;
                    _dimensionRepairTask = null;
                }
            }).ConfigureAwait(false);
            cts.Dispose();
        }
    }

    private async Task PublishRepairedDimensionsAsync(
        IReadOnlyDictionary<string, (int Width, int Height)> resolved,
        long requestVersion,
        long displayFilterVersion,
        CancellationTokenSource cts)
    {
        if (resolved.Count == 0 || cts.IsCancellationRequested)
            return;

        foreach (var (path, size) in resolved)
            _resolvedDimensions[path] = size;

        await PersistCachedDimensionsAsync(resolved).ConfigureAwait(false);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (!IsRepairStillCurrent(cts, requestVersion, displayFilterVersion))
                return;

            var current = await _dispatcher.InvokeAsync<(ContinuousDisplayGeometrySnapshot? Snapshot, ContinuousImageItemSource? Source, ImageDisplayGeometryOptions Options)>(() =>
            {
                if (!IsRepairStillCurrent(cts, requestVersion, displayFilterVersion))
                    return (null, null, default);

                var snap = _getSnapshot();
                var src = _getItemSource();
                if (snap is null || src is null || snap.Paths.Count != src.Count)
                    return (null, null, default);

                var activeOptions = _getGeometryIndex?.Invoke()?.Options ?? snap.GeometryIndex.Options;
                return (snap, src, activeOptions);
            }).ConfigureAwait(false);

            if (current.Snapshot is null || current.Source is null)
                return;

            var buildResult = await Task.Run<(bool Changed, ImageDisplayItemSize[] Sizes, ImageDisplayGeometryIndex? Geometry, int HitCount)>(() =>
            {
                var updatedSizes = new ImageDisplayItemSize[current.Snapshot.Paths.Count];
                var changed = false;
                var hitCount = 0;
                for (var i = 0; i < current.Snapshot.Paths.Count; i++)
                {
                    var size = current.Snapshot.Sizes[i];
                    if (resolved.TryGetValue(current.Snapshot.Paths[i], out var next) &&
                        HasUsableDimensions(next) &&
                        (!HasUsableDimensions(size) ||
                         Math.Abs(size.Width - next.Width) >= 1 ||
                         Math.Abs(size.Height - next.Height) >= 1))
                    {
                        size = new ImageDisplayItemSize(next.Width, next.Height);
                        changed = true;
                    }

                    updatedSizes[i] = size;
                    if (HasUsableDimensions(size))
                        hitCount++;
                }

                if (!changed)
                    return (false, updatedSizes, null, hitCount);

                var geometry = ImageDisplayGeometryIndex.Build(updatedSizes, current.Options);
                return (true, updatedSizes, geometry, hitCount);
            }, cts.Token).ConfigureAwait(false);

            if (!buildResult.Changed || buildResult.Geometry is null)
                return;

            var retryNeeded = await _dispatcher.InvokeAsync(() =>
            {
                var latestSnapshot = _getSnapshot();
                if (!IsRepairStillCurrent(cts, requestVersion, displayFilterVersion) ||
                    latestSnapshot is null ||
                    !latestSnapshot.HasSameData(current.Snapshot) ||
                    !ReferenceEquals(current.Source, _getItemSource()))
                {
                    return false;
                }

                var latestOptions = _getGeometryIndex?.Invoke()?.Options ?? latestSnapshot.GeometryIndex.Options;
                if (latestOptions != current.Options)
                    return true;

                _onBeforeInPlaceGeometryUpdate?.Invoke();
                current.Source.UpdateSizes(resolved);
                var nextSnapshot = current.Snapshot.WithUpdatedGeometry(
                    buildResult.Sizes,
                    buildResult.Geometry,
                    buildResult.HitCount);
                _setSnapshot(nextSnapshot);
                _setGeometryIndex(buildResult.Geometry);
                _onAfterInPlaceGeometryUpdate?.Invoke();
                return false;
            }).ConfigureAwait(false);

            if (!retryNeeded)
                return;
        }
    }

    private bool IsRepairStillCurrent(CancellationTokenSource cts, long requestVersion, long displayFilterVersion) =>
        !cts.IsCancellationRequested &&
        requestVersion == _version &&
        displayFilterVersion == _getDisplayFilterVersion() &&
        _getDisplayMode() == ImageDisplayMode.Continuous;

    private static IReadOnlyList<string> SlicePaths(IReadOnlyList<string> paths, int start, int count)
    {
        var take = Math.Min(count, paths.Count - start);
        if (start == 0 && take == paths.Count)
            return paths;
        var slice = new string[take];
        for (var i = 0; i < take; i++)
            slice[i] = paths[start + i];
        return slice;
    }

    private static bool HasUsableDimensions((int Width, int Height) size) =>
        size.Width > 1 && size.Height > 1;

    private static bool HasUsableDimensions(ImageDisplayItemSize size) =>
        double.IsFinite(size.Width) && double.IsFinite(size.Height) && size.Width > 1 && size.Height > 1;

    private static ImageDisplayLayoutMode ToImageDisplayLayoutMode(string? waterfallMode) =>
        waterfallMode switch
        {
            "Vertical" => ImageDisplayLayoutMode.Vertical,
            "Horizontal" => ImageDisplayLayoutMode.Horizontal,
            _ => ImageDisplayLayoutMode.None
        };
}
