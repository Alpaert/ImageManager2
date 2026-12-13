using ImageManager.Core.Models;

namespace ImageManager.Core.Recognition;

/// <summary>
/// Persists per-entry calibration configs and queries/mutates entry-level suppressed negative samples.
/// </summary>
public interface IRecognitionFeedbackRepository
{
    Task<RecognitionEntryFeedbackConfig?> GetEntryConfigAsync(long entryId, CancellationToken ct = default);

    Task<Dictionary<long, RecognitionEntryFeedbackConfig>> GetConfigsByTargetAsync(
        LibraryBuildTarget target,
        CancellationToken ct = default);

    Task<Dictionary<long, RecognitionEntryFeedbackSummary>> GetEntryFeedbackSummariesAsync(
        LibraryBuildTarget target,
        CancellationToken ct = default);

    Task UpsertEntryConfigAsync(RecognitionEntryFeedbackConfig config, CancellationToken ct = default);

    Task<List<SuppressedSampleRecord>> GetSuppressedSamplesForEntryAsync(
        LibraryBuildTarget target,
        string entryName,
        CancellationToken ct = default);

    Task<Dictionary<string, List<SuppressedSampleRecord>>> GetSuppressedSamplesByTargetAsync(
        LibraryBuildTarget target,
        CancellationToken ct = default);

    Task SetExcludeFromNegativeCacheAsync(
        LibraryBuildTarget target,
        string entryName,
        IReadOnlyCollection<long> imageMetaIds,
        bool excluded,
        CancellationToken ct = default);

    Task UnsuppressSamplesAsync(
        LibraryBuildTarget target,
        string entryName,
        IReadOnlyCollection<long> imageMetaIds,
        CancellationToken ct = default);
}

/// <summary>
/// Pure-CPU calibration analyzer and runtime profile publisher for custom recognition libraries.
/// </summary>
public interface IRecognitionCalibrationService
{
    Task<EntryCalibrationAnalysis?> AnalyzeEntryAsync(
        long entryId,
        double globalThreshold,
        CancellationToken ct = default);

    Task<RecognitionEntryRuntimeProfile?> BuildCandidateRuntimeProfileAsync(
        long entryId,
        double globalThreshold,
        double? candidateCustomThreshold,
        bool candidateNegativeCacheEnabled,
        double candidateNegativeMarginDelta,
        CancellationToken ct = default);

    Task<(RecognitionEntryFeedbackConfig Config, RecognitionEntryRuntimeProfile? Profile, string VersionId)>
        SaveAndPublishEntryConfigAsync(
            long entryId,
            double globalThreshold,
            double? customThreshold,
            bool negativeCacheEnabled,
            double negativeMarginDelta,
            CancellationToken ct = default);

    /// <summary>
    /// Builds and writes the companion feedback binary snapshot for a newly published store version.
    /// </summary>
    Task<IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile>> RebuildFeedbackSnapshotAsync(
        LibraryBuildTarget target,
        IReadOnlyDictionary<string, float[]> centroidsByName,
        int embeddingDim,
        double defaultGlobalThreshold,
        string versionDir,
        string modelsDir,
        CancellationToken ct = default);
}

/// <summary>
/// Full-library pure-CPU dry-run previewer and safe single-entry auto-tag synchronizer.
/// </summary>
public interface IRecognitionDryRunService
{
    Task<DryRunImpactReport> PreviewEntryImpactAsync(
        DryRunImpactRequest request,
        CancellationToken ct = default);

    Task<EntryCalibrationApplyResult> ApplyEntryCalibrationAsync(
        EntryCalibrationApplyRequest request,
        CancellationToken ct = default);
}
