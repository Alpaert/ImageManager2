using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Services;

namespace ImageManager.Infrastructure.Recognition;

/// <summary>
/// Pure-CPU calibration analyzer and runtime profile publisher for custom artist/character libraries.
/// Computes leave-one-out threshold diagnostics, runs Lock 2 positive-leak filtering on suppressed samples,
/// updates in-memory store snapshots atomically, and persists companion <c>*_feedback.bin</c> files.
/// </summary>
public sealed class RecognitionCalibrationService : IRecognitionCalibrationService
{
    private readonly IDbContextFactory _dbFactory;
    private readonly IRecognitionLibraryRepository _libraryRepo;
    private readonly IRecognitionFeedbackRepository _feedbackRepo;
    private readonly IArtistEmbeddingStore _artistStore;
    private readonly ICharacterEmbeddingStore _characterStore;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly WorkspaceStoragePaths? _storagePaths;

    public RecognitionCalibrationService(
        IDbContextFactory dbFactory,
        IRecognitionLibraryRepository libraryRepo,
        IRecognitionFeedbackRepository feedbackRepo,
        IArtistEmbeddingStore artistStore,
        ICharacterEmbeddingStore characterStore,
        IThumbnailCacheService thumbCache,
        WorkspaceStoragePaths? storagePaths = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _libraryRepo = libraryRepo ?? throw new ArgumentNullException(nameof(libraryRepo));
        _feedbackRepo = feedbackRepo ?? throw new ArgumentNullException(nameof(feedbackRepo));
        _artistStore = artistStore ?? throw new ArgumentNullException(nameof(artistStore));
        _characterStore = characterStore ?? throw new ArgumentNullException(nameof(characterStore));
        _thumbCache = thumbCache ?? throw new ArgumentNullException(nameof(thumbCache));
        _storagePaths = storagePaths;
    }

    public async Task<EntryCalibrationAnalysis?> AnalyzeEntryAsync(
        long entryId,
        double globalThreshold,
        CancellationToken ct = default)
    {
        var computed = await ComputeEntryStateAsync(entryId, globalThreshold, ct).ConfigureAwait(false);
        return computed?.Analysis;
    }

    public async Task<RecognitionEntryRuntimeProfile?> BuildCandidateRuntimeProfileAsync(
        long entryId,
        double globalThreshold,
        double? candidateCustomThreshold,
        bool candidateNegativeCacheEnabled,
        double candidateNegativeMarginDelta,
        CancellationToken ct = default)
    {
        var computed = await ComputeEntryStateAsync(entryId, globalThreshold, ct).ConfigureAwait(false);
        if (computed == null)
            return null;

        var clampedCustom = candidateCustomThreshold.HasValue
            ? Math.Clamp(candidateCustomThreshold.Value, RecognitionFeedbackEvaluator.MinCustomThreshold, RecognitionFeedbackEvaluator.MaxCustomThreshold)
            : (double?)null;
        var clampedDelta = Math.Clamp(
            candidateNegativeMarginDelta,
            RecognitionEntryFeedbackConfig.MinNegativeMarginDelta,
            RecognitionEntryFeedbackConfig.MaxNegativeMarginDelta);

        double effectiveThreshold = clampedCustom ?? globalThreshold;
        double grayUpper = RecognitionFeedbackEvaluator.ComputeGrayZoneUpperBound(computed.LooStats, effectiveThreshold);

        return new RecognitionEntryRuntimeProfile(
            EntryName: computed.Analysis.EntryName,
            CustomThreshold: clampedCustom,
            NegativeCacheEnabled: candidateNegativeCacheEnabled,
            GrayZoneUpperBound: grayUpper,
            NegativeMarginDelta: clampedDelta,
            NegativeVectors: computed.NegCache.CleanedNegativeVectors);
    }

