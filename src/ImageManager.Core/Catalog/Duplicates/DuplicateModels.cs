using ImageManager.Core.Search;

namespace ImageManager.Core.Catalog.Duplicates;

/// <summary>查重范围模式：单范围查重或跨目录 A vs B 对照。</summary>
public enum DuplicateScopeMode
{
    SingleScope = 0,
    CrossPoolComparison = 1
}

/// <summary>三档重复检测引擎标识。</summary>
public enum DuplicateMatchTier
{
    ExactMd5 = 0,
    Perceptual = 1,
    SscdDerivative = 2
}

/// <summary>视觉相似与 SSCD 派生图检测灵敏度预设。</summary>
public enum DuplicateSensitivityPreset
{
    Strict = 0,
    Standard = 1,
    Loose = 2
}

/// <summary>候选图所属作用域角色（跨目录对照时区分基准保留池 A 与待检入库池 B）。</summary>
public enum DuplicatePoolRole
{
    Single = 0,
    BaselineA = 1,
    CandidateB = 2
}

/// <summary>自动推荐保留规则（默认优先画质）。</summary>
public enum DuplicateKeepStrategy
{
    QualityFirst = 0,
    BaselinePoolAFirst = 1,
    LargestFileSizeFirst = 2,
    OldestImportedFirst = 3,
    NewestImportedFirst = 4,
    ShortestPathFirst = 5
}

/// <summary>重复副本安全处置方式。</summary>
public enum DuplicateDisposalMode
{
    MoveToQuarantine = 0,
    SendToRecycleBin = 1
}

/// <summary>查重扫描请求参数。</summary>
public sealed record DuplicateScanRequest(
    DuplicateScopeMode ScopeMode,
    SearchScopeSelection SingleScope,
    SearchScopeSelection? PoolAScope = null,
    SearchScopeSelection? PoolBScope = null,
    BrowseLocation? CurrentLocation = null,
    bool EnableExactMd5 = true,
    bool EnablePerceptual = true,
    bool EnableSscd = true,
    DuplicateSensitivityPreset Sensitivity = DuplicateSensitivityPreset.Strict,
    bool IncludeWithinPoolBDuplicates = false,
    DuplicateKeepStrategy InitialKeepStrategy = DuplicateKeepStrategy.QualityFirst);

/// <summary>查重扫描实时进度。</summary>
public sealed record DuplicateScanProgress(
    string Stage,
    int Processed,
    int Total,
    string Message);

/// <summary>重复组中的单张候选图片完整信息。</summary>
public sealed record DuplicateCandidateItem(
    long ImageMetaId,
    string FilePath,
    string FolderPath,
    string FileName,
    string Extension,
    int Width,
    int Height,
    long FileSize,
    string? FileHash,
    int? PersonalRating,
    int SystemRating,
    int AutoTagStatus,
    DateTime CreatedAt,
    IReadOnlyList<string> ManualTags,
    IReadOnlyList<long> VirtualFolderIds,
    IReadOnlyList<string> VirtualFolderNames,
    DuplicatePoolRole PoolRole,
    DuplicateMatchTier MatchTier,
    float SimilarityScore,
    string MatchReason)
{
    public long Pixels => Width > 0 && Height > 0 ? (long)Width * Height : 0L;
}

/// <summary>单个互斥重复组（任意图片在一次扫描结果中最多属于一个组）。</summary>
public sealed record DuplicateGroup(
    string GroupId,
    DuplicateMatchTier GroupTier,
    IReadOnlyList<DuplicateCandidateItem> Items,
    long RecommendedKeepImageId,
    float MaxSimilarityScore)
{
    public bool IsPureExact => GroupTier == DuplicateMatchTier.ExactMd5;
}

/// <summary>本次查重各索引维度的覆盖率与性能遥测。</summary>
public sealed record DuplicateScanCoverage(
    int ScopedImageCount,
    int PoolACount,
    int PoolBCount,
    int Md5ReadyCount,
    int PerceptualIndexedCount,
    int SscdIndexedCount,
    int IgnoredPairsSkipped,
    long ElapsedMs);

/// <summary>查重扫描完整输出。</summary>
public sealed record DuplicateScanResult(
    IReadOnlyList<DuplicateGroup> Groups,
    DuplicateScanCoverage Coverage,
    bool Cancelled = false);

/// <summary>单组最终处置决策：KeepImageId &gt; 0 时保留该图并可无损合并元数据；KeepImageId == 0 表示整组全部清理（不做元数据合并）。</summary>
public sealed record DuplicateGroupDecision(
    string GroupId,
    long KeepImageId,
    IReadOnlyList<long> DisposeImageIds);

/// <summary>批量处置执行计划。</summary>
public sealed record DuplicateDisposalPlan(
    IReadOnlyList<DuplicateGroupDecision> Decisions,
    DuplicateDisposalMode DisposalMode,
    string? QuarantineDirectory,
    bool MergeMetadata = true);

/// <summary>批量处置实时进度。</summary>
public sealed record DuplicateDisposalProgress(
    int ProcessedGroups,
    int TotalGroups,
    int DisposedFiles,
    string CurrentMessage);

/// <summary>无损元数据合并预览（供 UI 在清理前透明展示合并结果）。</summary>
public sealed record DuplicateMetadataMergePreview(
    IReadOnlyList<string> TagsToAdd,
    int? CurrentPersonalRating,
    int? MergedPersonalRating,
    IReadOnlyList<string> VirtualFoldersToAdd)
{
    public bool HasAnyMerge =>
        TagsToAdd.Count > 0 ||
        (MergedPersonalRating.HasValue && MergedPersonalRating != CurrentPersonalRating) ||
        VirtualFoldersToAdd.Count > 0;
}

/// <summary>单次处置失败明细。</summary>
public sealed record DuplicateDisposalError(
    long ImageMetaId,
    string FilePath,
    string Reason);

/// <summary>批量处置执行结果。</summary>
public sealed record DuplicateDisposalResult(
    int DisposedCount,
    int FailedCount,
    int SkippedCount,
    long ReclaimedBytes,
    int MergedTagCount,
    int MergedVirtualFolderCount,
    int UpgradedRatingCount,
    IReadOnlyList<string> DisposedPaths,
    IReadOnlyList<string> KeptPathsWithMergedMetadata,
    IReadOnlyList<DuplicateDisposalError> Errors,
    bool Cancelled = false);

/// <summary>已忽略非重复图片对记录。</summary>
public sealed record DuplicateIgnoredPairInfo(
    long ImageIdA,
    string FilePathA,
    long ImageIdB,
    string FilePathB,
    string CreatedAt);
