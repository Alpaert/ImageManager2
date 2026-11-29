using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Media;

namespace ImageManager.Infrastructure.Data.Repositories;

/// <summary>
/// Compatibility facade delegating to segregated catalog, tag/search, and hash repositories.
/// </summary>
public class ImageMetaRepository : IImageMetaRepository
{
    private readonly IImageMetaReadRepository _read;
    private readonly IImageMetaWriteRepository _write;
    private readonly IImageTagRepository _tag;
    private readonly IImageHashRepository _hash;

    public ImageMetaRepository(IDbContextFactory dbFactory, IHashDataVersionTracker? versionTracker = null)
        : this(
            new ImageMetaReadRepository(dbFactory),
            new ImageMetaWriteRepository(dbFactory, versionTracker),
            new ImageTagRepository(dbFactory),
            new ImageHashRepository(dbFactory, versionTracker))
    {
    }

    public ImageMetaRepository(
        IImageMetaReadRepository readRepository,
        IImageMetaWriteRepository writeRepository,
        IImageTagRepository tagRepository,
        IImageHashRepository hashRepository)
    {
        _read = readRepository ?? throw new ArgumentNullException(nameof(readRepository));
        _write = writeRepository ?? throw new ArgumentNullException(nameof(writeRepository));
        _tag = tagRepository ?? throw new ArgumentNullException(nameof(tagRepository));
        _hash = hashRepository ?? throw new ArgumentNullException(nameof(hashRepository));
    }

    // ==================== IImageMetaReadRepository ====================

    public Task<Dictionary<string, int?>> GetPersonalRatingsByPathsAsync(
        IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken = default)
        => _read.GetPersonalRatingsByPathsAsync(filePaths, cancellationToken);

    public Task<ImageMeta?> GetByIdAsync(long id) => _read.GetByIdAsync(id);
    public Task<ImageMeta?> GetByPathAsync(string filePath) => _read.GetByPathAsync(filePath);
    public Task<ImageMeta?> GetByPathAsync(string filePath, CancellationToken cancellationToken)
        => _read.GetByPathAsync(filePath, cancellationToken);
    public Task<List<ImageMeta>> GetByFolderAsync(string folderPath, bool recursive = true)
        => _read.GetByFolderAsync(folderPath, recursive);
    public Task<List<ImageMeta>> GetByFolderIdAsync(long folderId) => _read.GetByFolderIdAsync(folderId);
    public Task<IReadOnlyList<string>> GetFilePathsByFolderIdAsync(long folderId, CancellationToken cancellationToken = default)
        => _read.GetFilePathsByFolderIdAsync(folderId, cancellationToken);
    public Task<IReadOnlyList<ImageSortMetadata>> GetSortMetadataByFolderAsync(
        string folderPath, bool recursive, CancellationToken cancellationToken = default)
        => _read.GetSortMetadataByFolderAsync(folderPath, recursive, cancellationToken);
    public Task<IReadOnlyList<ImageSortMetadata>> GetSortMetadataByPathsAsync(
        IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken = default)
        => _read.GetSortMetadataByPathsAsync(filePaths, cancellationToken);
    public Task<int> CountByFolderIdAsync(long folderId) => _read.CountByFolderIdAsync(folderId);
    public Task<List<ImageMeta>> GetAllAsync() => _read.GetAllAsync();
    public Task<List<ImageMeta>> GetAllUnlinkedAsync() => _read.GetAllUnlinkedAsync();
    public Task<Dictionary<string, (int Width, int Height)>> GetDimensionsByPathsAsync(List<string> filePaths)
        => _read.GetDimensionsByPathsAsync(filePaths);
    public Task<Dictionary<string, int>> GetSystemRatingsByPathsAsync(List<string> filePaths)
        => _read.GetSystemRatingsByPathsAsync(filePaths);
    public Task<Dictionary<string, (long Id, int Status)>> GetStatusMapByPathsAsync(
        List<string> filePaths, CancellationToken cancellationToken = default, Action<int>? progress = null)
        => _read.GetStatusMapByPathsAsync(filePaths, cancellationToken, progress);
    public Task<Dictionary<string, long>> GetIdsByPathsAsync(List<string> filePaths)
        => _read.GetIdsByPathsAsync(filePaths);

    // ==================== IImageMetaWriteRepository ====================

