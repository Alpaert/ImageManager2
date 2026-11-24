namespace ImageManager.Core.Models;

public sealed class VirtualFolderInfo
{
    public long Id { get; set; }
    public long? ParentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public int LastPageIndex { get; set; }
    public bool HasChildren { get; set; }
}

public sealed record MediaReference(long? ImageMetaId, string FilePath);
public sealed record VirtualFolderMembership(long VirtualFolderId, long ImageMetaId);
public sealed record VirtualMediaEntry(ImageMeta Media, IReadOnlyList<long> MembershipFolderIds, int GroupSortOrder = 0);
public sealed record VirtualFolderMatch(long Id, string Name, IReadOnlyList<VirtualFolderInfo> Ancestors)
{
    public string FullPath => string.Join(" / ", Ancestors.Select(folder => folder.Name));
}
public sealed record VirtualFolderAddResult(int RequestedCount, int AddedCount, int ExistingCount,
    IReadOnlyList<long> MediaIds);
public sealed record VirtualFolderDeletePlan(long FolderId, int DescendantCount, int MembershipCount,
    int MediaCount, string SnapshotToken);
public sealed record MediaRelinkRequest(long ImageMetaId, string ExpectedOldPath, string NewPath);
public sealed record MediaRelinkResult(long ImageMetaId, string OldPath, string NewPath, bool Updated);

public enum VirtualFolderError
{
    InvalidName, DuplicateName, FolderNotFound, InvalidMedia, ScopeChanged, IdentityConflict
}

public sealed class VirtualFolderOperationException(VirtualFolderError code, string message)
    : InvalidOperationException(message)
{
    public VirtualFolderError Code { get; } = code;
}
