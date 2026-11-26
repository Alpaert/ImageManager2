using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ImageManager.Core.Search;

/// <summary>
/// 语义向量提取服务契约（自然语言搜图与语义图搜图共享）。
/// </summary>
public interface ISemanticEmbeddingService : IDisposable
{
    string ModelKey { get; }
    string ModelVersion { get; }
    int EmbeddingDimension { get; }
    string ModelDirectory { get; }
    string RuntimeDirectory { get; }

    void ValidateModelFiles();

    Task<float[]> GetImageEmbeddingAsync(string imagePath, CancellationToken ct = default);

    Task<IReadOnlyList<float[]?>> GetImageEmbeddingsBatchAsync(
        IReadOnlyList<string> imagePaths,
        CancellationToken ct = default);

    Task<float[]> GetTextEmbeddingAsync(string text, CancellationToken ct = default);

    void ReleaseModel();
}
