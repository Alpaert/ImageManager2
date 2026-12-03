using System.Collections.Concurrent;
using System.Diagnostics;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Hashing;

namespace ImageManager.Infrastructure.Services;

public sealed class SimilarImageService : ISimilarImageService, IDisposable
{
    private const int VectorQueryBatchSize = 500;

    private readonly ISemanticEmbeddingService _semanticEmbedding;
    private readonly SimilaritySnapshotManager _snapshotManager;
    private readonly IImageMetaReadRepository? _metaRepository;
    private readonly ISidecarVectorStore? _sidecarStore;
    private readonly ILightweightFeatureSidecarStore? _lightweightSidecarStore;
    private readonly ISearchScopeResolver? _scopeResolver;

    public bool SupportsIdScopeSearch =>
        _scopeResolver is not null && (_sidecarStore is not null || _lightweightSidecarStore is not null);

    internal int PerceptualSnapshotBuildCount => _snapshotManager.PerceptualSnapshotBuildCount;
    internal Action? PerceptualSnapshotBuildingHook
    {
        get => _snapshotManager.PerceptualSnapshotBuildingHook;
        set => _snapshotManager.PerceptualSnapshotBuildingHook = value;
    }
    internal Action? PerceptualSnapshotWaitingGateHook
    {
        get => _snapshotManager.PerceptualSnapshotWaitingGateHook;
        set => _snapshotManager.PerceptualSnapshotWaitingGateHook = value;
    }

    public SimilarImageService(
        IImageMetaRepository metaRepository,
        IImageEmbeddingRepository embeddingRepository,
        ISemanticEmbeddingService semanticEmbedding,
        IHashDataVersionTracker? versionTracker = null,
        ISidecarVectorStore? sidecarStore = null,
        ILightweightFeatureSidecarStore? lightweightSidecarStore = null,
        ISearchScopeResolver? scopeResolver = null)
        : this(
            new SimilaritySnapshotManager(metaRepository, embeddingRepository, versionTracker),
            semanticEmbedding,
            metaRepository,
            sidecarStore,
            lightweightSidecarStore,
            scopeResolver)
    {
    }

    internal SimilarImageService(
        SimilaritySnapshotManager snapshotManager,
        ISemanticEmbeddingService semanticEmbedding,
        IImageMetaReadRepository? metaRepository = null,
        ISidecarVectorStore? sidecarStore = null,
        ILightweightFeatureSidecarStore? lightweightSidecarStore = null,
        ISearchScopeResolver? scopeResolver = null)
    {
        _snapshotManager = snapshotManager ?? throw new ArgumentNullException(nameof(snapshotManager));
        _semanticEmbedding = semanticEmbedding ?? throw new ArgumentNullException(nameof(semanticEmbedding));
        _metaRepository = metaRepository;
        _sidecarStore = sidecarStore;
        _lightweightSidecarStore = lightweightSidecarStore;
        _scopeResolver = scopeResolver;
        AppLogger.MemAlways("SimilarSearch.");
        AppLogger.MemAlways("VectorSearch.");
    }

    public async Task<List<SimilaritySearchResult>> SearchByImageAsync(
        string baseFilePath,
        IEnumerable<string> candidates,
        SimilaritySearchMode mode,
        int limit = 50,
        CancellationToken ct = default)
    {
        var candidatePaths = candidates.ToArray();
        var watch = Stopwatch.StartNew();
        AppLogger.Memory($"SimilarSearch.Start kind=image mode={mode} candidates={candidatePaths.Length} managedMB={GetManagedMemoryMb():F1}");
        List<SimilaritySearchResult>? results = null;
        try
        {
            results = mode == SimilaritySearchMode.Perceptual
                ? await SearchPerceptualAsync(baseFilePath, candidatePaths, limit, ct)
                : await SearchVectorByImageAsync(baseFilePath, candidatePaths, mode, limit, ct);
            return results;
        }
        finally
        {
            AppLogger.Memory($"SimilarSearch.End kind=image mode={mode} elapsedMs={watch.ElapsedMilliseconds} results={results?.Count ?? -1} managedMB={GetManagedMemoryMb():F1}");
        }
    }

