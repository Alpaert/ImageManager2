using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog.Duplicates;

/// <summary>
/// 查重工作台偏好持久化、隔离目录归属校验与状态文案格式化助手，
/// 将纯规则/文案编排与主 ViewModel 交互流程解耦。
/// </summary>
internal static class DuplicateReviewPreferencesHelper
{
    public static async Task<(bool HasWarning, string WarningText)> ValidateQuarantineDirectoryAsync(
        IFolderRepository? folderRepository,
        string? quarantineDirectory)
    {
        if (string.IsNullOrWhiteSpace(quarantineDirectory) || folderRepository is null)
            return (false, string.Empty);

        try
        {
            var managed = await folderRepository.GetAllAsync();
            var normQ = SearchScopeTarget.NormalizePhysicalPath(quarantineDirectory);
            var insideManaged = managed.Any(f =>
            {
                if (f.IsArchived || string.IsNullOrWhiteSpace(f.Path)) return false;
                var normF = SearchScopeTarget.NormalizePhysicalPath(f.Path);
                return string.Equals(normQ, normF, StringComparison.OrdinalIgnoreCase) ||
                       SearchScopeTarget.IsStrictPhysicalDescendant(normQ, normF);
            });

            return insideManaged
                ? (true, "注意：当前隔离目录位于已纳管图库内部，建议改选图库外的独立文件夹。")
                : (false, string.Empty);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateReview] 校验隔离目录归属失败: {ex.Message}");
            return (false, string.Empty);
        }
    }

    public static async Task PersistPreferencesAsync(
        AppSettings appSettings,
        Func<Task> saveSettingsAsync,
        DuplicateKeepStrategy keepStrategy,
        bool mergeMetadata,
        bool enableExactMd5,
        bool enablePerceptual,
        bool enableSscd,
        DuplicateSensitivityPreset sensitivity)
    {
        try
        {
            appSettings.DuplicateAutoKeepRule = keepStrategy.ToString();
            appSettings.DuplicateMergeMetadataOnDispose = mergeMetadata;
            appSettings.DuplicateEnableExactMd5 = enableExactMd5;
            appSettings.DuplicateEnablePerceptual = enablePerceptual;
            appSettings.DuplicateEnableSscd = enableSscd;
            appSettings.DuplicateSensitivityPreset = sensitivity.ToString();
            await saveSettingsAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateReview] 保存查重偏好失败: {ex.Message}");
        }
    }

    public static string FormatCoverageSummary(
        DuplicateScanCoverage cov,
        bool isSingleScopeMode,
        bool enablePerceptual,
        bool enableSscd)
    {
        var scopePart = isSingleScopeMode
            ? $"扫描范围 {cov.ScopedImageCount:N0} 张"
            : $"基准池 A {cov.PoolACount:N0} 张 vs 待检池 B {cov.PoolBCount:N0} 张";
        var percPart = enablePerceptual ? $" | 感知覆盖 {cov.PerceptualIndexedCount:N0}" : string.Empty;
        var sscdPart = enableSscd ? $" | SSCD 覆盖 {cov.SscdIndexedCount:N0}" : string.Empty;
        var ignorePart = cov.IgnoredPairsSkipped > 0 ? $" | 已跳过忽略对 {cov.IgnoredPairsSkipped}" : string.Empty;
        return $"{scopePart} | MD5 就绪 {cov.Md5ReadyCount:N0}{percPart}{sscdPart}{ignorePart}";
    }

    public static string BuildDisposalConfirmationMessage(
        IReadOnlyList<DuplicateGroupDecision> decisions,
        int plannedFiles,
        long plannedBytes,
        bool isQuarantineMode,
        string quarantineDirectory,
        bool mergeMetadata,
        bool hasQuarantineWarning,
        string quarantineWarningText)
    {
        var modeDesc = isQuarantineMode ? $"移至隔离文件夹：{quarantineDirectory}" : "移入 Windows 系统回收站";
        var mergeDesc = mergeMetadata
            ? "清理前自动无损合并手动标签、最高个人评分、虚拟合集及样本库关联到保留图。"
            : "不合并副本元数据。";
        var warnLine = isQuarantineMode && hasQuarantineWarning ? $"\n\n⚠ {quarantineWarningText}" : string.Empty;
        var fullGroupCount = decisions.Count(d => d.KeepImageId == 0);
        var fullGroupWarn = fullGroupCount > 0
            ? $"\n\n⚠ 注意：其中有 {fullGroupCount} 组已勾选全部图片（无保留主图），将整组移出且不做元数据合并。"
            : string.Empty;

        return $"即将处理 {decisions.Count} 组共 {plannedFiles} 张图片（预计释放 {DuplicateCandidateCardViewModel.FormatBytes(plannedBytes)}）。\n\n" +
               $"处置方式：{modeDesc}\n元数据策略：{mergeDesc}{fullGroupWarn}{warnLine}";
    }

    public static string FormatDisposalSummary(DuplicateDisposalResult result)
    {
        var mergeNote = result.MergedTagCount + result.MergedVirtualFolderCount + result.UpgradedRatingCount > 0
            ? $"（无损合并：标签 +{result.MergedTagCount}、合集 +{result.MergedVirtualFolderCount}、评分升级 {result.UpgradedRatingCount}）"
            : string.Empty;
        var failNote = result.FailedCount > 0 ? $"，失败 {result.FailedCount} 张" : string.Empty;
        return result.Cancelled
            ? $"已停止清理：已完成 {result.DisposedCount} 张副本，释放 {DuplicateCandidateCardViewModel.FormatBytes(result.ReclaimedBytes)}{mergeNote}{failNote}（未处理组已保留）。"
            : $"清理完成：已处置 {result.DisposedCount} 张副本，释放 {DuplicateCandidateCardViewModel.FormatBytes(result.ReclaimedBytes)}{mergeNote}{failNote}。";
    }
}
