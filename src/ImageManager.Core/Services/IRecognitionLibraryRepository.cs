using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

public interface IRecognitionLibraryRepository
{
    Task SyncExistingStoreEntriesAsync(
        LibraryBuildTarget target,
        IReadOnlyDictionary<string, int> storeCounts,
        string? modelVersion,
        CancellationToken ct = default);

    Task<IReadOnlyList<RecognitionEntrySummary>> GetEntrySummariesAsync(
        LibraryBuildTarget target,
        CancellationToken ct = default);

    Task<RecognitionEntryDetail?> GetEntryDetailAsync(
        long entryId,
        CancellationToken ct = default);

    Task<RecognitionEntrySummary> CreateEntryAsync(
        LibraryBuildTarget target,
        string name,
        CancellationToken ct = default);

    Task<RecognitionEntrySummary> RenameEntryAsync(
        long entryId,
        string newName,
        CancellationToken ct = default);

    Task DeleteEntryAsync(
        long entryId,
        CancellationToken ct = default);

    Task<RecognitionFolderBinding> BindFolderAsync(
        long entryId,
        string folderPath,
        bool includeSubdirs = false,
        CancellationToken ct = default);

    Task UpdateFolderIncludeSubdirsAsync(
        long folderBindingId,
        bool includeSubdirs,
        CancellationToken ct = default);

    Task UnbindFolderAsync(
        long folderBindingId,
        CancellationToken ct = default);

    Task<int> ImportRootFoldersAsEntriesAsync(
        LibraryBuildTarget target,
        string rootDirectory,
        bool includeSubdirs = false,
        CancellationToken ct = default);

    Task<RecognitionLinkAddResult> AddDirectImageLinksAsync(
        long entryId,
        IReadOnlyCollection<MediaReference> media,
        CancellationToken ct = default);

    Task RemoveDirectImageLinkAsync(
        long entryId,
        long imageMetaId,
        CancellationToken ct = default);

    Task BindCollectionAsync(
        long entryId,
        long virtualFolderId,
        bool includeSubdirs = true,
        CancellationToken ct = default);

    Task UnbindCollectionAsync(
        long entryId,
        long virtualFolderId,
        CancellationToken ct = default);

    Task<int> ConvertCollectionToDirectLinksAsync(
        long entryId,
        long virtualFolderId,
        bool includeSubdirs = true,
        CancellationToken ct = default);

    Task<IReadOnlyList<RecognitionVirtualFolderOption>> GetAvailableCollectionsAsync(
        CancellationToken ct = default);

    Task MarkEntriesBuiltAsync(
        IReadOnlyList<(long EntryId, int SampleCount, string Signature, string ModelVersion)> updates,
        CancellationToken ct = default);
}
