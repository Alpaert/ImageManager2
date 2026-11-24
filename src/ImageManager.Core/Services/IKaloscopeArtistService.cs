using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

/// <summary>
/// Inference service contract for Kaloscope 3.0 artist style embedding (256d) and 44k built-in classifier.
/// </summary>
public interface IKaloscopeArtistService
{
    bool IsAvailable { get; }
    bool IsModelLoaded { get; }
    int BuiltInClassCount { get; }
    void ConfigureGpuMemLimitMb(int gpuMemLimitMb);
    string? GetBuiltInClassName(int classId);
    Task EnsureLoadedAsync(CancellationToken ct = default);
    Task<KaloscopeInferenceResult?> InferAsync(string imagePath, CancellationToken ct = default);
    Task<IReadOnlyList<KaloscopeInferenceResult?>> InferBatchAsync(IReadOnlyList<string> imagePaths, CancellationToken ct = default);
    void ReleaseSession();
}
