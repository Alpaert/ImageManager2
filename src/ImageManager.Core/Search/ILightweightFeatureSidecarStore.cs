namespace ImageManager.Core.Search;

public enum LightweightSignatureKind
{
    Color = 1,
    Atmosphere = 2
}

public readonly record struct PerceptualSidecarMatch(
    long ImageMetaId,
    float Score,
    bool IsStrict,
    long FileSize,
    long LastWriteTicks);

public sealed record PerceptualSidecarSearchResult(
    IReadOnlyList<PerceptualSidecarMatch> Matches,
    int EvaluatedCount,
    int HistogramEvaluatedCount,
    int TotalActiveCount);

public readonly record struct SignatureSidecarMatch(
    long ImageMetaId,
    float Score,
    long SourceFileSize,
    long SourceLastWriteTicks);

public sealed record SignatureSidecarSearchResult(
    IReadOnlyList<SignatureSidecarMatch> Matches,
    int EvaluatedCount,
    int TotalActiveCount);

public sealed record LightweightSidecarStats(
    string Key,
    int ActiveCount,
    long DiskBytes,
    string DirectoryPath);

/// <summary>
/// 轻量特征二进制侧车库契约：
/// 1) 感知相似（aHash/dHash/pHash + 64 维定点直方图，3-Hash 汉明短路 + mmap 并行）；
/// 2) 颜色（32 维）与氛围（51 维）定长 ushort 侧车（原汁原味卡方/加权 L2 + mmap 并行）。
/// </summary>
public interface ILightweightFeatureSidecarStore : IDisposable
{
    Task EnsurePerceptualSyncedAsync(CancellationToken ct = default);

    Task<PerceptualSidecarSearchResult> SearchPerceptualTopKAsync(
        ulong averageHash,
        ulong differenceHash,
        ulong perceptualHash,
        ReadOnlyMemory<double> histogram,
        IReadOnlySet<long>? allowedImageIds,
        int limit,
        CancellationToken ct = default);

    Task EnsureSignatureSyncedAsync(
        LightweightSignatureKind kind,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        CancellationToken ct = default);

    Task<SignatureSidecarSearchResult> SearchSignatureTopKAsync(
        LightweightSignatureKind kind,
        string modelKey,
        string modelVersion,
        ReadOnlyMemory<float> queryVector,
        IReadOnlySet<long>? allowedImageIds,
        int limit,
        CancellationToken ct = default);

    Task DeleteSignatureModelAsync(string modelKey, string modelVersion, CancellationToken ct = default);

    Task<IReadOnlyList<LightweightSidecarStats>> GetStatsAsync(CancellationToken ct = default);
}
