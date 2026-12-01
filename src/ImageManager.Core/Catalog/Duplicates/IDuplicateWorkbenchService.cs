namespace ImageManager.Core.Catalog.Duplicates;

/// <summary>
/// 重复图片查重工作台核心服务契约：提供三档可扩展扫描（MD5 / 感知指纹 / SSCD 派生图）与事务安全无损处置。
/// </summary>
public interface IDuplicateWorkbenchService
{
    /// <summary>
    /// 按指定范围（单范围或 A vs B 对照）与启用档位扫描重复图片，返回互斥重复组与索引覆盖统计。
    /// </summary>
    Task<DuplicateScanResult> ScanAsync(
        DuplicateScanRequest request,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken ct = default);

    /// <summary>
    /// 按用户确认的保留/清理决策执行无损元数据合并与磁盘安全处置（移至隔离目录或送入系统回收站）。
    /// </summary>
    Task<DuplicateDisposalResult> ExecuteDisposalAsync(
        DuplicateDisposalPlan plan,
        IProgress<DuplicateDisposalProgress>? progress = null,
        CancellationToken ct = default);
}

/// <summary>
/// 持久化「忽略非重复图片对」仓储契约。
/// </summary>
public interface IDuplicateIgnoreRepository
{
    /// <summary>加载全量规范化忽略对集合 (ImageIdA &lt; ImageIdB)，供扫描期 O(1) 过滤。</summary>
    Task<HashSet<(long ImageIdA, long ImageIdB)>> LoadIgnoredPairSetAsync(CancellationToken ct = default);

    /// <summary>将指定重复组内图片两两记入忽略名单。</summary>
    Task<int> AddIgnoredGroupAsync(IReadOnlyList<long> imageMetaIds, CancellationToken ct = default);

    /// <summary>查询已忽略的非重复图片对明细（供管理弹窗查看与恢复）。</summary>
    Task<IReadOnlyList<DuplicateIgnoredPairInfo>> GetIgnoredPairsAsync(int limit = 500, CancellationToken ct = default);

    /// <summary>恢复单条已忽略记录。</summary>
    Task<bool> RemoveIgnoredPairAsync(long imageIdA, long imageIdB, CancellationToken ct = default);

    /// <summary>清空全部已忽略记录。</summary>
    Task<int> ClearAllAsync(CancellationToken ct = default);
}
