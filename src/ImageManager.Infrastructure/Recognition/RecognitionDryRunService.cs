using System.Diagnostics;
using System.Runtime.InteropServices;
using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Services.Inference;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Recognition;

/// <summary>
/// Pure-CPU streaming dry-run impact simulator and safe single-entry auto-tag applier.
/// Streams cached <c>pixai</c> (1024d) or <c>kaloscope3</c> (256d) embeddings directly from SQLite
/// with reusable stack/array buffers so scanning 110k+ images completes sub-second without GPU usage.
/// </summary>
public sealed class RecognitionDryRunService : IRecognitionDryRunService
{
    private readonly IDbContextFactory _dbFactory;
    private readonly IRecognitionLibraryRepository _libraryRepo;
    private readonly IRecognitionCalibrationService _calibrationService;
    private readonly IArtistEmbeddingStore _artistStore;
    private readonly ICharacterEmbeddingStore _characterStore;
    private readonly IKaloscopeArtistService? _kaloscopeService;
    private readonly IChineseTagLibrary? _chineseLib;
    private readonly CharacterEmbeddingTagSyncRepository _tagSyncRepo;

    public RecognitionDryRunService(
        IDbContextFactory dbFactory,
        IRecognitionLibraryRepository libraryRepo,
        IRecognitionCalibrationService calibrationService,
        IArtistEmbeddingStore artistStore,
        ICharacterEmbeddingStore characterStore,
        CharacterEmbeddingTagSyncRepository tagSyncRepo,
        IKaloscopeArtistService? kaloscopeService = null,
        IChineseTagLibrary? chineseLib = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _libraryRepo = libraryRepo ?? throw new ArgumentNullException(nameof(libraryRepo));
        _calibrationService = calibrationService ?? throw new ArgumentNullException(nameof(calibrationService));
        _artistStore = artistStore ?? throw new ArgumentNullException(nameof(artistStore));
        _characterStore = characterStore ?? throw new ArgumentNullException(nameof(characterStore));
        _tagSyncRepo = tagSyncRepo ?? throw new ArgumentNullException(nameof(tagSyncRepo));
        _kaloscopeService = kaloscopeService;
        _chineseLib = chineseLib;
    }

    public async Task<DryRunImpactReport> PreviewEntryImpactAsync(
        DryRunImpactRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scan = await ScanEntryImpactCoreAsync(request, collectAllMutations: false, ct).ConfigureAwait(false);
        return scan.Report;
    }

    public async Task<EntryCalibrationApplyResult> ApplyEntryCalibrationAsync(
        EntryCalibrationApplyRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var (savedConfig, _, versionId) = await _calibrationService.SaveAndPublishEntryConfigAsync(
            request.EntryId,
            request.GlobalThreshold,
            request.CustomThreshold,
            request.NegativeCacheEnabled,
            request.NegativeMarginDelta,
            ct).ConfigureAwait(false);

        int revoked = 0;
        int added = 0;
        int fallbackAdded = 0;

        if (request.SyncExistingAutoTags)
        {
            var dryRunRequest = new DryRunImpactRequest(
                EntryId: request.EntryId,
                GlobalThreshold: request.GlobalThreshold,
                GlobalArtistMarginThreshold: request.GlobalArtistMarginThreshold,
                ArtistEnableBuiltInFallback: request.ArtistEnableBuiltInFallback,
                ArtistBuiltInProbThreshold: request.ArtistBuiltInProbThreshold,
                CharacterMaxMatchesPerImage: request.CharacterMaxMatchesPerImage,
                CandidateCustomThreshold: savedConfig.CustomThreshold,
                CandidateNegativeCacheEnabled: savedConfig.NegativeCacheEnabled,
                CandidateNegativeMarginDelta: savedConfig.NegativeMarginDelta,
                MaxPreviewItemsPerBucket: 0);

            var scan = await ScanEntryImpactCoreAsync(dryRunRequest, collectAllMutations: true, ct).ConfigureAwait(false);
            if (savedConfig.Target == LibraryBuildTarget.Character)
            {
                (revoked, added) = await _tagSyncRepo.SyncSingleCharacterEntryTagsAsync(
                    savedConfig.EntryName,
                    scan.CharacterRevokes,
                    scan.Adds,
                    ct).ConfigureAwait(false);
            }
            else
            {
                var localizedName = _chineseLib?.Lookup(savedConfig.EntryName) ?? savedConfig.EntryName;
                (revoked, added, fallbackAdded) = await _tagSyncRepo.SyncSingleArtistEntryTagsAsync(
                    localizedName,
                    scan.ArtistRevokes,
                    scan.Adds,
                    ct).ConfigureAwait(false);
            }
        }

        return new EntryCalibrationApplyResult(
            EntryId: savedConfig.EntryId,
            EntryName: savedConfig.EntryName,
            RevokedAutoTagCount: revoked,
            AddedAutoTagCount: added,
            FallbackBuiltInArtistCount: fallbackAdded,
            ActiveNegativeCount: savedConfig.CachedNegativeCount,
            ExcludedLeakCount: savedConfig.ExcludedLeakCount,
            SnapshotVersionId: versionId);
    }