    public Task<int> PublishAutoTagResultsAsync(
        IReadOnlyList<AutoTagPublication> items, CancellationToken cancellationToken = default)
        => _write.PublishAutoTagResultsAsync(items, cancellationToken);
    public Task SetPersonalRatingAsync(string filePath, int? rating, CancellationToken cancellationToken = default)
        => _write.SetPersonalRatingAsync(filePath, rating, cancellationToken);
    public Task SetUnratedPersonalRatingsAsync(
        IReadOnlyCollection<string> filePaths, int rating, CancellationToken cancellationToken = default)
        => _write.SetUnratedPersonalRatingsAsync(filePaths, rating, cancellationToken);
    public Task<long> UpsertAsync(ImageMeta meta) => _write.UpsertAsync(meta);
    public Task BulkUpsertAsync(List<ImageMeta> metas) => _write.BulkUpsertAsync(metas);
    public Task<int> DeleteAsync(long id) => _write.DeleteAsync(id);
    public Task<int> DeleteByPathAsync(string filePath) => _write.DeleteByPathAsync(filePath);
    public Task<int> DeleteByFolderAsync(string folderPath, bool recursive = true)
        => _write.DeleteByFolderAsync(folderPath, recursive);
    public Task SetFolderIdAsync(string filePath, long folderId) => _write.SetFolderIdAsync(filePath, folderId);
    public Task<int> UnlinkFolderIdAsync(long folderId) => _write.UnlinkFolderIdAsync(folderId);
    public Task<int> UnlinkOrphanFolderIdsAsync() => _write.UnlinkOrphanFolderIdsAsync();
    public Task UpdateFilePathAsync(long id, string newPath, long newFolderId)
        => _write.UpdateFilePathAsync(id, newPath, newFolderId);
    public Task UpdateDimensionsByPathsAsync(IReadOnlyDictionary<string, (int Width, int Height)> dimensions)
        => _write.UpdateDimensionsByPathsAsync(dimensions);
    public Task SetSystemRatingByPathAsync(string filePath, int rating)
        => _write.SetSystemRatingByPathAsync(filePath, rating);
    public Task SetSystemRatingBatchAsync(IReadOnlyList<(long ImageId, int Rating)> items)
        => _write.SetSystemRatingBatchAsync(items);
    public Task SetAutoTagStatusByPathAsync(string filePath, int status)
        => _write.SetAutoTagStatusByPathAsync(filePath, status);
    public Task SetAutoTagStatusBatchAsync(List<string> filePaths, int status)
        => _write.SetAutoTagStatusBatchAsync(filePaths, status);
    public Task<Dictionary<string, (long Id, int Status)>> RegisterAutoTagFilesAsync(
        IReadOnlyList<AutoTagFileRegistration> files, CancellationToken cancellationToken = default)
        => _write.RegisterAutoTagFilesAsync(files, cancellationToken);

    // ==================== IImageTagRepository ====================