    public Task<List<SimilaritySearchResult>> SearchByTextAsync(
        string query,
        IEnumerable<string> candidates,
        int limit = 50,
        CancellationToken ct = default)
    {
        var candidatePaths = candidates.ToArray();
        return Task.Run(async () =>
        {
            var watch = Stopwatch.StartNew();
            AppLogger.Memory($"SimilarSearch.Start kind=text mode={SimilaritySearchMode.Semantic} candidates={candidatePaths.Length} managedMB={GetManagedMemoryMb():F1}");
            List<SimilaritySearchResult>? results = null;
            try
            {
                var embeddingWatch = Stopwatch.StartNew();
                float[] queryVector;
                try
                {
                    queryVector = await _semanticEmbedding.GetTextEmbeddingAsync(query, ct).ConfigureAwait(false);
                }
                finally
                {
                    AppLogger.Memory($"SimilarSearch.TextEmbedding elapsedMs={embeddingWatch.ElapsedMilliseconds}");
                }

                var vectorWatch = Stopwatch.StartNew();
                try
                {
                    results = await SearchVectorsAsync(
                        queryVector,
                        candidatePaths,
                        SimilaritySearchMode.Semantic,
                        null,
                        limit,
                        ct).ConfigureAwait(false);
                }
                finally
                {
                    AppLogger.Memory($"SimilarSearch.VectorStage elapsedMs={vectorWatch.ElapsedMilliseconds} results={results?.Count ?? -1}");
                }
                return results;
            }
            finally
            {
                AppLogger.Memory($"SimilarSearch.End kind=text mode={SimilaritySearchMode.Semantic} elapsedMs={watch.ElapsedMilliseconds} results={results?.Count ?? -1} managedMB={GetManagedMemoryMb():F1}");
            }
        }, CancellationToken.None);
    }

