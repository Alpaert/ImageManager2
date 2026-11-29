using ImageManager.Core.Models;
using ImageManager.Core.Search;

namespace ImageManager.Core.Services;

public interface IRegionSearchService
{
    // Optional bounded model keep-alive. Creating a session must not load a model.
    // Disposing it must not synchronously release native inference resources.
    IDisposable? BeginSession() => null;

    bool SupportsIdScopeSearch => false;

    // Coordinates refer to the first frame's raw raster. A null region uses the whole image.
    Task<RegionSearchResponse> SearchAsync(
        string imagePath,
        ImageRegion? region,
        IReadOnlyCollection<string> candidates,
        RegionSearchMode mode,
        int limit,
        CancellationToken ct = default);

    Task<RegionSearchResponse> SearchInScopeAsync(
        string imagePath,
        ImageRegion? region,
        SearchIdScope scope,
        RegionSearchMode mode,
        int limit,
        CancellationToken ct = default)
        => throw new NotSupportedException("ID-scope search is not supported by this implementation.");
}
