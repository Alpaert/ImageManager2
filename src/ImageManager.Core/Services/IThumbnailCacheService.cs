using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ImageManager.Core.Services;

public interface IThumbnailCacheService
{
    string CacheDirectory { get; set; }
    Task<(byte[]? Data, int Width, int Height)> GetOrCreateThumbnailAsync(string filePath, int decodeWidth, CancellationToken ct = default);
    /// <summary>
    /// 优先复用任意已存在宽度的内存/磁盘缩略图缓存，避免为次级小尺寸重复全图解码和写盘；仅在完全无合适缓存时按建议宽度生成。
    /// </summary>
    Task<(byte[]? Data, int Width, int Height)> GetBestAvailableThumbnailAsync(string filePath, int preferredWidth, CancellationToken ct = default)
        => GetOrCreateThumbnailAsync(filePath, preferredWidth, ct);
    Task ClearAsync();
    long EstimatedMemoryBytes { get; }
    void Trim(long maxBytes, string? protectedKey = null);
    void MoveDiskCache(string oldPath, string newPath);
    void InvalidateThumbnail(string filePath);
    (int Width, int Height) GetDimensions(string filePath);
    (int Width, int Height) GetDimensionsOrUnknown(string filePath);
    (byte[]? Pixels, int Width, int Height) DecodeRawPixels(string filePath, int maxWidth) => (null, 0, 0);
    byte[]? DecodeForHashInput(string filePath, int maxSize = 256);
    Task<Dictionary<string, (int Width, int Height)>> GetCachedDimensionsAsync(IReadOnlyCollection<string> filePaths, CancellationToken ct = default);
    void ConfigureWatchedScope(string? rootDirectory, bool includeSubdirectories) { }
    void InvalidateWatchedVersions(string? changedPath = null) { }
}