    public bool SupportsScopedTagQuery => _tag.SupportsScopedTagQuery;
    public Task<List<string>> ExecuteScopedTagQueryAsync(TagSearchQuery query, SearchIdScope scope, CancellationToken ct = default)
        => _tag.ExecuteScopedTagQueryAsync(query, scope, ct);
    public Task SetTagsAsync(long imageId, List<string> tags) => _tag.SetTagsAsync(imageId, tags);
    public Task AddAutoTagsAsync(long imageId, List<string> tagNames) => _tag.AddAutoTagsAsync(imageId, tagNames);
    public Task AddAutoTagsBatchAsync(IReadOnlyList<(long ImageId, IReadOnlyList<string> TagNames)> items)
        => _tag.AddAutoTagsBatchAsync(items);
    public Task ReplaceAutoTagAsync(long imageId, string englishTagName, long chineseTagId)
        => _tag.ReplaceAutoTagAsync(imageId, englishTagName, chineseTagId);
    public Task ReplaceAutoTagsBatchAsync(List<(long ImageId, string EnglishName, long ChineseId)> replacements)
        => _tag.ReplaceAutoTagsBatchAsync(replacements);
    public Task DeleteAutoTagFromImageAsync(long imageId, string tagName)
        => _tag.DeleteAutoTagFromImageAsync(imageId, tagName);
    public Task<int> DeleteAllAutoTagsByFolderAsync(string folderPath, bool recursive = true)
        => _tag.DeleteAllAutoTagsByFolderAsync(folderPath, recursive);
    public Task ClearTagsAndStatusBatchAsync(List<string> filePaths) => _tag.ClearTagsAndStatusBatchAsync(filePaths);
    public Task<List<TagCount>> GetTagCountsAsync() => _tag.GetTagCountsAsync();
    public Task<List<string>> GetFilePathsByTagAsync(string tagName) => _tag.GetFilePathsByTagAsync(tagName);
    public Task<List<string>> GetFilePathsByTagsAsync(List<string> tagNames, bool requireAll)
        => _tag.GetFilePathsByTagsAsync(tagNames, requireAll);
    public Task<List<string>> GetFilePathsByTagsExcludingAsync(
        List<string> includeTags, bool requireAll, List<string> excludeTags)
        => _tag.GetFilePathsByTagsExcludingAsync(includeTags, requireAll, excludeTags);
    public Task<List<string>> GetFilePathsByTagAndEachAsync(
        List<string> baseTags, bool requireAllBase, List<string> eachTags, List<string>? excludeTags = null)
        => _tag.GetFilePathsByTagAndEachAsync(baseTags, requireAllBase, eachTags, excludeTags);
    public Task<List<string>> GetFilePathsExcludingTagsAsync(List<string> excludeTags, bool requireAll)
        => _tag.GetFilePathsExcludingTagsAsync(excludeTags, requireAll);
    public Task<List<string>> GetFilePathsWithNoTagsAsync() => _tag.GetFilePathsWithNoTagsAsync();
    public Task<Dictionary<string, List<string>>> GetTagMapByFolderAsync(string folderPath, bool recursive = true)
        => _tag.GetTagMapByFolderAsync(folderPath, recursive);
    public Task<Dictionary<string, List<string>>> GetTagMapByPathsAsync(List<string> filePaths)
        => _tag.GetTagMapByPathsAsync(filePaths);
    public Task<List<TagCount>> GetCoOccurringTagsAsync(
        List<string> filePaths, List<string>? excludeNames = null, string? nameFilter = null)
        => _tag.GetCoOccurringTagsAsync(filePaths, excludeNames, nameFilter);
    public Task<ICoTagQuerySession> CreateCoTagQuerySessionAsync(
        IReadOnlyCollection<string> filePaths,
        IReadOnlyCollection<string>? excludeNames = null,
        CancellationToken cancellationToken = default)
        => _tag.CreateCoTagQuerySessionAsync(filePaths, excludeNames, cancellationToken);
    public Task AddTagToImagesAsync(List<long> imageIds, string tag) => _tag.AddTagToImagesAsync(imageIds, tag);
    public Task RemoveTagFromImagesAsync(List<long> imageIds, string tag)
        => _tag.RemoveTagFromImagesAsync(imageIds, tag);
    public Task ClearTagsFromImagesAsync(List<long> imageIds) => _tag.ClearTagsFromImagesAsync(imageIds);

    // ==================== IImageHashRepository ====================

    public Task<List<ImageMeta>> GetHashMetadataByPathsAsync(IReadOnlyCollection<string> filePaths)
        => _hash.GetHashMetadataByPathsAsync(filePaths);
    public Task<Dictionary<string, string>> GetPerceptualHashesByPathsAsync(List<string> filePaths)
        => _hash.GetPerceptualHashesByPathsAsync(filePaths);
    public Task<Dictionary<string, string>> GetFileHashesByPathsAsync(List<string> filePaths)
        => _hash.GetFileHashesByPathsAsync(filePaths);
    public Task<HashSet<string>> GetHashedPathsAsync(List<string> filePaths) => _hash.GetHashedPathsAsync(filePaths);
    public Task ResetHashStatusAsync() => _hash.ResetHashStatusAsync();
    public Task<List<string>> ResetFailedHashStatusByFolderAsync(string folderPath, bool recursive = true)
        => _hash.ResetFailedHashStatusByFolderAsync(folderPath, recursive);
    public Task<ImageMeta?> GetByFileHashAsync(string fileHash) => _hash.GetByFileHashAsync(fileHash);
    public Task<ImageHashUpdateBatchResult> UpdateHashBatchAsync(IReadOnlyList<ImageHashUpdateItem> items)
        => _hash.UpdateHashBatchAsync(items);
    public Task<int> RegisterNewFilesBatchAsync(IReadOnlyList<ImageMeta> newFiles)
        => _hash.RegisterNewFilesBatchAsync(newFiles);
}
