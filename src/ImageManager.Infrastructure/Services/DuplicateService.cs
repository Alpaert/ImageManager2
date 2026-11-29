using System.Security.Cryptography;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Imaging;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// 面向大规模图库的重复图检测服务：
/// 批量查库复用已有 FileHash，按 FileSize 剪枝跳过唯一大小文件（免除无意义 MD5 与磁盘读图），
/// 仅对真实 MD5 重复组补充尺寸并移动多余副本。
/// </summary>
public class DuplicateService : IDuplicateService
{
    private const int MetadataBatchSize = 500;

    private readonly IImageMetaRepository _metaRepo;
    private readonly IMediaMoveService _mediaMoveService;

    public DuplicateService(IImageMetaRepository metaRepo, IMediaMoveService mediaMoveService)
    {
        _metaRepo = metaRepo ?? throw new ArgumentNullException(nameof(metaRepo));
        _mediaMoveService = mediaMoveService ?? throw new ArgumentNullException(nameof(mediaMoveService));
    }

    public async Task<(int exactCount, int fuzzyCount)> DetectAndMoveDuplicatesAsync(
        IEnumerable<string> filePaths,
        string targetDir,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(targetDir);
        if (ct.IsCancellationRequested)
            return (0, 0);

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count < 2)
            return (0, 0);

        // 1. 分批从数据库批量加载已有 FileHash 与 FileSize，避免 N 次单条 SQLite 查询。
        var metaByPath = new Dictionary<string, ImageMeta>(distinctPaths.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var batch in distinctPaths.Chunk(MetadataBatchSize))
        {
            if (ct.IsCancellationRequested)
                return (0, 0);

            var rows = await _metaRepo.GetHashMetadataByPathsAsync(batch).ConfigureAwait(false);
            foreach (var row in rows)
                metaByPath[row.FilePath] = row;
        }

        // 2. 收集文件大小分布，用于对缺少 FileHash 的文件做 O(N) 唯一大小剪枝（大小不同绝不可能 MD5 相同）。
        var entries = new List<CandidateEntry>(distinctPaths.Count);
        var sizeCounts = new Dictionary<long, int>();

        foreach (var file in distinctPaths)
        {
            if (ct.IsCancellationRequested)
                return (0, 0);

            metaByPath.TryGetValue(file, out var meta);
            var fileHash = meta?.FileHash;
            var fileSize = meta?.FileSize ?? 0;

            if (string.IsNullOrEmpty(fileHash) || fileSize <= 0)
            {
                if (!TryReadFileLength(file, out var diskSize))
                    continue;
                if (fileSize <= 0)
                    fileSize = diskSize;
            }

            entries.Add(new CandidateEntry(file, fileHash, fileSize));
            if (fileSize >= 0)
                sizeCounts[fileSize] = sizeCounts.GetValueOrDefault(fileSize) + 1;
        }

        // 3. 仅对缺少 FileHash 且同 FileSize 至少出现 2 次的候选文件计算 MD5。
        var hashGroups = new Dictionary<string, List<CandidateEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (ct.IsCancellationRequested)
                return (0, 0);

            var hash = entry.FileHash;
            if (string.IsNullOrEmpty(hash))
            {
                if (sizeCounts.GetValueOrDefault(entry.FileSize) < 2)
                    continue;

                hash = await TryComputeMd5Async(entry.FilePath, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(hash))
                    continue;
            }

            if (!hashGroups.TryGetValue(hash, out var list))
            {
                list = new List<CandidateEntry>(2);
                hashGroups[hash] = list;
            }
            list.Add(entry with { FileHash = hash });
        }

        var exactGroups = hashGroups.Values.Where(g => g.Count > 1).ToList();
        if (exactGroups.Count == 0)
            return (0, 0);

        // 4. 仅对真实重复组批量查询数据库宽高，缺失时才读取磁盘图片头。
        var duplicatePaths = exactGroups.SelectMany(g => g).Select(e => e.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var dimensionsByPath = new Dictionary<string, (int Width, int Height)>(duplicatePaths.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var batch in duplicatePaths.Chunk(MetadataBatchSize))
        {
            if (ct.IsCancellationRequested)
                return (0, 0);

            var dims = await _metaRepo.GetDimensionsByPathsAsync(batch.ToList()).ConfigureAwait(false);
            foreach (var pair in dims)
                dimensionsByPath[pair.Key] = pair.Value;
        }

        int exactCount = 0;
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in exactGroups)
        {
            if (ct.IsCancellationRequested)
                break;

            var scored = new List<(CandidateEntry Entry, long Pixels)>(group.Count);
            foreach (var item in group)
            {
                if (ct.IsCancellationRequested)
                    break;

                if (!dimensionsByPath.TryGetValue(item.FilePath, out var dim) || (dim.Width <= 0 && dim.Height <= 0))
                    dim = await TryGetDiskDimensionsAsync(item.FilePath, ct).ConfigureAwait(false);

                scored.Add((item, (long)dim.Width * dim.Height));
            }

            if (scored.Count < 2)
                continue;

            var keep = scored
                .OrderByDescending(x => x.Pixels)
                .ThenByDescending(x => x.Entry.FileSize)
                .First().Entry;

            foreach (var (item, _) in scored)
            {
                if (ct.IsCancellationRequested)
                    break;
                if (string.Equals(item.FilePath, keep.FilePath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (moved.Contains(item.FilePath))
                    continue;

                var result = await _mediaMoveService.MoveFilesAsync(
                    new MediaMoveRequest([item.FilePath], targetDir),
                    cancellationToken: ct).ConfigureAwait(false);

                if (result.SuccessCount > 0)
                {
                    moved.Add(item.FilePath);
                    exactCount++;
                }
            }
        }

        return (exactCount, 0);
    }

    private static bool TryReadFileLength(string path, out long length)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                length = -1;
                return false;
            }
            length = info.Length;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateService] 读取文件大小失败 ({path}): {ex.Message}");
            length = -1;
            return false;
        }
    }

    private static async Task<string?> TryComputeMd5Async(string path, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(path);
                var hash = MD5.HashData(stream);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateService] 计算 MD5 失败 ({path}): {ex.Message}");
            return null;
        }
    }

    private static async Task<(int Width, int Height)> TryGetDiskDimensionsAsync(string path, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return ThumbnailGenerator.GetDimensions(path);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (0, 0);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateService] 读取图片尺寸失败 ({path}): {ex.Message}");
            return (0, 0);
        }
    }

    private sealed record CandidateEntry(string FilePath, string? FileHash, long FileSize);
}