    private async Task<InternalScanResult> ScanEntryImpactCoreAsync(
        DryRunImpactRequest request,
        bool collectAllMutations,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var detail = await _libraryRepo.GetEntryDetailAsync(request.EntryId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"找不到识别库条目 Id={request.EntryId}");

        var summary = detail.Summary;
        bool isArtist = summary.Target == LibraryBuildTarget.Artist;
        string entryName = summary.Name;
        string localizedEntryTag = isArtist
            ? (_chineseLib?.Lookup(entryName) ?? entryName)
            : entryName;

        var candidateProfile = await _calibrationService.BuildCandidateRuntimeProfileAsync(
            request.EntryId,
            request.GlobalThreshold,
            request.CandidateCustomThreshold,
            request.CandidateNegativeCacheEnabled,
            request.CandidateNegativeMarginDelta,
            ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"无法构建条目「{entryName}」的试算配置");

        double effectiveThreshold = candidateProfile.CustomThreshold ?? request.GlobalThreshold;
        int dim;
        string modelKey;
        string modelVersion;
        float[] entryCentroid;

        // Snapshot all competitor centroids so Artist Top-1 + Margin and Character MaxMatchesPerImage are faithfully simulated.
        List<(string Name, float[] Centroid, RecognitionEntryRuntimeProfile? Profile)> otherEntries = [];
        ArtistStoreSnapshot? artistSnap = null;
        CharacterStoreSnapshot? charSnap = null;

        if (isArtist)
        {
            artistSnap = _artistStore.CurrentSnapshot;
            dim = KaloscopeArtistConstants.EmbeddingDim;
            modelKey = KaloscopeArtistConstants.ModelKey;
            modelVersion = KaloscopeArtistConstants.ModelVersion;

            if (!artistSnap.Artists.TryGetValue(entryName, out var rawCentroid) || rawCentroid.Length != dim)
                throw new InvalidOperationException($"画师「{entryName}」尚未建库，请先点击「建库」后再预览全库影响");

            entryCentroid = RecognitionFeedbackEvaluator.NormalizeCopy(rawCentroid)
                ?? throw new InvalidOperationException($"画师「{entryName}」特征向量无效");

            foreach (var (name, vec) in artistSnap.Artists)
            {
                if (string.Equals(name, entryName, StringComparison.OrdinalIgnoreCase) || vec.Length != dim)
                    continue;
                var norm = RecognitionFeedbackEvaluator.NormalizeCopy(vec);
                if (norm == null) continue;
                artistSnap.EntryProfiles.TryGetValue(name, out var p);
                otherEntries.Add((name, norm, p));
            }
        }
        else
        {
            charSnap = _characterStore.CurrentSnapshot;
            dim = 1024;
            modelKey = "pixai";
            modelVersion = "v0.9";

            if (!charSnap.Characters.TryGetValue(entryName, out var rawCentroid) || rawCentroid.Length != dim)
                throw new InvalidOperationException($"角色「{entryName}」尚未建库，请先点击「建库」后再预览全库影响");

            entryCentroid = RecognitionFeedbackEvaluator.NormalizeCopy(rawCentroid)
                ?? throw new InvalidOperationException($"角色「{entryName}」特征向量无效");

            foreach (var (name, vec) in charSnap.Characters)
            {
                if (string.Equals(name, entryName, StringComparison.OrdinalIgnoreCase) || vec.Length != dim)
                    continue;
                var norm = RecognitionFeedbackEvaluator.NormalizeCopy(vec);
                if (norm == null) continue;
                charSnap.EntryProfiles.TryGetValue(name, out var p);
                otherEntries.Add((name, norm, p));
            }
        }

        using var conn = _dbFactory.CreateConnection();

        // 1. Load images that currently hold this entry's auto-generated tag.
        string autoSource = isArtist
            ? KaloscopeArtistConstants.SelfTrainedTagSource
            : CharacterEmbeddingTagSyncRepository.CharacterEmbeddingSource;

        var currentAutoTaggedIds = (await conn.QueryAsync<long>(new CommandDefinition("""
            SELECT it.ImageMetaId
            FROM ImageTag it
            INNER JOIN Tag t ON t.Id = it.TagId
            WHERE it.Source = @Source
              AND t.Name = @TagName COLLATE NOCASE
            """,
            new { Source = autoSource, TagName = localizedEntryTag },
            cancellationToken: ct)).ConfigureAwait(false)).ToHashSet();

        // 2. Load per-image suppression set for this entry (to avoid recommending adding suppressed images
        //    and to measure natural model blocking coverage on historical suppressed images).
        string suppressionTable = isArtist ? "SuppressedArtistTag" : "SuppressedCharacterTag";
        var suppressedIds = (await conn.QueryAsync<long>(new CommandDefinition($"""
            SELECT ImageMetaId
            FROM {suppressionTable}
            WHERE TagName = @EntryName COLLATE NOCASE
               OR TagName = @LocalizedName COLLATE NOCASE
            """,
            new { EntryName = entryName, LocalizedName = localizedEntryTag },
            cancellationToken: ct)).ConfigureAwait(false)).ToHashSet();

        // 3. For artist apply mode, load built-in 44k predictions for currently tagged images so revokes can fallback cleanly.
        Dictionary<long, (int Top1ClassId, float Top1Prob)>? builtInPreds = null;
        if (isArtist && collectAllMutations && request.ArtistEnableBuiltInFallback && currentAutoTaggedIds.Count > 0)
        {
            builtInPreds = new Dictionary<long, (int, float)>();
            foreach (var chunk in currentAutoTaggedIds.Chunk(500))
            {
                ct.ThrowIfCancellationRequested();
                var rows = await conn.QueryAsync<(long ImageMetaId, int Top1ClassId, float Top1Prob)>(new CommandDefinition("""
                    SELECT ImageMetaId, Top1ClassId, Top1Prob
                    FROM ImageArtistPrediction
                    WHERE ModelVersion = @ModelVersion
                      AND ImageMetaId IN @Ids
                    """,
                    new { ModelVersion = KaloscopeArtistConstants.ModelVersion, Ids = chunk },
                    cancellationToken: ct)).ConfigureAwait(false);
                foreach (var (id, cid, prob) in rows)
                    builtInPreds[id] = (cid, prob);
            }
        }

        // 4. Stream all unarchived embeddings for this model directly from SQLite.
        int expectedBytes = dim * sizeof(float);
        var blobBuffer = new byte[expectedBytes];
        var queryVec = new float[dim];

        int scannedCount = 0;
        int candidateAutoMatchedCount = 0;
        int totalToRevoke = 0;
        int totalToAdd = 0;
        int suppressedNaturalBlocked = 0;
        int suppressedWithVectorCount = 0;

        var revokePreview = new List<DryRunAffectedItem>();
        var addPreview = new List<DryRunAffectedItem>();
        var charRevokes = new List<(long ImageMetaId, long SourceRevision)>();
        var artistRevokes = new List<SingleEntryArtistRevokeItem>();
        var adds = new List<SingleEntryTagAddItem>();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ie.ImageMetaId,
                   im.FilePath,
                   im.SourceRevision,
                   ie.EmbeddingBlob
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            LEFT JOIN Folder f ON f.Id = im.FolderId
            WHERE ie.ModelKey = $modelKey
              AND ie.ModelVersion = $modelVersion
              AND ie.EmbeddingDim = $dim
              AND length(ie.EmbeddingBlob) = $expectedBytes
              AND im.FilePath IS NOT NULL
              AND COALESCE(f.IsArchived, 0) = 0
            """;
        cmd.Parameters.AddWithValue("$modelKey", modelKey);
        cmd.Parameters.AddWithValue("$modelVersion", modelVersion);
        cmd.Parameters.AddWithValue("$dim", dim);
        cmd.Parameters.AddWithValue("$expectedBytes", expectedBytes);

        int maxMatches = Math.Clamp(request.CharacterMaxMatchesPerImage, 1, 5);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if ((scannedCount & 511) == 0)
                ct.ThrowIfCancellationRequested();

            long imageId = reader.GetInt64(0);
            string filePath = reader.GetString(1);
            long sourceRevision = reader.GetInt64(2);

            long bytesRead = reader.GetBytes(3, 0, blobBuffer, 0, expectedBytes);
            if (bytesRead != expectedBytes)
                continue;

            MemoryMarshal.Cast<byte, float>(blobBuffer.AsSpan()).CopyTo(queryVec);
            EmbeddingMath.Normalize(queryVec);
            scannedCount++;

            double posSim = RecognitionFeedbackEvaluator.Dot(queryVec, entryCentroid);
            var eval = RecognitionFeedbackEvaluator.EvaluateCandidate(
                queryVec,
                posSim,
                request.GlobalThreshold,
                candidateProfile);

            bool isSuppressed = suppressedIds.Contains(imageId);
            if (isSuppressed)
            {
                suppressedWithVectorCount++;
                if (!eval.IsAccepted)
                    suppressedNaturalBlocked++;
            }

            bool currentlyHasAutoTag = currentAutoTaggedIds.Contains(imageId);
            bool wouldWinAutoTag = false;
            DryRunDecisionReason decisionReason = DryRunDecisionReason.ThresholdRaised;

            if (!isSuppressed && eval.IsAccepted)
            {
                if (isArtist)
                {
                    // Verify this artist beats all unblocked competitors by GlobalArtistMarginThreshold.
                    double bestOtherSim = double.NegativeInfinity;
                    for (int k = 0; k < otherEntries.Count; k++)
                    {
                        var other = otherEntries[k];
                        double oSim = RecognitionFeedbackEvaluator.Dot(queryVec, other.Centroid);
                        if (other.Profile is { NegativeCacheEnabled: true, NegativeVectors.Count: > 0 })
                        {
                            var oEval = RecognitionFeedbackEvaluator.EvaluateCandidate(queryVec, oSim, request.GlobalThreshold, other.Profile);
                            if (oEval.Reason == CandidateRejectionReason.BlockedByNegativeCache)
                                continue;
                        }
                        if (oSim > bestOtherSim)
                            bestOtherSim = oSim;
                    }

                    bool beatsAll = otherEntries.Count == 0 ||
                        double.IsNegativeInfinity(bestOtherSim) ||
                        (posSim > bestOtherSim && (posSim - bestOtherSim) >= request.GlobalArtistMarginThreshold);

                    if (beatsAll)
                        wouldWinAutoTag = true;
                    else
                        decisionReason = DryRunDecisionReason.MarginOrCompetitionChanged;
                }
                else
                {
                    // Character: check whether this entry lands within top maxMatches accepted characters.
                    if (maxMatches >= otherEntries.Count + 1)
                    {
                        wouldWinAutoTag = true;
                    }
                    else
                    {
                        int higherAccepted = 0;
                        for (int k = 0; k < otherEntries.Count; k++)
                        {
                            var other = otherEntries[k];
                            double oSim = RecognitionFeedbackEvaluator.Dot(queryVec, other.Centroid);
                            if (oSim <= posSim)
                                continue;
                            var oEval = RecognitionFeedbackEvaluator.EvaluateCandidate(queryVec, oSim, request.GlobalThreshold, other.Profile);
                            if (oEval.IsAccepted)
                            {
                                higherAccepted++;
                                if (higherAccepted >= maxMatches)
                                    break;
                            }
                        }

                        if (higherAccepted < maxMatches)
                            wouldWinAutoTag = true;
                        else
                            decisionReason = DryRunDecisionReason.MarginOrCompetitionChanged;
                    }
                }
            }
            else if (!eval.IsAccepted)
            {
                decisionReason = eval.Reason == CandidateRejectionReason.BlockedByNegativeCache
                    ? DryRunDecisionReason.NegativeCacheBlocked
                    : DryRunDecisionReason.ThresholdRaised;
            }

            if (wouldWinAutoTag)
                candidateAutoMatchedCount++;

            if (currentlyHasAutoTag && !wouldWinAutoTag)
            {
                totalToRevoke++;
                if (collectAllMutations)
                {
                    if (isArtist)
                    {
                        string? fallbackTag = null;
                        if (builtInPreds != null &&
                            builtInPreds.TryGetValue(imageId, out var pred) &&
                            pred.Top1ClassId >= 0 &&
                            pred.Top1Prob >= request.ArtistBuiltInProbThreshold)
                        {
                            var rawBuiltIn = _kaloscopeService?.GetBuiltInClassName(pred.Top1ClassId);
                            if (!string.IsNullOrWhiteSpace(rawBuiltIn))
                                fallbackTag = _chineseLib?.Lookup(rawBuiltIn) ?? rawBuiltIn;
                        }
                        artistRevokes.Add(new SingleEntryArtistRevokeItem(imageId, sourceRevision, fallbackTag));
                    }
                    else
                    {
                        charRevokes.Add((imageId, sourceRevision));
                    }
                }
                else if (request.MaxPreviewItemsPerBucket > 0)
                {
                    revokePreview.Add(new DryRunAffectedItem(
                        imageId,
                        filePath,
                        posSim,
                        eval.MaxNegativeSimilarity,
                        decisionReason,
                        FormatRevokeDetail(decisionReason, posSim, effectiveThreshold, eval.MaxNegativeSimilarity)));
                }
            }
            else if (!currentlyHasAutoTag && wouldWinAutoTag)
            {
                totalToAdd++;
                if (collectAllMutations)
                {
                    adds.Add(new SingleEntryTagAddItem(imageId, sourceRevision));
                }
                else if (request.MaxPreviewItemsPerBucket > 0)
                {
                    addPreview.Add(new DryRunAffectedItem(
                        imageId,
                        filePath,
                        posSim,
                        eval.MaxNegativeSimilarity,
                        DryRunDecisionReason.ThresholdLowered,
                        $"新增命中 · s+={posSim:0.000} ≥ {effectiveThreshold:0.00}"));
                }
            }
        }

        // Order revocations by highest positive similarity first so the user inspects the riskiest candidates first!
        revokePreview.Sort((a, b) => b.PositiveSimilarity.CompareTo(a.PositiveSimilarity));
        if (request.MaxPreviewItemsPerBucket > 0 && revokePreview.Count > request.MaxPreviewItemsPerBucket)
            revokePreview.RemoveRange(request.MaxPreviewItemsPerBucket, revokePreview.Count - request.MaxPreviewItemsPerBucket);

        addPreview.Sort((a, b) => b.PositiveSimilarity.CompareTo(a.PositiveSimilarity));
        if (request.MaxPreviewItemsPerBucket > 0 && addPreview.Count > request.MaxPreviewItemsPerBucket)
            addPreview.RemoveRange(request.MaxPreviewItemsPerBucket, addPreview.Count - request.MaxPreviewItemsPerBucket);

        sw.Stop();

        var report = new DryRunImpactReport(
            EntryId: request.EntryId,
            Target: summary.Target,
            EntryName: entryName,
            ScannedImageCount: scannedCount,
            CurrentAutoMatchedCount: currentAutoTaggedIds.Count,
            CandidateAutoMatchedCount: candidateAutoMatchedCount,
            TotalToRevokeCount: totalToRevoke,
            TotalToAddCount: totalToAdd,
            SuppressedSampleTotalCount: suppressedWithVectorCount,
            SuppressedSampleNaturalBlockedCount: suppressedNaturalBlocked,
            ActiveNegativeVectorCount: candidateProfile.NegativeVectors.Count,
            EffectiveThreshold: effectiveThreshold,
            EffectiveGrayZoneUpperBound: candidateProfile.GrayZoneUpperBound,
            EffectiveNegativeMarginDelta: candidateProfile.NegativeMarginDelta,
            ElapsedMilliseconds: sw.ElapsedMilliseconds,
            ToRevokePreview: revokePreview,
            ToAddPreview: addPreview);

        return new InternalScanResult(report, charRevokes, artistRevokes, adds);
    }

    private static string FormatRevokeDetail(
        DryRunDecisionReason reason,
        double posSim,
        double effectiveThreshold,
        double? maxNegSim) => reason switch
        {
            DryRunDecisionReason.NegativeCacheBlocked =>
                $"负缓存拦截 · s+={posSim:0.000} < s-={maxNegSim.GetValueOrDefault():0.000} (差值 +{(maxNegSim.GetValueOrDefault() - posSim):0.000})",
            DryRunDecisionReason.MarginOrCompetitionChanged =>
                $"竞争/Margin 不足 · s+={posSim:0.000}",
            _ =>
                $"阈值拦截 · s+={posSim:0.000} < {effectiveThreshold:0.00}"
        };

    private sealed record InternalScanResult(
        DryRunImpactReport Report,
        List<(long ImageMetaId, long SourceRevision)> CharacterRevokes,
        List<SingleEntryArtistRevokeItem> ArtistRevokes,
        List<SingleEntryTagAddItem> Adds);
}
