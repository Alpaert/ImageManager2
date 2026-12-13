using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

public interface IVirtualFolderRepository
{
    Task<IReadOnlyList<VirtualFolderInfo>> GetChildrenAsync(long? parentId, CancellationToken cancellationToken = default);
    Task<VirtualFolderInfo?> GetByIdAsync(long folderId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VirtualFolderInfo>> GetAncestorsAsync(long folderId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VirtualFolderMatch>> FindByPrefixAsync(string prefix, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VirtualFolderMatch>> SearchByKeywordAsync(string keyword, int maxResults = 50,
        CancellationToken cancellationToken = default) =>
        FindByPrefixAsync(keyword, cancellationToken);
    Task<VirtualFolderInfo> CreateAsync(long? parentId, string name, CancellationToken cancellationToken = default);
    Task RenameAsync(long folderId, string name, CancellationToken cancellationToken = default);
    Task SetLastPageIndexAsync(long folderId, int pageIndex, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VirtualMediaEntry>> GetMembersAsync(long folderId, bool recursive, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<VirtualFolderMembership>> GetMembershipsAsync(long rootFolderId, bool recursive,
        IReadOnlyCollection<long> mediaIds, CancellationToken cancellationToken = default);
    Task<VirtualFolderAddResult> AddMembersAsync(long folderId, IReadOnlyCollection<MediaReference> media,
        CancellationToken cancellationToken = default);
    Task<int> RemoveMembersAsync(long rootFolderId, bool recursive,
        IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken cancellationToken = default);
    Task<VirtualFolderDeletePlan> PreviewDeleteAsync(long folderId, CancellationToken cancellationToken = default);
    Task DeleteSubtreeAsync(long folderId, string expectedSnapshotToken, CancellationToken cancellationToken = default);
}
