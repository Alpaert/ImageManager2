using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.App.ViewModels;
using ImageManager.Core.Search;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class VectorStorageHealthViewModelTests
{
    [Fact]
    public async Task RefreshCompactAndCleanup_UpdateRowsSummariesAndTriggerCallback()
    {
        var stub = new StubMaintenanceService();
        var storageChangedCount = 0;
        var vm = new VectorStorageHealthViewModel(stub, () =>
        {
            storageChangedCount++;
            return Task.CompletedTask;
        });

        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(vm.HasLoaded);
        Assert.Equal("1.00 GB", vm.MainDatabaseSizeText);
        Assert.Equal("64.0 MB", vm.SidecarTotalSizeText);
        Assert.Contains("4.0 MB / 32.0 MB", vm.TagCacheUsageText);
        Assert.Equal(2, vm.Items.Count);
        Assert.Contains("2,698", vm.LegacyCleanupHint);

        await vm.CompactSidecarsCommand.ExecuteAsync(null);
        Assert.Equal(1, stub.CompactCalls);
        Assert.Equal(1, storageChangedCount);
        Assert.Contains("已紧缩 1 个侧车模型", vm.OperationStatusText);

        await vm.CleanupAndVacuumCommand.ExecuteAsync(null);
        Assert.Equal(1, stub.CleanupCalls);
        Assert.Equal(2, storageChangedCount);
        Assert.Contains("清理旧版向量 2,698 条", vm.OperationStatusText);
    }

    private sealed class StubMaintenanceService : IVectorStorageMaintenanceService
    {
        public int CompactCalls { get; private set; }
        public int CleanupCalls { get; private set; }

        public Task<VectorStorageHealthReport> GetHealthReportAsync(CancellationToken ct = default)
        {
            var items = new List<SidecarIndexHealthItem>
            {
                new("PixAI 局部/内容向量 (1024维)", "高维向量", "pixai", "v0.9", 56000, CompactCalls > 0 ? 0 : 1200, 56L * 1024 * 1024, 56000, true),
                new("感知相似指纹", "轻量特征", "perceptual", "v1", 100000, 0, 8L * 1024 * 1024, 100000, false)
            };

            return Task.FromResult(new VectorStorageHealthReport(
                MainDatabaseBytes: CleanupCalls > 0 ? 900L * 1024 * 1024 : 1024L * 1024 * 1024,
                SidecarTotalBytes: 64L * 1024 * 1024,
                TagBitmapCacheBytes: 4L * 1024 * 1024,
                TagBitmapCacheMaxBytes: 32L * 1024 * 1024,
                TagBitmapCachedCount: 12,
                LegacyChineseClipRowCount: CleanupCalls > 0 ? 0 : 2698,
                LegacyChineseClipBytes: CleanupCalls > 0 ? 0 : 6L * 1024 * 1024,
                StaleEmbeddingRowCount: 0,
                TotalDatabaseEmbeddingRows: 200000,
                TotalDatabaseEmbeddingBytes: 400L * 1024 * 1024,
                Items: items));
        }

        public Task<SidecarCompactionResult> CompactSidecarIndexesAsync(CancellationToken ct = default)
        {
            CompactCalls++;
            return Task.FromResult(new SidecarCompactionResult(1, 1200, 2L * 1024 * 1024));
        }

        public Task<DatabaseCleanupResult> CleanupLegacyVectorsAndVacuumAsync(CancellationToken ct = default)
        {
            CleanupCalls++;
            return Task.FromResult(new DatabaseCleanupResult(2698, 12, 1024L * 1024 * 1024, 900L * 1024 * 1024));
        }
    }
}
