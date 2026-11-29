using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.Common.Helpers;
using ImageManager.Core.Search;

namespace ImageManager.App.ViewModels;

public sealed record SidecarIndexHealthRow(
    string DisplayName,
    string Category,
    string CountSummary,
    string DiskSizeText,
    string FragmentationText,
    string StatusBadge);

/// <summary>
/// 设置中心「存储与缓存」页的侧车向量索引健康与存储维护子 ViewModel。
/// </summary>
public sealed partial class VectorStorageHealthViewModel : ViewModelBase
{
    private readonly IVectorStorageMaintenanceService _maintenance;
    private readonly Func<Task>? _onStorageChangedAsync;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteActions))]
    private bool _isBusy;

    [ObservableProperty] private bool _hasLoaded;
    [ObservableProperty] private string _mainDatabaseSizeText = "—";
    [ObservableProperty] private string _sidecarTotalSizeText = "—";
    [ObservableProperty] private string _tagCacheUsageText = "—";
    [ObservableProperty] private string _legacyCleanupHint = "清理旧版 Chinese-CLIP 与已失效历史向量并执行主库 VACUUM（不删除当前有效模型向量）。";
    [ObservableProperty] private string _operationStatusText = string.Empty;

    public ObservableCollection<SidecarIndexHealthRow> Items { get; } = new();

    public bool CanExecuteActions => !IsBusy;

    public VectorStorageHealthViewModel(
        IVectorStorageMaintenanceService maintenance,
        Func<Task>? onStorageChangedAsync = null)
    {
        _maintenance = maintenance ?? throw new ArgumentNullException(nameof(maintenance));
        _onStorageChangedAsync = onStorageChangedAsync;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        OperationStatusText = "正在巡检侧车索引与主库状态…";
        try
        {
            var report = await Task.Run(() => _maintenance.GetHealthReportAsync());
            ApplyReport(report);
            HasLoaded = true;
            OperationStatusText = $"状态已更新（主库含 {report.TotalDatabaseEmbeddingRows:N0} 条向量记录）";
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[VectorStorageHealth] Refresh failed: {ex.Message}");
            OperationStatusText = $"读取索引健康状态失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CompactSidecarsAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        OperationStatusText = "正在紧缩高维侧车索引并回收墓碑槽位…";
        try
        {
            var result = await Task.Run(() => _maintenance.CompactSidecarIndexesAsync());
            var report = await Task.Run(() => _maintenance.GetHealthReportAsync());
            ApplyReport(report);
            HasLoaded = true;

            OperationStatusText = result.CompactedModels == 0
                ? "所有侧车索引均无墓碑碎片，无需紧缩。"
                : $"已紧缩 {result.CompactedModels} 个侧车模型，清除 {result.RemovedTombstones:N0} 个墓碑槽位，释放 {FormatBytes(result.FreedBytes)}。";

            if (_onStorageChangedAsync is not null)
                await _onStorageChangedAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[VectorStorageHealth] Compact failed: {ex.Message}");
            OperationStatusText = $"紧缩侧车索引失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CleanupAndVacuumAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        OperationStatusText = "正在清理旧版废弃向量并执行主库 VACUUM（大图库可能需要数秒）…";
        try
        {
            var result = await Task.Run(() => _maintenance.CleanupLegacyVectorsAndVacuumAsync());
            var report = await Task.Run(() => _maintenance.GetHealthReportAsync());
            ApplyReport(report);
            HasLoaded = true;

            OperationStatusText =
                $"维护完成：清理旧版向量 {result.DeletedLegacyRows:N0} 条、失效记录 {result.DeletedStaleRows:N0} 条，" +
                $"主库体积 {FormatBytes(result.DatabaseBytesBefore)} → {FormatBytes(result.DatabaseBytesAfter)}（净释放 {FormatBytes(result.FreedBytes)}）。";

            if (_onStorageChangedAsync is not null)
                await _onStorageChangedAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[VectorStorageHealth] Cleanup+VACUUM failed: {ex.Message}");
            OperationStatusText = $"清理与主库压缩失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyReport(VectorStorageHealthReport report)
    {
        MainDatabaseSizeText = FormatBytes(report.MainDatabaseBytes);
        SidecarTotalSizeText = FormatBytes(report.SidecarTotalBytes);
        TagCacheUsageText =
            $"{FormatBytes(report.TagBitmapCacheBytes)} / {FormatBytes(report.TagBitmapCacheMaxBytes)}（{report.TagBitmapCachedCount} 标签）";

        if (report.LegacyChineseClipRowCount > 0 || report.StaleEmbeddingRowCount > 0)
        {
            LegacyCleanupHint =
                $"检测到 {report.LegacyChineseClipRowCount:N0} 条旧版 Chinese-CLIP 向量（约 {FormatBytes(report.LegacyChineseClipBytes)}）" +
                $"与 {report.StaleEmbeddingRowCount:N0} 条失效历史记录，可安全清理并执行 VACUUM 压缩主库（保留全部当前有效向量）。";
        }
        else
        {
            LegacyCleanupHint =
                "未发现旧版 Chinese-CLIP 或失效向量；仍可执行 VACUUM 回收历史删除留下的主库空闲页（保留全部有效向量）。";
        }

        Items.Clear();
        foreach (var item in report.Items)
        {
            var countSummary = $"{item.ActiveCount:N0} / {item.DatabaseRowCount:N0}";
            var diskText = item.DiskBytes > 0 ? FormatBytes(item.DiskBytes) : "未构建";
            var fragText = item.SupportsCompaction
                ? item.TombstoneCount > 0
                    ? $"{item.FragmentationRatio * 100:0.0}% ({item.TombstoneCount:N0})"
                    : "0.0%"
                : "定长无碎片";
            var statusBadge = item.DatabaseRowCount == 0 && item.ActiveCount == 0
                ? "暂无数据"
                : item.ActiveCount == 0
                    ? "按需自动构建"
                    : item.IsSynced
                        ? "已同步"
                        : "下次搜索增量同步";

            Items.Add(new SidecarIndexHealthRow(
                item.DisplayName,
                item.Category,
                countSummary,
                diskText,
                fragText,
                statusBadge));
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        var kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        var mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        return $"{mb / 1024.0:0.00} GB";
    }
}