    public async Task<(RecognitionEntryFeedbackConfig Config, RecognitionEntryRuntimeProfile? Profile, string VersionId)>
        SaveAndPublishEntryConfigAsync(
            long entryId,
            double globalThreshold,
            double? customThreshold,
            bool negativeCacheEnabled,
            double negativeMarginDelta,
            CancellationToken ct = default)
    {
        var computed = await ComputeEntryStateAsync(entryId, globalThreshold, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"找不到识别库条目 Id={entryId}");

        var clampedCustom = customThreshold.HasValue
            ? Math.Round(
                Math.Clamp(customThreshold.Value, RecognitionFeedbackEvaluator.MinCustomThreshold, RecognitionFeedbackEvaluator.MaxCustomThreshold),
                3,
                MidpointRounding.AwayFromZero)
            : (double?)null;
        var clampedDelta = Math.Round(
            Math.Clamp(negativeMarginDelta, RecognitionEntryFeedbackConfig.MinNegativeMarginDelta, RecognitionEntryFeedbackConfig.MaxNegativeMarginDelta),
            3,
            MidpointRounding.AwayFromZero);

        double effectiveThreshold = clampedCustom ?? globalThreshold;
        double grayUpper = RecognitionFeedbackEvaluator.ComputeGrayZoneUpperBound(computed.LooStats, effectiveThreshold);
        double leakGuard = RecognitionFeedbackEvaluator.ComputeLeakGuardThreshold(computed.LooStats);

        var updatedConfig = new RecognitionEntryFeedbackConfig(
            EntryId: entryId,
            Target: computed.Analysis.Target,
            EntryName: computed.Analysis.EntryName,
            CustomThreshold: clampedCustom,
            NegativeCacheEnabled: negativeCacheEnabled,
            NegativeMarginDelta: clampedDelta,
            GrayZoneUpperBound: grayUpper,
            PositiveLeakGuardThreshold: leakGuard,
            SuggestedThreshold: computed.Analysis.SuggestedThreshold,
            PositiveLooP05: computed.LooStats.HasEnoughSamples ? computed.LooStats.P05 : null,
            PositiveLooP10: computed.LooStats.HasEnoughSamples ? computed.LooStats.P10 : null,
            PositiveLooMedian: computed.LooStats.HasEnoughSamples ? computed.LooStats.Median : null,
            PositiveLooP80: computed.LooStats.HasEnoughSamples ? computed.LooStats.P80 : null,
            CachedNegativeCount: computed.NegCache.CleanedNegativeVectors.Count,
            ExcludedLeakCount: computed.NegCache.AutoExcludedLeakCount,
            UpdatedAtUtc: DateTime.UtcNow);

        await _feedbackRepo.UpsertEntryConfigAsync(updatedConfig, ct).ConfigureAwait(false);

        bool hasEffectiveRule = clampedCustom.HasValue || (negativeCacheEnabled && computed.NegCache.CleanedNegativeVectors.Count > 0);
        RecognitionEntryRuntimeProfile? newProfile = hasEffectiveRule
            ? new RecognitionEntryRuntimeProfile(
                EntryName: computed.Analysis.EntryName,
                CustomThreshold: clampedCustom,
                NegativeCacheEnabled: negativeCacheEnabled,
                GrayZoneUpperBound: grayUpper,
                NegativeMarginDelta: clampedDelta,
                NegativeVectors: computed.NegCache.CleanedNegativeVectors)
            : null;

        var versionId = PublishSingleProfileHotUpdate(computed.Analysis.Target, computed.Analysis.EntryName, newProfile);
        return (updatedConfig, newProfile, versionId);
    }

