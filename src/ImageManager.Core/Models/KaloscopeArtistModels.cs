namespace ImageManager.Core.Models;

public static class KaloscopeArtistConstants
{
    public const string ModelKey = "kaloscope3";
    public const string ModelVersion = "v1";
    public const int EmbeddingDim = 256;
    public const string ModelFileName = "kaloscope3_v1_fp16.onnx";
    public const string ClassMappingFileName = "class_mapping.csv";
    public const string SelfTrainedTagSource = "KaloscopeArtist";
    public const string BuiltInTagSource = "KaloscopeBuiltInArtist";
}

public enum ArtistMatchComputeMode
{
    ComputeMissingAndMatch = 0,
    RematchCachedOnly = 1,
    RecomputeAllAndMatch = 2
}

public sealed record KaloscopeInferenceResult(
    float[] StyleEmbedding256,
    int Top1ClassId,
    float Top1Prob,
    string? Top1ArtistName);

public sealed record KaloscopeAutoTagOptions(
    bool Enabled = true,
    double ArtistSimilarityThreshold = 0.62,
    double ArtistMarginThreshold = 0.05,
    bool EnableBuiltInFallback = true,
    double BuiltInProbThreshold = 0.50,
    int GpuMemLimitMb = 2048,
    bool AutoReleaseSessionOnIdle = true);

public sealed record ArtistStoreSearchMatch(
    string ArtistName,
    double Top1Similarity,
    double Top2Similarity,
    double Margin);

public sealed record ArtistMatchRequest(
    string? FolderPath,
    bool Recursive = true,
    ArtistMatchComputeMode ComputeMode = ArtistMatchComputeMode.ComputeMissingAndMatch,
    double SimilarityThreshold = 0.62,
    double MarginThreshold = 0.05,
    bool EnableBuiltInFallback = true,
    double BuiltInProbThreshold = 0.50,
    int BatchSize = 4,
    int GpuMemLimitMb = 2048,
    bool AutoReleaseSessionAfterRun = true);

public sealed record ArtistMatchProgress(
    int ProcessedCount,
    int TotalCount,
    int ComputedCount,
    int CachedHitCount,
    int MatchedSelfTrainedCount,
    int MatchedBuiltInCount,
    int MissingCacheCount,
    int WrittenTagsCount,
    string Stage,
    long OperationId = 0);

public sealed record ArtistMatchResult(
    int TotalImages,
    int ComputedCount,
    int CachedHitCount,
    int MissingCacheCount,
    int MatchedSelfTrainedCount,
    int MatchedBuiltInCount,
    int WrittenTagsCount,
    int FailedCount,
    bool Completed,
    bool Cancelled,
    string? ErrorMessage = null);

public sealed record ArtistPredictionWrite(
    long ImageMetaId,
    int Top1ClassId,
    float Top1Prob,
    string? FileHash,
    long SourceFileSize,
    long SourceLastWriteTicks,
    long SourceRevision = 0);

public sealed record KaloscopeCandidateRecord(
    long ImageMetaId,
    string FilePath,
    long FileSize,
    long LastWriteTicks,
    string? FileHash,
    long SourceRevision,
    float[]? CachedEmbedding,
    bool HasValidEmbedding,
    int? CachedTop1ClassId,
    float? CachedTop1Prob,
    bool HasValidPrediction);

public sealed record KaloscopeTagReplacement(
    long ImageMetaId,
    long SourceRevision,
    string? TagName,
    string? TagSource);
