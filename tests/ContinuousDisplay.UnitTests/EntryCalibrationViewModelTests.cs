using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.App.Recognition;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class EntryCalibrationViewModelTests
{
    [Fact]
    public async Task CalibrationVm_LoadsAnalysis_AppliesSuggestedThreshold_PreviewsAndPromotesSuppressedBatch()
    {
        var feedbackRepo = new InMemoryFeedbackRepo();
        var calibrationSvc = new FakeCalibrationService();
        var dryRunSvc = new FakeDryRunService();
        var libraryRepo = new FakeLibraryRepo();
        long? reloadedEntryId = null;

        using var vm = new EntryCalibrationAndNegativesViewModel(
            feedbackRepo: feedbackRepo,
            calibrationService: calibrationSvc,
            dryRunService: dryRunSvc,
            libraryRepo: libraryRepo,
            thumbCache: null,
            getGlobalThreshold: _ => 0.62,
            getArtistMarginThreshold: () => 0.05,
            getArtistEnableBuiltInFallback: () => true,
            getArtistBuiltInProbThreshold: () => 0.50,
            getCharacterMaxMatches: () => 1,
            onReloadLibraryAsync: id => { reloadedEntryId = id; return Task.CompletedTask; });

        var entry = new EntryListItemViewModel(
            Id: 10, Target: LibraryBuildTarget.Artist, Name: "anon",
            IsBuilt: true, BuiltSampleCount: 20, FolderCount: 0, FolderImageCount: 0,
            DirectLinkCount: 20, CollectionCount: 0, CollectionImageCount: 0,
            DedupSampleCount: 20, SyncState: RecognitionEntrySyncState.Synced,
            MatchedTagCount: 80, CustomThreshold: null, NegativeCacheEnabled: false,
            SuppressedCount: 2, CachedNegativeCount: 2);

        await vm.LoadForEntryAsync(entry, []);

        Assert.True(vm.HasSuggestedThreshold);
        Assert.Equal(0.68, vm.SuggestedThreshold);
        Assert.False(vm.UseCustomThreshold);
        Assert.Equal(2, vm.SuppressedVm.FilteredSuppressedItems.Count);

        // Adopt suggested threshold
        vm.ApplySuggestedThresholdCommand.Execute(null);
        Assert.True(vm.UseCustomThreshold);
        Assert.Equal(0.68, vm.CustomThresholdValue);

        // Run Dry-Run Preview
        vm.NegativeCacheEnabled = true;
        await vm.RunDryRunPreviewCommand.ExecuteAsync(null);
        Assert.True(vm.HasDryRunReport);
        Assert.Single(vm.VisibleDryRunItems);
        Assert.Contains("将撤销 1 张", vm.DryRunSummaryHeadline);

        // Select first suppressed card and promote to new entry
        vm.SuppressedVm.FilteredSuppressedItems[0].IsSelected = true;
        vm.OnPromptPromoteSuppressedAsync = _ => Task.FromResult<PromoteSuppressedDecision?>(
            new PromoteSuppressedDecision(
                Confirmed: true,
                CreateNewEntry: true,
                NewEntryName: "lookalike_artist",
                TargetExistingEntryId: null,
                ExcludeFromSourceNegativeCache: true));

        await vm.SuppressedVm.PromoteSelectedToEntryCommand.ExecuteAsync(null);

        Assert.Equal("lookalike_artist", libraryRepo.LastCreatedEntryName);
        Assert.Single(libraryRepo.LastAddedLinks);
        Assert.True(feedbackRepo.LastExcludedFlag);
        Assert.Equal(10, reloadedEntryId);
    }

    private sealed class InMemoryFeedbackRepo : IRecognitionFeedbackRepository
    {
        public bool LastExcludedFlag { get; private set; }
        public Task<RecognitionEntryFeedbackConfig?> GetEntryConfigAsync(long entryId, CancellationToken ct = default) => Task.FromResult<RecognitionEntryFeedbackConfig?>(null);
        public Task<Dictionary<long, RecognitionEntryFeedbackConfig>> GetConfigsByTargetAsync(LibraryBuildTarget target, CancellationToken ct = default) => Task.FromResult(new Dictionary<long, RecognitionEntryFeedbackConfig>());
        public Task<Dictionary<long, RecognitionEntryFeedbackSummary>> GetEntryFeedbackSummariesAsync(LibraryBuildTarget target, CancellationToken ct = default) => Task.FromResult(new Dictionary<long, RecognitionEntryFeedbackSummary>());
        public Task UpsertEntryConfigAsync(RecognitionEntryFeedbackConfig config, CancellationToken ct = default) => Task.CompletedTask;
        public Task<List<SuppressedSampleRecord>> GetSuppressedSamplesForEntryAsync(LibraryBuildTarget target, string entryName, CancellationToken ct = default) => Task.FromResult(new List<SuppressedSampleRecord>());
        public Task<Dictionary<string, List<SuppressedSampleRecord>>> GetSuppressedSamplesByTargetAsync(LibraryBuildTarget target, CancellationToken ct = default) => Task.FromResult(new Dictionary<string, List<SuppressedSampleRecord>>());
        public Task SetExcludeFromNegativeCacheAsync(LibraryBuildTarget target, string entryName, IReadOnlyCollection<long> imageMetaIds, bool excluded, CancellationToken ct = default)
        {
            LastExcludedFlag = excluded;
            return Task.CompletedTask;
        }
        public Task UnsuppressSamplesAsync(LibraryBuildTarget target, string entryName, IReadOnlyCollection<long> imageMetaIds, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeCalibrationService : IRecognitionCalibrationService
    {
        public Task<EntryCalibrationAnalysis?> AnalyzeEntryAsync(long entryId, double globalThreshold, CancellationToken ct = default)
        {
            var cfg = new RecognitionEntryFeedbackConfig(entryId, LibraryBuildTarget.Artist, "anon", null, false, 0.03, 0.78, 0.85, 0.68, 0.69, 0.71, 0.78, 0.85, 2, 0, DateTime.UtcNow);
            var loo = new PositiveLooStats(20, true, 0.69, 0.71, 0.78, 0.85, 0.66, 0.92);
            var suppressed = new List<SuppressedSampleItem>
            {
                new(101, "C:\\fp1.png", "anon", DateTime.UtcNow, false, true, 0.66, 0.70, SuppressedSampleCacheStatus.ActiveInNegativeCache),
                new(102, "C:\\fp2.png", "anon", DateTime.UtcNow, false, true, 0.64, 0.68, SuppressedSampleCacheStatus.ActiveInNegativeCache)
            };
            return Task.FromResult<EntryCalibrationAnalysis?>(new EntryCalibrationAnalysis(
                entryId, LibraryBuildTarget.Artist, "anon", true, 20, 20, cfg, loo, 0.68,
                "建议上调至 0.68", 0.78, 0.85, 2, 0, 0, 0, suppressed));
        }

        public Task<RecognitionEntryRuntimeProfile?> BuildCandidateRuntimeProfileAsync(long entryId, double globalThreshold, double? candidateCustomThreshold, bool candidateNegativeCacheEnabled, double candidateNegativeMarginDelta, CancellationToken ct = default)
            => Task.FromResult<RecognitionEntryRuntimeProfile?>(null);

        public Task<(RecognitionEntryFeedbackConfig Config, RecognitionEntryRuntimeProfile? Profile, string VersionId)> SaveAndPublishEntryConfigAsync(long entryId, double globalThreshold, double? customThreshold, bool negativeCacheEnabled, double negativeMarginDelta, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile>> RebuildFeedbackSnapshotAsync(LibraryBuildTarget target, IReadOnlyDictionary<string, float[]> centroidsByName, int embeddingDim, double defaultGlobalThreshold, string versionDir, string modelsDir, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile>>(new Dictionary<string, RecognitionEntryRuntimeProfile>());
    }

    private sealed class FakeDryRunService : IRecognitionDryRunService
    {
        public Task<DryRunImpactReport> PreviewEntryImpactAsync(DryRunImpactRequest request, CancellationToken ct = default)
        {
            var revoke = new DryRunAffectedItem(501, "C:\\fp_hit.png", 0.67, 0.79, DryRunDecisionReason.NegativeCacheBlocked, "负缓存拦截");
            return Task.FromResult(new DryRunImpactReport(
                request.EntryId, LibraryBuildTarget.Artist, "anon",
                ScannedImageCount: 1000, CurrentAutoMatchedCount: 80, CandidateAutoMatchedCount: 79,
                TotalToRevokeCount: 1, TotalToAddCount: 0, SuppressedSampleTotalCount: 2,
                SuppressedSampleNaturalBlockedCount: 2, ActiveNegativeVectorCount: 2,
                EffectiveThreshold: request.CandidateCustomThreshold ?? request.GlobalThreshold,
                EffectiveGrayZoneUpperBound: 0.78, EffectiveNegativeMarginDelta: request.CandidateNegativeMarginDelta,
                ElapsedMilliseconds: 12, ToRevokePreview: [revoke], ToAddPreview: []));
        }

        public Task<EntryCalibrationApplyResult> ApplyEntryCalibrationAsync(EntryCalibrationApplyRequest request, CancellationToken ct = default)
            => Task.FromResult(new EntryCalibrationApplyResult(request.EntryId, "anon", 1, 0, 0, 2, 0, "v_test"));
    }

    private sealed class FakeLibraryRepo : IRecognitionLibraryRepository
    {
        public string? LastCreatedEntryName { get; private set; }
        public List<MediaReference> LastAddedLinks { get; private set; } = [];

        public Task<RecognitionEntrySummary> CreateEntryAsync(LibraryBuildTarget target, string name, CancellationToken ct = default)
        {
            LastCreatedEntryName = name;
            return Task.FromResult(new RecognitionEntrySummary(99, target, name, false, 0, null, null, null, 0, 0, 0, 0, 0, 0, "", RecognitionEntrySyncState.Empty, 0));
        }

        public Task<RecognitionLinkAddResult> AddDirectImageLinksAsync(long entryId, IReadOnlyCollection<MediaReference> media, CancellationToken ct = default)
        {
            LastAddedLinks = media.ToList();
            return Task.FromResult(new RecognitionLinkAddResult(entryId, LastCreatedEntryName ?? "", media.Count, media.Count, 0));
        }

        public Task SyncExistingStoreEntriesAsync(LibraryBuildTarget target, IReadOnlyDictionary<string, int> storeCounts, string? modelVersion, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RecognitionEntrySummary>> GetEntrySummariesAsync(LibraryBuildTarget target, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RecognitionEntrySummary>>([]);
        public Task<RecognitionEntryDetail?> GetEntryDetailAsync(long entryId, CancellationToken ct = default) => Task.FromResult<RecognitionEntryDetail?>(null);
        public Task<RecognitionEntrySummary> RenameEntryAsync(long entryId, string newName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteEntryAsync(long entryId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<RecognitionFolderBinding> BindFolderAsync(long entryId, string folderPath, bool includeSubdirs = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpdateFolderIncludeSubdirsAsync(long folderBindingId, bool includeSubdirs, CancellationToken ct = default) => Task.CompletedTask;
        public Task UnbindFolderAsync(long folderBindingId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> ImportRootFoldersAsEntriesAsync(LibraryBuildTarget target, string rootDirectory, bool includeSubdirs = false, CancellationToken ct = default) => Task.FromResult(0);
        public Task RemoveDirectImageLinkAsync(long entryId, long imageMetaId, CancellationToken ct = default) => Task.CompletedTask;
        public Task BindCollectionAsync(long entryId, long virtualFolderId, bool includeSubdirs = true, CancellationToken ct = default) => Task.CompletedTask;
        public Task UnbindCollectionAsync(long entryId, long virtualFolderId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> ConvertCollectionToDirectLinksAsync(long entryId, long virtualFolderId, bool includeSubdirs = true, CancellationToken ct = default) => Task.FromResult(0);
        public Task<IReadOnlyList<RecognitionVirtualFolderOption>> GetAvailableCollectionsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RecognitionVirtualFolderOption>>([]);
        public Task MarkEntriesBuiltAsync(IReadOnlyList<(long EntryId, int SampleCount, string Signature, string ModelVersion)> builtEntries, CancellationToken ct = default) => Task.CompletedTask;
    }
}