    public async Task<IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile>> RebuildFeedbackSnapshotAsync(
        LibraryBuildTarget target,
        IReadOnlyDictionary<string, float[]> centroidsByName,
        int embeddingDim,
        double defaultGlobalThreshold,
        string versionDir,
        string modelsDir,
        CancellationToken ct = default)
    {
        var profiles = new Dictionary<string, RecognitionEntryRuntimeProfile>(StringComparer.OrdinalIgnoreCase);
        if (centroidsByName.Count == 0)
            return profiles;

        var configsById = await _feedbackRepo.GetConfigsByTargetAsync(target, ct).ConfigureAwait(false);
        if (configsById.Count == 0)
            return profiles;

        var suppressedByName = await _feedbackRepo.GetSuppressedSamplesByTargetAsync(target, ct).ConfigureAwait(false);

        foreach (var (_, cfg) in configsById)
        {
            ct.ThrowIfCancellationRequested();
            if (!centroidsByName.TryGetValue(cfg.EntryName, out var rawCentroid) || rawCentroid.Length != embeddingDim)
                continue;

            bool needsProfile = cfg.CustomThreshold.HasValue || cfg.NegativeCacheEnabled;
            if (!needsProfile)
                continue;

            var detail = await _libraryRepo.GetEntryDetailAsync(cfg.EntryId, ct).ConfigureAwait(false);
            var (modelKey, modelVersion, expectedDim) = GetModelSpec(target);
            if (expectedDim != embeddingDim)
                continue;

            var positiveVectors = detail != null
                ? await LoadNormalizedPositiveVectorsAsync(detail, modelKey, modelVersion, expectedDim, ct).ConfigureAwait(false)
                : [];
            var centroid = RecognitionFeedbackEvaluator.NormalizeCopy(rawCentroid)
                ?? RecognitionFeedbackEvaluator.ComputeNormalizedCentroid(positiveVectors);
            var looStats = RecognitionFeedbackEvaluator.ComputePositiveLooStats(positiveVectors);

            var suppressedRows = suppressedByName.TryGetValue(cfg.EntryName, out var sList) ? sList : [];
            var negVecById = suppressedRows.Count > 0
                ? await LoadNormalizedEmbeddingsByIdsAsync(suppressedRows.Select(s => s.ImageMetaId), modelKey, modelVersion, expectedDim, ct).ConfigureAwait(false)
                : new Dictionary<long, float[]>();

            var candidates = suppressedRows
                .Select(r => (r, negVecById.GetValueOrDefault(r.ImageMetaId)))
                .ToList();

            var negCache = RecognitionFeedbackEvaluator.BuildGuardedNegativeCache(
                positiveVectors,
                centroid,
                looStats,
                candidates);

            double effectiveThreshold = cfg.CustomThreshold ?? defaultGlobalThreshold;
            double grayUpper = RecognitionFeedbackEvaluator.ComputeGrayZoneUpperBound(looStats, effectiveThreshold);
            double leakGuard = RecognitionFeedbackEvaluator.ComputeLeakGuardThreshold(looStats);

            var negToCentroid = negCache.Diagnostics
                .Where(d => d.SimilarityToCentroid.HasValue)
                .Select(d => d.SimilarityToCentroid!.Value)
                .ToList();
            var (suggested, _) = RecognitionFeedbackEvaluator.ComputeSuggestedThreshold(
                looStats,
                negToCentroid,
                defaultGlobalThreshold);

            var refreshedCfg = cfg with
            {
                GrayZoneUpperBound = grayUpper,
                PositiveLeakGuardThreshold = leakGuard,
                SuggestedThreshold = suggested,
                PositiveLooP05 = looStats.HasEnoughSamples ? looStats.P05 : cfg.PositiveLooP05,
                PositiveLooP10 = looStats.HasEnoughSamples ? looStats.P10 : cfg.PositiveLooP10,
                PositiveLooMedian = looStats.HasEnoughSamples ? looStats.Median : cfg.PositiveLooMedian,
                PositiveLooP80 = looStats.HasEnoughSamples ? looStats.P80 : cfg.PositiveLooP80,
                CachedNegativeCount = negCache.CleanedNegativeVectors.Count,
                ExcludedLeakCount = negCache.AutoExcludedLeakCount,
                UpdatedAtUtc = DateTime.UtcNow
            };
            await _feedbackRepo.UpsertEntryConfigAsync(refreshedCfg, ct).ConfigureAwait(false);

            if (refreshedCfg.CustomThreshold.HasValue ||
                (refreshedCfg.NegativeCacheEnabled && negCache.CleanedNegativeVectors.Count > 0))
            {
                profiles[cfg.EntryName] = new RecognitionEntryRuntimeProfile(
                    EntryName: cfg.EntryName,
                    CustomThreshold: refreshedCfg.CustomThreshold,
                    NegativeCacheEnabled: refreshedCfg.NegativeCacheEnabled,
                    GrayZoneUpperBound: grayUpper,
                    NegativeMarginDelta: refreshedCfg.NegativeMarginDelta,
                    NegativeVectors: negCache.CleanedNegativeVectors);
            }
        }

        // Write companion files into versionDir & legacy modelsDir (if any active profiles or stale companion exists).
        bool isArtist = target == LibraryBuildTarget.Artist;
        string fileName = isArtist
            ? RecognitionFeedbackSnapshotSerializer.ArtistFeedbackFileName
            : RecognitionFeedbackSnapshotSerializer.CharacterFeedbackFileName;

        var versionFeedbackPath = Path.Combine(versionDir, fileName);
        var legacyFeedbackPath = Path.Combine(modelsDir, fileName);
        if (profiles.Count > 0 || File.Exists(versionFeedbackPath) || File.Exists(legacyFeedbackPath))
        {
            RecognitionFeedbackSnapshotSerializer.SaveAtomic(versionFeedbackPath, embeddingDim, profiles);
            try
            {
                RecognitionFeedbackSnapshotSerializer.SaveAtomic(legacyFeedbackPath, embeddingDim, profiles);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"同步伴生校准快照兼容副本失败: {ex.Message}");
            }
        }

