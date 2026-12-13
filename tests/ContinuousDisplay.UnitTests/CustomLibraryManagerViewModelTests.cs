using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class CustomLibraryManagerViewModelTests
{
    private sealed class FakeRecognitionRepo : IRecognitionLibraryRepository
    {
        private readonly Dictionary<long, EntryState> _entries = new();
        private long _nextId = 1;
        public List<RecognitionVirtualFolderOption> Collections { get; } =
        [
            new(13, "佩丽卡", "佩丽卡", 12)
        ];

        public int RemoveDirectLinkCalls { get; private set; }
        public int DeleteEntryCalls { get; private set; }
        public int RenameEntryCalls { get; private set; }

        private sealed class EntryState
        {
            public long Id { get; init; }
            public LibraryBuildTarget Target { get; init; }
            public string Name { get; set; } = string.Empty;
            public bool IsBuilt { get; set; }
            public int BuiltSampleCount { get; set; }
            public int MatchedTagCount { get; set; }
            public List<RecognitionFolderBinding> Folders { get; } = [];
            public List<RecognitionCollectionBinding> Collections { get; } = [];
            public List<RecognitionDirectLinkItem> DirectLinks { get; } = [];
            public List<RecognitionResolvedSample> CustomSamples { get; } = [];
        }

        public void SeedBuiltEntry(
            LibraryBuildTarget target,
            string name,
            int sampleCount,
            int matchedTagCount,
            IEnumerable<RecognitionResolvedSample>? samples = null)
        {
            long id = _nextId++;
            var state = new EntryState
            {
                Id = id,
                Target = target,
                Name = name,
                IsBuilt = true,
                BuiltSampleCount = sampleCount,
                MatchedTagCount = matchedTagCount
            };
            if (samples != null)
                state.CustomSamples.AddRange(samples);
            _entries[id] = state;
        }

        private RecognitionEntrySummary ToSummary(EntryState s)
        {
            int dedup = Math.Max(s.CustomSamples.Count, s.DirectLinks.Count + s.Folders.Count * 2 + s.Collections.Sum(c => c.CurrentImageCount));
            var syncState = !s.IsBuilt
                ? (dedup > 0 ? RecognitionEntrySyncState.Pending : RecognitionEntrySyncState.Empty)
                : RecognitionEntrySyncState.Synced;

            return new RecognitionEntrySummary(
                s.Id,
                s.Target,
                s.Name,
                s.IsBuilt,
                s.BuiltSampleCount,
                s.IsBuilt ? "sig" : null,
                "v0.9",
                DateTime.UtcNow,
                s.Folders.Count,
                s.Folders.Count * 2,
                s.DirectLinks.Count,
                s.Collections.Count,
                s.Collections.Sum(c => c.CurrentImageCount),
                dedup,
                "sig",
                syncState,
                s.MatchedTagCount);
        }

        public Task SyncExistingStoreEntriesAsync(LibraryBuildTarget target, IReadOnlyDictionary<string, int> storeCounts, string? modelVersion, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RecognitionEntrySummary>> GetEntrySummariesAsync(LibraryBuildTarget target, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RecognitionEntrySummary>>(
                _entries.Values.Where(e => e.Target == target).Select(ToSummary).ToList());

        public Task<RecognitionEntryDetail?> GetEntryDetailAsync(long entryId, CancellationToken ct = default)
        {
            if (!_entries.TryGetValue(entryId, out var s))
                return Task.FromResult<RecognitionEntryDetail?>(null);

            var samples = s.CustomSamples.Count > 0
                ? s.CustomSamples.ToList()
                : s.DirectLinks.Select(d => new RecognitionResolvedSample(d.FilePath, d.ImageMetaId, RecognitionSampleSourceKind.DirectLink, "直链")).ToList();

            return Task.FromResult<RecognitionEntryDetail?>(new RecognitionEntryDetail(
                ToSummary(s), s.Folders.ToList(), s.Collections.ToList(), s.DirectLinks.ToList(), samples));
        }

        public Task<RecognitionEntrySummary> CreateEntryAsync(LibraryBuildTarget target, string name, CancellationToken ct = default)
        {
            long id = _nextId++;
            var s = new EntryState { Id = id, Target = target, Name = name.Trim() };
            _entries[id] = s;
            return Task.FromResult(ToSummary(s));
        }

        public Task<RecognitionEntrySummary> RenameEntryAsync(long entryId, string newName, CancellationToken ct = default)
        {
            RenameEntryCalls++;
            var s = _entries[entryId];
            s.Name = newName.Trim();
            return Task.FromResult(ToSummary(s));
        }

        public Task DeleteEntryAsync(long entryId, CancellationToken ct = default)
        {
            DeleteEntryCalls++;
            _entries.Remove(entryId);
            return Task.CompletedTask;
        }

        public Task<RecognitionFolderBinding> BindFolderAsync(long entryId, string folderPath, bool includeSubdirs = false, CancellationToken ct = default)
        {
            var binding = new RecognitionFolderBinding(_nextId++, entryId, folderPath, includeSubdirs);
            _entries[entryId].Folders.Add(binding);
            return Task.FromResult(binding);
        }

        public Task UpdateFolderIncludeSubdirsAsync(long folderBindingId, bool includeSubdirs, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task UnbindFolderAsync(long folderBindingId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<int> ImportRootFoldersAsEntriesAsync(LibraryBuildTarget target, string rootDirectory, bool includeSubdirs = false, CancellationToken ct = default)
            => Task.FromResult(0);

        public Task<RecognitionLinkAddResult> AddDirectImageLinksAsync(long entryId, IReadOnlyCollection<MediaReference> media, CancellationToken ct = default)
        {
            var s = _entries[entryId];
            int added = 0;
            foreach (var m in media)
            {
                long mid = m.ImageMetaId ?? _nextId++;
                if (!s.DirectLinks.Any(x => x.ImageMetaId == mid))
                {
                    s.DirectLinks.Add(new RecognitionDirectLinkItem(entryId, mid, m.FilePath));
                    added++;
                }
            }
            return Task.FromResult(new RecognitionLinkAddResult(entryId, s.Name, media.Count, added, media.Count - added));
        }

        public Task RemoveDirectImageLinkAsync(long entryId, long imageMetaId, CancellationToken ct = default)
        {
            RemoveDirectLinkCalls++;
            _entries[entryId].DirectLinks.RemoveAll(d => d.ImageMetaId == imageMetaId);
            return Task.CompletedTask;
        }

        public Task BindCollectionAsync(long entryId, long virtualFolderId, bool includeSubdirs = true, CancellationToken ct = default)
        {
            var opt = Collections.Single(c => c.VirtualFolderId == virtualFolderId);
            _entries[entryId].Collections.Add(new RecognitionCollectionBinding(entryId, opt.VirtualFolderId, opt.Name, opt.FullPath, includeSubdirs, opt.RecursiveImageCount));
            return Task.CompletedTask;
        }

        public Task UnbindCollectionAsync(long entryId, long virtualFolderId, CancellationToken ct = default)
        {
            _entries[entryId].Collections.RemoveAll(c => c.VirtualFolderId == virtualFolderId);
            return Task.CompletedTask;
        }

        public Task<int> ConvertCollectionToDirectLinksAsync(long entryId, long virtualFolderId, bool includeSubdirs = true, CancellationToken ct = default)
            => Task.FromResult(0);

        public Task<IReadOnlyList<RecognitionVirtualFolderOption>> GetAvailableCollectionsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RecognitionVirtualFolderOption>>(Collections);

        public Task MarkEntriesBuiltAsync(IReadOnlyList<(long EntryId, int SampleCount, string Signature, string ModelVersion)> updates, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class FakeBuilderService : ILibraryBuilderService
    {
        public int BuildEntriesCallCount { get; private set; }
        public Func<HybridLibraryBuildRequest, IProgress<LibraryBuildProgress>?, CancellationToken, Task<LibraryBuildResult>>? OnBuildEntriesAsync { get; set; }
        public List<(LibraryBuildTarget Target, string EntryName)> RemovedFromStore { get; } = [];
        public List<(LibraryBuildTarget Target, string OldName, string NewName)> RenamedInStore { get; } = [];

        public Task<LibraryBuildResult> BuildLibraryAsync(LibraryBuildRequest request, IProgress<LibraryBuildProgress>? progress = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new LibraryBuildResult(0, 0, 0, 0, true, false));

        public Task<LibraryBuildResult> BuildEntriesAsync(HybridLibraryBuildRequest request, IProgress<LibraryBuildProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            BuildEntriesCallCount++;
            if (OnBuildEntriesAsync != null)
                return OnBuildEntriesAsync(request, progress, cancellationToken);

            return Task.FromResult(new LibraryBuildResult(1, 0, 1, 1, true, false));
        }

        public Task RemoveEntryFromStoreAsync(LibraryBuildTarget target, string entryName, CancellationToken cancellationToken = default)
        {
            RemovedFromStore.Add((target, entryName));
            return Task.CompletedTask;
        }

        public Task RenameEntryInStoreAsync(LibraryBuildTarget target, string oldName, string newName, CancellationToken cancellationToken = default)
        {
            RenamedInStore.Add((target, oldName, newName));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeEmbeddingRepo : IImageEmbeddingRepository
    {
        public List<(string TagName, string[] Sources)> DeletedTags { get; } = [];

        public Task UpsertBatchAsync(IReadOnlyList<ImageEmbeddingWrite> embeddings, string modelKey, string modelVersion) => Task.CompletedTask;
        public Task UpsertAsync(long imageMetaId, string? fileHash, float[] embedding, string modelKey, string modelVersion, long sourceRevision = 0) => Task.CompletedTask;
        public Task<List<ImageEmbeddingRecord>> GetByFolderPrefixAsync(string folderPath, string modelKey, string modelVersion) => Task.FromResult(new List<ImageEmbeddingRecord>());
        public Task UpsertSearchBatchAsync(IReadOnlyList<SearchEmbeddingWrite> embeddings, string modelKey, string modelVersion) => Task.CompletedTask;
        public Task<List<ImageEmbeddingRecord>> GetValidSearchEmbeddingsByPathsAsync(string modelKey, string modelVersion, IReadOnlyCollection<string> filePaths, CancellationToken ct = default) => Task.FromResult(new List<ImageEmbeddingRecord>());
        public Task<List<SearchIndexCandidate>> GetSearchIndexCandidatesAsync(VectorIndexScope scope) => Task.FromResult(new List<SearchIndexCandidate>());
        public Task<int> GetValidSearchEmbeddingCountAsync(string modelKey, string modelVersion) => Task.FromResult(0);
        public Task<HashSet<long>> GetValidSearchEmbeddingIdsAsync(string modelKey, string modelVersion) => Task.FromResult(new HashSet<long>());
        public Task DeleteModelAsync(string modelKey, string modelVersion) => Task.CompletedTask;
        public Task DeleteModelForImagesAsync(string modelKey, string modelVersion, IReadOnlyCollection<long> imageMetaIds) => Task.CompletedTask;
        public Task<int> AddCharacterEmbeddingTagsAsync(IReadOnlyList<(long ImageMetaId, string TagName, long SourceRevision)> matches, string source) => Task.FromResult(0);
        public Task<List<KaloscopeCandidateRecord>> GetKaloscopeCandidatesAsync(string? folderPath, bool recursive, string modelVersion, CancellationToken ct = default) => Task.FromResult(new List<KaloscopeCandidateRecord>());
        public Task<HashSet<long>> GetValidKaloscopeImageIdsAsync(IReadOnlyCollection<long> imageMetaIds, string modelVersion, CancellationToken ct = default) => Task.FromResult(new HashSet<long>());
        public Task UpsertArtistPredictionBatchAsync(IReadOnlyList<ArtistPredictionWrite> predictions, string modelVersion, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> ReplaceKaloscopeArtistTagsAsync(IReadOnlyList<KaloscopeTagReplacement> replacements, CancellationToken ct = default) => Task.FromResult(0);
        public Task<Dictionary<long, List<(string TagName, string TagSource)>>> GetExistingKaloscopeArtistTagsAsync(CancellationToken ct = default) => Task.FromResult(new Dictionary<long, List<(string TagName, string TagSource)>>());
        public Task<Dictionary<string, float[]>> GetReusableEmbeddingsByPathsAsync(string modelKey, string modelVersion, IReadOnlyCollection<string> filePaths, CancellationToken ct = default) => Task.FromResult(new Dictionary<string, float[]>());
        public Task<List<ImageEmbeddingRecord>> GetAllByModelAsync(string modelKey, string modelVersion, CancellationToken ct = default) => Task.FromResult(new List<ImageEmbeddingRecord>());
        public Task<Dictionary<string, int>> GetTagHitCountsBySourceAsync(IReadOnlyCollection<string> sources, CancellationToken ct = default) => Task.FromResult(new Dictionary<string, int>());
        public Task<int> DeleteTagsByNameAndSourcesAsync(string tagName, IReadOnlyCollection<string> sources, CancellationToken ct = default)
        {
            DeletedTags.Add((tagName, sources.ToArray()));
            return Task.FromResult(5);
        }
    }

    [Fact]
    public async Task CurationActions_NeverTriggerBuildEntriesAsync()
    {
        var repo = new FakeRecognitionRepo();
        var builder = new FakeBuilderService();
        using var vm = new CustomLibraryManagerViewModel(
            recognitionLibraryRepo: repo,
            libraryBuilderService: builder,
            initialTab: LibraryBuildTarget.Artist);

        await vm.InitializeAsync();

        vm.NewEntryName = "TestArtist";
        await vm.ConfirmCreateEntryCommand.ExecuteAsync(null);
        await vm.BindFolderPathToSelectedAsync(@"C:\fake\artist", includeSubdirs: false);
        var firstCol = repo.Collections.First();
        PickCollectionRequest? capturedPick = null;
        vm.OnPickCollectionAsync = async req =>
        {
            capturedPick = req;
            await vm.BindCollectionByIdAsync(firstCol.VirtualFolderId, firstCol.FullPath);
        };
        await vm.BindCollectionCommand.ExecuteAsync(null);
        Assert.NotNull(capturedPick);
        Assert.Equal("TestArtist", capturedPick!.EntryName);
        Assert.Empty(capturedPick.AlreadyBoundIds);
        Assert.Contains(vm.BoundCollections, c => c.VirtualFolderId == firstCol.VirtualFolderId);

        await repo.AddDirectImageLinksAsync(vm.SelectedEntry!.Id, [new MediaReference(999, @"C:\fake\img1.jpg")]);
        await vm.InitializeAsync();
        var directSample = vm.SamplePreviewItems.First(i => i.IsDirectLink);
        await vm.UnlinkDirectSampleCommand.ExecuteAsync(directSample);

        Assert.Equal(0, builder.BuildEntriesCallCount);
        Assert.Equal(1, repo.RemoveDirectLinkCalls);
    }

    [Fact]
    public async Task TabSwitch_IsBlockedWhileBuilding()
    {
        var repo = new FakeRecognitionRepo();
        var builder = new FakeBuilderService();
        var holdBuildTcs = new TaskCompletionSource<LibraryBuildResult>();
        builder.OnBuildEntriesAsync = (_, _, _) => holdBuildTcs.Task;

        using var vm = new CustomLibraryManagerViewModel(
            recognitionLibraryRepo: repo,
            libraryBuilderService: builder,
            initialTab: LibraryBuildTarget.Artist);

        var created = await repo.CreateEntryAsync(LibraryBuildTarget.Artist, "ArtistA");
        await repo.BindFolderAsync(created.Id, @"C:\fake\dir");
        await vm.InitializeAsync();

        var buildTask = vm.BuildPendingCommand.ExecuteAsync(null);
        Assert.True(vm.IsBuilding);
        Assert.False(vm.CanSwitchTab);

        vm.SwitchTabCommand.Execute(LibraryBuildTarget.Character);
        Assert.Equal(LibraryBuildTarget.Artist, vm.ActiveTab);

        holdBuildTcs.SetResult(new LibraryBuildResult(1, 0, 1, 1, true, false));
        await buildTask;

        Assert.False(vm.IsBuilding);
        Assert.True(vm.CanSwitchTab);
        vm.SwitchTabCommand.Execute(LibraryBuildTarget.Character);
        Assert.Equal(LibraryBuildTarget.Character, vm.ActiveTab);
    }

    [Fact]
    public async Task SamplePreview_PaginatesAt60AndFiltersBySource()
    {
        var samples = new List<RecognitionResolvedSample>();
        for (int i = 0; i < 100; i++)
            samples.Add(new RecognitionResolvedSample($@"C:\folder\f_{i}.jpg", null, RecognitionSampleSourceKind.Folder, "文件夹"));
        for (int i = 0; i < 20; i++)
            samples.Add(new RecognitionResolvedSample($@"C:\links\l_{i}.jpg", 1000 + i, RecognitionSampleSourceKind.DirectLink, "直链"));
        for (int i = 0; i < 15; i++)
            samples.Add(new RecognitionResolvedSample($@"C:\cols\c_{i}.jpg", 2000 + i, RecognitionSampleSourceKind.Collection, "合集:佩丽卡"));

        var repo = new FakeRecognitionRepo();
        repo.SeedBuiltEntry(LibraryBuildTarget.Character, "佩丽卡", 135, 91, samples);

        using var vm = new CustomLibraryManagerViewModel(
            recognitionLibraryRepo: repo,
            initialTab: LibraryBuildTarget.Character);

        await vm.InitializeAsync();

        Assert.Equal(60, vm.SamplePreviewItems.Count);
        Assert.True(vm.HasMoreSamples);
        // Full-library preview navigation (Option 2A) returns all 135 filtered samples even before LoadMore
        Assert.Equal(135, vm.GetFilteredSamplePaths().Count);

        vm.LoadMoreSamplesCommand.Execute(null);
        Assert.Equal(120, vm.SamplePreviewItems.Count);
        Assert.True(vm.HasMoreSamples);

        vm.LoadMoreSamplesCommand.Execute(null);
        Assert.Equal(135, vm.SamplePreviewItems.Count);
        Assert.False(vm.HasMoreSamples);

        vm.SampleFilterIndex = 2; // DirectLink
        Assert.Equal(20, vm.SamplePreviewItems.Count);
        Assert.Equal(20, vm.GetFilteredSamplePaths().Count);
        Assert.All(vm.SamplePreviewItems, s => Assert.True(s.IsDirectLink));

        vm.SampleFilterIndex = 3; // Collection
        Assert.Equal(15, vm.SamplePreviewItems.Count);
        Assert.Equal(15, vm.GetFilteredSamplePaths().Count);
        Assert.All(vm.SamplePreviewItems, s => Assert.True(s.IsCollectionSource));
    }

    [Fact]
    public async Task DeleteEntry_HonorsClearAutoTagsCheckbox_AndRenamePromptsTagRename()
    {
        var repo = new FakeRecognitionRepo();
        repo.SeedBuiltEntry(LibraryBuildTarget.Character, "CharA", 10, 12);
        repo.SeedBuiltEntry(LibraryBuildTarget.Character, "CharB", 20, 25);

        var builder = new FakeBuilderService();
        var embRepo = new FakeEmbeddingRepo();
        var tagRenames = new List<(string OldName, string NewName)>();
        int mutatedCount = 0;

        using var vm = new CustomLibraryManagerViewModel(
            recognitionLibraryRepo: repo,
            libraryBuilderService: builder,
            embeddingRepo: embRepo,
            onRenameLibraryTagAsync: (oldN, newN) =>
            {
                tagRenames.Add((oldN, newN));
                return Task.FromResult(RenameResult.Success);
            },
            onTagsMutatedAsync: () =>
            {
                mutatedCount++;
                return Task.CompletedTask;
            },
            initialTab: LibraryBuildTarget.Character);

        await vm.InitializeAsync();

        // 1. Delete CharA with ClearAutoTags = false
        vm.SelectedEntry = vm.FilteredEntries.Single(e => e.Name == "CharA");
        vm.OnConfirmDeleteEntryAsync = _ => Task.FromResult<DeleteEntryConfirmDecision?>(new DeleteEntryConfirmDecision(true, ClearAutoTags: false));
        await vm.DeleteSelectedEntryCommand.ExecuteAsync(null);

        Assert.Empty(embRepo.DeletedTags);
        Assert.Single(builder.RemovedFromStore);
        Assert.Equal("CharA", builder.RemovedFromStore[0].EntryName);

        // 2. Rename CharB and confirm tag rename
        vm.SelectedEntry = vm.FilteredEntries.Single(e => e.Name == "CharB");
        vm.BeginRenameSelectedCommand.Execute(null);
        vm.RenameDraftText = "CharB_New";
        vm.OnConfirmRenameTagsAsync = (_, _) => Task.FromResult(true);
        await vm.ConfirmRenameSelectedCommand.ExecuteAsync(null);

        Assert.Single(tagRenames);
        Assert.Equal(("CharB", "CharB_New"), tagRenames[0]);
        Assert.Single(builder.RenamedInStore);
        Assert.Equal((LibraryBuildTarget.Character, "CharB", "CharB_New"), builder.RenamedInStore[0]);

        // 3. Delete CharB_New with ClearAutoTags = true
        vm.SelectedEntry = vm.FilteredEntries.Single(e => e.Name == "CharB_New");
        vm.OnConfirmDeleteEntryAsync = _ => Task.FromResult<DeleteEntryConfirmDecision?>(new DeleteEntryConfirmDecision(true, ClearAutoTags: true));
        await vm.DeleteSelectedEntryCommand.ExecuteAsync(null);

        Assert.Single(embRepo.DeletedTags);
        Assert.Equal("CharB_New", embRepo.DeletedTags[0].TagName);
        Assert.Contains("CharacterEmbedding", embRepo.DeletedTags[0].Sources);
        Assert.Equal(1, mutatedCount);
    }
}
