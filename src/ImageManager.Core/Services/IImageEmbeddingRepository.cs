using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

public sealed record ImageEmbeddingRecord(
    long ImageMetaId,
    string FilePath,
    string? FileHash,
    float[] Embedding,
    long SourceFileSize = 0,
    long SourceLastWriteTicks = 0,
    long SourceRevision = 0);

public sealed record SearchIndexCandidate(
    long ImageMetaId,
    string FilePath,
    long FileSize,
    long LastWriteTicks,
    long SourceRevision = 0);

public sealed record SearchEmbeddingWrite(
    long ImageMetaId,
    long SourceFileSize,
    long SourceLastWriteTicks,
    float[] Embedding,
    long SourceRevision = 0);

public sealed record ImageEmbeddingWrite(
    long ImageMetaId, string? FileHash, float[] Embedding, long SourceRevision = 0);

public interface IImageEmbeddingRepository
{
    Task UpsertBatchAsync(
        IReadOnlyList<ImageEmbeddingWrite> embeddings,
        string modelKey,
        string modelVersion);

    Task UpsertAsync(
        long imageMetaId,
        string? fileHash,
        float[] embedding,
        string modelKey,
        string modelVersion,
        long sourceRevision = 0);

    Task<List<ImageEmbeddingRecord>> GetByFolderPrefixAsync(
        string folderPath,
        string modelKey,
        string modelVersion);

    Task UpsertSearchBatchAsync(
        IReadOnlyList<SearchEmbeddingWrite> embeddings,
        string modelKey,
        string modelVersion);

    Task<List<ImageEmbeddingRecord>> GetValidSearchEmbeddingsByPathsAsync(
        string modelKey,
        string modelVersion,
        IReadOnlyCollection<string> filePaths,
        CancellationToken ct = default);

    Task<List<SearchIndexCandidate>> GetSearchIndexCandidatesAsync(VectorIndexScope scope);

    Task<int> GetValidSearchEmbeddingCountAsync(
        string modelKey,
        string modelVersion);

    Task<HashSet<long>> GetValidSearchEmbeddingIdsAsync(
        string modelKey,
        string modelVersion);

    Task DeleteModelAsync(string modelKey, string modelVersion);

    Task DeleteModelForImagesAsync(
        string modelKey,
        string modelVersion,
        IReadOnlyCollection<long> imageMetaIds);

    Task<int> AddCharacterEmbeddingTagsAsync(
        IReadOnlyList<(long ImageMetaId, string TagName, long SourceRevision)> matches,
        string source);

    Task<List<KaloscopeCandidateRecord>> GetKaloscopeCandidatesAsync(
        string? folderPath,
        bool recursive,
        string modelVersion,
        CancellationToken ct = default);

    Task<HashSet<long>> GetValidKaloscopeImageIdsAsync(
        IReadOnlyCollection<long> imageMetaIds,
        string modelVersion,
        CancellationToken ct = default);

    Task UpsertArtistPredictionBatchAsync(
        IReadOnlyList<ArtistPredictionWrite> predictions,
        string modelVersion,
        CancellationToken ct = default);

    Task<int> ReplaceKaloscopeArtistTagsAsync(
        IReadOnlyList<KaloscopeTagReplacement> replacements,
        CancellationToken ct = default);

    Task<Dictionary<long, List<(string TagName, string TagSource)>>> GetExistingKaloscopeArtistTagsAsync(
        CancellationToken ct = default);

    Task<Dictionary<string, float[]>> GetReusableEmbeddingsByPathsAsync(
        string modelKey,
        string modelVersion,
        IReadOnlyCollection<string> filePaths,
        CancellationToken ct = default);

    Task<List<ImageEmbeddingRecord>> GetAllByModelAsync(
        string modelKey,
        string modelVersion,
        CancellationToken ct = default);

    Task<Dictionary<string, int>> GetTagHitCountsBySourceAsync(
        IReadOnlyCollection<string> sources,
        CancellationToken ct = default);

    Task<int> DeleteTagsByNameAndSourcesAsync(
        string tagName,
        IReadOnlyCollection<string> sources,
        CancellationToken ct = default);
}
