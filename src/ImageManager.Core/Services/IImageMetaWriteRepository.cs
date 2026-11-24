using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

public interface IImageMetaWriteRepository
{
    Task<int> PublishAutoTagResultsAsync(IReadOnlyList<AutoTagPublication> items, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Revision-checked inference publication is not supported by this repository.");
    Task SetPersonalRatingAsync(string filePath, int? rating, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Personal rating writes are not supported by this repository.");
    Task SetUnratedPersonalRatingsAsync(IReadOnlyCollection<string> filePaths, int rating,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Personal rating writes are not supported by this repository.");
    Task<long> UpsertAsync(ImageMeta meta);
    Task BulkUpsertAsync(List<ImageMeta> metas);
    Task<int> DeleteAsync(long id);
    Task<int> DeleteByPathAsync(string filePath);
    Task<int> DeleteByFolderAsync(string folderPath, bool recursive = true);
    Task SetFolderIdAsync(string filePath, long folderId);
    Task<int> UnlinkFolderIdAsync(long folderId);
    Task<int> UnlinkOrphanFolderIdsAsync();
    Task UpdateFilePathAsync(long id, string newPath, long newFolderId);
    Task UpdateDimensionsByPathsAsync(IReadOnlyDictionary<string, (int Width, int Height)> dimensions);
    Task SetSystemRatingByPathAsync(string filePath, int rating);
    Task SetSystemRatingBatchAsync(IReadOnlyList<(long ImageId, int Rating)> items);
    Task SetAutoTagStatusByPathAsync(string filePath, int status);
    Task SetAutoTagStatusBatchAsync(List<string> filePaths, int status);
    Task<Dictionary<string, (long Id, int Status)>> RegisterAutoTagFilesAsync(
        IReadOnlyList<AutoTagFileRegistration> files, CancellationToken cancellationToken = default);
}
