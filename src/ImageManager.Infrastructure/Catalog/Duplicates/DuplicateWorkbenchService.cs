using ImageManager.Core.Catalog.Duplicates;

namespace ImageManager.Infrastructure.Catalog.Duplicates;

/// <summary>
/// 重复图片查重工作台门面服务：聚合三档扫描编排与事务安全无损处置服务。
/// </summary>
public sealed class DuplicateWorkbenchService(
    DuplicateScanCoordinator scanCoordinator,
    DuplicateDisposalService disposalService) : IDuplicateWorkbenchService
{
    private readonly DuplicateScanCoordinator _scanCoordinator = scanCoordinator ?? throw new ArgumentNullException(nameof(scanCoordinator));
    private readonly DuplicateDisposalService _disposalService = disposalService ?? throw new ArgumentNullException(nameof(disposalService));

    public Task<DuplicateScanResult> ScanAsync(
        DuplicateScanRequest request,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken ct = default)
        => _scanCoordinator.ScanAsync(request, progress, ct);

    public Task<DuplicateDisposalResult> ExecuteDisposalAsync(
        DuplicateDisposalPlan plan,
        IProgress<DuplicateDisposalProgress>? progress = null,
        CancellationToken ct = default)
        => _disposalService.ExecuteDisposalAsync(plan, progress, ct);
}