    public Task<List<SimilaritySearchResult>> SearchByImageInScopeAsync(
        string baseFilePath,
        SearchIdScope scope,
        SimilaritySearchMode mode,
        int limit = 50,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (limit <= 0 || scope.IsEmpty)
            return Task.FromResult<List<SimilaritySearchResult>>([]);
        if (_scopeResolver is null)
            throw new InvalidOperationException("ID-scope search requires ISearchScopeResolver.");

        return Task.Run(async () =>
        {
            var watch = Stopwatch.StartNew();
            var excludedId = await _scopeResolver.GetImageIdByPathAsync(baseFilePath, ct).ConfigureAwait(false);
            var effectiveScope = excludedId is { } id ? scope.Excluding(id) : scope;
            if (effectiveScope.IsEmpty)
                return [];

            if (mode == SimilaritySearchMode.Perceptual)
                return await SearchPerceptualByIdScopeAsync(baseFilePath, effectiveScope, limit, watch, ct).ConfigureAwait(false);

            var queryVector = mode switch
            {
                SimilaritySearchMode.Semantic => await _semanticEmbedding.GetImageEmbeddingAsync(baseFilePath, ct).ConfigureAwait(false),
                SimilaritySearchMode.Atmosphere => ImageSignatureService.ComputeAtmosphere(baseFilePath),
                SimilaritySearchMode.Color => ImageSignatureService.ComputeColor(baseFilePath),
                _ => []
            };
            if (queryVector.Length == 0)
                return [];

            return await SearchVectorByIdScopeAsync(queryVector, effectiveScope, mode, limit, watch, ct).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    public Task<List<SimilaritySearchResult>> SearchByTextInScopeAsync(
        string query,
        SearchIdScope scope,
        int limit = 50,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (limit <= 0 || scope.IsEmpty)
            return Task.FromResult<List<SimilaritySearchResult>>([]);
        if (_scopeResolver is null)
            throw new InvalidOperationException("ID-scope search requires ISearchScopeResolver.");

        return Task.Run(async () =>
        {
            var watch = Stopwatch.StartNew();
            var queryVector = await _semanticEmbedding.GetTextEmbeddingAsync(query, ct).ConfigureAwait(false);
            if (queryVector.Length == 0)
                return [];

            return await SearchVectorByIdScopeAsync(queryVector, scope, SimilaritySearchMode.Semantic, limit, watch, ct).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    private async Task<List<SimilaritySearchResult>> SearchVectorByIdScopeAsync(
        float[] queryVector,
        SearchIdScope scope,
        SimilaritySearchMode mode,
        int limit,
        Stopwatch watch,
        CancellationToken ct)
    {
        var (modelKey, modelVersion) = GetModel(mode);
        var allowedSet = scope.ToAllowedSet();
        var maxCap = allowedSet is not null ? allowedSet.Count : int.MaxValue;
        var fetchLimit = Math.Min(maxCap, Math.Max(limit * 4, 200));

        if (mode == SimilaritySearchMode.Semantic)
        {
            if (_sidecarStore is null)
                throw new InvalidOperationException("Semantic ID-scope search requires ISidecarVectorStore.");
            await _sidecarStore.EnsureSyncedFromDatabaseAsync(modelKey, modelVersion, queryVector.Length, ct);

            while (true)
            {
                var res = await _sidecarStore.SearchTopKAsync(
                    modelKey, modelVersion, queryVector.Length, queryVector, allowedSet, fetchLimit, ct);
                var paths = await _scopeResolver!.GetPathsByIdsAsync(res.Matches.Select(m => m.ImageMetaId).ToArray(), ct);
                var results = ValidateScoredMatches(res.Matches, paths, limit, ct);
                if (results.Count >= limit || res.Matches.Count < fetchLimit || fetchLimit >= maxCap)
                {
                    AppLogger.Memory($"VectorSearch.End mode=Semantic backend=idScope twoStage={res.UsedTwoStageBq1} evaluated={res.EvaluatedCount} returned={results.Count} elapsedMs={watch.ElapsedMilliseconds}");
                    return results;
                }
                fetchLimit = (int)Math.Min(maxCap, (long)fetchLimit * 4);
            }
        }

        if (_lightweightSidecarStore is null)
            throw new InvalidOperationException("Signature ID-scope search requires ILightweightFeatureSidecarStore.");
        var kind = mode == SimilaritySearchMode.Color ? LightweightSignatureKind.Color : LightweightSignatureKind.Atmosphere;
        await _lightweightSidecarStore.EnsureSignatureSyncedAsync(kind, modelKey, modelVersion, queryVector.Length, ct);

        while (true)
        {
            var res = await _lightweightSidecarStore.SearchSignatureTopKAsync(
                kind, modelKey, modelVersion, queryVector, allowedSet, fetchLimit, ct);
            var paths = await _scopeResolver!.GetPathsByIdsAsync(res.Matches.Select(m => m.ImageMetaId).ToArray(), ct);
            var results = new List<SimilaritySearchResult>(Math.Min(limit, res.Matches.Count));
            foreach (var match in res.Matches)
            {
                ct.ThrowIfCancellationRequested();
                if (!paths.TryGetValue(match.ImageMetaId, out var path))
                    continue;
                if (!ImageEmbeddingRepository.MatchesSearchFileState(path, match.SourceFileSize, match.SourceLastWriteTicks))
                    continue;
                results.Add(new SimilaritySearchResult(path, match.Score));
                if (results.Count >= limit)
                    break;
            }
            if (results.Count >= limit || res.Matches.Count < fetchLimit || fetchLimit >= maxCap)
            {
                AppLogger.Memory($"VectorSearch.End mode={mode} backend=idScope evaluated={res.EvaluatedCount} returned={results.Count} elapsedMs={watch.ElapsedMilliseconds}");
                return results;
            }
            fetchLimit = (int)Math.Min(maxCap, (long)fetchLimit * 4);
        }
    }

    private async Task<List<SimilaritySearchResult>> SearchPerceptualByIdScopeAsync(
        string baseFilePath,
        SearchIdScope scope,
        int limit,
        Stopwatch watch,
        CancellationToken ct)
    {
        if (_lightweightSidecarStore is null)
            throw new InvalidOperationException("Perceptual ID-scope search requires ILightweightFeatureSidecarStore.");

        var baseHashValue = await Task.Run(() => HashService.ComputeCombinedPerceptualHashFromFile(baseFilePath), ct);
        if (!SimilarImageScorer.TryParsePerceptualHash(baseHashValue, out var baseHash))
            return [];

        await _lightweightSidecarStore.EnsurePerceptualSyncedAsync(ct);
        var allowedSet = scope.ToAllowedSet();
        var maxCap = allowedSet is not null ? allowedSet.Count : int.MaxValue;
        var fetchLimit = Math.Min(maxCap, Math.Max(limit * 4, 200));

        while (true)
        {
            var res = await _lightweightSidecarStore.SearchPerceptualTopKAsync(
                baseHash.Average, baseHash.Difference, baseHash.Perceptual, baseHash.Histogram, allowedSet, fetchLimit, ct);
            var paths = await _scopeResolver!.GetPathsByIdsAsync(res.Matches.Select(m => m.ImageMetaId).ToArray(), ct);
            var results = new List<SimilaritySearchResult>(Math.Min(limit, res.Matches.Count));
            foreach (var match in res.Matches)
            {
                ct.ThrowIfCancellationRequested();
                if (!paths.TryGetValue(match.ImageMetaId, out var path))
                    continue;
                var isFresh = match.FileSize > 0 && match.LastWriteTicks > 0
                    ? ImageEmbeddingRepository.MatchesSearchFileState(path, match.FileSize, match.LastWriteTicks)
                    : File.Exists(path);
                if (!isFresh)
                    continue;
                results.Add(new SimilaritySearchResult(
                    path,
                    match.Score,
                    match.IsStrict ? SimilarityMatchKind.PerceptualStrict : SimilarityMatchKind.PerceptualFallback));
                if (results.Count >= limit)
                    break;
            }
            if (results.Count >= limit || res.Matches.Count < fetchLimit || fetchLimit >= maxCap)
            {
                AppLogger.Memory($"PerceptualSearch.End backend=idScope evaluated={res.EvaluatedCount} histEvaluated={res.HistogramEvaluatedCount} returned={results.Count} elapsedMs={watch.ElapsedMilliseconds}");
                return results;
            }
            fetchLimit = (int)Math.Min(maxCap, (long)fetchLimit * 4);
        }
    }

    private static List<SimilaritySearchResult> ValidateScoredMatches(
        IReadOnlyList<SidecarVectorMatch> matches,
        Dictionary<long, string> idToPath,
        int limit,
        CancellationToken ct)
    {
        var results = new List<SimilaritySearchResult>(Math.Min(limit, matches.Count));
        foreach (var match in matches)
        {
            ct.ThrowIfCancellationRequested();
            if (!idToPath.TryGetValue(match.ImageMetaId, out var path))
                continue;
            if (!ImageEmbeddingRepository.MatchesSearchFileState(path, match.SourceFileSize, match.SourceLastWriteTicks))
                continue;
            results.Add(new SimilaritySearchResult(path, match.Score));
            if (results.Count >= limit)
                break;
        }
        return results;
    }

    private async Task<List<SimilaritySearchResult>> SearchVectorByImageAsync(
        string baseFilePath,
        IEnumerable<string> candidates,
        SimilaritySearchMode mode,
        int limit,
        CancellationToken ct)
    {
        var queryVector = mode switch
        {
            SimilaritySearchMode.Semantic => await _semanticEmbedding.GetImageEmbeddingAsync(baseFilePath, ct),
            SimilaritySearchMode.Atmosphere => await Task.Run(() => ImageSignatureService.ComputeAtmosphere(baseFilePath), ct),
            SimilaritySearchMode.Color => await Task.Run(() => ImageSignatureService.ComputeColor(baseFilePath), ct),
            _ => []
        };
        return await SearchVectorsAsync(queryVector, candidates, mode, baseFilePath, limit, ct);
    }

    private async Task<List<SimilaritySearchResult>> SearchVectorsAsync(
        float[] queryVector,
        IEnumerable<string> candidates,
        SimilaritySearchMode mode,
        string? excludedPath,
        int limit,
        CancellationToken ct)
    {
        if (queryVector.Length == 0 || limit <= 0)
            return [];

        var candidateSet = candidates
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (candidateSet.Count == 0)
            return [];

        var candidatePaths = candidateSet.ToArray();
        var (modelKey, modelVersion) = GetModel(mode);
        if (mode == SimilaritySearchMode.Semantic && _sidecarStore is not null && _metaRepository is not null)
        {
            return await SearchSemanticViaSidecarAsync(
                queryVector, candidatePaths, modelKey, modelVersion, excludedPath, limit, ct);
        }

        if ((mode is SimilaritySearchMode.Color or SimilaritySearchMode.Atmosphere) &&
            _lightweightSidecarStore is not null &&
            _metaRepository is not null)
        {
            var signatureKind = mode == SimilaritySearchMode.Color
                ? LightweightSignatureKind.Color
                : LightweightSignatureKind.Atmosphere;
            return await SearchSignatureViaSidecarAsync(
                signatureKind, mode, queryVector, candidatePaths, modelKey, modelVersion, excludedPath, limit, ct);
        }

        _snapshotManager.OnVectorSearchStarted();
        VectorSnapshotLoadResult snapshotLoad;
        try
        {
            snapshotLoad = await Task.Run(
                () => _snapshotManager.GetVectorSnapshotAsync(
                    new VectorSnapshotKey(modelKey, modelVersion),
                    candidatePaths,
                    queryVector.Length,
                    ct),
                ct);
        }
        catch
        {
            _snapshotManager.OnVectorSearchEnded();
            throw;
        }

        var queue = new PriorityQueue<SimilaritySearchResult, float>();
        AppLogger.Memory($"VectorSearch.Start mode={mode} candidates={candidatePaths.Length} batchSize={VectorQueryBatchSize} cacheHit={snapshotLoad.CacheHit} cacheBuild={snapshotLoad.CacheBuilt}");
        try
        {
            await Task.Run(() =>
            {
                foreach (var item in snapshotLoad.Snapshot.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.Equals(item.FilePath, excludedPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var score = mode switch
                    {
                        SimilaritySearchMode.Semantic => SimilarImageScorer.DotProduct(queryVector, item.Embedding),
                        SimilaritySearchMode.Atmosphere => ImageSignatureService.AtmosphereScore(queryVector, item.Embedding),
                        SimilaritySearchMode.Color => ImageSignatureService.ColorScore(queryVector, item.Embedding),
                        _ => float.NegativeInfinity
                    };
                    if (!float.IsFinite(score))
                        continue;

                    var result = new SimilaritySearchResult(item.FilePath, score);
                    if (queue.Count < limit)
                        queue.Enqueue(result, score);
                    else if (queue.TryPeek(out _, out var minimum) && score > minimum)
                    {
                        queue.Dequeue();
                        queue.Enqueue(result, score);
                    }
                }
            }, ct);

            var results = new List<SimilaritySearchResult>(queue.Count);
            while (queue.TryDequeue(out var result, out _))
                results.Add(result);
            results.Sort((left, right) => right.Score.CompareTo(left.Score));
            return results;
        }
        finally
        {
            AppLogger.Memory($"VectorSearch.End mode={mode} candidates={candidatePaths.Length} batches={snapshotLoad.BatchCount} queued={queue.Count} cacheHit={snapshotLoad.CacheHit} cacheBuild={snapshotLoad.CacheBuilt}");
            _snapshotManager.OnVectorSearchEnded();
        }
    }

    private async Task<(Dictionary<long, string> IdToPath, HashSet<long> AllowedIds)> ResolveCandidateIdsAsync(
        string[] candidatePaths,
        string? excludedPath,
        CancellationToken ct)
    {
        var filteredPaths = excludedPath is null
            ? candidatePaths.ToList()
            : candidatePaths.Where(p => !string.Equals(p, excludedPath, StringComparison.OrdinalIgnoreCase)).ToList();

        var pathToId = await _metaRepository!.GetIdsByPathsAsync(filteredPaths);
        ct.ThrowIfCancellationRequested();
        var idToPath = new Dictionary<long, string>(pathToId.Count);
        var allowedIds = new HashSet<long>(pathToId.Count);
        foreach (var pair in pathToId)
        {
            idToPath[pair.Value] = pair.Key;
            allowedIds.Add(pair.Value);
        }

        return (idToPath, allowedIds);
    }

    private async Task<List<SimilaritySearchResult>> SearchSemanticViaSidecarAsync(
        float[] queryVector,
        string[] candidatePaths,
        string modelKey,
        string modelVersion,
        string? excludedPath,
        int limit,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var (idToPath, allowedIds) = await ResolveCandidateIdsAsync(candidatePaths, excludedPath, ct);
        if (allowedIds.Count == 0)
            return [];

        await _sidecarStore!.EnsureSyncedFromDatabaseAsync(modelKey, modelVersion, queryVector.Length, ct);

        var fetchLimit = Math.Min(allowedIds.Count, Math.Max(limit * 4, 200));
        SidecarVectorSearchResult searchResult;
        List<SimilaritySearchResult> results;
        var checkedFiles = 0;

        while (true)
        {
            searchResult = await _sidecarStore.SearchTopKAsync(
                modelKey, modelVersion, queryVector.Length, queryVector, allowedIds, fetchLimit, ct);

            results = new List<SimilaritySearchResult>(Math.Min(limit, searchResult.Matches.Count));
            checkedFiles = 0;
            foreach (var match in searchResult.Matches)
            {
                ct.ThrowIfCancellationRequested();
                if (!idToPath.TryGetValue(match.ImageMetaId, out var path))
                    continue;

                checkedFiles++;
                if (!ImageEmbeddingRepository.MatchesSearchFileState(path, match.SourceFileSize, match.SourceLastWriteTicks))
                    continue;

                results.Add(new SimilaritySearchResult(path, match.Score));
                if (results.Count >= limit)
                    break;
            }

            if (results.Count >= limit ||
                searchResult.Matches.Count < fetchLimit ||
                fetchLimit >= allowedIds.Count)
            {
                break;
            }

            fetchLimit = Math.Min(allowedIds.Count, fetchLimit * 4);
        }

        AppLogger.Memory(
            $"VectorSearch.End mode=Semantic backend=sidecar twoStage={searchResult.UsedTwoStageBq1} " +
            $"candidates={candidatePaths.Length} evaluated={searchResult.EvaluatedCount} checkedFiles={checkedFiles} " +
            $"returned={results.Count} elapsedMs={watch.ElapsedMilliseconds}");
        return results;
    }

    private async Task<List<SimilaritySearchResult>> SearchSignatureViaSidecarAsync(
        LightweightSignatureKind kind,
        SimilaritySearchMode mode,
        float[] queryVector,
        string[] candidatePaths,
        string modelKey,
        string modelVersion,
        string? excludedPath,
        int limit,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var (idToPath, allowedIds) = await ResolveCandidateIdsAsync(candidatePaths, excludedPath, ct);
        if (allowedIds.Count == 0)
            return [];

        await _lightweightSidecarStore!.EnsureSignatureSyncedAsync(kind, modelKey, modelVersion, queryVector.Length, ct);

        var fetchLimit = Math.Min(allowedIds.Count, Math.Max(limit * 4, 200));
        SignatureSidecarSearchResult searchResult;
        List<SimilaritySearchResult> results;
        var checkedFiles = 0;

        while (true)
        {
            searchResult = await _lightweightSidecarStore.SearchSignatureTopKAsync(
                kind, modelKey, modelVersion, queryVector, allowedIds, fetchLimit, ct);

            results = new List<SimilaritySearchResult>(Math.Min(limit, searchResult.Matches.Count));
            checkedFiles = 0;
            foreach (var match in searchResult.Matches)
            {
                ct.ThrowIfCancellationRequested();
                if (!idToPath.TryGetValue(match.ImageMetaId, out var path))
                    continue;

                checkedFiles++;
                if (!ImageEmbeddingRepository.MatchesSearchFileState(path, match.SourceFileSize, match.SourceLastWriteTicks))
                    continue;

                results.Add(new SimilaritySearchResult(path, match.Score));
                if (results.Count >= limit)
                    break;
            }

            if (results.Count >= limit ||
                searchResult.Matches.Count < fetchLimit ||
                fetchLimit >= allowedIds.Count)
            {
                break;
            }

            fetchLimit = Math.Min(allowedIds.Count, fetchLimit * 4);
        }

        AppLogger.Memory(
            $"VectorSearch.End mode={mode} backend=lightweightSidecar " +
            $"candidates={candidatePaths.Length} evaluated={searchResult.EvaluatedCount} checkedFiles={checkedFiles} " +
            $"returned={results.Count} elapsedMs={watch.ElapsedMilliseconds}");
        return results;
    }

    public void InvalidateVectorSnapshots()
    {
        _snapshotManager.InvalidateVectorSnapshots();
    }

    public void InvalidatePerceptualSnapshot()
    {
        _snapshotManager.InvalidatePerceptualSnapshot();
    }

    public void TrimSnapshotsForMemoryPressure()
    {
        _snapshotManager.TrimForMemoryPressure();
    }

    private async Task<List<SimilaritySearchResult>> SearchPerceptualAsync(
        string baseFilePath,
        IEnumerable<string> candidates,
        int limit,
        CancellationToken ct)
    {
        var files = candidates
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length == 0 || limit <= 0)
            return [];

        if (_lightweightSidecarStore is not null && _metaRepository is not null)
        {
            return await SearchPerceptualViaSidecarAsync(baseFilePath, files, limit, ct);
        }

        _snapshotManager.OnPerceptualSearchStarted();
        try
        {
            AppLogger.Info($"PerceptualSearch candidates={files.Length} base={Path.GetFileName(baseFilePath)}");
            ct.ThrowIfCancellationRequested();
            var snapshot = await _snapshotManager.GetPerceptualHashSnapshotAsync(files, ct);

            var baseHashValue = await Task.Run(() => HashService.ComputeCombinedPerceptualHashFromFile(baseFilePath), ct);
            if (!SimilarImageScorer.TryParsePerceptualHash(baseHashValue, out var baseHash))
            {
                AppLogger.Warn($"PerceptualSearch base hash failed: {baseFilePath}");
                return [];
            }
            AppLogger.Info($"PerceptualSearch usableHashes={snapshot.Hashes.Count} baseHashLength={baseHashValue.Length} cached=true");
            var results = new ConcurrentBag<SimilaritySearchResult>();
            await Task.Run(() => Parallel.ForEach(files, new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Environment.ProcessorCount
            }, path =>
            {
                if (string.Equals(path, baseFilePath, StringComparison.OrdinalIgnoreCase) ||
                    !snapshot.Hashes.TryGetValue(path, out var candidateHash))
                    return;
                var (score, isStrict) = SimilarImageScorer.ScorePerceptualMatch(baseHash, candidateHash);
                if (!isStrict && score < SimilarImageScorer.PerceptualFallbackThreshold)
                    return;
                results.Add(new SimilaritySearchResult(
                    path,
                    score,
                    isStrict ? SimilarityMatchKind.PerceptualStrict : SimilarityMatchKind.PerceptualFallback));
            }), ct);
            return results
                .OrderBy(item => item.MatchKind == SimilarityMatchKind.PerceptualStrict ? 0 : 1)
                .ThenByDescending(item => item.Score)
                .Take(limit)
                .ToList();
        }
        finally
        {
            _snapshotManager.OnPerceptualSearchEnded();
        }
    }

    private async Task<List<SimilaritySearchResult>> SearchPerceptualViaSidecarAsync(
        string baseFilePath,
        string[] files,
        int limit,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var baseHashValue = await Task.Run(() => HashService.ComputeCombinedPerceptualHashFromFile(baseFilePath), ct);
        if (!SimilarImageScorer.TryParsePerceptualHash(baseHashValue, out var baseHash))
        {
            AppLogger.Warn($"PerceptualSearch base hash failed: {baseFilePath}");
            return [];
        }

        var (idToPath, allowedIds) = await ResolveCandidateIdsAsync(files, baseFilePath, ct);
        if (allowedIds.Count == 0)
            return [];

        await _lightweightSidecarStore!.EnsurePerceptualSyncedAsync(ct);

        var fetchLimit = Math.Min(allowedIds.Count, Math.Max(limit * 4, 200));
        PerceptualSidecarSearchResult searchResult;
        List<SimilaritySearchResult> results;
        var checkedFiles = 0;

        while (true)
        {
            searchResult = await _lightweightSidecarStore.SearchPerceptualTopKAsync(
                baseHash.Average,
                baseHash.Difference,
                baseHash.Perceptual,
                baseHash.Histogram,
                allowedIds,
                fetchLimit,
                ct);

            results = new List<SimilaritySearchResult>(Math.Min(limit, searchResult.Matches.Count));
            checkedFiles = 0;
            foreach (var match in searchResult.Matches)
            {
                ct.ThrowIfCancellationRequested();
                if (!idToPath.TryGetValue(match.ImageMetaId, out var path))
                    continue;

                checkedFiles++;
                var isFresh = match.FileSize > 0 && match.LastWriteTicks > 0
                    ? ImageEmbeddingRepository.MatchesSearchFileState(path, match.FileSize, match.LastWriteTicks)
                    : File.Exists(path);
                if (!isFresh)
                    continue;

                results.Add(new SimilaritySearchResult(
                    path,
                    match.Score,
                    match.IsStrict ? SimilarityMatchKind.PerceptualStrict : SimilarityMatchKind.PerceptualFallback));
                if (results.Count >= limit)
                    break;
            }

            if (results.Count >= limit ||
                searchResult.Matches.Count < fetchLimit ||
                fetchLimit >= allowedIds.Count)
            {
                break;
            }

            fetchLimit = Math.Min(allowedIds.Count, fetchLimit * 4);
        }

        AppLogger.Memory(
            $"PerceptualSearch.End backend=lightweightSidecar candidates={files.Length} " +
            $"evaluated={searchResult.EvaluatedCount} histEvaluated={searchResult.HistogramEvaluatedCount} " +
            $"checkedFiles={checkedFiles} returned={results.Count} elapsedMs={watch.ElapsedMilliseconds}");
        return results;
    }

    public void Dispose()
    {
        _snapshotManager.Dispose();
    }

    private (string ModelKey, string ModelVersion) GetModel(SimilaritySearchMode mode) => mode switch
    {
        SimilaritySearchMode.Semantic => (_semanticEmbedding.ModelKey, _semanticEmbedding.ModelVersion),
        SimilaritySearchMode.Atmosphere => (ImageSignatureService.AtmosphereModelKey, ImageSignatureService.ModelVersion),
        SimilaritySearchMode.Color => (ImageSignatureService.ColorModelKey, ImageSignatureService.ModelVersion),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static double GetManagedMemoryMb() => GC.GetTotalMemory(false) / 1048576.0;
}
