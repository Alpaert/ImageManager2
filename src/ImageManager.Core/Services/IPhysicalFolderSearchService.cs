using ImageManager.Core.Catalog;

namespace ImageManager.Core.Services;

/// <summary>
/// Searches imported physical folder trees across arbitrary unexpanded depths without blocking the UI thread.
/// </summary>
public interface IPhysicalFolderSearchService
{
    /// <summary>
    /// Searches <paramref name="roots"/> for folders matching <paramref name="keyword"/>.
    /// When fast cached/in-memory hits are ready before full disk indexing finishes,
    /// invokes <paramref name="onPartialResults"/> immediately and returns the complete ranked list once done.
    /// </summary>
    Task<IReadOnlyList<PhysicalFolderSearchResult>> SearchAsync(
        IReadOnlyList<PhysicalFolderSearchRoot> roots,
        string keyword,
        int maxResults = SidebarSearchMatcher.DefaultMaxResults,
        Action<IReadOnlyList<PhysicalFolderSearchResult>>? onPartialResults = null,
        CancellationToken ct = default);

    /// <summary>
    /// Invalidates cached directory index entries for <paramref name="path"/> after folder add/remove/archive/move/delete.
    /// </summary>
    void InvalidatePath(string path, bool includeDescendants = true);

    /// <summary>
    /// Updates cached direct children for <paramref name="parentPath"/> when live directory contents are observed.
    /// </summary>
    void NotifyDirectorySynced(string parentPath, IReadOnlyList<string> liveChildDirectories);
}
