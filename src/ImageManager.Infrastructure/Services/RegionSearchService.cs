using System.Diagnostics;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Imaging;
using ImageManager.Infrastructure.Services.Inference;
using SkiaSharp;

namespace ImageManager.Infrastructure.Services;

public sealed class RegionSearchService(
    IImageEmbeddingRepository embeddings,
    ImageEmbeddingRepository pixaiRepository,
    SscdEmbeddingService sscd,
    PixaiTagService pixai,
    string modelsRoot,
    RegionCandidateSnapshotCache? snapshots = null,
    ISidecarVectorStore? sidecarStore = null,
    IImageMetaReadRepository? metaRepository = null,
    ISearchScopeResolver? scopeResolver = null) : IRegionSearchService
{
    private const int PixaiDimension = 1024;
    private const long MaximumRegionSourcePixels = 32_000_000;

    public bool SupportsIdScopeSearch => sidecarStore is not null && scopeResolver is not null;

    public IDisposable? BeginSession() => pixai.BeginSearchSession();

    public async Task<RegionSearchResponse> SearchInScopeAsync(
        string imagePath,
        ImageRegion? region,
        SearchIdScope scope,
        RegionSearchMode mode,
        int limit,
        CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ct.ThrowIfCancellationRequested();

        if (!SupportsIdScopeSearch)
            throw new InvalidOperationException("ID-scope region search requires ISidecarVectorStore and ISearchScopeResolver.");

        var model = ResolveCandidateModel(mode);
        var isOriginal = mode == RegionSearchMode.FindOriginal;

        var effectiveScope = scope;
        if (!isOriginal)
        {
            var excludedId = await scopeResolver!.GetImageIdByPathAsync(imagePath, ct);
            if (excludedId is { } id)
                effectiveScope = scope.Excluding(id);
        }

        var candidateCount = effectiveScope.EffectiveCount;
        if (effectiveScope.IsEmpty || limit == 0)
        {
            AppLogger.Info($"RegionSearch.Ranked mode={mode} backend=idScope rankMs=0 totalMs={watch.ElapsedMilliseconds}");
            return new RegionSearchResponse([], 0, candidateCount);
        }

        var prepWatch = Stopwatch.StartNew();
        await sidecarStore!.EnsureSyncedFromDatabaseAsync(model.Key, model.Version, model.Dimension, ct);
        AppLogger.Info($"RegionSearch.SidecarReady mode={mode} backend=idScope scopedIds={candidateCount} syncMs={prepWatch.ElapsedMilliseconds}");

        var query = await EncodeQueryVectorAsync(imagePath, region, model, mode, isOriginal, watch, ct);

        var rankWatch = Stopwatch.StartNew();
        var allowedSet = effectiveScope.ToAllowedSet();
        var maxCap = allowedSet is not null ? allowedSet.Count : int.MaxValue;
        var fetchLimit = Math.Min(maxCap, Math.Max(limit * 4, 200));
        SidecarVectorSearchResult searchResult;
        List<SimilaritySearchResult> validatedResults;
        long fileCheckMs;
        int checkedFiles;

        while (true)
        {
            searchResult = await sidecarStore.SearchTopKAsync(
                model.Key, model.Version, model.Dimension, query, allowedSet, fetchLimit, ct);

            var fileCheckWatch = Stopwatch.StartNew();
            var matchIds = searchResult.Matches.Select(m => m.ImageMetaId).ToArray();
            var idToPath = await scopeResolver!.GetPathsByIdsAsync(matchIds, ct);

            validatedResults = new List<SimilaritySearchResult>(Math.Min(limit, searchResult.Matches.Count));
            checkedFiles = 0;

            foreach (var match in searchResult.Matches)
            {
                ct.ThrowIfCancellationRequested();
                if (!idToPath.TryGetValue(match.ImageMetaId, out var path))
                    continue;

                checkedFiles++;
                if (!MatchesFileState(path, match.SourceFileSize, match.SourceLastWriteTicks))
                    continue;

                validatedResults.Add(new SimilaritySearchResult(path, match.Score));
                if (validatedResults.Count >= limit)
                    break;
            }

            fileCheckMs = fileCheckWatch.ElapsedMilliseconds;
            if (validatedResults.Count >= limit ||
                searchResult.Matches.Count < fetchLimit ||
                fetchLimit >= maxCap)
            {
                break;
            }

            fetchLimit = (int)Math.Min(maxCap, (long)fetchLimit * 4);
        }

        var reportedCandidates = candidateCount > 0 ? candidateCount : searchResult.EvaluatedCount;
        AppLogger.Info(
            $"RegionSearch.Ranked mode={mode} backend=idScope twoStage={searchResult.UsedTwoStageBq1} " +
            $"evaluated={searchResult.EvaluatedCount} checkedFiles={checkedFiles} " +
            $"rankMs={rankWatch.ElapsedMilliseconds} fileCheckMs={fileCheckMs} totalMs={watch.ElapsedMilliseconds}");

        return new RegionSearchResponse(validatedResults, searchResult.EvaluatedCount, reportedCandidates);
    }

    private static RegionCandidateModel ResolveCandidateModel(RegionSearchMode mode) => mode switch
    {
        RegionSearchMode.FindOriginal => new RegionCandidateModel(
            SscdEmbeddingService.ModelKey, SscdEmbeddingService.ModelVersion, SscdEmbeddingService.Dimension),
        RegionSearchMode.SimilarContent => new RegionCandidateModel("pixai", "v0.9", PixaiDimension),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private async Task<float[]> EncodeQueryVectorAsync(
        string imagePath,
        ImageRegion? region,
        RegionCandidateModel model,
        RegionSearchMode mode,
        bool isOriginal,
        Stopwatch totalWatch,
        CancellationToken ct)
    {
        if (isOriginal && !sscd.IsAvailable)
            throw new InvalidOperationException("SSCD 模型不可用，请先安装模型。");

        float[] query;
        if (isOriginal)
        {
            using var bitmap = await Task.Run(() => region is null
                ? InferenceImageLoader.DecodeForInference(imagePath) ?? throw new InvalidDataException("无法解码查询图片。")
                : DecodeRegion(imagePath, region), ct);
            AppLogger.Info($"RegionSearch.QueryDecoded mode={mode} ms={totalWatch.ElapsedMilliseconds}");
            query = await sscd.EncodeAsync(bitmap, ct);
        }
        else
        {
            using var bitmap = await Task.Run(() => DecodePixaiQuery(imagePath, region), ct);
            AppLogger.Info($"RegionSearch.QueryDecoded mode={mode} ms={totalWatch.ElapsedMilliseconds}");
            query = await pixai.EncodeSearchRegionAsync(bitmap, Path.Combine(modelsRoot, "pixai"), ct);
        }

        AppLogger.Info($"RegionSearch.QueryEncoded mode={mode} ms={totalWatch.ElapsedMilliseconds}");
        if (!IsUsableVector(query, model.Dimension))
            throw new InvalidOperationException("无法提取查询图片的有效向量。");
        return query;
    }

    public async Task<RegionSearchResponse> SearchAsync(
        string imagePath, ImageRegion? region, IReadOnlyCollection<string> candidates,
        RegionSearchMode mode, int limit, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ct.ThrowIfCancellationRequested();
        var model = mode switch
        {
            RegionSearchMode.FindOriginal => new RegionCandidateModel(
                SscdEmbeddingService.ModelKey, SscdEmbeddingService.ModelVersion, SscdEmbeddingService.Dimension),
            RegionSearchMode.SimilarContent => new RegionCandidateModel("pixai", "v0.9", PixaiDimension),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        var isOriginal = mode == RegionSearchMode.FindOriginal;
        var queryPath = Path.GetFullPath(imagePath);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            paths.Add(Path.GetFullPath(path));
        }
        var excludedPath = isOriginal ? null : queryPath;
        var candidateCount = paths.Count - (excludedPath is not null && paths.Contains(excludedPath) ? 1 : 0);
        if (candidateCount == 0)
        {
            AppLogger.Info($"RegionSearch.Ranked mode={mode} rankMs=0 totalMs={watch.ElapsedMilliseconds}");
            return new RegionSearchResponse([], 0, 0);
        }

        if (sidecarStore is not null && metaRepository is not null)
        {
            return await SearchViaSidecarAsync(
                imagePath, region, paths, excludedPath, candidateCount, model, mode, isOriginal, limit, watch, ct);
        }

        Task<List<ImageEmbeddingRecord>> LoadRowsAsync(CancellationToken token) => isOriginal
            ? embeddings.GetValidSearchEmbeddingsByPathsAsync(model.Key, model.Version, paths, token)
            : pixaiRepository.GetPixaiSearchEmbeddingsByPathsAsync(paths, token);

        var candidateWatch = Stopwatch.StartNew();
        var loaded = await Task.Run(async () => snapshots is not null
            ? await snapshots.GetAsync(model, paths, LoadRowsAsync, ct)
            : new RegionCandidateLoadResult(RegionCandidateSnapshotCache.FilterUsableVectors(
                await LoadRowsAsync(ct), model.Dimension, ct), false), ct);
        var loadMs = candidateWatch.ElapsedMilliseconds;
        candidateWatch.Restart();
        var usable = await Task.Run(() => FilterCurrentCandidates(loaded.Rows, excludedPath, ct), ct);
        var cacheStatus = loaded.CacheHit ? "hit" : "miss";
        AppLogger.Info($"RegionSearch.CandidateCache mode={mode} status={cacheStatus} candidates={candidateCount} " +
            $"loadMs={loadMs} fileCheckMs={candidateWatch.ElapsedMilliseconds}");
        AppLogger.Info($"RegionSearch.CandidatesReady mode={mode} usable={usable.Count} ms={watch.ElapsedMilliseconds}");
        if (usable.Count == 0 || limit == 0)
        {
            AppLogger.Info($"RegionSearch.Ranked mode={mode} rankMs=0 totalMs={watch.ElapsedMilliseconds}");
            return new RegionSearchResponse([], usable.Count, candidateCount);
        }

        if (isOriginal && !sscd.IsAvailable)
            throw new InvalidOperationException("SSCD 模型不可用，请先安装模型。");

        float[] query;
        if (isOriginal)
        {
            using var bitmap = await Task.Run(() => region is null
                ? InferenceImageLoader.DecodeForInference(imagePath) ?? throw new InvalidDataException("无法解码查询图片。")
                : DecodeRegion(imagePath, region), ct);
            AppLogger.Info($"RegionSearch.QueryDecoded mode={mode} ms={watch.ElapsedMilliseconds}");
            query = await sscd.EncodeAsync(bitmap, ct);
        }
        else
        {
            using var bitmap = await Task.Run(() => DecodePixaiQuery(imagePath, region), ct);
            AppLogger.Info($"RegionSearch.QueryDecoded mode={mode} ms={watch.ElapsedMilliseconds}");
            query = await pixai.EncodeSearchRegionAsync(bitmap, Path.Combine(modelsRoot, "pixai"), ct);
        }
        AppLogger.Info($"RegionSearch.QueryEncoded mode={mode} ms={watch.ElapsedMilliseconds}");
        if (!IsUsableVector(query, model.Dimension))
            throw new InvalidOperationException("无法提取查询图片的有效向量。");

        var rankWatch = Stopwatch.StartNew();
        var results = await Task.Run(() => usable.Select(row =>
        {
            ct.ThrowIfCancellationRequested();
            return new SimilaritySearchResult(
                row.FilePath, (float)EmbeddingMath.CosineSimilarity(query, row.Embedding));
        }).OrderByDescending(result => result.Score)
            .ThenBy(result => result.FilePath, StringComparer.OrdinalIgnoreCase)
            .Take(limit).ToArray(), ct);
        AppLogger.Info($"RegionSearch.Ranked mode={mode} rankMs={rankWatch.ElapsedMilliseconds} totalMs={watch.ElapsedMilliseconds}");
        return new RegionSearchResponse(results, usable.Count, candidateCount);
    }

    private async Task<RegionSearchResponse> SearchViaSidecarAsync(
        string imagePath,
        ImageRegion? region,
        HashSet<string> candidatePaths,
        string? excludedPath,
        int candidateCount,
        RegionCandidateModel model,
        RegionSearchMode mode,
        bool isOriginal,
        int limit,
        Stopwatch totalWatch,
        CancellationToken ct)
    {
        var prepWatch = Stopwatch.StartNew();
        var filteredPaths = excludedPath is null
            ? candidatePaths.ToList()
            : candidatePaths.Where(p => !string.Equals(p, excludedPath, StringComparison.OrdinalIgnoreCase)).ToList();

        var pathToId = await metaRepository!.GetIdsByPathsAsync(filteredPaths);
        ct.ThrowIfCancellationRequested();

        var idToPath = new Dictionary<long, string>(pathToId.Count);
        var allowedIds = new HashSet<long>(pathToId.Count);
        foreach (var pair in pathToId)
        {
            idToPath[pair.Value] = pair.Key;
            allowedIds.Add(pair.Value);
        }

        await sidecarStore!.EnsureSyncedFromDatabaseAsync(model.Key, model.Version, model.Dimension, ct);
        var syncMs = prepWatch.ElapsedMilliseconds;
        AppLogger.Info($"RegionSearch.SidecarReady mode={mode} candidates={candidateCount} mappedIds={allowedIds.Count} syncMs={syncMs}");

        if (allowedIds.Count == 0 || limit == 0)
            return new RegionSearchResponse([], 0, candidateCount);

        if (isOriginal && !sscd.IsAvailable)
            throw new InvalidOperationException("SSCD 模型不可用，请先安装模型。");

        float[] query;
        if (isOriginal)
        {
            using var bitmap = await Task.Run(() => region is null
                ? InferenceImageLoader.DecodeForInference(imagePath) ?? throw new InvalidDataException("无法解码查询图片。")
                : DecodeRegion(imagePath, region), ct);
            AppLogger.Info($"RegionSearch.QueryDecoded mode={mode} ms={totalWatch.ElapsedMilliseconds}");
            query = await sscd.EncodeAsync(bitmap, ct);
        }
        else
        {
            using var bitmap = await Task.Run(() => DecodePixaiQuery(imagePath, region), ct);
            AppLogger.Info($"RegionSearch.QueryDecoded mode={mode} ms={totalWatch.ElapsedMilliseconds}");
            query = await pixai.EncodeSearchRegionAsync(bitmap, Path.Combine(modelsRoot, "pixai"), ct);
        }

        AppLogger.Info($"RegionSearch.QueryEncoded mode={mode} ms={totalWatch.ElapsedMilliseconds}");
        if (!IsUsableVector(query, model.Dimension))
            throw new InvalidOperationException("无法提取查询图片的有效向量。");

        // Lazy File Validation: 仅对侧车召回的 Top (limit × 4) 候选验证磁盘文件状态，避免全盘 FileInfo 扫盘。
        var rankWatch = Stopwatch.StartNew();
        var fetchLimit = Math.Min(allowedIds.Count, Math.Max(limit * 4, 200));
        SidecarVectorSearchResult searchResult;
        List<SimilaritySearchResult> validatedResults;
        long fileCheckMs;
        int checkedFiles;

        while (true)
        {
            searchResult = await sidecarStore.SearchTopKAsync(
                model.Key, model.Version, model.Dimension, query, allowedIds, fetchLimit, ct);

            var fileCheckWatch = Stopwatch.StartNew();
            validatedResults = new List<SimilaritySearchResult>(Math.Min(limit, searchResult.Matches.Count));
            checkedFiles = 0;

            foreach (var match in searchResult.Matches)
            {
                ct.ThrowIfCancellationRequested();
                if (!idToPath.TryGetValue(match.ImageMetaId, out var path))
                    continue;

                checkedFiles++;
                if (!MatchesFileState(path, match.SourceFileSize, match.SourceLastWriteTicks))
                    continue;

                validatedResults.Add(new SimilaritySearchResult(path, match.Score));
                if (validatedResults.Count >= limit)
                    break;
            }

            fileCheckMs = fileCheckWatch.ElapsedMilliseconds;
            if (validatedResults.Count >= limit ||
                searchResult.Matches.Count < fetchLimit ||
                fetchLimit >= allowedIds.Count)
            {
                break;
            }

            fetchLimit = Math.Min(allowedIds.Count, fetchLimit * 4);
        }

        AppLogger.Info(
            $"RegionSearch.Ranked mode={mode} backend=sidecar twoStage={searchResult.UsedTwoStageBq1} " +
            $"evaluated={searchResult.EvaluatedCount} checkedFiles={checkedFiles} " +
            $"rankMs={rankWatch.ElapsedMilliseconds} fileCheckMs={fileCheckMs} totalMs={totalWatch.ElapsedMilliseconds}");

        return new RegionSearchResponse(validatedResults, searchResult.EvaluatedCount, candidateCount);
    }

    internal static List<ImageEmbeddingRecord> FilterCurrentCandidates(
        IReadOnlyList<ImageEmbeddingRecord> rows, string? excludedPath, CancellationToken ct)
    {
        var usable = new List<ImageEmbeddingRecord>(rows.Count);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (excludedPath is not null && string.Equals(row.FilePath, excludedPath, StringComparison.OrdinalIgnoreCase))
                continue;
            if (MatchesFileState(row.FilePath, row.SourceFileSize, row.SourceLastWriteTicks))
                usable.Add(row);
        }
        return usable;
    }

    internal static bool IsUsableVector(float[] vector, int dimension)
    {
        if (vector.Length != dimension)
            return false;
        var nonzero = false;
        foreach (var value in vector)
        {
            if (!float.IsFinite(value))
                return false;
            nonzero |= value != 0;
        }
        return nonzero;
    }

    internal static bool MatchesFileState(string path, long length, long ticks) =>
        ImageEmbeddingRepository.MatchesSearchFileState(path, length, ticks);

    internal static SKBitmap DecodeRegion(string imagePath, ImageRegion? region)
    {
        using var stream = File.Open(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("无法解码图片。");
        var source = codec.Info;
        if ((long)source.Width * source.Height > MaximumRegionSourcePixels)
            throw new InvalidDataException("精确选区暂支持不超过 3200 万像素的原图，请使用较小的图片或整图搜索。");
        if (region is { } bounds && (bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0 ||
            (long)bounds.X + bounds.Width > source.Width || (long)bounds.Y + bounds.Height > source.Height))
            throw new ArgumentOutOfRangeException(nameof(region), "选区超出图片范围。");

        var bitmap = new SKBitmap(source.WithColorType(SKColorType.Rgba8888));
        try
        {
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels(), new SKCodecOptions(0)) != SKCodecResult.Success)
                throw new InvalidDataException("无法解码图片的第一帧。");
            if (region is null)
                return bitmap;

            var (x, y, width, height) = region;
            var subset = new SKBitmap();
            if (!bitmap.ExtractSubset(subset, SKRectI.Create(x, y, width, height)))
            {
                subset.Dispose();
                throw new InvalidDataException("无法读取图片选区。");
            }
            bitmap.Dispose();
            return subset;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static SKBitmap DecodePixaiQuery(string path, ImageRegion? region)
    {
        if (region is null)
            return InferenceImageLoader.DecodeForInference(path)
                ?? throw new InvalidDataException("无法解码查询图片。");

        using var crop = DecodeRegion(path, region);
        var scale = Math.Min(1.0, (double)InferenceImageLoader.DefaultDecodeMaxSize / Math.Max(crop.Width, crop.Height));
        var width = Math.Max(1, (int)(crop.Width * scale));
        var height = Math.Max(1, (int)(crop.Height * scale));
        var info = new SKImageInfo(width, height, crop.ColorType, crop.AlphaType);
        return crop.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidDataException("无法缩放查询选区。");
    }
}
