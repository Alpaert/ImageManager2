using ImageManager.App.Recognition;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class SamplePreviewLauncherTests
{
    [Fact]
    public void BuildPreviewSequence_FiltersMissingAndNonImages_DeduplicatesAndComputesStartIndex()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\samples\a.jpg",
            @"C:\samples\b.png",
            @"C:\samples\clip.mp4",
            @"C:\samples\c.webp"
        };

        var candidates = new[]
        {
            @"C:\samples\missing.jpg",
            @"C:\samples\a.jpg",
            @"C:\samples\clip.mp4",
            @"C:\samples\A.JPG",
            @"C:\samples\b.png",
            @"C:\samples\c.webp"
        };

        var result = SamplePreviewLauncher.BuildPreviewSequence(
            candidates,
            @"C:\samples\b.png",
            existing.Contains);

        Assert.Null(result.ErrorMessage);
        Assert.Equal(new[] { @"C:\samples\a.jpg", @"C:\samples\b.png", @"C:\samples\c.webp" }, result.Paths);
        Assert.Equal(1, result.StartIndex);
    }

    [Fact]
    public void BuildPreviewSequence_MissingTarget_ReturnsErrorAndEmptyList()
    {
        var result = SamplePreviewLauncher.BuildPreviewSequence(
            new[] { @"C:\samples\a.jpg" },
            @"C:\samples\deleted.jpg",
            p => string.Equals(p, @"C:\samples\a.jpg", StringComparison.OrdinalIgnoreCase));

        Assert.Empty(result.Paths);
        Assert.Equal(-1, result.StartIndex);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void BuildPreviewSequence_NonImageTarget_ReturnsErrorAndEmptyList()
    {
        var result = SamplePreviewLauncher.BuildPreviewSequence(
            new[] { @"C:\samples\clip.mp4" },
            @"C:\samples\clip.mp4",
            _ => true);

        Assert.Empty(result.Paths);
        Assert.Equal(-1, result.StartIndex);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void BuildPreviewSequence_TargetNotInCandidates_PrependsTargetAtZero()
    {
        var result = SamplePreviewLauncher.BuildPreviewSequence(
            new[] { @"C:\samples\a.jpg", @"C:\samples\b.jpg" },
            @"C:\samples\target.png",
            _ => true);

        Assert.Null(result.ErrorMessage);
        Assert.Equal(0, result.StartIndex);
        Assert.Equal(new[] { @"C:\samples\target.png", @"C:\samples\a.jpg", @"C:\samples\b.jpg" }, result.Paths);
    }

    [Fact]
    public void EntrySuppressedSamplesViewModel_GetFilteredSuppressedPaths_ReturnsAllFilteredBeyondPageLimit()
    {
        var items = new List<SuppressedSampleItem>();
        for (int i = 0; i < 52; i++)
        {
            items.Add(new SuppressedSampleItem(
                ImageMetaId: i + 1,
                FilePath: $@"C:\neg\active_{i}.jpg",
                TagName: "anon",
                CreatedAtUtc: DateTime.UtcNow,
                ExcludeFromNegativeCache: false,
                HasCachedVector: true,
                SimilarityToCentroid: 0.65,
                MaxSimilarityToPositive: 0.70,
                CacheStatus: SuppressedSampleCacheStatus.ActiveInNegativeCache));
        }

        for (int i = 0; i < 8; i++)
        {
            items.Add(new SuppressedSampleItem(
                ImageMetaId: 100 + i,
                FilePath: $@"C:\neg\manual_{i}.jpg",
                TagName: "anon",
                CreatedAtUtc: DateTime.UtcNow,
                ExcludeFromNegativeCache: true,
                HasCachedVector: true,
                SimilarityToCentroid: 0.61,
                MaxSimilarityToPositive: 0.68,
                CacheStatus: SuppressedSampleCacheStatus.ManuallyExcluded));
        }

        for (int i = 0; i < 5; i++)
        {
            items.Add(new SuppressedSampleItem(
                ImageMetaId: 200 + i,
                FilePath: $@"C:\neg\leak_{i}.jpg",
                TagName: "anon",
                CreatedAtUtc: DateTime.UtcNow,
                ExcludeFromNegativeCache: false,
                HasCachedVector: true,
                SimilarityToCentroid: 0.79,
                MaxSimilarityToPositive: 0.88,
                CacheStatus: SuppressedSampleCacheStatus.AutoExcludedPositiveLeak));
        }

        var analysis = CreateAnalysis(items);
        using var vm = new EntrySuppressedSamplesViewModel(
            feedbackRepo: null,
            libraryRepo: null,
            thumbCache: null,
            onSyncPublishedConfigIfEnabledAsync: null,
            onReloadLibraryAsync: null,
            onRefreshCurrentEntryAsync: null,
            setStatusBanner: null,
            setParentStatus: null,
            reportErrorAsync: null);

        vm.BindAnalysis(CreateEntryItem(), Array.Empty<RecognitionEntrySummary>(), analysis);

        // UI page displays first 48, while preview path sequence exposes all 65 filtered items
        Assert.Equal(48, vm.FilteredSuppressedItems.Count);
        Assert.True(vm.HasMoreSuppressed);
        Assert.Equal(65, vm.GetFilteredSuppressedPaths().Count);

        vm.SuppressedFilterIndex = 1; // ActiveInNegativeCache
        Assert.Equal(48, vm.FilteredSuppressedItems.Count);
        Assert.Equal(52, vm.GetFilteredSuppressedPaths().Count);

        vm.SuppressedFilterIndex = 2; // ManuallyExcluded
        Assert.Equal(8, vm.FilteredSuppressedItems.Count);
        Assert.Equal(8, vm.GetFilteredSuppressedPaths().Count);

        vm.SuppressedFilterIndex = 3; // AutoExcludedPositiveLeak
        Assert.Equal(5, vm.FilteredSuppressedItems.Count);
        Assert.Equal(5, vm.GetFilteredSuppressedPaths().Count);
    }

    [Fact]
    public async Task EntryCalibrationAndNegativesViewModel_GetActiveDryRunPaths_MatchesSelectedBucket()
    {
        var revokeItems = new[]
        {
            new DryRunAffectedItem(1, @"C:\dry\revoke_1.jpg", 0.66, 0.71, DryRunDecisionReason.NegativeCacheBlocked, "负缓存拦截"),
            new DryRunAffectedItem(2, @"C:\dry\revoke_2.jpg", 0.63, null, DryRunDecisionReason.ThresholdRaised, "阈值拦截")
        };
        var addItems = new[]
        {
            new DryRunAffectedItem(3, @"C:\dry\add_1.jpg", 0.64, null, DryRunDecisionReason.ThresholdLowered, "新增命中"),
            new DryRunAffectedItem(4, @"C:\dry\add_2.jpg", 0.62, null, DryRunDecisionReason.ThresholdLowered, "新增命中"),
            new DryRunAffectedItem(5, @"C:\dry\add_3.jpg", 0.61, null, DryRunDecisionReason.ThresholdLowered, "新增命中")
        };

        var report = new DryRunImpactReport(
            EntryId: 1,
            Target: LibraryBuildTarget.Artist,
            EntryName: "anon",
            ScannedImageCount: 1000,
            CurrentAutoMatchedCount: 100,
            CandidateAutoMatchedCount: 101,
            TotalToRevokeCount: revokeItems.Length,
            TotalToAddCount: addItems.Length,
            SuppressedSampleTotalCount: 0,
            SuppressedSampleNaturalBlockedCount: 0,
            ActiveNegativeVectorCount: 0,
            EffectiveThreshold: 0.62,
            EffectiveGrayZoneUpperBound: 0.75,
            EffectiveNegativeMarginDelta: 0.03,
            ElapsedMilliseconds: 15,
            ToRevokePreview: revokeItems,
            ToAddPreview: addItems);

        var analysis = CreateAnalysis(Array.Empty<SuppressedSampleItem>());
        var fakeFeedback = new StubFeedbackRepo();
        var fakeCalibration = new StubCalibrationService(analysis);
        var fakeDryRun = new StubDryRunService(report);

        using var vm = new EntryCalibrationAndNegativesViewModel(
            feedbackRepo: fakeFeedback,
            calibrationService: fakeCalibration,
            dryRunService: fakeDryRun,
            libraryRepo: null,
            thumbCache: null,
            getGlobalThreshold: _ => 0.62,
            getArtistMarginThreshold: () => 0.05,
            getArtistEnableBuiltInFallback: () => false,
            getArtistBuiltInProbThreshold: () => 0.70,
            getCharacterMaxMatches: () => 4);

        var entryItem = CreateEntryItem();
        await vm.LoadForEntryAsync(entryItem, Array.Empty<RecognitionEntrySummary>());
        await vm.RunDryRunPreviewCommand.ExecuteAsync(null);

        // Default bucket 0 = Revoke
        Assert.Equal(new[] { @"C:\dry\revoke_1.jpg", @"C:\dry\revoke_2.jpg" }, vm.GetActiveDryRunPaths());

        // Switch bucket 1 = Add
        vm.SwitchDryRunBucketCommand.Execute("add");
        Assert.Equal(new[] { @"C:\dry\add_1.jpg", @"C:\dry\add_2.jpg", @"C:\dry\add_3.jpg" }, vm.GetActiveDryRunPaths());
    }

    private static EntryListItemViewModel CreateEntryItem() => new(
        Id: 1,
        Target: LibraryBuildTarget.Artist,
        Name: "anon",
        IsBuilt: true,
        BuiltSampleCount: 100,
        FolderCount: 0,
        FolderImageCount: 0,
        DirectLinkCount: 100,
        CollectionCount: 0,
        CollectionImageCount: 0,
        DedupSampleCount: 100,
        SyncState: RecognitionEntrySyncState.Synced,
        MatchedTagCount: 80);

    private static EntryCalibrationAnalysis CreateAnalysis(IReadOnlyList<SuppressedSampleItem> suppressed)
    {
        var config = new RecognitionEntryFeedbackConfig(
            EntryId: 1,
            Target: LibraryBuildTarget.Artist,
            EntryName: "anon",
            CustomThreshold: null,
            NegativeCacheEnabled: false,
            NegativeMarginDelta: RecognitionEntryFeedbackConfig.DefaultNegativeMarginDelta,
            GrayZoneUpperBound: 0.75,
            PositiveLeakGuardThreshold: 0.80,
            SuggestedThreshold: 0.65,
            PositiveLooP05: 0.54,
            PositiveLooP10: 0.60,
            PositiveLooMedian: 0.75,
            PositiveLooP80: 0.80,
            CachedNegativeCount: 0,
            ExcludedLeakCount: 0,
            UpdatedAtUtc: DateTime.UtcNow);

        return new EntryCalibrationAnalysis(
            EntryId: 1,
            Target: LibraryBuildTarget.Artist,
            EntryName: "anon",
            IsBuilt: true,
            TotalPositiveSamples: 100,
            CachedPositiveSamples: 100,
            Config: config,
            LooStats: new PositiveLooStats(100, true, 0.54, 0.60, 0.75, 0.80, 0.48, 0.92),
            SuggestedThreshold: 0.65,
            SuggestedThresholdReason: "ok",
            ComputedGrayZoneUpperBound: 0.75,
            ComputedLeakGuardThreshold: 0.80,
            ActiveNegativeCount: suppressed.Count(s => s.CacheStatus == SuppressedSampleCacheStatus.ActiveInNegativeCache),
            AutoExcludedLeakCount: suppressed.Count(s => s.CacheStatus == SuppressedSampleCacheStatus.AutoExcludedPositiveLeak),
            ManuallyExcludedCount: suppressed.Count(s => s.CacheStatus == SuppressedSampleCacheStatus.ManuallyExcluded),
            MissingNegativeVectorCount: 0,
            SuppressedSamples: suppressed);
    }

    private sealed class StubFeedbackRepo : IRecognitionFeedbackRepository
    {
        public Task<RecognitionEntryFeedbackConfig?> GetEntryConfigAsync(long entryId, CancellationToken ct = default)
            => Task.FromResult<RecognitionEntryFeedbackConfig?>(null);
        public Task<Dictionary<long, RecognitionEntryFeedbackConfig>> GetConfigsByTargetAsync(LibraryBuildTarget target, CancellationToken ct = default)
            => Task.FromResult(new Dictionary<long, RecognitionEntryFeedbackConfig>());
        public Task<Dictionary<long, RecognitionEntryFeedbackSummary>> GetEntryFeedbackSummariesAsync(LibraryBuildTarget target, CancellationToken ct = default)
            => Task.FromResult(new Dictionary<long, RecognitionEntryFeedbackSummary>());
        public Task UpsertEntryConfigAsync(RecognitionEntryFeedbackConfig config, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<List<SuppressedSampleRecord>> GetSuppressedSamplesForEntryAsync(LibraryBuildTarget target, string entryName, CancellationToken ct = default)
            => Task.FromResult(new List<SuppressedSampleRecord>());
        public Task<Dictionary<string, List<SuppressedSampleRecord>>> GetSuppressedSamplesByTargetAsync(LibraryBuildTarget target, CancellationToken ct = default)
            => Task.FromResult(new Dictionary<string, List<SuppressedSampleRecord>>());
        public Task SetExcludeFromNegativeCacheAsync(LibraryBuildTarget target, string entryName, IReadOnlyCollection<long> imageMetaIds, bool excluded, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task UnsuppressSamplesAsync(LibraryBuildTarget target, string entryName, IReadOnlyCollection<long> imageMetaIds, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class StubCalibrationService(EntryCalibrationAnalysis analysis) : IRecognitionCalibrationService
    {
        public Task<EntryCalibrationAnalysis?> AnalyzeEntryAsync(long entryId, double globalThreshold, CancellationToken ct = default)
            => Task.FromResult<EntryCalibrationAnalysis?>(analysis);
        public Task<RecognitionEntryRuntimeProfile?> BuildCandidateRuntimeProfileAsync(long entryId, double globalThreshold, double? candidateCustomThreshold, bool candidateNegativeCacheEnabled, double candidateNegativeMarginDelta, CancellationToken ct = default)
            => Task.FromResult<RecognitionEntryRuntimeProfile?>(null);
        public Task<(RecognitionEntryFeedbackConfig Config, RecognitionEntryRuntimeProfile? Profile, string VersionId)> SaveAndPublishEntryConfigAsync(long entryId, double globalThreshold, double? customThreshold, bool negativeCacheEnabled, double negativeMarginDelta, CancellationToken ct = default)
            => Task.FromResult((analysis.Config, (RecognitionEntryRuntimeProfile?)null, "v1"));
        public Task<IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile>> RebuildFeedbackSnapshotAsync(LibraryBuildTarget target, IReadOnlyDictionary<string, float[]> centroidsByName, int embeddingDim, double defaultGlobalThreshold, string versionDir, string modelsDir, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile>>(new Dictionary<string, RecognitionEntryRuntimeProfile>());
    }

    private sealed class StubDryRunService(DryRunImpactReport report) : IRecognitionDryRunService
    {
        public Task<DryRunImpactReport> PreviewEntryImpactAsync(DryRunImpactRequest request, CancellationToken ct = default)
            => Task.FromResult(report);
        public Task<EntryCalibrationApplyResult> ApplyEntryCalibrationAsync(EntryCalibrationApplyRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
