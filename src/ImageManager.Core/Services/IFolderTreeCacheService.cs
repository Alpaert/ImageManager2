namespace ImageManager.Core.Services;

/// <summary>Cached direct-child folder summary used to avoid re-probing grandchild directories on tree expansion.</summary>
public sealed record CachedFolderChild(string Name, bool HasChildren);

/// <summary>Stores and retrieves lazily discovered physical folder tree levels.</summary>
public interface IFolderTreeCacheService
{
    Task<IReadOnlyList<CachedFolderChild>?> TryGetChildrenAsync(
        string parentPath, CancellationToken ct = default);

    Task SaveChildrenAsync(
        string parentPath, IReadOnlyList<CachedFolderChild> children, CancellationToken ct = default);

    Task InvalidateAsync(
        string path, bool includeDescendants = false, CancellationToken ct = default);

    Task FlushAsync(CancellationToken ct = default);
}
