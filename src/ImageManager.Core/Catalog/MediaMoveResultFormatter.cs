using ImageManager.Core.Models;

namespace ImageManager.Core.Catalog;

/// <summary>
/// Formats human-readable summary status strings for batch media move outcomes.
/// </summary>
public static class MediaMoveResultFormatter
{
    /// <summary>Formats a summary string describing succeeded, failed, cancelled, or compensation-pending items.</summary>
    public static string Format(MediaMoveBatchResult result, string targetDir)
    {
        if (result.CompensationFailedCount > 0)
        {
            var firstComp = result.Items.FirstOrDefault(i => i.Status == MediaMoveItemStatus.CompensationFailed);
            var detail = firstComp != null ? $" (例如 {Path.GetFileName(firstComp.SourcePath)}: {firstComp.Error})" : "";
            return $"移动遇到异常需人工核查: 成功 {result.SuccessCount}, 失败 {result.FailedCount}, 待处理 {result.CompensationFailedCount}{detail}";
        }

        if (result.FailedCount > 0)
        {
            var firstFail = result.Items.FirstOrDefault(i => i.Status == MediaMoveItemStatus.Failed);
            var detail = firstFail != null ? $" (例如 {Path.GetFileName(firstFail.SourcePath)}: {firstFail.Error})" : "";
            return $"已移动 {result.SuccessCount} 个文件，失败 {result.FailedCount} 个到: {targetDir}{detail}";
        }

        if (result.CancelledCount > 0)
        {
            return $"移动已取消: 已移动 {result.SuccessCount} 个文件，未执行 {result.CancelledCount + result.SkippedCount} 个";
        }

        return $"已移动 {result.SuccessCount} 个文件到: {targetDir}";
    }
}
