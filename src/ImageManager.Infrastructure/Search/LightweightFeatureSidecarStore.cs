using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 轻量特征二进制侧车库统一门面：聚合感知相似（Perceptual）与颜色/氛围（Color/Atmosphere）定长侧车。
/// </summary>
public sealed class LightweightFeatureSidecarStore : ILightweightFeatureSidecarStore
{
    private readonly PerceptualSidecarStore _perceptual;
    private readonly SignatureSidecarStore _signatures;

    public LightweightFeatureSidecarStore(string rootDirectory, IDbContextFactory dbFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(dbFactory);
        _perceptual = new PerceptualSidecarStore(rootDirectory, dbFactory);
        _signatures = new SignatureSidecarStore(rootDirectory, dbFactory);
    }

    public Task EnsurePerceptualSyncedAsync(CancellationToken ct = default)
        => _perceptual.EnsureSyncedAsync(ct);

    public Task<PerceptualSidecarSearchResult> SearchPerceptualTopKAsync(
        ulong averageHash,
        ulong differenceHash,
        ulong perceptualHash,
        ReadOnlyMemory<double> histogram,
        IReadOnlySet<long>? allowedImageIds,
        int limit,
        CancellationToken ct = default)
        => _perceptual.SearchTopKAsync(
            averageHash, differenceHash, perceptualHash, histogram, allowedImageIds, limit, ct);

    internal Task<SidecarClusterScanOutput> FindPerceptualNearDuplicatesAsync(
        DuplicateScopeFilter scopeFilter,
        IReadOnlySet<long>? skipImageIds,
        DuplicateSensitivityPreset sensitivity,
        IReadOnlySet<(long, long)> ignoredPairs,
        CancellationToken ct = default)
        => _perceptual.FindNearDuplicatesAsync(scopeFilter, skipImageIds, sensitivity, ignoredPairs, ct);

    public Task EnsureSignatureSyncedAsync(
        LightweightSignatureKind kind,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        CancellationToken ct = default)
        => _signatures.EnsureSyncedAsync(kind, modelKey, modelVersion, expectedDimension, ct);

    public Task<SignatureSidecarSearchResult> SearchSignatureTopKAsync(
        LightweightSignatureKind kind,
        string modelKey,
        string modelVersion,
        ReadOnlyMemory<float> queryVector,
        IReadOnlySet<long>? allowedImageIds,
        int limit,
        CancellationToken ct = default)
        => _signatures.SearchTopKAsync(kind, modelKey, modelVersion, queryVector, allowedImageIds, limit, ct);

    public Task DeleteSignatureModelAsync(string modelKey, string modelVersion, CancellationToken ct = default)
        => _signatures.DeleteModelAsync(modelKey, modelVersion, ct);

    public async Task<IReadOnlyList<LightweightSidecarStats>> GetStatsAsync(CancellationToken ct = default)
    {
        var results = new List<LightweightSidecarStats>();
        var perceptual = await _perceptual.GetStatsAsync(ct).ConfigureAwait(false);
        if (perceptual is not null)
            results.Add(perceptual);
        results.AddRange(await _signatures.GetStatsAsync(ct).ConfigureAwait(false));
        return results;
    }

    public void Dispose()
    {
        _perceptual.Dispose();
        _signatures.Dispose();
    }
}
