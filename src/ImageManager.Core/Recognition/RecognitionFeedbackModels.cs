using ImageManager.Core.Models;

namespace ImageManager.Core.Recognition;

/// <summary>
/// Per-entry leave-one-out cosine similarity distribution statistics computed from positive sample embeddings.
/// </summary>
public sealed record PositiveLooStats(
    int SampleCount,
    bool HasEnoughSamples,
    double P05,
    double P10,
    double Median,
    double P80,
    double Min,
    double Max)
{
    public static PositiveLooStats Empty { get; } = new(0, false, 0, 0, 0, 0, 0, 0);
}

/// <summary>
/// Persisted per-entry calibration settings and latest positive-sample distribution diagnostics.
/// </summary>
public sealed record RecognitionEntryFeedbackConfig(
    long EntryId,
    LibraryBuildTarget Target,
    string EntryName,
    double? CustomThreshold,
    bool NegativeCacheEnabled,
    double NegativeMarginDelta,
    double? GrayZoneUpperBound,
    double? PositiveLeakGuardThreshold,
    double? SuggestedThreshold,
    double? PositiveLooP05,
    double? PositiveLooP10,
    double? PositiveLooMedian,
    double? PositiveLooP80,
    int CachedNegativeCount,
    int ExcludedLeakCount,
    DateTime UpdatedAtUtc)
{
    public const double DefaultNegativeMarginDelta = 0.03;
    public const double MinNegativeMarginDelta = 0.00;
    public const double MaxNegativeMarginDelta = 0.10;
}

/// <summary>
/// Immutable hot-path runtime profile embedded inside in-memory store snapshots for lock-free matching.
/// All vectors in <see cref="NegativeVectors"/> are L2-normalized.
/// </summary>
public sealed record RecognitionEntryRuntimeProfile(
    string EntryName,
    double? CustomThreshold,
    bool NegativeCacheEnabled,
    double GrayZoneUpperBound,
    double NegativeMarginDelta,
    IReadOnlyList<float[]> NegativeVectors);

/// <summary>
/// Lightweight summary badge info attached to left-hand entry list items.
/// </summary>
public sealed record RecognitionEntryFeedbackSummary(
    long EntryId,
    double? CustomThreshold,
    bool NegativeCacheEnabled,
    int SuppressedCount,
    int CachedNegativeCount);

public enum SuppressedSampleCacheStatus
{
    ActiveInNegativeCache = 0,
    ManuallyExcluded = 1,
    AutoExcludedPositiveLeak = 2,
    MissingEmbedding = 3
}

/// <summary>
/// Raw database row for a suppressed image associated with a recognition entry.
/// </summary>
public sealed record SuppressedSampleRecord(
    long ImageMetaId,
    string FilePath,
    string TagName,
    DateTime CreatedAtUtc,
    bool ExcludeFromNegativeCache);

/// <summary>
/// Diagnostic item displayed in the visual negative-sample review workbench.
/// </summary>
public sealed record SuppressedSampleItem(
    long ImageMetaId,
    string FilePath,
    string TagName,
    DateTime CreatedAtUtc,
    bool ExcludeFromNegativeCache,
    bool HasCachedVector,
    double? SimilarityToCentroid,
    double? MaxSimilarityToPositive,
    SuppressedSampleCacheStatus CacheStatus);

/// <summary>
/// Complete calibration analysis for a single entry, computed purely on CPU from cached embeddings.
/// </summary>
public sealed record EntryCalibrationAnalysis(
    long EntryId,
    LibraryBuildTarget Target,
    string EntryName,
    bool IsBuilt,
    int TotalPositiveSamples,
    int CachedPositiveSamples,
    RecognitionEntryFeedbackConfig Config,
    PositiveLooStats LooStats,
    double? SuggestedThreshold,
    string SuggestedThresholdReason,
    double ComputedGrayZoneUpperBound,
    double ComputedLeakGuardThreshold,
    int ActiveNegativeCount,
    int AutoExcludedLeakCount,
    int ManuallyExcludedCount,
    int MissingNegativeVectorCount,
    IReadOnlyList<SuppressedSampleItem> SuppressedSamples);

public enum CandidateRejectionReason
{
    Accepted = 0,
    ThresholdNotMet = 1,
    BlockedByNegativeCache = 2
}

public readonly record struct CandidateEvaluationResult(
    bool IsAccepted,
    CandidateRejectionReason Reason,
    double EffectiveThreshold,
    double? MaxNegativeSimilarity);

public enum DryRunDecisionReason
{
    ThresholdRaised = 0,
    NegativeCacheBlocked = 1,
    ThresholdLowered = 2,
    MarginOrCompetitionChanged = 3
}

/// <summary>
/// Parameters for running a pure-CPU, zero-mutation full-library dry-run preview on one entry.
/// </summary>
public sealed record DryRunImpactRequest(
    long EntryId,
    double GlobalThreshold,
    double GlobalArtistMarginThreshold,
    bool ArtistEnableBuiltInFallback,
    double ArtistBuiltInProbThreshold,
    int CharacterMaxMatchesPerImage,
    double? CandidateCustomThreshold,
    bool CandidateNegativeCacheEnabled,
    double CandidateNegativeMarginDelta,
    int MaxPreviewItemsPerBucket = 200);

public sealed record DryRunAffectedItem(
    long ImageMetaId,
    string FilePath,
    double PositiveSimilarity,
    double? MaxNegativeSimilarity,
    DryRunDecisionReason Reason,
    string DetailText);

public sealed record DryRunImpactReport(
    long EntryId,
    LibraryBuildTarget Target,
    string EntryName,
    int ScannedImageCount,
    int CurrentAutoMatchedCount,
    int CandidateAutoMatchedCount,
    int TotalToRevokeCount,
    int TotalToAddCount,
    int SuppressedSampleTotalCount,
    int SuppressedSampleNaturalBlockedCount,
    int ActiveNegativeVectorCount,
    double EffectiveThreshold,
    double EffectiveGrayZoneUpperBound,
    double EffectiveNegativeMarginDelta,
    long ElapsedMilliseconds,
    IReadOnlyList<DryRunAffectedItem> ToRevokePreview,
    IReadOnlyList<DryRunAffectedItem> ToAddPreview);

public sealed record EntryCalibrationApplyRequest(
    long EntryId,
    double GlobalThreshold,
    double GlobalArtistMarginThreshold,
    bool ArtistEnableBuiltInFallback,
    double ArtistBuiltInProbThreshold,
    int CharacterMaxMatchesPerImage,
    double? CustomThreshold,
    bool NegativeCacheEnabled,
    double NegativeMarginDelta,
    bool SyncExistingAutoTags);

public sealed record EntryCalibrationApplyResult(
    long EntryId,
    string EntryName,
    int RevokedAutoTagCount,
    int AddedAutoTagCount,
    int FallbackBuiltInArtistCount,
    int ActiveNegativeCount,
    int ExcludedLeakCount,
    string SnapshotVersionId);

public sealed record NegativeCacheBuildResult(
    IReadOnlyList<float[]> CleanedNegativeVectors,
    int AutoExcludedLeakCount,
    int ManuallyExcludedCount,
    int MissingVectorCount,
    IReadOnlyList<SuppressedSampleItem> Diagnostics);
