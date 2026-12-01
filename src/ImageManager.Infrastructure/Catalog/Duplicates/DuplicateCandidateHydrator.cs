using System.Globalization;
using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Imaging;
using ImageManager.Infrastructure.Search;

namespace ImageManager.Infrastructure.Catalog.Duplicates;

/// <summary>
/// 重复组候选图惰性水合器：仅对落入真实重复组的极少数 ImageMetaId 批量查询完整元数据、
/// 手动/已确认标签与虚拟合集归属，按需验证磁盘存在性并补全缺失尺寸。
/// </summary>
internal sealed class DuplicateCandidateHydrator(IDbContextFactory dbFactory)
{
    private const int ChunkSize = 500;
    private readonly IDbContextFactory _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));

    internal sealed record RawCandidateMetadata(
        long Id,
        string FilePath,
        int Width,
        int Height,
        long FileSize,
        string? FileHash,
        int? PersonalRating,
        int SystemRating,
        int AutoTagStatus,
        DateTime CreatedAt,
        List<string> ManualTags,
        List<long> VirtualFolderIds,
        List<string> VirtualFolderNames);

    private sealed class ImageRowDto
    {
        public long Id { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public long FileSize { get; set; }
        public string? FileHash { get; set; }
        public int? PersonalRating { get; set; }
        public int SystemRating { get; set; }
        public int AutoTagStatus { get; set; }
        public string? CreatedAt { get; set; }
    }

    public async Task<Dictionary<long, RawCandidateMetadata>> HydrateExistingAsync(
        IReadOnlyCollection<long> candidateIds,
        CancellationToken ct)
    {
        var result = new Dictionary<long, RawCandidateMetadata>(candidateIds.Count);
        if (candidateIds.Count == 0)
            return result;

        var distinctIds = candidateIds.Where(id => id > 0).Distinct().ToArray();
        using var conn = _dbFactory.CreateConnection();

        var tagMap = new Dictionary<long, List<string>>();
        var vfIdMap = new Dictionary<long, List<long>>();
        var vfNameMap = new Dictionary<long, List<string>>();
        var rows = new List<ImageRowDto>(distinctIds.Length);

        foreach (var chunk in distinctIds.Chunk(ChunkSize))
        {
            ct.ThrowIfCancellationRequested();

            var metaRows = await conn.QueryAsync<ImageRowDto>(new CommandDefinition(
                """
                SELECT Id, FilePath, Width, Height, FileSize, FileHash,
                       PersonalRating, SystemRating, AutoTagStatus, CreatedAt
                FROM ImageMeta
                WHERE Id IN @Ids
                """,
                new { Ids = chunk },
                cancellationToken: ct)).ConfigureAwait(false);
            rows.AddRange(metaRows);

            var tagRows = await conn.QueryAsync<(long ImageMetaId, string TagName)>(new CommandDefinition(
                """
                SELECT it.ImageMetaId, t.Name AS TagName
                FROM ImageTag it
                INNER JOIN Tag t ON t.Id = it.TagId
                WHERE it.ImageMetaId IN @Ids
                  AND (it.Source IS NULL OR it.Source = 'AutoTagConfirmed')
                ORDER BY t.Name COLLATE NOCASE
                """,
                new { Ids = chunk },
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var (imageId, tagName) in tagRows)
            {
                if (string.IsNullOrWhiteSpace(tagName))
                    continue;
                if (!tagMap.TryGetValue(imageId, out var list))
                {
                    list = [];
                    tagMap[imageId] = list;
                }
                list.Add(tagName);
            }

            var vfRows = await conn.QueryAsync<(long ImageMetaId, long VirtualFolderId, string FolderName)>(new CommandDefinition(
                """
                SELECT vfm.ImageMetaId, vfm.VirtualFolderId, vf.Name AS FolderName
                FROM VirtualFolderMember vfm
                INNER JOIN VirtualFolder vf ON vf.Id = vfm.VirtualFolderId
                WHERE vfm.ImageMetaId IN @Ids
                ORDER BY vf.Name COLLATE NOCASE
                """,
                new { Ids = chunk },
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var (imageId, vfId, vfName) in vfRows)
            {
                if (!vfIdMap.TryGetValue(imageId, out var ids))
                {
                    ids = [];
                    vfIdMap[imageId] = ids;
                    vfNameMap[imageId] = [];
                }
                ids.Add(vfId);
                vfNameMap[imageId].Add(vfName);
            }
        }

        // 惰性验证磁盘文件存在并按需补读图片尺寸（仅对重复组内少量文件执行 I/O）
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(row.FilePath))
                continue;

            FileInfo info;
            try
            {
                info = new FileInfo(row.FilePath);
                if (!info.Exists)
                    continue;
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[DuplicateHydrator] 检查文件状态失败 ({row.FilePath}): {ex.Message}");
                continue;
            }

            var fileSize = row.FileSize > 0 ? row.FileSize : info.Length;
            var width = row.Width;
            var height = row.Height;
            if (width <= 0 || height <= 0)
            {
                try
                {
                    var dims = ThumbnailGenerator.GetDimensions(row.FilePath);
                    if (dims.Width > 0 && dims.Height > 0)
                    {
                        width = dims.Width;
                        height = dims.Height;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"[DuplicateHydrator] 读取图片尺寸失败 ({row.FilePath}): {ex.Message}");
                }
            }

            var createdAt = ParseCreatedAt(row.CreatedAt, info.CreationTimeUtc);
            result[row.Id] = new RawCandidateMetadata(
                row.Id,
                row.FilePath,
                width,
                height,
                fileSize,
                row.FileHash,
                row.PersonalRating,
                row.SystemRating,
                row.AutoTagStatus,
                createdAt,
                tagMap.TryGetValue(row.Id, out var tags) ? tags : [],
                vfIdMap.TryGetValue(row.Id, out var vIds) ? vIds : [],
                vfNameMap.TryGetValue(row.Id, out var vNames) ? vNames : []);
        }

        return result;
    }

    public static DuplicateCandidateItem ToCandidateItem(
        RawCandidateMetadata raw,
        DuplicatePoolRole poolRole,
        DuplicateMatchTier matchTier,
        float similarityScore,
        string matchReason)
    {
        var folderPath = Path.GetDirectoryName(raw.FilePath) ?? string.Empty;
        var fileName = Path.GetFileName(raw.FilePath);
        var ext = Path.GetExtension(raw.FilePath);

        return new DuplicateCandidateItem(
            raw.Id,
            raw.FilePath,
            folderPath,
            fileName,
            ext,
            raw.Width,
            raw.Height,
            raw.FileSize,
            raw.FileHash,
            raw.PersonalRating,
            raw.SystemRating,
            raw.AutoTagStatus,
            raw.CreatedAt,
            raw.ManualTags,
            raw.VirtualFolderIds,
            raw.VirtualFolderNames,
            poolRole,
            matchTier,
            similarityScore,
            matchReason);
    }

    private static DateTime ParseCreatedAt(string? raw, DateTime fallback)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }
        return fallback;
    }
}
