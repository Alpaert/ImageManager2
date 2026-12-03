using System.IO;
using ImageManager.App.Models;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;

namespace ImageManager.App.Catalog;

/// <summary>
/// 文件夹卡片列表的差量对账、对象复用与安全目录枚举辅助类。
/// </summary>
internal static class FolderItemsReconciler
{
    private static readonly HashSet<string> TemporaryDownloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".crdownload",
        ".tmp",
        ".part",
        ".opdownload",
        ".partial",
        ".download"
    };

    internal readonly record struct FolderReconciliationResult(
        bool Changed,
        IReadOnlyList<FolderViewItem> Items,
        int ReusedCount,
        int AddedCount);

    public static bool IsTemporaryDownloadFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && TemporaryDownloadExtensions.Contains(ext);
    }

    /// <summary>
    /// 安全枚举指定目录的直接子目录并按名称排序；取消时抛出 <see cref="OperationCanceledException"/>，
    /// 遇到瞬时 I/O 异常时记录日志并返回 <c>null</c>（避免误将现有列表清空）。
    /// </summary>
    public static List<string>? TryEnumerateDirectories(string folder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return new List<string>();

        try
        {
            var result = new List<string>();
            foreach (var directory in Directory.EnumerateDirectories(folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(directory);
            }

            result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(
                GetDirectoryName(a),
                GetDirectoryName(b)));
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Enumerate child directories failed: {folder} | {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 将磁盘最新子目录列表与现有卡片列表对账：顺序和路径完全一致时直接返回无变更；
    /// 存在增删时复用已有 <see cref="FolderViewItem"/>（保留已加载封面、计数与选中状态）。
    /// </summary>
    public static FolderReconciliationResult Reconcile(
        IReadOnlyList<FolderViewItem> existing,
        IReadOnlyList<string> liveDirectories)
    {
        if (existing.Count == liveDirectories.Count && AreExactPathMatch(existing, liveDirectories))
            return new FolderReconciliationResult(Changed: false, existing, existing.Count, AddedCount: 0);

        var existingByPath = new Dictionary<string, FolderViewItem>(existing.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < existing.Count; i++)
        {
            var card = existing[i];
            if (card.VirtualFolderId.HasValue || string.IsNullOrWhiteSpace(card.FolderPath))
                continue;
            existingByPath.TryAdd(FolderContentOperations.NormalizeComparisonPath(card.FolderPath), card);
        }

        var nextItems = new List<FolderViewItem>(liveDirectories.Count);
        var reused = 0;
        var added = 0;
        for (var i = 0; i < liveDirectories.Count; i++)
        {
            var directory = liveDirectories[i];
            var normalized = FolderContentOperations.NormalizeComparisonPath(directory);
            if (existingByPath.TryGetValue(normalized, out var existingCard))
            {
                nextItems.Add(existingCard);
                reused++;
            }
            else
            {
                nextItems.Add(new FolderViewItem
                {
                    FolderPath = directory,
                    DisplayName = GetDirectoryName(directory)
                });
                added++;
            }
        }

        return new FolderReconciliationResult(Changed: true, nextItems, reused, added);
    }

    private static bool AreExactPathMatch(
        IReadOnlyList<FolderViewItem> existing,
        IReadOnlyList<string> liveDirectories)
    {
        for (var i = 0; i < existing.Count; i++)
        {
            var card = existing[i];
            if (card.VirtualFolderId.HasValue || string.IsNullOrWhiteSpace(card.FolderPath))
                return false;

            var existingPath = FolderContentOperations.NormalizeComparisonPath(card.FolderPath);
            var livePath = FolderContentOperations.NormalizeComparisonPath(liveDirectories[i]);
            if (!string.Equals(existingPath, livePath, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static string GetDirectoryName(string path) =>
        Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}
