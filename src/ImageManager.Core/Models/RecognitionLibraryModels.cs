namespace ImageManager.Core.Models;

public enum RecognitionSampleSourceKind
{
    Folder = 0,
    DirectLink = 1,
    Collection = 2
}

public enum RecognitionEntrySyncState
{
    Empty = 0,
    Pending = 1,
    Changed = 2,
    Synced = 3
}

public sealed record RecognitionFolderBinding(
    long Id,
    long EntryId,
    string FolderPath,
    bool IncludeSubdirs);

public sealed record RecognitionCollectionBinding(
    long EntryId,
    long VirtualFolderId,
    string CollectionName,
    string CollectionPath,
    bool IncludeSubdirs,
    int CurrentImageCount);

public sealed record RecognitionDirectLinkItem(
    long EntryId,
    long ImageMetaId,
    string FilePath,
    bool ExistsOnDisk = true);

public sealed record RecognitionResolvedSample(
    string FilePath,
    long? ImageMetaId,
    RecognitionSampleSourceKind SourceKind,
    string SourceLabel);

public sealed record RecognitionEntrySummary(
    long Id,
    LibraryBuildTarget Target,
    string Name,
    bool IsBuilt,
    int BuiltSampleCount,
    string? BuiltSignature,
    string? BuiltModelVersion,
    DateTime? BuiltAtUtc,
    int FolderCount,
    int FolderImageCount,
    int DirectLinkCount,
    int CollectionCount,
    int CollectionImageCount,
    int DedupSampleCount,
    string CurrentSignature,
    RecognitionEntrySyncState SyncState,
    int MatchedTagCount);

public sealed record RecognitionEntryDetail(
    RecognitionEntrySummary Summary,
    IReadOnlyList<RecognitionFolderBinding> Folders,
    IReadOnlyList<RecognitionCollectionBinding> Collections,
    IReadOnlyList<RecognitionDirectLinkItem> DirectLinks,
    IReadOnlyList<RecognitionResolvedSample> ResolvedSamples);

public sealed record RecognitionVirtualFolderOption(
    long VirtualFolderId,
    string Name,
    string FullPath,
    int RecursiveImageCount);

public sealed record RecognitionLinkAddResult(
    long EntryId,
    string EntryName,
    int RequestedCount,
    int AddedCount,
    int DuplicateCount);
