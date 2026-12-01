using ImageManager.App.Catalog.Duplicates;
using ImageManager.Core.Catalog;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Models;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class DuplicateWorkbenchUnitTests
{
    private static DuplicateCandidateItem MakeCandidate(
        long id,
        string path,
        int width = 1920,
        int height = 1080,
        long fileSize = 1_000_000,
        string? fileHash = "abc",
        int? rating = null,
        DateTime? createdAt = null,
        IReadOnlyList<string>? manualTags = null,
        IReadOnlyList<long>? vfIds = null,
        IReadOnlyList<string>? vfNames = null,
        DuplicatePoolRole poolRole = DuplicatePoolRole.Single,
        DuplicateMatchTier tier = DuplicateMatchTier.ExactMd5,
        float score = 1.0f) => new(
        ImageMetaId: id,
        FilePath: path,
        FolderPath: Path.GetDirectoryName(path) ?? string.Empty,
        FileName: Path.GetFileName(path),
        Extension: Path.GetExtension(path),
        Width: width,
        Height: height,
        FileSize: fileSize,
        FileHash: fileHash,
        PersonalRating: rating,
        SystemRating: 0,
        AutoTagStatus: 1,
        CreatedAt: createdAt ?? new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        ManualTags: manualTags ?? [],
        VirtualFolderIds: vfIds ?? [],
        VirtualFolderNames: vfNames ?? [],
        PoolRole: poolRole,
        MatchTier: tier,
        SimilarityScore: score,
        MatchReason: "test");

    [Fact]
    public void QualityFirst_PrefersHigherPixelsThenLosslessFormatThenFileSizeThenMetadata()
    {
        // 1. Resolution wins over format
        var lowResPng = MakeCandidate(1, @"E:\a\small.png", 1000, 1000, 5_000_000);
        var highResJpg = MakeCandidate(2, @"E:\a\large.jpg", 3840, 2160, 1_500_000);
        Assert.Equal(2, DuplicateKeepPolicy.SelectRecommendedKeep([lowResPng, highResJpg]).ImageMetaId);

        // 2. Same resolution: lossless PNG wins over JPG
        var sameResJpg = MakeCandidate(3, @"E:\a\pic.jpg", 2000, 2000, 4_000_000);
        var sameResPng = MakeCandidate(4, @"E:\a\pic.png", 2000, 2000, 3_000_000);
        Assert.Equal(4, DuplicateKeepPolicy.SelectRecommendedKeep([sameResJpg, sameResPng]).ImageMetaId);

        // 3. Same resolution & format: larger file size wins
        var smallJpg = MakeCandidate(5, @"E:\a\q70.jpg", 2000, 2000, 800_000);
        var bigJpg = MakeCandidate(6, @"E:\a\q98.jpg", 2000, 2000, 2_400_000);
        Assert.Equal(6, DuplicateKeepPolicy.SelectRecommendedKeep([smallJpg, bigJpg]).ImageMetaId);

        // 4. Identical quality/size (e.g. MD5 exact): higher personal rating wins, then BaselineA
        var unrated = MakeCandidate(7, @"E:\a\c1.png", 2000, 2000, 2_000_000, rating: null, poolRole: DuplicatePoolRole.BaselineA);
        var rated = MakeCandidate(8, @"E:\b\c2.png", 2000, 2000, 2_000_000, rating: 5, poolRole: DuplicatePoolRole.CandidateB);
        Assert.Equal(8, DuplicateKeepPolicy.SelectRecommendedKeep([unrated, rated]).ImageMetaId);

        var poolA = MakeCandidate(9, @"E:\main\c1.png", 2000, 2000, 2_000_000, poolRole: DuplicatePoolRole.BaselineA);
        var poolB = MakeCandidate(10, @"E:\dl\c2.png", 2000, 2000, 2_000_000, poolRole: DuplicatePoolRole.CandidateB);
        Assert.Equal(9, DuplicateKeepPolicy.SelectRecommendedKeep([poolB, poolA]).ImageMetaId);
    }

    [Fact]
    public void BaselinePoolAFirst_OverridesHigherQualityInPoolB()
    {
        var poolAJpg = MakeCandidate(1, @"E:\main\a.jpg", 1200, 1200, 500_000, poolRole: DuplicatePoolRole.BaselineA);
        var poolBPng = MakeCandidate(2, @"E:\dl\b.png", 4000, 3000, 8_000_000, poolRole: DuplicatePoolRole.CandidateB);

        // Default QualityFirst picks PoolB PNG
        Assert.Equal(2, DuplicateKeepPolicy.SelectRecommendedKeep([poolAJpg, poolBPng], DuplicateKeepStrategy.QualityFirst).ImageMetaId);
        // BaselinePoolAFirst protects PoolA
        Assert.Equal(1, DuplicateKeepPolicy.SelectRecommendedKeep([poolAJpg, poolBPng], DuplicateKeepStrategy.BaselinePoolAFirst).ImageMetaId);
    }

    [Fact]
    public void ComputeMetadataMergePreview_AggregatesTagsMaxRatingAndVirtualFolders()
    {
        var keep = MakeCandidate(1, @"E:\a\keep.png", rating: 3, manualTags: ["风景"], vfIds: [10], vfNames: ["壁纸"]);
        var dup1 = MakeCandidate(2, @"E:\b\d1.jpg", rating: 5, manualTags: ["风景", "精选"], vfIds: [10, 20], vfNames: ["壁纸", "2025收藏"]);
        var dup2 = MakeCandidate(3, @"E:\c\d2.jpg", rating: 4, manualTags: ["夜空", "精选"], vfIds: [30], vfNames: ["夜景"]);

        var preview = DuplicateKeepPolicy.ComputeMetadataMergePreview(keep, [dup1, dup2]);

        Assert.True(preview.HasAnyMerge);
        Assert.Equal(3, preview.CurrentPersonalRating);
        Assert.Equal(5, preview.MergedPersonalRating);
        Assert.Equal(new[] { "精选", "夜空" }, preview.TagsToAdd);
        Assert.Equal(new[] { "2025收藏", "夜景" }, preview.VirtualFoldersToAdd);
    }

    [Fact]
    public async Task ViewModel_FirstUseQuarantine_RequiresManualFolderSelectionAndPersists()
    {
        var settings = new AppSettings { DuplicateQuarantineDirectory = string.Empty };
        var savedCount = 0;
        var fakeWorkbench = new FakeDuplicateWorkbenchService
        {
            ScanResult = new DuplicateScanResult(
            [
                new DuplicateGroup(
                    "DUP-00001",
                    DuplicateMatchTier.ExactMd5,
                    [
                        MakeCandidate(1, @"E:\main\a.png", 2000, 2000, 2_000_000),
                        MakeCandidate(2, @"E:\dl\a_copy.png", 2000, 2000, 2_000_000)
                    ],
                    1,
                    1.0f),
                new DuplicateGroup(
                    "DUP-00002",
                    DuplicateMatchTier.Perceptual,
                    [
                        MakeCandidate(3, @"E:\main\b.png", 2000, 2000, 3_000_000, fileHash: "h3", tier: DuplicateMatchTier.Perceptual, score: 0.94f),
                        MakeCandidate(4, @"E:\dl\b.jpg", 1920, 1080, 900_000, fileHash: "h4", tier: DuplicateMatchTier.Perceptual, score: 0.94f)
                    ],
                    3,
                    0.94f)
            ],
            new DuplicateScanCoverage(100, 100, 0, 100, 95, 50, 0, 42))
        };
        var fakeIgnore = new FakeDuplicateIgnoreRepository();

        using var vm = new DuplicateReviewViewModel(
            fakeWorkbench,
            fakeIgnore,
            folderRepository: null,
            virtualFolderRepository: null,
            thumbCache: null,
            appSettings: settings,
            saveSettingsAsync: () => { savedCount++; return Task.CompletedTask; },
            currentLocation: BrowseLocation.ForPhysical(@"E:\main"),
            currentLocationName: "main");

        await vm.StartScanAsync();
        Assert.Equal(2, vm.AllGroupCount);
        Assert.Equal(1, vm.ExactGroupCount);
        Assert.Equal(1, vm.PerceptualGroupCount);
        Assert.False(vm.HasQuarantineDirectory);

        // SelectAllPureExact MUST select ONLY pure MD5 exact groups, never perceptual/SSCD groups
        vm.SelectAllPureExact();
        Assert.Equal(1, vm.SelectedBatchGroupCount);
        Assert.True(vm.VisibleGroups.Single(g => g.GroupId == "DUP-00001").IsSelectedForBatch);
        Assert.False(vm.VisibleGroups.Single(g => g.GroupId == "DUP-00002").IsSelectedForBatch);

        // 1. User cancels first-use quarantine folder picker -> zero disposal executed
        var pickerCalls = 0;
        vm.PickFolderAsync = _ => { pickerCalls++; return Task.FromResult<string?>(null); };
        vm.ConfirmActionAsync = (_, _) => Task.FromResult(true);

        await vm.ExecuteSelectedDisposalAsync();
        Assert.Equal(1, pickerCalls);
        Assert.Null(fakeWorkbench.LastDisposalPlan);
        Assert.Equal(string.Empty, settings.DuplicateQuarantineDirectory);

        // 2. User manually chooses quarantine folder -> persisted to AppSettings and disposal proceeds
        var chosenDir = Path.Combine(Path.GetTempPath(), "IM2-ManualQuarantine");
        vm.PickFolderAsync = _ => { pickerCalls++; return Task.FromResult<string?>(chosenDir); };

        await vm.ExecuteSelectedDisposalAsync();
        Assert.Equal(2, pickerCalls);
        Assert.Equal(Path.GetFullPath(chosenDir), settings.DuplicateQuarantineDirectory);
        Assert.True(savedCount >= 1);
        Assert.NotNull(fakeWorkbench.LastDisposalPlan);
        Assert.Equal(DuplicateDisposalMode.MoveToQuarantine, fakeWorkbench.LastDisposalPlan!.DisposalMode);
        Assert.Equal(Path.GetFullPath(chosenDir), fakeWorkbench.LastDisposalPlan.QuarantineDirectory);
        Assert.Single(fakeWorkbench.LastDisposalPlan.Decisions);
        Assert.Equal(1, fakeWorkbench.LastDisposalPlan.Decisions[0].KeepImageId);
        Assert.Equal(new long[] { 2 }, fakeWorkbench.LastDisposalPlan.Decisions[0].DisposeImageIds);
    }

    [Fact]
    public async Task ViewModel_IgnoreAndRestoreFlow_UpdatesActiveGroupsAndIgnoredCount()
    {
        var fakeWorkbench = new FakeDuplicateWorkbenchService
        {
            ScanResult = new DuplicateScanResult(
            [
                new DuplicateGroup(
                    "DUP-00001",
                    DuplicateMatchTier.SscdDerivative,
                    [
                        MakeCandidate(11, @"E:\a\orig.png", fileHash: "h11", tier: DuplicateMatchTier.SscdDerivative, score: 0.88f),
                        MakeCandidate(12, @"E:\a\crop.jpg", fileHash: "h12", tier: DuplicateMatchTier.SscdDerivative, score: 0.88f)
                    ],
                    11,
                    0.88f)
            ],
            new DuplicateScanCoverage(10, 10, 0, 10, 10, 10, 0, 5))
        };
        var fakeIgnore = new FakeDuplicateIgnoreRepository();

        using var vm = new DuplicateReviewViewModel(
            fakeWorkbench, fakeIgnore, null, null, null,
            new AppSettings(), () => Task.CompletedTask, null, null);

        await vm.StartScanAsync();
        Assert.Single(vm.VisibleGroups);

        await vm.IgnoreGroupAsync(vm.VisibleGroups[0]);
        Assert.Empty(vm.VisibleGroups);
        Assert.Equal(1, vm.IgnoredManager.Count);

        await vm.IgnoredManager.OpenAsync();
        Assert.True(vm.IgnoredManager.IsOpen);
        Assert.Single(vm.IgnoredManager.Items);

        await vm.IgnoredManager.RestorePairAsync(vm.IgnoredManager.Items[0]);
        Assert.Empty(vm.IgnoredManager.Items);
        Assert.Equal(0, vm.IgnoredManager.Count);
    }

    [Fact]
    public async Task ViewModel_ShiftRangeCheckAndSelectAllClearSelection_WorksAccurately()
    {
        var groups = Enumerable.Range(1, 6).Select(i => new DuplicateGroup(
            $"DUP-{i:D5}",
            DuplicateMatchTier.ExactMd5,
            [
                MakeCandidate(i * 10L + 1, $@"E:\main\g{i}_a.png"),
                MakeCandidate(i * 10L + 2, $@"E:\dl\g{i}_b.png")
            ],
            i * 10L + 1,
            1.0f)).ToList();

        var fakeWorkbench = new FakeDuplicateWorkbenchService
        {
            ScanResult = new DuplicateScanResult(groups, new DuplicateScanCoverage(12, 12, 0, 12, 0, 0, 0, 10))
        };

        using var vm = new DuplicateReviewViewModel(
            fakeWorkbench, new FakeDuplicateIgnoreRepository(), null, null, null,
            new AppSettings(), () => Task.CompletedTask, null, null);

        await vm.StartScanAsync();
        Assert.Equal(6, vm.VisibleGroups.Count);
        Assert.Equal("已选 0 / 6", vm.LeftSelectionCounterText);

        // 1. Check index 1 (anchor), then Shift+check index 4 -> indices 1..4 checked
        vm.ToggleGroupBatchSelection(vm.VisibleGroups[1], shiftHeld: false);
        vm.ToggleGroupBatchSelection(vm.VisibleGroups[4], shiftHeld: true);

        Assert.False(vm.VisibleGroups[0].IsSelectedForBatch);
        Assert.True(vm.VisibleGroups[1].IsSelectedForBatch);
        Assert.True(vm.VisibleGroups[2].IsSelectedForBatch);
        Assert.True(vm.VisibleGroups[3].IsSelectedForBatch);
        Assert.True(vm.VisibleGroups[4].IsSelectedForBatch);
        Assert.False(vm.VisibleGroups[5].IsSelectedForBatch);
        Assert.Equal(4, vm.SelectedBatchGroupCount);
        Assert.Equal("已选 4 / 6", vm.LeftSelectionCounterText);

        // 2. Uncheck index 4 (anchor), then Shift+click index 2 (currently checked -> target false) -> indices 2..4 unchecked
        vm.ToggleGroupBatchSelection(vm.VisibleGroups[4], shiftHeld: false);
        vm.ToggleGroupBatchSelection(vm.VisibleGroups[2], shiftHeld: true);

        Assert.True(vm.VisibleGroups[1].IsSelectedForBatch);
        Assert.False(vm.VisibleGroups[2].IsSelectedForBatch);
        Assert.False(vm.VisibleGroups[3].IsSelectedForBatch);
        Assert.False(vm.VisibleGroups[4].IsSelectedForBatch);
        Assert.Equal(1, vm.SelectedBatchGroupCount);

        // 3. SelectAllVisible & ClearSelection（并验证从 0 一次全选时 CanExecuteDisposal 通知瞬间的最新值为 true）
        bool? lastNotifiedCanExecute = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DuplicateReviewViewModel.CanExecuteDisposal))
                lastNotifiedCanExecute = vm.CanExecuteDisposal;
        };

        vm.ClearSelection();
        Assert.False(vm.CanExecuteDisposal);
        Assert.Equal(false, lastNotifiedCanExecute);

        vm.SelectAllVisible();
        Assert.Equal(6, vm.SelectedBatchGroupCount);
        Assert.Equal("已选 6 / 6", vm.LeftSelectionCounterText);
        Assert.True(vm.CanExecuteDisposal);
        Assert.Equal(true, lastNotifiedCanExecute);

        vm.ClearSelection();
        Assert.Equal(0, vm.SelectedBatchGroupCount);
        Assert.Equal("已选 0 / 6", vm.LeftSelectionCounterText);
        Assert.False(vm.CanExecuteDisposal);
        Assert.Equal(false, lastNotifiedCanExecute);
    }

    [Fact]
    public async Task ViewModel_ExecuteSelectedDisposal_WhenCancelledMidway_OnlyMarksActuallyDisposedGroupsResolved()
    {
        var groups = Enumerable.Range(1, 3).Select(i => new DuplicateGroup(
            $"DUP-{i:D5}",
            DuplicateMatchTier.ExactMd5,
            [
                MakeCandidate(i * 10L + 1, $@"E:\main\g{i}_keep.png"),
                MakeCandidate(i * 10L + 2, $@"E:\dl\g{i}_dup.png")
            ],
            i * 10L + 1,
            1.0f)).ToList();

        var fakeWorkbench = new FakeDuplicateWorkbenchService
        {
            ScanResult = new DuplicateScanResult(groups, new DuplicateScanCoverage(6, 6, 0, 6, 0, 0, 0, 5)),
            CustomDisposalResult = new DuplicateDisposalResult(
                DisposedCount: 1,
                FailedCount: 0,
                SkippedCount: 0,
                ReclaimedBytes: 1_000_000,
                MergedTagCount: 0,
                MergedVirtualFolderCount: 0,
                UpgradedRatingCount: 0,
                DisposedPaths: [@"E:\dl\g1_dup.png"],
                KeptPathsWithMergedMetadata: [],
                Errors: [],
                Cancelled: true)
        };

        using var vm = new DuplicateReviewViewModel(
            fakeWorkbench, new FakeDuplicateIgnoreRepository(), null, null, null,
            new AppSettings { DuplicateQuarantineDirectory = @"E:\Quarantine" },
            () => Task.CompletedTask, null, null);
        vm.ConfirmActionAsync = (_, _) => Task.FromResult(true);

        await vm.StartScanAsync();
        vm.SelectAllVisible();
        Assert.Equal(3, vm.SelectedBatchGroupCount);

        await vm.ExecuteSelectedDisposalAsync();

        // 仅已完成处置的第 1 组被移除，未处理的第 2、3 组必须继续保留在列表中并保持勾选状态
        Assert.Equal(2, vm.VisibleGroups.Count);
        Assert.DoesNotContain(vm.VisibleGroups, g => g.GroupId == "DUP-00001");
        Assert.All(vm.VisibleGroups, g => Assert.True(g.IsSelectedForBatch));
        Assert.Equal(2, vm.SelectedBatchGroupCount);
        Assert.Contains("已停止清理", vm.StatusText);
    }

    [Fact]
    public void ThumbnailLoader_CardGroupLruAndDecodeBounds_EvictsOldGroupsAndCapsTallImages()
    {
        // 1. 验证右侧卡片组级 LRU（上限 3 组）与最近访问提升顺序
        using var loader = new DuplicateThumbnailLoader(thumbCache: null);
        var groups = Enumerable.Range(1, 5).Select(i => new DuplicateGroupItemViewModel(
            new DuplicateGroup(
                $"DUP-{i:D5}",
                DuplicateMatchTier.ExactMd5,
                [
                    MakeCandidate(i * 10L + 1, $@"E:\a\g{i}_1.png"),
                    MakeCandidate(i * 10L + 2, $@"E:\b\g{i}_2.png")
                ],
                i * 10L + 1,
                1.0f))).ToList();

        Assert.Null(loader.TouchCardGroupLruAndCollectEvictions(groups[0]));
        Assert.Null(loader.TouchCardGroupLruAndCollectEvictions(groups[1]));
        Assert.Null(loader.TouchCardGroupLruAndCollectEvictions(groups[2]));
        Assert.Equal(3, loader.CachedCardGroupCount);

        // 回访 groups[0] 提升至最新，此时访问 groups[3] 应淘汰最旧的 groups[1]
        Assert.Null(loader.TouchCardGroupLruAndCollectEvictions(groups[0]));
        var evicted1 = loader.TouchCardGroupLruAndCollectEvictions(groups[3]);
        Assert.NotNull(evicted1);
        Assert.Single(evicted1!);
        Assert.Same(groups[1], evicted1[0]);
        Assert.Equal(3, loader.CachedCardGroupCount);

        // 访问 groups[4] 应淘汰 groups[2]
        var evicted2 = loader.TouchCardGroupLruAndCollectEvictions(groups[4]);
        Assert.NotNull(evicted2);
        Assert.Same(groups[2], evicted2![0]);

        // EvictGroup 从缓存中摘除指定组
        loader.EvictGroup(groups[0]);
        Assert.Equal(2, loader.CachedCardGroupCount);

        // 2. 验证宽高双约束解码策略（避免长竖图/条漫内存膨胀）
        Assert.Equal((false, 360), DuplicateThumbnailLoader.ResolveDecodeTarget(1920, 1080, 360, 360));
        Assert.Equal((false, 360), DuplicateThumbnailLoader.ResolveDecodeTarget(1500, 1500, 360, 360));
        Assert.Equal((true, 360), DuplicateThumbnailLoader.ResolveDecodeTarget(1000, 2000, 360, 360));
        Assert.Equal((true, 360), DuplicateThumbnailLoader.ResolveDecodeTarget(1000, 6000, 360, 360));
        Assert.Equal((false, 96), DuplicateThumbnailLoader.ResolveDecodeTarget(1000, 2000, 96, 256));
        Assert.Equal((true, 256), DuplicateThumbnailLoader.ResolveDecodeTarget(1000, 6000, 96, 256));
        Assert.Equal((false, 360), DuplicateThumbnailLoader.ResolveDecodeTarget(0, 0, 360, 360));
    }

    [Fact]
    public async Task ViewModel_FreeCardDisposeToggling_AllowsSwappingKeepUncheckingAllAndFullGroupDisposal()
    {
        var g1 = new DuplicateGroup(
            "DUP-00001",
            DuplicateMatchTier.Perceptual,
            [
                MakeCandidate(11, @"E:\b\left.png", fileSize: 1_400_000, poolRole: DuplicatePoolRole.CandidateB),
                MakeCandidate(12, @"E:\a\right.png", fileSize: 1_400_000, poolRole: DuplicatePoolRole.BaselineA)
            ],
            11,
            1.0f);
        var g2 = new DuplicateGroup(
            "DUP-00002",
            DuplicateMatchTier.ExactMd5,
            [
                MakeCandidate(21, @"E:\a\k.png", fileSize: 2_000_000),
                MakeCandidate(22, @"E:\b\d1.png", fileSize: 2_000_000),
                MakeCandidate(23, @"E:\b\d2.png", fileSize: 2_000_000)
            ],
            21,
            1.0f);

        var fakeWorkbench = new FakeDuplicateWorkbenchService
        {
            ScanResult = new DuplicateScanResult([g1, g2], new DuplicateScanCoverage(5, 3, 2, 5, 5, 0, 0, 5))
        };

        using var vm = new DuplicateReviewViewModel(
            fakeWorkbench, new FakeDuplicateIgnoreRepository(), null, null, null,
            new AppSettings { DuplicateQuarantineDirectory = @"E:\Quarantine" },
            () => Task.CompletedTask, null, null);

        string? confirmMsg = null;
        vm.ConfirmActionAsync = (_, msg) => { confirmMsg = msg; return Task.FromResult(true); };

        await vm.StartScanAsync();
        vm.SelectAllVisible();

        var group1 = vm.VisibleGroups[0];
        var leftCard = group1.Items[0];
        var rightCard = group1.Items[1];

        // 1. 默认状态：推荐保留图未勾选，其余副本已勾选
        Assert.True(leftCard.IsKept);
        Assert.False(leftCard.IsMarkedForDispose);
        Assert.False(rightCard.IsKept);
        Assert.True(rightCard.IsMarkedForDispose);
        Assert.Equal(2, vm.SelectedBatchGroupCount);
        Assert.Equal(3, vm.SelectedBatchFileCount);

        // 2. 直接勾选主保留图 -> 整组全勾（无主保留图，KeepImageId == 0），实时计入底部统计
        leftCard.IsMarkedForDispose = true;
        Assert.False(leftCard.IsKept);
        Assert.True(leftCard.IsMarkedForDispose);
        Assert.False(rightCard.IsKept);
        Assert.True(rightCard.IsMarkedForDispose);
        var allDisposeDecision = group1.BuildDecision();
        Assert.NotNull(allDisposeDecision);
        Assert.Equal(0L, allDisposeDecision!.KeepImageId);
        Assert.Equal(new long[] { 11, 12 }, allDisposeDecision.DisposeImageIds);
        Assert.Equal(4, vm.SelectedBatchFileCount);

        // 3. 取消勾选右边 -> 右边自动晋升为主保留图，实现「删左留右」
        rightCard.IsMarkedForDispose = false;
        Assert.True(rightCard.IsKept);
        Assert.False(rightCard.IsMarkedForDispose);
        Assert.True(leftCard.IsMarkedForDispose);
        var swapDecision = group1.BuildDecision();
        Assert.NotNull(swapDecision);
        Assert.Equal(12L, swapDecision!.KeepImageId);
        Assert.Equal(new long[] { 11 }, swapDecision.DisposeImageIds);
        Assert.Equal(3, vm.SelectedBatchFileCount);

        // 4. 再取消勾选左边 -> 组内全不删，BuildDecision 为 null 且不计入待清理组数
        leftCard.IsMarkedForDispose = false;
        Assert.Null(group1.BuildDecision());
        Assert.Equal(1, vm.SelectedBatchGroupCount);
        Assert.Equal(2, vm.SelectedBatchFileCount);

        // 5. 勾选整组全部删除并执行批量清理 -> 确认文案给出整组无保留主图提醒，且计划正确传递 KeepImageId = 0
        leftCard.IsMarkedForDispose = true;
        rightCard.IsMarkedForDispose = true;
        await vm.ExecuteSelectedDisposalAsync();

        Assert.NotNull(confirmMsg);
        Assert.Contains("无保留主图", confirmMsg);
        Assert.NotNull(fakeWorkbench.LastDisposalPlan);
        Assert.Equal(2, fakeWorkbench.LastDisposalPlan!.Decisions.Count);
        var d1 = fakeWorkbench.LastDisposalPlan.Decisions.Single(d => d.GroupId == "DUP-00001");
        Assert.Equal(0L, d1.KeepImageId);
        Assert.Equal(new long[] { 11, 12 }, d1.DisposeImageIds);
    }

    [Fact]
    public async Task ViewModel_IgnoreOrDisposeCurrentGroup_AdvancesToNextGroupInPlaceWithoutResettingList()
    {
        var groups = Enumerable.Range(1, 5).Select(i => new DuplicateGroup(
            $"DUP-{i:D5}",
            DuplicateMatchTier.Perceptual,
            [
                MakeCandidate(i * 10L + 1, $@"E:\a\g{i}_1.png", tier: DuplicateMatchTier.Perceptual, score: 0.95f),
                MakeCandidate(i * 10L + 2, $@"E:\b\g{i}_2.png", tier: DuplicateMatchTier.Perceptual, score: 0.95f)
            ],
            i * 10L + 1,
            0.95f)).ToList();

        var fakeWorkbench = new FakeDuplicateWorkbenchService
        {
            ScanResult = new DuplicateScanResult(groups, new DuplicateScanCoverage(10, 5, 5, 10, 10, 0, 0, 5))
        };

        using var vm = new DuplicateReviewViewModel(
            fakeWorkbench, new FakeDuplicateIgnoreRepository(), null, null, null,
            new AppSettings { DuplicateQuarantineDirectory = @"E:\Quarantine" },
            () => Task.CompletedTask, null, null);
        vm.ConfirmActionAsync = (_, _) => Task.FromResult(true);

        await vm.StartScanAsync();
        Assert.Equal(5, vm.VisibleGroups.Count);

        var actions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        vm.VisibleGroups.CollectionChanged += (_, e) => actions.Add(e.Action);

        // 1. 选中第 3 组（DUP-00003）并忽略 -> 应原地移除且直接顺延到第 4 组（DUP-00004），绝不回到第 1 组、绝不 Reset 列表
        vm.SelectedGroup = vm.VisibleGroups[2];
        await vm.IgnoreGroupAsync(vm.SelectedGroup);
        Assert.Equal("DUP-00004", vm.SelectedGroup?.GroupId);
        Assert.Equal(4, vm.VisibleGroups.Count);
        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Remove], actions);

        // 2. 选中最后一组（DUP-00005）并忽略 -> 顺延退至新的最后一组（DUP-00004）
        actions.Clear();
        vm.SelectedGroup = vm.VisibleGroups[^1];
        await vm.IgnoreGroupAsync(vm.SelectedGroup);
        Assert.Equal("DUP-00004", vm.SelectedGroup?.GroupId);
        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Remove], actions);

        // 3. 选中中间第 2 组（DUP-00002）并执行「仅清理此组」 -> 同样原地移除并顺延到下一组（DUP-00004）
        actions.Clear();
        vm.SelectedGroup = vm.VisibleGroups[1];
        await vm.ExecuteSingleGroupDisposalAsync(vm.SelectedGroup);
        Assert.Equal("DUP-00004", vm.SelectedGroup?.GroupId);
        Assert.Equal(2, vm.VisibleGroups.Count);
        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Remove], actions);
    }

    private sealed class FakeDuplicateWorkbenchService : IDuplicateWorkbenchService
    {
        public DuplicateScanResult ScanResult { get; set; } = new([], new DuplicateScanCoverage(0, 0, 0, 0, 0, 0, 0, 0));
        public DuplicateDisposalResult? CustomDisposalResult { get; set; }
        public DuplicateDisposalPlan? LastDisposalPlan { get; private set; }

        public Task<DuplicateScanResult> ScanAsync(
            DuplicateScanRequest request,
            IProgress<DuplicateScanProgress>? progress = null,
            CancellationToken ct = default)
            => Task.FromResult(ScanResult);

        public Task<DuplicateDisposalResult> ExecuteDisposalAsync(
            DuplicateDisposalPlan plan,
            IProgress<DuplicateDisposalProgress>? progress = null,
            CancellationToken ct = default)
        {
            LastDisposalPlan = plan;
            if (CustomDisposalResult is not null)
                return Task.FromResult(CustomDisposalResult);
            var disposed = plan.Decisions.Sum(d => d.DisposeImageIds.Count);
            return Task.FromResult(new DuplicateDisposalResult(disposed, 0, 0, 2_000_000, 0, 0, 0, [], [], []));
        }
    }

    private sealed class FakeDuplicateIgnoreRepository : IDuplicateIgnoreRepository
    {
        private readonly List<DuplicateIgnoredPairInfo> _items = new();

        public Task<HashSet<(long ImageIdA, long ImageIdB)>> LoadIgnoredPairSetAsync(CancellationToken ct = default)
            => Task.FromResult(_items.Select(i => (i.ImageIdA, i.ImageIdB)).ToHashSet());

        public Task<int> AddIgnoredGroupAsync(IReadOnlyList<long> imageMetaIds, CancellationToken ct = default)
        {
            var sorted = imageMetaIds.Distinct().OrderBy(x => x).ToArray();
            var added = 0;
            for (var i = 0; i < sorted.Length; i++)
            {
                for (var j = i + 1; j < sorted.Length; j++)
                {
                    if (_items.All(x => x.ImageIdA != sorted[i] || x.ImageIdB != sorted[j]))
                    {
                        _items.Add(new DuplicateIgnoredPairInfo(sorted[i], $@"E:\img_{sorted[i]}.png", sorted[j], $@"E:\img_{sorted[j]}.png", "2026-11-29"));
                        added++;
                    }
                }
            }
            return Task.FromResult(added);
        }

        public Task<IReadOnlyList<DuplicateIgnoredPairInfo>> GetIgnoredPairsAsync(int limit = 500, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DuplicateIgnoredPairInfo>>(_items.Take(limit).ToList());

        public Task<bool> RemoveIgnoredPairAsync(long imageIdA, long imageIdB, CancellationToken ct = default)
        {
            var removed = _items.RemoveAll(x => x.ImageIdA == imageIdA && x.ImageIdB == imageIdB) > 0;
            return Task.FromResult(removed);
        }

        public Task<int> ClearAllAsync(CancellationToken ct = default)
        {
            var count = _items.Count;
            _items.Clear();
            return Task.FromResult(count);
        }
    }
}
