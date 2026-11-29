using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// IImageEmbeddingRepository 轻量装饰器：在不修改冻结文件 ImageEmbeddingRepository 的前提下，
/// 在角色/画师标签写入与删除路径自动通知 ITagBitmapCache 失效，确保位图缓存零脏读。
/// </summary>
public sealed class TagCacheInvalidatingEmbeddingRepository(
    IImageEmbeddingRepository inner,
    ITagBitmapCache tagBitmapCache) : IImageEmbeddingRepository
{
    private readonly IImageEmbeddingRepository _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly ITagBitmapCache _tagBitmapCache = tagBitmapCache ?? throw new ArgumentNullException(nameof(tagBitmapCache));

    public Task UpsertBatchAsync(IReadOnlyList<ImageEmbeddingWrite> embeddings, string modelKey, string modelVersion)
        => _inner.UpsertBatchAsync(embeddings, modelKey, modelVersion);

    public Task UpsertAsync(long imageMetaId, string? fileHash, float[] embedding, string modelKey, string modelVersion, long sourceRevision = 0)
        => _inner.UpsertAsync(imageMetaId, fileHash, embedding, modelKey, modelVersion, sourceRevision);

    public Task<List<ImageEmbeddingRecord>> GetByFolderPrefixAsync(string folderPath, string modelKey, string modelVersion)
        => _inner.GetByFolderPrefixAsync(folderPath, modelKey, modelVersion);

    public Task UpsertSearchBatchAsync(IReadOnlyList<SearchEmbeddingWrite> embeddings, string modelKey, string modelVersion)
        => _inner.UpsertSearchBatchAsync(embeddings, modelKey, modelVersion);

    public Task<List<ImageEmbeddingRecord>> GetValidSearchEmbeddingsByPathsAsync(
        string modelKey, string modelVersion, IReadOnlyCollection<string> filePaths, CancellationToken ct = default)
        => _inner.GetValidSearchEmbeddingsByPathsAsync(modelKey, modelVersion, filePaths, ct);

    public Task<List<SearchIndexCandidate>> GetSearchIndexCandidatesAsync(VectorIndexScope scope)
        => _inner.GetSearchIndexCandidatesAsync(scope);

    public Task<int> GetValidSearchEmbeddingCountAsync(string modelKey, string modelVersion)
        => _inner.GetValidSearchEmbeddingCountAsync(modelKey, modelVersion);

    public Task<HashSet<long>> GetValidSearchEmbeddingIdsAsync(string modelKey, string modelVersion)
        => _inner.GetValidSearchEmbeddingIdsAsync(modelKey, modelVersion);

    public Task DeleteModelAsync(string modelKey, string modelVersion)
        => _inner.DeleteModelAsync(modelKey, modelVersion);

    public Task DeleteModelForImagesAsync(string modelKey, string modelVersion, IReadOnlyCollection<long> imageMetaIds)
        => _inner.DeleteModelForImagesAsync(modelKey, modelVersion, imageMetaIds);

    public async Task<int> AddCharacterEmbeddingTagsAsync(
        IReadOnlyList<(long ImageMetaId, string TagName, long SourceRevision)> matches,
        string source)
    {
        var written = await _inner.AddCharacterEmbeddingTagsAsync(matches, source).ConfigureAwait(false);
        if (written > 0)
            _tagBitmapCache.InvalidateAll();
        return written;
    }

    public Task<List<KaloscopeCandidateRecord>> GetKaloscopeCandidatesAsync(
        string? folderPath, bool recursive, string modelVersion, CancellationToken ct = default)
        => _inner.GetKaloscopeCandidatesAsync(folderPath, recursive, modelVersion, ct);

    public Task<HashSet<long>> GetValidKaloscopeImageIdsAsync(
        IReadOnlyCollection<long> imageMetaIds, string modelVersion, CancellationToken ct = default)
        => _inner.GetValidKaloscopeImageIdsAsync(imageMetaIds, modelVersion, ct);

    public Task UpsertArtistPredictionBatchAsync(
        IReadOnlyList<ArtistPredictionWrite> predictions, string modelVersion, CancellationToken ct = default)
        => _inner.UpsertArtistPredictionBatchAsync(predictions, modelVersion, ct);

    public async Task<int> ReplaceKaloscopeArtistTagsAsync(
        IReadOnlyList<KaloscopeTagReplacement> replacements,
        CancellationToken ct = default)
    {
        var written = await _inner.ReplaceKaloscopeArtistTagsAsync(replacements, ct).ConfigureAwait(false);
        if (replacements is { Count: > 0 })
            _tagBitmapCache.InvalidateAll();
        return written;
    }

    public Task<Dictionary<long, List<(string TagName, string TagSource)>>> GetExistingKaloscopeArtistTagsAsync(
        CancellationToken ct = default)
        => _inner.GetExistingKaloscopeArtistTagsAsync(ct);

    public Task<Dictionary<string, float[]>> GetReusableEmbeddingsByPathsAsync(
        string modelKey, string modelVersion, IReadOnlyCollection<string> filePaths, CancellationToken ct = default)
        => _inner.GetReusableEmbeddingsByPathsAsync(modelKey, modelVersion, filePaths, ct);

    public Task<List<ImageEmbeddingRecord>> GetAllByModelAsync(
        string modelKey, string modelVersion, CancellationToken ct = default)
        => _inner.GetAllByModelAsync(modelKey, modelVersion, ct);

    public Task<Dictionary<string, int>> GetTagHitCountsBySourceAsync(
        IReadOnlyCollection<string> sources, CancellationToken ct = default)
        => _inner.GetTagHitCountsBySourceAsync(sources, ct);

    public async Task<int> DeleteTagsByNameAndSourcesAsync(
        string tagName, IReadOnlyCollection<string> sources, CancellationToken ct = default)
    {
        var deleted = await _inner.DeleteTagsByNameAndSourcesAsync(tagName, sources, ct).ConfigureAwait(false);
        if (deleted > 0)
            _tagBitmapCache.InvalidateAll();
        return deleted;
    }
}
