using ImageManager.Core.Models;
using ImageManager.Core.Search;

namespace ImageManager.Core.Services;

public interface ISimilarImageService
{
    void InvalidateVectorSnapshots();
    void InvalidatePerceptualSnapshot();
    void TrimSnapshotsForMemoryPressure() { }

    bool SupportsIdScopeSearch => false;

    Task<List<SimilaritySearchResult>> SearchByImageAsync(
        string baseFilePath,
        IEnumerable<string> candidates,
        SimilaritySearchMode mode,
        int limit = 50,
        CancellationToken ct = default);

    Task<List<SimilaritySearchResult>> SearchByTextAsync(
        string query,
        IEnumerable<string> candidates,
        int limit = 50,
        CancellationToken ct = default);

    Task<List<SimilaritySearchResult>> SearchByImageInScopeAsync(
        string baseFilePath,
        SearchIdScope scope,
        SimilaritySearchMode mode,
        int limit = 50,
        CancellationToken ct = default)
        => throw new NotSupportedException("ID-scope search is not supported by this implementation.");

    Task<List<SimilaritySearchResult>> SearchByTextInScopeAsync(
        string query,
        SearchIdScope scope,
        int limit = 50,
        CancellationToken ct = default)
        => throw new NotSupportedException("ID-scope search is not supported by this implementation.");
}