        return profiles;
    }

    private string PublishSingleProfileHotUpdate(
        LibraryBuildTarget target,
        string entryName,
        RecognitionEntryRuntimeProfile? newProfile)
    {
        bool isArtist = target == LibraryBuildTarget.Artist;
        int dim;
        string versionId;
        Dictionary<string, RecognitionEntryRuntimeProfile> merged;

        if (isArtist)
        {
            var snap = _artistStore.CurrentSnapshot;
            dim = snap.EmbeddingDim > 0 ? snap.EmbeddingDim : KaloscopeArtistConstants.EmbeddingDim;
            versionId = snap.VersionId;
            merged = new Dictionary<string, RecognitionEntryRuntimeProfile>(snap.EntryProfiles, StringComparer.OrdinalIgnoreCase);
            if (newProfile != null)
                merged[entryName] = newProfile;
            else
                merged.Remove(entryName);

            _artistStore.UpdateEntryProfiles(merged);
        }
        else
        {
            var snap = _characterStore.CurrentSnapshot;
            dim = snap.EmbeddingDim > 0 ? snap.EmbeddingDim : 1024;
            versionId = snap.VersionId;
            merged = new Dictionary<string, RecognitionEntryRuntimeProfile>(snap.EntryProfiles, StringComparer.OrdinalIgnoreCase);
            if (newProfile != null)
                merged[entryName] = newProfile;
            else
                merged.Remove(entryName);

            _characterStore.UpdateEntryProfiles(merged);
        }

        PersistCompanionFilesForActiveVersion(isArtist, versionId, dim, merged);
        return versionId;
    }

    private void PersistCompanionFilesForActiveVersion(
        bool isArtist,
        string versionId,
        int embeddingDim,
        IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile> profiles)
    {
        try
        {
            var modelsDir = _storagePaths?.CustomStoresDirectory ?? Path.Combine(_thumbCache.CacheDirectory, "models");
            var storeDir = Path.Combine(modelsDir, isArtist ? "artist_store" : "character_store");
            var fileName = isArtist
                ? RecognitionFeedbackSnapshotSerializer.ArtistFeedbackFileName
                : RecognitionFeedbackSnapshotSerializer.CharacterFeedbackFileName;

            var legacyPath = Path.Combine(modelsDir, fileName);
            RecognitionFeedbackSnapshotSerializer.SaveAtomic(legacyPath, embeddingDim, profiles);

            if (!string.IsNullOrWhiteSpace(versionId) && !string.Equals(versionId, "empty", StringComparison.OrdinalIgnoreCase))
            {
                var activeVersionDir = Path.Combine(storeDir, versionId);
                if (Directory.Exists(activeVersionDir))
                {
                    RecognitionFeedbackSnapshotSerializer.SaveAtomic(
                        Path.Combine(activeVersionDir, fileName),
                        embeddingDim,
                        profiles);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"保存伴生校准快照失败（内存热更新已生效）: {ex.Message}");
        }
    }

    private async Task<ComputedEntryState?> ComputeEntryStateAsync(
        long entryId,
        double globalThreshold,
        CancellationToken ct)
    {
        var detail = await _libraryRepo.GetEntryDetailAsync(entryId, ct).ConfigureAwait(false);
        if (detail == null)
            return null;

        var summary = detail.Summary;
        var (modelKey, modelVersion, expectedDim) = GetModelSpec(summary.Target);

        var config = await _feedbackRepo.GetEntryConfigAsync(entryId, ct).ConfigureAwait(false)
            ?? new RecognitionEntryFeedbackConfig(
                EntryId: entryId,
                Target: summary.Target,
                EntryName: summary.Name,
                CustomThreshold: null,
                NegativeCacheEnabled: false,
                NegativeMarginDelta: RecognitionEntryFeedbackConfig.DefaultNegativeMarginDelta,
                GrayZoneUpperBound: null,
                PositiveLeakGuardThreshold: null,
                SuggestedThreshold: null,
                PositiveLooP05: null,
                PositiveLooP10: null,
                PositiveLooMedian: null,
                PositiveLooP80: null,
                CachedNegativeCount: 0,
                ExcludedLeakCount: 0,
                UpdatedAtUtc: DateTime.UtcNow);

        var positiveVectors = await LoadNormalizedPositiveVectorsAsync(
            detail,
            modelKey,
            modelVersion,
            expectedDim,
            ct).ConfigureAwait(false);

        float[]? storeCentroid = null;
        if (summary.Target == LibraryBuildTarget.Artist)
        {
            if (_artistStore.Artists.TryGetValue(summary.Name, out var aVec) && aVec.Length == expectedDim)
                storeCentroid = RecognitionFeedbackEvaluator.NormalizeCopy(aVec);
        }
        else
        {
            if (_characterStore.Characters.TryGetValue(summary.Name, out var cVec) && cVec.Length == expectedDim)
                storeCentroid = RecognitionFeedbackEvaluator.NormalizeCopy(cVec);
        }

        var centroid = storeCentroid ?? RecognitionFeedbackEvaluator.ComputeNormalizedCentroid(positiveVectors);
        var looStats = RecognitionFeedbackEvaluator.ComputePositiveLooStats(positiveVectors);

        var suppressedRecords = await _feedbackRepo
            .GetSuppressedSamplesForEntryAsync(summary.Target, summary.Name, ct)
            .ConfigureAwait(false);

        var suppressedVecMap = suppressedRecords.Count > 0
            ? await LoadNormalizedEmbeddingsByIdsAsync(
                suppressedRecords.Select(r => r.ImageMetaId),
                modelKey,
                modelVersion,
                expectedDim,
                ct).ConfigureAwait(false)
            : new Dictionary<long, float[]>();

        var negCandidates = suppressedRecords
            .Select(r => (r, suppressedVecMap.GetValueOrDefault(r.ImageMetaId)))
            .ToList();

        var negCache = RecognitionFeedbackEvaluator.BuildGuardedNegativeCache(
            positiveVectors,
            centroid,
            looStats,
            negCandidates);

        var negToCentroidSims = negCache.Diagnostics
            .Where(d => d.SimilarityToCentroid.HasValue)
            .Select(d => d.SimilarityToCentroid!.Value)
            .ToList();

        var (suggestedThreshold, suggestedReason) = RecognitionFeedbackEvaluator.ComputeSuggestedThreshold(
            looStats,
            negToCentroidSims,
            globalThreshold);

        double effectiveThreshold = config.CustomThreshold ?? globalThreshold;
        double grayUpper = RecognitionFeedbackEvaluator.ComputeGrayZoneUpperBound(looStats, effectiveThreshold);
        double leakGuard = RecognitionFeedbackEvaluator.ComputeLeakGuardThreshold(looStats);

        var analysis = new EntryCalibrationAnalysis(
            EntryId: entryId,
            Target: summary.Target,
            EntryName: summary.Name,
            IsBuilt: summary.IsBuilt,
            TotalPositiveSamples: detail.ResolvedSamples.Count,
            CachedPositiveSamples: positiveVectors.Count,
            Config: config,
            LooStats: looStats,
            SuggestedThreshold: suggestedThreshold,
            SuggestedThresholdReason: suggestedReason,
            ComputedGrayZoneUpperBound: grayUpper,
            ComputedLeakGuardThreshold: leakGuard,
            ActiveNegativeCount: negCache.CleanedNegativeVectors.Count,
            AutoExcludedLeakCount: negCache.AutoExcludedLeakCount,
            ManuallyExcludedCount: negCache.ManuallyExcludedCount,
            MissingNegativeVectorCount: negCache.MissingVectorCount,
            SuppressedSamples: negCache.Diagnostics);

        return new ComputedEntryState(analysis, looStats, negCache);
    }

    private async Task<List<float[]>> LoadNormalizedPositiveVectorsAsync(
        RecognitionEntryDetail detail,
        string modelKey,
        string modelVersion,
        int expectedDim,
        CancellationToken ct)
    {
        if (detail.ResolvedSamples.Count == 0)
            return [];

        var byId = new List<long>();
        var byPath = new List<string>();
        foreach (var sample in detail.ResolvedSamples)
        {
            if (sample.ImageMetaId is > 0)
                byId.Add(sample.ImageMetaId.Value);
            else if (!string.IsNullOrWhiteSpace(sample.FilePath))
                byPath.Add(sample.FilePath);
        }

        foreach (var link in detail.DirectLinks)
        {
            if (link.ImageMetaId > 0)
                byId.Add(link.ImageMetaId);
        }

        var result = new List<float[]>(detail.ResolvedSamples.Count);
        var seenIds = new HashSet<long>();

        if (byId.Count > 0)
        {
            var idMap = await LoadNormalizedEmbeddingsByIdsAsync(byId, modelKey, modelVersion, expectedDim, ct)
                .ConfigureAwait(false);
            foreach (var (id, vec) in idMap)
            {
                seenIds.Add(id);
                result.Add(vec);
            }
        }

        if (byPath.Count > 0)
        {
            var pathMap = await LoadNormalizedEmbeddingsByPathsAsync(byPath, modelKey, modelVersion, expectedDim, ct)
                .ConfigureAwait(false);
            foreach (var (id, vec) in pathMap)
            {
                if (seenIds.Add(id))
                    result.Add(vec);
            }
        }

        return result;
    }

    private async Task<Dictionary<long, float[]>> LoadNormalizedEmbeddingsByIdsAsync(
        IEnumerable<long> imageIds,
        string modelKey,
        string modelVersion,
        int expectedDim,
        CancellationToken ct)
    {
        var result = new Dictionary<long, float[]>();
        int expectedBytes = expectedDim * sizeof(float);

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in imageIds.Where(id => id > 0).Distinct().Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<(long ImageMetaId, byte[] EmbeddingBlob)>(new CommandDefinition("""
                SELECT ImageMetaId, EmbeddingBlob
                FROM ImageEmbedding
                WHERE ModelKey = @ModelKey
                  AND ModelVersion = @ModelVersion
                  AND EmbeddingDim = @ExpectedDim
                  AND length(EmbeddingBlob) = @ExpectedBytes
                  AND ImageMetaId IN @Ids
                """,
                new
                {
                    ModelKey = modelKey,
                    ModelVersion = modelVersion,
                    ExpectedDim = expectedDim,
                    ExpectedBytes = expectedBytes,
                    Ids = chunk
                },
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var (id, blob) in rows)
            {
                var vec = DecodeAndNormalize(blob, expectedDim);
                if (vec != null)
                    result[id] = vec;
            }
        }

        return result;
    }

    private async Task<List<(long ImageMetaId, float[] Vector)>> LoadNormalizedEmbeddingsByPathsAsync(
        IEnumerable<string> filePaths,
        string modelKey,
        string modelVersion,
        int expectedDim,
        CancellationToken ct)
    {
        var result = new List<(long ImageMetaId, float[] Vector)>();
        int expectedBytes = expectedDim * sizeof(float);

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<(long ImageMetaId, byte[] EmbeddingBlob)>(new CommandDefinition("""
                SELECT ie.ImageMetaId, ie.EmbeddingBlob
                FROM ImageMeta im
                INNER JOIN ImageEmbedding ie ON ie.ImageMetaId = im.Id
                WHERE ie.ModelKey = @ModelKey
                  AND ie.ModelVersion = @ModelVersion
                  AND ie.EmbeddingDim = @ExpectedDim
                  AND length(ie.EmbeddingBlob) = @ExpectedBytes
                  AND im.FilePath COLLATE NOCASE IN @Paths
                """,
                new
                {
                    ModelKey = modelKey,
                    ModelVersion = modelVersion,
                    ExpectedDim = expectedDim,
                    ExpectedBytes = expectedBytes,
                    Paths = chunk
                },
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var (id, blob) in rows)
            {
                var vec = DecodeAndNormalize(blob, expectedDim);
                if (vec != null)
                    result.Add((id, vec));
            }
        }

        return result;
    }

    private static float[]? DecodeAndNormalize(byte[]? blob, int expectedDim)
    {
        if (blob == null || blob.Length != expectedDim * sizeof(float))
            return null;

        var raw = new float[expectedDim];
        Buffer.BlockCopy(blob, 0, raw, 0, blob.Length);
        return RecognitionFeedbackEvaluator.NormalizeCopy(raw);
    }

    private static (string ModelKey, string ModelVersion, int ExpectedDim) GetModelSpec(LibraryBuildTarget target) =>
        target == LibraryBuildTarget.Artist
            ? (KaloscopeArtistConstants.ModelKey, KaloscopeArtistConstants.ModelVersion, KaloscopeArtistConstants.EmbeddingDim)
            : ("pixai", "v0.9", 1024);

    private sealed record ComputedEntryState(
        EntryCalibrationAnalysis Analysis,
        PositiveLooStats LooStats,
        NegativeCacheBuildResult NegCache);
}
