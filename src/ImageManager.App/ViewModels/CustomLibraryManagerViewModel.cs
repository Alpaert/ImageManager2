using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Converters;
using ImageManager.App.Recognition;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public sealed partial class CustomLibraryManagerViewModel : ViewModelBase, IDisposable
{
    private const int PreviewPageSize = 60;

    private readonly IRecognitionLibraryRepository? _recognitionRepo;
    private readonly ILibraryBuilderService? _libraryBuilderService;
    private readonly IArtistEmbeddingStore? _artistStore;
    private readonly ICharacterEmbeddingStore? _characterStore;
    private readonly IImageEmbeddingRepository? _embeddingRepo;
    private readonly IKaloscopeArtistService? _kaloscopeArtistService;
    private readonly IThumbnailCacheService? _thumbCache;
    private readonly AppSettings _appSettings;
    private readonly Func<Task>? _saveSettingsAsync;
    private readonly Func<LibraryBuildTarget, CancellationToken, Task>? _runGlobalRematchAsync;
    private readonly Func<string, string, Task<RenameResult>>? _onRenameLibraryTagAsync;
    private readonly Func<string, Task>? _onJumpToTagSearchAsync;
    private readonly Func<Task>? _onTagsMutatedAsync;
    private readonly IArtistTagSuppressionRepository? _artistTagSuppressionRepo;
    private readonly ICharacterTagSuppressionRepository? _characterTagSuppressionRepo;
    private readonly IRecognitionFeedbackRepository? _feedbackRepo;
    private readonly IVirtualFolderRepository? _virtualFolderRepo;

    private List<RecognitionEntrySummary> _artistSummaries = [];
    private List<RecognitionEntrySummary> _characterSummaries = [];
    private Dictionary<long, RecognitionEntryFeedbackSummary> _artistFeedbackSummaries = [];
    private Dictionary<long, RecognitionEntryFeedbackSummary> _characterFeedbackSummaries = [];
    private RecognitionEntryDetail? _currentDetail;
    private CancellationTokenSource? _workCts;
    private CancellationTokenSource? _thumbCts;
    private Task? _activeWorkTask;
    private int _previewDisplayLimit = PreviewPageSize;
    private bool _suppressParamSave;
    private bool _disposed;

    private int _artistSelfHitSum;
    private int _artistBuiltInHitSum;
    private int _characterHitSum;

    [ObservableProperty, NotifyPropertyChangedFor(
        nameof(IsArtistTab),
        nameof(IsCharacterTab),
        nameof(MenuOriginText),
        nameof(ModelReadyText),
        nameof(ActiveListHeading),
        nameof(HasLegacyArtistMismatchWarning),
        nameof(LegacyArtistMismatchWarning),
        nameof(SummaryBuiltRatioText),
        nameof(SummaryHitText),
        nameof(SummaryRulePrimaryText),
        nameof(SummaryRuleSecondaryText),
        nameof(PendingBuildCount),
        nameof(PendingBuildSummaryText),
        nameof(BuildButtonText),
        nameof(CanStartBuild),
        nameof(CanBuildSingle),
        nameof(RematchButtonText))]
    private LibraryBuildTarget _activeTab;

    [ObservableProperty] private bool _isParamsExpanded;
    [ObservableProperty] private bool _isCreatingEntry;
    [ObservableProperty] private string _newEntryName = string.Empty;
    [ObservableProperty] private string _leftSearchText = string.Empty;
    [ObservableProperty] private int _leftFilterIndex; // 0=全部, 1=待建库/有变动, 2=已同步
    [ObservableProperty, NotifyPropertyChangedFor(
        nameof(HasSelectedEntry),
        nameof(CanBuildSingle),
        nameof(SelectedStatusText),
        nameof(SelectedStatusDetailText),
        nameof(SelectedIsPending),
        nameof(SelectedIsChanged),
        nameof(SelectedIsSynced),
        nameof(SelectedIsEmpty),
        nameof(SelectedHeaderMetaText),
        nameof(SelectedIsBuilt),
        nameof(CalibrationSubTabText))]
    private EntryListItemViewModel? _selectedEntry;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSamplePreviewTab), nameof(IsCalibrationTab))]
    private int _rightSubTabIndex; // 0=正样本预览, 1=阈值校准与负样本

    public EntryCalibrationAndNegativesViewModel CalibrationVm { get; }
    public bool IsSamplePreviewTab => RightSubTabIndex == 0;
    public bool IsCalibrationTab => RightSubTabIndex == 1;
    public string CalibrationSubTabText => SelectedEntry is { SuppressedCount: > 0 } e
        ? $"校准与负样本 (抑制 {e.SuppressedCount})"
        : "校准与负样本";

    [ObservableProperty] private bool _isRenamingSelected;
    [ObservableProperty] private string _renameDraftText = string.Empty;
    [ObservableProperty] private int _sampleFilterIndex; // 0=全部, 1=文件夹, 2=直链, 3=合集
    [ObservableProperty] private string _previewCountText = "混合样本预览（共 0 张）";
    [ObservableProperty] private bool _hasMoreSamples;
    [ObservableProperty] private string _loadMoreSamplesText = "加载更多";

    [ObservableProperty, NotifyPropertyChangedFor(
        nameof(IsBusy),
        nameof(CanSwitchTab),
        nameof(CanStartBuild),
        nameof(CanBuildSingle),
        nameof(CanCancelWork))]
    private bool _isBuilding;

    [ObservableProperty, NotifyPropertyChangedFor(
        nameof(IsBusy),
        nameof(CanSwitchTab),
        nameof(CanStartBuild),
        nameof(CanBuildSingle),
        nameof(CanCancelWork))]
    private bool _isRematching;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCancelWork))]
    private bool _isCancelling;

    [ObservableProperty] private int _progressValue;
    [ObservableProperty] private int _progressTotal;
    [ObservableProperty] private string _statusText = "就绪（整理样本只保存引用，点击「开始建库」执行计算）";
    [ObservableProperty] private bool _showPostBuildBanner;
    [ObservableProperty] private string _postBuildBannerText = string.Empty;

    // Parameter drawer properties synced directly to AppSettings
    [ObservableProperty] private double _artistSimilarityThreshold;
    [ObservableProperty] private double _artistMarginThreshold;
    [ObservableProperty] private bool _artistEnableBuiltInFallback;
    [ObservableProperty] private double _artistBuiltInProbThreshold;
    [ObservableProperty] private bool _characterRecognitionEnabled;
    [ObservableProperty] private double _characterMatchThreshold;
    [ObservableProperty] private int _characterMaxMatchesPerImage;

    // Collections
    public ObservableCollection<EntryListItemViewModel> FilteredEntries { get; } = new();
    public ObservableCollection<RecognitionFolderBinding> BoundFolders { get; } = new();
    public ObservableCollection<RecognitionCollectionBinding> BoundCollections { get; } = new();
    public ObservableCollection<SamplePreviewItemViewModel> SamplePreviewItems { get; } = new();
    public IVirtualFolderRepository? VirtualFolderRepository => _virtualFolderRepo;
    public AppSettings AppSettings => _appSettings;
    public Task SavePreviewSettingsAsync() => _saveSettingsAsync?.Invoke() ?? Task.CompletedTask;
    public IReadOnlyList<string> GetFilteredSamplePaths() => GetFilteredSamples().Select(s => s.FilePath).ToList();

    // Window/Dialog delegates
    public Func<bool, Task<string?>>? OnPickFolderAsync { get; set; }
    public Func<Task<(string FolderPath, bool IncludeSubdirs)?>>? OnPickSingleFolderWithSubdirsAsync { get; set; }
    public Func<PickCollectionRequest, Task>? OnPickCollectionAsync { get; set; }
    public Func<DeleteEntryConfirmRequest, Task<DeleteEntryConfirmDecision?>>? OnConfirmDeleteEntryAsync { get; set; }
    public Func<string, string, Task<bool>>? OnConfirmRenameTagsAsync { get; set; }
    public Func<string, Task>? OnShowErrorAsync { get; set; }

    public Task WaitForActiveWorkAsync() => _activeWorkTask ?? Task.CompletedTask;

    public bool IsArtistTab => ActiveTab == LibraryBuildTarget.Artist;
    public bool IsCharacterTab => ActiveTab == LibraryBuildTarget.Character;
    public bool IsBusy => IsBuilding || IsRematching;
    public bool CanSwitchTab => !IsBusy;
    public bool CanCancelWork => IsBusy && !IsCancelling;

    public string MenuOriginText => IsArtistTab ? "AI → 画师嵌入库构建" : "AI → 角色嵌入库构建";

    public string ModelReadyText => IsArtistTab
        ? (_kaloscopeArtistService?.IsAvailable == false ? "Kaloscope 3.0 模型未找到" : "Kaloscope 3.0 FP16 · 256 维")
        : "PixAI v0.9 · 1024 维";

    public string ActiveListHeading => IsArtistTab ? "画师列表" : "角色列表";

    public string ArtistTabBadgeText
    {
        get
        {
            int built = _artistSummaries.Count(s => s.IsBuilt);
            int pending = _artistSummaries.Count(s => s.SyncState is RecognitionEntrySyncState.Pending or RecognitionEntrySyncState.Changed);
            return pending > 0 ? $"已建 {built} · 待建 {pending}" : $"已建 {built}";
        }
    }

    public string CharacterTabBadgeText
    {
        get
        {
            int built = _characterSummaries.Count(s => s.IsBuilt);
            int pending = _characterSummaries.Count(s => s.SyncState is RecognitionEntrySyncState.Pending or RecognitionEntrySyncState.Changed);
            return pending > 0 ? $"已建 {built} · 待建 {pending}" : $"已建 {built}";
        }
    }

    public bool HasLegacyArtistMismatchWarning => IsArtistTab && _artistStore?.IsLegacyDimensionMismatch == true;

    public string LegacyArtistMismatchWarning => HasLegacyArtistMismatchWarning
        ? $"检测到旧版 {_artistStore!.LoadedEmbeddingDim} 维 (PixAI) 画师库，已停用以防误判；整理样本后点击「开始建库」即可自动升级为 Kaloscope 3.0 (256 维)。"
        : string.Empty;

    public string SummaryBuiltRatioText
    {
        get
        {
            var list = ActiveSummaries;
            int built = list.Count(s => s.IsBuilt);
            return IsArtistTab ? $"{built} / {list.Count} 位" : $"{built} / {list.Count} 个";
        }
    }

    public string SummaryHitText => IsArtistTab
        ? $"自训练 {_artistSelfHitSum} · 内置兜底 {_artistBuiltInHitSum}"
        : $"{_characterHitSum} 条角色标签";

    public string SummaryRulePrimaryText => IsArtistTab
        ? $"相似度 ≥ {ArtistSimilarityThreshold:0.00} · Margin ≥ {ArtistMarginThreshold:0.00}"
        : (CharacterRecognitionEnabled
            ? $"相似度 ≥ {CharacterMatchThreshold:0.00} · 最多 {CharacterMaxMatchesPerImage} 个/图"
            : "自定义角色识别已停用");

    public string SummaryRuleSecondaryText => IsArtistTab
        ? (ArtistEnableBuiltInFallback
            ? $"内置 44k 兜底 ≥ {ArtistBuiltInProbThreshold:0.00}"
            : "已关闭内置 44k 兜底")
        : "双模型打标或文件夹匹配时生效";

    public bool HasSelectedEntry => SelectedEntry != null;
    public bool SelectedIsBuilt => SelectedEntry?.IsBuilt == true;
    public bool SelectedIsPending => SelectedEntry?.SyncState == RecognitionEntrySyncState.Pending;
    public bool SelectedIsChanged => SelectedEntry?.SyncState == RecognitionEntrySyncState.Changed;
    public bool SelectedIsSynced => SelectedEntry?.SyncState == RecognitionEntrySyncState.Synced;
    public bool SelectedIsEmpty => SelectedEntry?.SyncState == RecognitionEntrySyncState.Empty;

    public string SelectedStatusText => SelectedEntry?.StatusLabel ?? string.Empty;

    public string SelectedStatusDetailText => SelectedEntry?.SyncState switch
    {
        RecognitionEntrySyncState.Pending => "待建库，点击底部「开始建库」生效",
        RecognitionEntrySyncState.Changed => "样本或名称已变动，需重新建库生效",
        RecognitionEntrySyncState.Synced => "已建库且为最新状态",
        RecognitionEntrySyncState.Empty => "暂无样本，请绑定文件夹、合集或看图右键直链",
        _ => string.Empty
    };

    public string SelectedHeaderMetaText => SelectedEntry == null
        ? string.Empty
        : SelectedEntry.IsBuilt && SelectedEntry.DedupSampleCount == 0 && SelectedEntry.BuiltSampleCount > 0 && SelectedEntry.HasNoSources
            ? $"沿用已有特征库（原 {SelectedEntry.BuiltSampleCount} 张样本，可随时追加文件夹/直链/合集）· 全库命中 {SelectedEntry.MatchedTagCount} 张"
            : SelectedEntry.IsBuilt
                ? $"去重共 {SelectedEntry.DedupSampleCount} 张样本（文件夹 {SelectedEntry.FolderImageCount} · 直链 {SelectedEntry.DirectLinkCount} · 合集 {SelectedEntry.CollectionImageCount}）· 全库命中 {SelectedEntry.MatchedTagCount} 张"
                : $"去重共 {SelectedEntry.DedupSampleCount} 张样本（文件夹 {SelectedEntry.FolderImageCount} · 直链 {SelectedEntry.DirectLinkCount} · 合集 {SelectedEntry.CollectionImageCount}）· 尚未建库";

    public bool HasBoundFolders => BoundFolders.Count > 0;
    public bool HasBoundCollections => BoundCollections.Count > 0;

    public int PendingBuildCount => ActiveSummaries.Count(s =>
        s.DedupSampleCount > 0 &&
        s.SyncState is RecognitionEntrySyncState.Pending or RecognitionEntrySyncState.Changed);

    public string PendingBuildSummaryText
    {
        get
        {
            var pending = ActiveSummaries.Where(s =>
                s.DedupSampleCount > 0 &&
                s.SyncState is RecognitionEntrySyncState.Pending or RecognitionEntrySyncState.Changed).ToList();
            if (pending.Count == 0)
                return "当前全部有效条目均已同步（可新建条目、导入目录或去主界面右键挑图链接）";

            int sampleSum = pending.Sum(p => p.DedupSampleCount);
            return $"待建库 / 有变动：{pending.Count} 项 · 共 {sampleSum} 张去重样本（优先复用已缓存向量）";
        }
    }

    public string BuildButtonText => $"开始建库 ({PendingBuildCount} 项待处理)";
    public bool CanStartBuild => !IsBusy && PendingBuildCount > 0;
    public bool CanBuildSingle => !IsBusy && SelectedEntry is { DedupSampleCount: > 0 };
    public string SingleBuildButtonText => SelectedEntry?.IsBuilt == true ? "重算此项" : "仅建库此项";

    public string RematchButtonText => IsArtistTab
        ? "基于已缓存向量立即重匹配画师 (0 GPU)"
        : "基于已缓存向量立即重匹配角色 (0 GPU)";

    private List<RecognitionEntrySummary> ActiveSummaries => IsArtistTab ? _artistSummaries : _characterSummaries;

    public CustomLibraryManagerViewModel(
        IRecognitionLibraryRepository? recognitionLibraryRepo = null,
        ILibraryBuilderService? libraryBuilderService = null,
        IArtistEmbeddingStore? artistStore = null,
        ICharacterEmbeddingStore? characterStore = null,
        IImageEmbeddingRepository? embeddingRepo = null,
        IKaloscopeArtistService? kaloscopeArtistService = null,
        IThumbnailCacheService? thumbCache = null,
        AppSettings? appSettings = null,
        Func<Task>? saveSettingsAsync = null,
        Func<LibraryBuildTarget, CancellationToken, Task>? runGlobalRematchAsync = null,
        Func<string, string, Task<RenameResult>>? onRenameLibraryTagAsync = null,
        Func<string, Task>? onJumpToTagSearchAsync = null,
        Func<Task>? onTagsMutatedAsync = null,
        IArtistTagSuppressionRepository? artistTagSuppressionRepo = null,
        LibraryBuildTarget initialTab = LibraryBuildTarget.Artist,
        ICharacterTagSuppressionRepository? characterTagSuppressionRepo = null,
        IRecognitionFeedbackRepository? feedbackRepo = null,
        IRecognitionCalibrationService? calibrationService = null,
        IRecognitionDryRunService? dryRunService = null,
        IVirtualFolderRepository? virtualFolderRepo = null)
    {
        _recognitionRepo = recognitionLibraryRepo;
        _libraryBuilderService = libraryBuilderService;
        _artistStore = artistStore;
        _characterStore = characterStore;
        _embeddingRepo = embeddingRepo;
        _kaloscopeArtistService = kaloscopeArtistService;
        _thumbCache = thumbCache;
        _appSettings = appSettings ?? new AppSettings();
        _saveSettingsAsync = saveSettingsAsync;
        _runGlobalRematchAsync = runGlobalRematchAsync;
        _onRenameLibraryTagAsync = onRenameLibraryTagAsync;
        _onJumpToTagSearchAsync = onJumpToTagSearchAsync;
        _onTagsMutatedAsync = onTagsMutatedAsync;
        _artistTagSuppressionRepo = artistTagSuppressionRepo;
        _characterTagSuppressionRepo = characterTagSuppressionRepo;
        _feedbackRepo = feedbackRepo;
        _virtualFolderRepo = virtualFolderRepo;
        _activeTab = initialTab;

        _suppressParamSave = true;
        _artistSimilarityThreshold = _appSettings.KaloscopeArtistSimilarityThreshold;
        _artistMarginThreshold = _appSettings.KaloscopeArtistMarginThreshold;
        _artistEnableBuiltInFallback = _appSettings.KaloscopeEnableBuiltInFallback;
        _artistBuiltInProbThreshold = _appSettings.KaloscopeBuiltInProbThreshold;
        _characterRecognitionEnabled = _appSettings.EnableCharacterRecognition;
        _characterMatchThreshold = _appSettings.CharacterMatchThreshold;
        _characterMaxMatchesPerImage = _appSettings.CharacterMaxMatchesPerImage;
        _suppressParamSave = false;

        CalibrationVm = new EntryCalibrationAndNegativesViewModel(
            feedbackRepo: feedbackRepo,
            calibrationService: calibrationService,
            dryRunService: dryRunService,
            libraryRepo: recognitionLibraryRepo,
            thumbCache: thumbCache,
            getGlobalThreshold: target => target == LibraryBuildTarget.Artist
                ? ArtistSimilarityThreshold
                : CharacterMatchThreshold,
            getArtistMarginThreshold: () => ArtistMarginThreshold,
            getArtistEnableBuiltInFallback: () => ArtistEnableBuiltInFallback,
            getArtistBuiltInProbThreshold: () => ArtistBuiltInProbThreshold,
            getCharacterMaxMatches: () => CharacterMaxMatchesPerImage,
            onReloadLibraryAsync: id => ReloadAllDataAsync(id),
            onTagsMutatedAsync: onTagsMutatedAsync,
            setParentStatus: msg => StatusText = msg,
            reportErrorAsync: ReportErrorAsync);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_recognitionRepo == null)
        {
            StatusText = "识别库仓库未初始化";
            return;
        }

        await SyncStoresIntoDatabaseAsync(ct);
        await ReloadAllDataAsync(preferredEntryId: null, ct);
    }

    private async Task SyncStoresIntoDatabaseAsync(CancellationToken ct)
    {
        await SyncStoreEntriesAsync(_recognitionRepo, LibraryBuildTarget.Artist, _artistStore, _characterStore, ct);
        await SyncStoreEntriesAsync(_recognitionRepo, LibraryBuildTarget.Character, _artistStore, _characterStore, ct);
    }

    internal static async Task SyncStoreEntriesAsync(
        IRecognitionLibraryRepository? repo,
        LibraryBuildTarget target,
        IArtistEmbeddingStore? artistStore,
        ICharacterEmbeddingStore? characterStore,
        CancellationToken ct = default)
    {
        if (repo == null)
            return;

        if (target == LibraryBuildTarget.Artist &&
            artistStore is { Count: > 0, IsLegacyDimensionMismatch: false })
        {
            var counts = artistStore.CurrentSnapshot.ImageCounts
                .Where(kv => artistStore.CurrentSnapshot.Artists.ContainsKey(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var name in artistStore.CurrentSnapshot.Artists.Keys)
                counts.TryAdd(name, -1);
            await repo.SyncExistingStoreEntriesAsync(
                LibraryBuildTarget.Artist,
                counts,
                KaloscopeArtistConstants.ModelVersion,
                ct);
        }
        else if (target == LibraryBuildTarget.Character &&
                 characterStore is { Count: > 0 })
        {
            var counts = characterStore.CurrentSnapshot.ImageCounts
                .Where(kv => characterStore.CurrentSnapshot.Characters.ContainsKey(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var name in characterStore.CurrentSnapshot.Characters.Keys)
                counts.TryAdd(name, -1);
            await repo.SyncExistingStoreEntriesAsync(
                LibraryBuildTarget.Character,
                counts,
                "v0.9",
                ct);
        }
    }

    private async Task ReloadAllDataAsync(long? preferredEntryId = null, CancellationToken ct = default)
    {
        if (_recognitionRepo == null)
            return;

        long targetSelectionId = preferredEntryId ?? SelectedEntry?.Id ?? 0;

        _artistSummaries = (await _recognitionRepo.GetEntrySummariesAsync(LibraryBuildTarget.Artist, ct)).ToList();
        _characterSummaries = (await _recognitionRepo.GetEntrySummariesAsync(LibraryBuildTarget.Character, ct)).ToList();
        if (_feedbackRepo != null)
        {
            _artistFeedbackSummaries = await _feedbackRepo.GetEntryFeedbackSummariesAsync(LibraryBuildTarget.Artist, ct);
            _characterFeedbackSummaries = await _feedbackRepo.GetEntryFeedbackSummariesAsync(LibraryBuildTarget.Character, ct);
        }

        if (_embeddingRepo != null)
        {
            var selfHits = await _embeddingRepo.GetTagHitCountsBySourceAsync(
                [KaloscopeArtistConstants.SelfTrainedTagSource], ct);
            var builtInHits = await _embeddingRepo.GetTagHitCountsBySourceAsync(
                [KaloscopeArtistConstants.BuiltInTagSource], ct);
            var charHits = await _embeddingRepo.GetTagHitCountsBySourceAsync(
                ["CharacterEmbedding"], ct);

            _artistSelfHitSum = selfHits.Values.Sum();
            _artistBuiltInHitSum = builtInHits.Values.Sum();
            _characterHitSum = charHits.Values.Sum();
        }

        NotifySummaryBindings();
        ApplyLeftListFilter(targetSelectionId);
        await LoadSelectedDetailAsync(ct);
    }

    private void NotifySummaryBindings()
    {
        OnPropertyChanged(nameof(ArtistTabBadgeText));
        OnPropertyChanged(nameof(CharacterTabBadgeText));
        OnPropertyChanged(nameof(HasLegacyArtistMismatchWarning));
        OnPropertyChanged(nameof(LegacyArtistMismatchWarning));
        OnPropertyChanged(nameof(SummaryBuiltRatioText));
        OnPropertyChanged(nameof(SummaryHitText));
        OnPropertyChanged(nameof(SummaryRulePrimaryText));
        OnPropertyChanged(nameof(SummaryRuleSecondaryText));
        OnPropertyChanged(nameof(PendingBuildCount));
        OnPropertyChanged(nameof(PendingBuildSummaryText));
        OnPropertyChanged(nameof(BuildButtonText));
        OnPropertyChanged(nameof(CanStartBuild));
        OnPropertyChanged(nameof(CanBuildSingle));
        OnPropertyChanged(nameof(SingleBuildButtonText));
        OnPropertyChanged(nameof(RematchButtonText));
    }

    private void ApplyLeftListFilter(long preferredEntryId = 0)
    {
        var kw = LeftSearchText.Trim();
        var filtered = ActiveSummaries.Where(s =>
        {
            if (!string.IsNullOrWhiteSpace(kw) &&
                !s.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return false;

            return LeftFilterIndex switch
            {
                1 => s.SyncState is RecognitionEntrySyncState.Pending or RecognitionEntrySyncState.Changed,
                2 => s.SyncState == RecognitionEntrySyncState.Synced,
                _ => true
            };
        }).Select(ToListItemVm).ToList();

        long keepId = preferredEntryId > 0 ? preferredEntryId : SelectedEntry?.Id ?? 0;

        FilteredEntries.Clear();
        foreach (var item in filtered)
            FilteredEntries.Add(item);

        SelectedEntry = FilteredEntries.FirstOrDefault(e => e.Id == keepId)
            ?? FilteredEntries.FirstOrDefault();
    }

    private EntryListItemViewModel ToListItemVm(RecognitionEntrySummary s)
    {
        var map = s.Target == LibraryBuildTarget.Artist ? _artistFeedbackSummaries : _characterFeedbackSummaries;
        map.TryGetValue(s.Id, out var fb);
        return new EntryListItemViewModel(
            s.Id,
            s.Target,
            s.Name,
            s.IsBuilt,
            s.BuiltSampleCount,
            s.FolderCount,
            s.FolderImageCount,
            s.DirectLinkCount,
            s.CollectionCount,
            s.CollectionImageCount,
            s.DedupSampleCount,
            s.SyncState,
            s.MatchedTagCount,
            fb?.CustomThreshold,
            fb?.NegativeCacheEnabled ?? false,
            fb?.SuppressedCount ?? 0,
            fb?.CachedNegativeCount ?? 0);
    }

    partial void OnActiveTabChanged(LibraryBuildTarget value)
    {
        IsCreatingEntry = false;
        IsRenamingSelected = false;
        ShowPostBuildBanner = false;
        SampleFilterIndex = 0;
        _previewDisplayLimit = PreviewPageSize;
        ApplyLeftListFilter(0);
        _ = LoadSelectedDetailAsync();
    }

    partial void OnLeftSearchTextChanged(string value) => ApplyLeftListFilter();
    partial void OnLeftFilterIndexChanged(int value) => ApplyLeftListFilter();

    partial void OnSelectedEntryChanged(EntryListItemViewModel? value)
    {
        IsRenamingSelected = false;
        _previewDisplayLimit = PreviewPageSize;
        OnPropertyChanged(nameof(SingleBuildButtonText));
        _ = LoadSelectedDetailAsync();
    }

    partial void OnSampleFilterIndexChanged(int value)
    {
        _previewDisplayLimit = PreviewPageSize;
        RebuildSamplePreview();
    }

    partial void OnArtistSimilarityThresholdChanged(double value) => PersistParams();
    partial void OnArtistMarginThresholdChanged(double value) => PersistParams();
    partial void OnArtistEnableBuiltInFallbackChanged(bool value) => PersistParams();
    partial void OnArtistBuiltInProbThresholdChanged(double value) => PersistParams();
    partial void OnCharacterRecognitionEnabledChanged(bool value) => PersistParams();
    partial void OnCharacterMatchThresholdChanged(double value) => PersistParams();
    partial void OnCharacterMaxMatchesPerImageChanged(int value) => PersistParams();

    private void PersistParams()
    {
        if (_suppressParamSave)
            return;

        _appSettings.KaloscopeArtistSimilarityThreshold = Math.Clamp(ArtistSimilarityThreshold, 0.30, 0.90);
        _appSettings.KaloscopeArtistMarginThreshold = Math.Clamp(ArtistMarginThreshold, 0.00, 0.25);
        _appSettings.KaloscopeEnableBuiltInFallback = ArtistEnableBuiltInFallback;
        _appSettings.KaloscopeBuiltInProbThreshold = Math.Clamp(ArtistBuiltInProbThreshold, 0.10, 0.95);
        _appSettings.EnableCharacterRecognition = CharacterRecognitionEnabled;
        _appSettings.CharacterMatchThreshold = Math.Clamp(CharacterMatchThreshold, 0.10, 0.90);
        _appSettings.CharacterMaxMatchesPerImage = Math.Clamp(CharacterMaxMatchesPerImage, 1, 5);

        OnPropertyChanged(nameof(SummaryRulePrimaryText));
        OnPropertyChanged(nameof(SummaryRuleSecondaryText));

        if (_saveSettingsAsync != null)
            _ = _saveSettingsAsync();
    }

    private async Task LoadSelectedDetailAsync(CancellationToken ct = default)
    {
        if (_recognitionRepo == null || SelectedEntry == null)
        {
            _currentDetail = null;
            BoundFolders.Clear();
            BoundCollections.Clear();
            OnPropertyChanged(nameof(HasBoundFolders));
            OnPropertyChanged(nameof(HasBoundCollections));
            RebuildSamplePreview();
            await CalibrationVm.LoadForEntryAsync(null, ActiveSummaries, ct);
            return;
        }

        try
        {
            var detail = await _recognitionRepo.GetEntryDetailAsync(SelectedEntry.Id, ct);
            if (_disposed)
                return;

            _currentDetail = detail;
            BoundFolders.Clear();
            BoundCollections.Clear();

            if (detail != null)
            {
                foreach (var f in detail.Folders)
                    BoundFolders.Add(f);
                foreach (var c in detail.Collections)
                    BoundCollections.Add(c);
            }

            OnPropertyChanged(nameof(HasBoundFolders));
            OnPropertyChanged(nameof(HasBoundCollections));
            RebuildSamplePreview();
            await CalibrationVm.LoadForEntryAsync(SelectedEntry, ActiveSummaries, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusText = $"加载条目详情失败: {ex.Message}";
        }
    }

    private void RebuildSamplePreview()
    {
        CancelThumbnailLoads();
        SamplePreviewItems.Clear();

        if (_currentDetail == null)
        {
            PreviewCountText = "混合样本预览（共 0 张）";
            HasMoreSamples = false;
            LoadMoreSamplesText = "加载更多";
            return;
        }

        var allSamples = _currentDetail.ResolvedSamples;
        var filtered = GetFilteredSamples();

        int shownCount = Math.Min(_previewDisplayLimit, filtered.Count);
        int remaining = Math.Max(0, filtered.Count - shownCount);
        PreviewCountText = SampleFilterIndex == 0
            ? $"混合样本预览（去重共 {allSamples.Count} 张）"
            : $"筛选结果 {filtered.Count} 张 / 去重共 {allSamples.Count} 张";
        HasMoreSamples = remaining > 0;
        LoadMoreSamplesText = $"加载更多（剩余 {remaining} 张）";

        var itemsToLoad = new List<SamplePreviewItemViewModel>(shownCount);
        for (int i = 0; i < shownCount; i++)
        {
            var vm = new SamplePreviewItemViewModel(filtered[i]);
            SamplePreviewItems.Add(vm);
            itemsToLoad.Add(vm);
        }

        if (_thumbCache != null && itemsToLoad.Count > 0)
        {
            var cts = new CancellationTokenSource();
            _thumbCts = cts;
            _ = LoadPreviewThumbnailsAsync(itemsToLoad, cts.Token);
        }
    }

    private List<RecognitionResolvedSample> GetFilteredSamples()
    {
        if (_currentDetail == null)
            return [];

        var allSamples = _currentDetail.ResolvedSamples;
        return SampleFilterIndex switch
        {
            1 => allSamples.Where(s => s.SourceKind == RecognitionSampleSourceKind.Folder).ToList(),
            2 => allSamples.Where(s => s.SourceKind == RecognitionSampleSourceKind.DirectLink).ToList(),
            3 => allSamples.Where(s => s.SourceKind == RecognitionSampleSourceKind.Collection).ToList(),
            _ => allSamples.ToList()
        };
    }

    private async Task LoadPreviewThumbnailsAsync(List<SamplePreviewItemViewModel> items, CancellationToken ct)
    {
        var thumbCache = _thumbCache;
        if (thumbCache == null)
            return;

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = items.Select(async item =>
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var (data, _, _) = await Task.Run(async () =>
                {
                    var loaded = await thumbCache.GetOrCreateThumbnailAsync(item.FilePath, 200, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && loaded.Data is { Length: > 0 })
                        ByteArrayToBitmapConverter.Predecode(loaded.Data);
                    return loaded;
                }, ct);
                if (!ct.IsCancellationRequested && data is { Length: > 0 })
                    item.ThumbnailData = data;
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Ignore broken thumbnail decode in preview grid
            }
            finally
            {
                gate.Release();
            }
        });

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void SwitchTab(LibraryBuildTarget target)
    {
        if (IsBusy || ActiveTab == target)
            return;
        ActiveTab = target;
    }

    [RelayCommand]
    private void SwitchRightSubTab(int index) => RightSubTabIndex = index == 1 ? 1 : 0;

    [RelayCommand]
    private void ToggleParamsDrawer() => IsParamsExpanded = !IsParamsExpanded;

    [RelayCommand]
    private void ShowCreateEntryBox()
    {
        if (IsBusy) return;
        NewEntryName = string.Empty;
        IsCreatingEntry = !IsCreatingEntry;
    }

    [RelayCommand]
    private void CancelCreateEntry() => IsCreatingEntry = false;

    [RelayCommand]
    private async Task ConfirmCreateEntryAsync()
    {
        if (IsBusy || _recognitionRepo == null)
            return;

        var trimmed = NewEntryName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        try
        {
            var created = await _recognitionRepo.CreateEntryAsync(ActiveTab, trimmed);
            IsCreatingEntry = false;
            NewEntryName = string.Empty;
            await ReloadAllDataAsync(created.Id);
            StatusText = $"已新建条目「{created.Name}」（可通过右侧绑定文件夹、关联合集或看图右键直链样本）";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ImportRootFolderAsync()
    {
        if (IsBusy || _recognitionRepo == null || OnPickFolderAsync == null)
            return;

        var rootDir = await OnPickFolderAsync(true);
        if (string.IsNullOrWhiteSpace(rootDir))
            return;

        await ImportRootFolderPathAsync(rootDir, includeSubdirs: false);
    }

    public async Task ImportRootFolderPathAsync(string rootDir, bool includeSubdirs = false)
    {
        if (_recognitionRepo == null || string.IsNullOrWhiteSpace(rootDir))
            return;

        try
        {
            int count = await _recognitionRepo.ImportRootFoldersAsEntriesAsync(ActiveTab, rootDir, includeSubdirs);
            await ReloadAllDataAsync();
            StatusText = count > 0
                ? $"已从目录导入 {count} 个待建库条目（只保存绑定关系，点击底部「开始建库」后生效）"
                : "所选根目录下未发现子文件夹";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync($"导入目录失败: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ImportSingleFolderAsEntryAsync()
    {
        if (IsBusy || _recognitionRepo == null || OnPickSingleFolderWithSubdirsAsync == null)
            return;

        var picked = await OnPickSingleFolderWithSubdirsAsync();
        if (picked == null || string.IsNullOrWhiteSpace(picked.Value.FolderPath))
            return;

        await ImportSingleFolderPathAsync(picked.Value.FolderPath, picked.Value.IncludeSubdirs);
    }

    public async Task ImportSingleFolderPathAsync(string folderPath, bool includeSubdirs = false)
    {
        if (_recognitionRepo == null || string.IsNullOrWhiteSpace(folderPath))
            return;

        var dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)));
        if (string.IsNullOrWhiteSpace(dirName))
            return;

        try
        {
            var existing = ActiveSummaries.FirstOrDefault(s =>
                string.Equals(s.Name, dirName, StringComparison.OrdinalIgnoreCase));
            var entryId = existing?.Id ?? (await _recognitionRepo.CreateEntryAsync(ActiveTab, dirName)).Id;
            await _recognitionRepo.BindFolderAsync(entryId, folderPath, includeSubdirs);
            await ReloadAllDataAsync(entryId);
            StatusText = $"已将文件夹导入到「{dirName}」（点击底部「开始建库」生效）";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync($"导入文件夹失败: {ex.Message}");
        }
    }

    [RelayCommand]
    private void BeginRenameSelected()
    {
        if (IsBusy || SelectedEntry == null)
            return;

        RenameDraftText = SelectedEntry.Name;
        IsRenamingSelected = true;
    }

    [RelayCommand]
    private void CancelRenameSelected() => IsRenamingSelected = false;

    [RelayCommand]
    private async Task ConfirmRenameSelectedAsync()
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null)
            return;

        var oldName = SelectedEntry.Name;
        var newName = RenameDraftText.Trim();
        if (string.IsNullOrWhiteSpace(newName) ||
            string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            IsRenamingSelected = false;
            return;
        }

        try
        {
            bool wasBuilt = SelectedEntry.IsBuilt;
            int hitCount = SelectedEntry.MatchedTagCount;
            long entryId = SelectedEntry.Id;

            await _recognitionRepo.RenameEntryAsync(entryId, newName);
            if (wasBuilt && _libraryBuilderService != null)
                await _libraryBuilderService.RenameEntryInStoreAsync(ActiveTab, oldName, newName);
            if (ActiveTab == LibraryBuildTarget.Artist &&
                _artistTagSuppressionRepo != null &&
                !string.Equals(oldName, newName, StringComparison.Ordinal))
            {
                await _artistTagSuppressionRepo.RenameTagAsync(oldName, newName);
            }
            else if (ActiveTab == LibraryBuildTarget.Character &&
                     _characterTagSuppressionRepo != null &&
                     !string.Equals(oldName, newName, StringComparison.Ordinal))
            {
                await _characterTagSuppressionRepo.RenameTagAsync(oldName, newName);
            }

            IsRenamingSelected = false;

            if ((wasBuilt || hitCount > 0) &&
                _onRenameLibraryTagAsync != null &&
                OnConfirmRenameTagsAsync != null &&
                !string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            {
                bool shouldRenameTags = await OnConfirmRenameTagsAsync(oldName, newName);
                if (shouldRenameTags)
                {
                    var renameResult = await _onRenameLibraryTagAsync(oldName, newName);
                    StatusText = renameResult == RenameResult.Success
                        ? $"已将条目与图库标签从「{oldName}」重命名为「{newName}」"
                        : $"已重命名条目为「{newName}」，但标签「{newName}」已存在未合并";
                }
                else
                {
                    StatusText = $"已重命名特征库条目为「{newName}」";
                }
            }
            else
            {
                StatusText = $"已重命名为「{newName}」";
            }

            await ReloadAllDataAsync(entryId);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex.Message);
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedEntryAsync()
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null)
            return;

        var entry = SelectedEntry;
        var decision = OnConfirmDeleteEntryAsync != null
            ? await OnConfirmDeleteEntryAsync(new DeleteEntryConfirmRequest(entry.Name, entry.IsBuilt, entry.MatchedTagCount))
            : new DeleteEntryConfirmDecision(true, false);

        if (decision is not { Confirmed: true })
            return;

        try
        {
            await _recognitionRepo.DeleteEntryAsync(entry.Id);
            if (_libraryBuilderService != null)
                await _libraryBuilderService.RemoveEntryFromStoreAsync(ActiveTab, entry.Name);

            if (decision.ClearAutoTags && _embeddingRepo != null)
            {
                var sources = ActiveTab == LibraryBuildTarget.Artist
                    ? new[] { KaloscopeArtistConstants.SelfTrainedTagSource, KaloscopeArtistConstants.BuiltInTagSource }
                    : new[] { "CharacterEmbedding" };
                var removedTags = await _embeddingRepo.DeleteTagsByNameAndSourcesAsync(entry.Name, sources);
                if (removedTags > 0 && _onTagsMutatedAsync != null)
                    await _onTagsMutatedAsync();
            }

            await ReloadAllDataAsync();
            StatusText = decision.ClearAutoTags
                ? $"已删除条目「{entry.Name}」并清理系统写入标签（未删除任何磁盘原图）"
                : $"已删除条目「{entry.Name}」（未删除任何磁盘原图）";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync($"删除失败: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ViewMatchedImagesAsync()
    {
        if (SelectedEntry == null || _onJumpToTagSearchAsync == null)
            return;

        await _onJumpToTagSearchAsync(SelectedEntry.Name);
        StatusText = $"已在主界面筛选标签「{SelectedEntry.Name}」";
    }

    [RelayCommand]
    private async Task BindFolderToSelectedAsync()
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null || OnPickSingleFolderWithSubdirsAsync == null)
            return;

        var picked = await OnPickSingleFolderWithSubdirsAsync();
        if (picked == null || string.IsNullOrWhiteSpace(picked.Value.FolderPath))
            return;

        await BindFolderPathToSelectedAsync(picked.Value.FolderPath, picked.Value.IncludeSubdirs);
    }

    public async Task BindFolderPathToSelectedAsync(string folderPath, bool includeSubdirs = false)
    {
        if (_recognitionRepo == null || SelectedEntry == null || string.IsNullOrWhiteSpace(folderPath))
            return;

        try
        {
            await _recognitionRepo.BindFolderAsync(SelectedEntry.Id, folderPath, includeSubdirs);
            await ReloadAllDataAsync(SelectedEntry.Id);
            StatusText = $"已绑定文件夹到「{SelectedEntry.Name}」（点击底部「开始建库」生效）";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync($"绑定文件夹失败: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ToggleFolderIncludeSubdirsAsync(RecognitionFolderBinding? binding)
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null || binding == null)
            return;

        try
        {
            await _recognitionRepo.UpdateFolderIncludeSubdirsAsync(binding.Id, !binding.IncludeSubdirs);
            await ReloadAllDataAsync(SelectedEntry.Id);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex.Message);
        }
    }

    [RelayCommand]
    private async Task UnbindFolderAsync(RecognitionFolderBinding? binding)
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null || binding == null)
            return;

        try
        {
            await _recognitionRepo.UnbindFolderAsync(binding.Id);
            await ReloadAllDataAsync(SelectedEntry.Id);
            StatusText = $"已解绑文件夹「{binding.FolderPath}」（原文件保留不动）";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex.Message);
        }
    }

    [RelayCommand]
    private async Task BindCollectionAsync()
    {
        if (IsBusy || SelectedEntry == null || OnPickCollectionAsync == null)
            return;

        var boundIds = BoundCollections.Select(c => c.VirtualFolderId).ToHashSet();
        await OnPickCollectionAsync(new PickCollectionRequest(SelectedEntry.Name, boundIds));
    }

    public async Task BindCollectionByIdAsync(
        long virtualFolderId,
        string? displayPath = null,
        bool includeSubdirs = true,
        CancellationToken ct = default)
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null || virtualFolderId <= 0)
            return;

        var entryId = SelectedEntry.Id;
        await _recognitionRepo.BindCollectionAsync(entryId, virtualFolderId, includeSubdirs, ct);
        await ReloadAllDataAsync(entryId, ct);
        var label = displayPath ?? BoundCollections.FirstOrDefault(c => c.VirtualFolderId == virtualFolderId)?.CollectionPath ?? $"#{virtualFolderId}";
        StatusText = $"已动态关联合集「{label}」（点击底部「开始建库」生效）";
    }

    [RelayCommand]
    private async Task ConvertCollectionToLinksAsync(RecognitionCollectionBinding? binding)
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null || binding == null)
            return;

        try
        {
            int count = await _recognitionRepo.ConvertCollectionToDirectLinksAsync(
                SelectedEntry.Id, binding.VirtualFolderId, binding.IncludeSubdirs);
            await ReloadAllDataAsync(SelectedEntry.Id);
            StatusText = $"已将合集「{binding.CollectionName}」的 {count} 张图片转为静态直链并解除动态绑定";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex.Message);
        }
    }

    [RelayCommand]
    private async Task UnbindCollectionAsync(RecognitionCollectionBinding? binding)
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null || binding == null)
            return;

        try
        {
            await _recognitionRepo.UnbindCollectionAsync(SelectedEntry.Id, binding.VirtualFolderId);
            await ReloadAllDataAsync(SelectedEntry.Id);
            StatusText = $"已解除合集「{binding.CollectionName}」关联";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex.Message);
        }
    }

    [RelayCommand]
    private async Task UnlinkDirectSampleAsync(SamplePreviewItemViewModel? item)
    {
        if (IsBusy || _recognitionRepo == null || SelectedEntry == null || item is not { ImageMetaId: { } mediaId })
            return;

        try
        {
            await _recognitionRepo.RemoveDirectImageLinkAsync(SelectedEntry.Id, mediaId);
            await ReloadAllDataAsync(SelectedEntry.Id);
            StatusText = $"已取消「{item.FileName}」的建库链接（硬盘原图保持不动）";
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex.Message);
        }
    }

    [RelayCommand]
    private void LoadMoreSamples()
    {
        _previewDisplayLimit += PreviewPageSize;
        RebuildSamplePreview();
    }

    [RelayCommand]
    private async Task BuildPendingAsync()
    {
        if (!CanStartBuild)
            return;

        await ExecuteBuildAsync(entryIds: null);
    }

    [RelayCommand]
    private async Task BuildSelectedEntryAsync()
    {
        if (!CanBuildSingle || SelectedEntry == null)
            return;

        await ExecuteBuildAsync(entryIds: [SelectedEntry.Id]);
    }

    private async Task ExecuteBuildAsync(IReadOnlyList<long>? entryIds)
    {
        if (_libraryBuilderService == null)
        {
            StatusText = "错误: 建库服务不可用";
            return;
        }

        _workCts?.Cancel();
        _workCts?.Dispose();
        _workCts = new CancellationTokenSource();
        var ct = _workCts.Token;

        IsBuilding = true;
        IsCancelling = false;
        ShowPostBuildBanner = false;
        ProgressValue = 0;
        ProgressTotal = 0;
        StatusText = "准备开始建库…";

        var progress = new Progress<LibraryBuildProgress>(p =>
        {
            if (IsCancelling) return;
            ProgressValue = p.CurrentIndex;
            ProgressTotal = p.TotalCount;
            StatusText = p.Stage;
        });

        var work = RunBuildCoreAsync(entryIds, progress, ct);
        _activeWorkTask = work;
        await work;
    }

    private async Task RunBuildCoreAsync(
        IReadOnlyList<long>? entryIds,
        IProgress<LibraryBuildProgress> progress,
        CancellationToken ct)
    {
        var currentTab = ActiveTab;
        try
        {
            if (currentTab == LibraryBuildTarget.Artist)
            {
                int gpuMemMb = _appSettings.KaloscopeGpuMemLimitMb > 0 ? _appSettings.KaloscopeGpuMemLimitMb : 2048;
                if (_kaloscopeArtistService != null)
                    await Task.Run(() => _kaloscopeArtistService.ConfigureGpuMemLimitMb(gpuMemMb), ct);
            }

            int batchSize = currentTab == LibraryBuildTarget.Artist
                ? Math.Clamp(_appSettings.KaloscopeBatchSize, 1, 8)
                : 8;

            var result = await _libraryBuilderService!.BuildEntriesAsync(
                new HybridLibraryBuildRequest(
                    Target: currentTab,
                    EntryIds: entryIds,
                    BatchSize: batchSize,
                    CheckpointInterval: 10,
                    CommitProgressOnCancel: true),
                progress,
                ct);

            if (result.Cancelled)
            {
                StatusText = result.BuiltCount > 0
                    ? $"已停止建库（已保存断点进度 {result.BuiltCount} 项，共 {result.TotalInStore} 项）"
                    : "已取消建库";
                if (result.BuiltCount > 0)
                {
                    PostBuildBannerText = $"已保存 {result.BuiltCount} 项到最新快照。是否立即对图库已有向量重匹配？";
                    ShowPostBuildBanner = true;
                }
            }
            else if (!string.IsNullOrEmpty(result.ErrorMessage))
            {
                StatusText = $"建库失败: {result.ErrorMessage}";
            }
            else
            {
                StatusText = result.BuiltCount > 0
                    ? $"建库完成！新增/更新 {result.BuiltCount} 项，共 {result.TotalInStore} 项"
                    : $"全部条目均已是最新（共 {result.TotalInStore} 项）";

                if (result.BuiltCount > 0 && _runGlobalRematchAsync != null)
                {
                    PostBuildBannerText = $"建库完成！已更新 {result.BuiltCount} 项到最新快照。是否立即对图库已有向量重新匹配以刷新标签？";
                    ShowPostBuildBanner = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消建库";
        }
        catch (Exception ex)
        {
            StatusText = $"建库异常: {ex.Message}";
        }
        finally
        {
            if (currentTab == LibraryBuildTarget.Artist &&
                _appSettings.KaloscopeAutoReleaseSessionOnIdle &&
                _kaloscopeArtistService?.IsModelLoaded == true)
            {
                try { await Task.Run(() => _kaloscopeArtistService.ReleaseSession()); }
                catch (Exception ex) { AppLogger.Warn($"Release Kaloscope session failed: {ex.Message}"); }
            }

            IsCancelling = false;
            IsBuilding = false;
            _activeWorkTask = null;
            _workCts?.Dispose();
            _workCts = null;

            await ReloadAllDataAsync(SelectedEntry?.Id);
        }
    }

    [RelayCommand]
    private void CancelWork()
    {
        if (IsBusy && !IsCancelling)
        {
            IsCancelling = true;
            StatusText = IsBuilding ? "正在停止并保存已完成进度…" : "正在取消重匹配…";
        }

        try
        {
            _workCts?.Cancel();
        }
        catch { }
    }

    [RelayCommand]
    private async Task RematchAllCachedAsync()
    {
        if (IsBusy || _runGlobalRematchAsync == null)
            return;

        _workCts?.Cancel();
        _workCts?.Dispose();
        _workCts = new CancellationTokenSource();
        var ct = _workCts.Token;

        IsRematching = true;
        IsCancelling = false;
        ShowPostBuildBanner = false;
        StatusText = IsArtistTab
            ? "正在对全库已有 Kaloscope 向量执行 0 GPU 重匹配…"
            : "正在对全库已有 PixAI 向量执行 0 GPU 重匹配…";

        var task = RunRematchCoreAsync(ct);
        _activeWorkTask = task;
        await task;
    }

    private async Task RunRematchCoreAsync(CancellationToken ct)
    {
        try
        {
            await _runGlobalRematchAsync!(ActiveTab, ct);
            StatusText = "已完成全库已有向量重匹配！";
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消重匹配";
        }
        catch (Exception ex)
        {
            StatusText = $"重匹配失败: {ex.Message}";
        }
        finally
        {
            if (!_disposed)
            {
                try
                {
                    await ReloadAllDataAsync(SelectedEntry?.Id);
                }
                catch
                {
                    // Ensure busy flags always reset cleanly
                }
            }

            IsCancelling = false;
            IsRematching = false;
            _activeWorkTask = null;
            _workCts?.Dispose();
            _workCts = null;
        }
    }

    [RelayCommand]
    private void DismissPostBuildBanner() => ShowPostBuildBanner = false;

    private async Task ReportErrorAsync(string message)
    {
        StatusText = $"错误: {message}";
        if (OnShowErrorAsync != null)
            await OnShowErrorAsync(message);
    }

    private void CancelThumbnailLoads()
    {
        try { _thumbCts?.Cancel(); } catch { }
        try { _thumbCts?.Dispose(); } catch { }
        _thumbCts = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CalibrationVm.Dispose();
        CancelThumbnailLoads();
        try { _workCts?.Cancel(); } catch { }
        try { _workCts?.Dispose(); } catch { }
        _workCts = null;
    }
}
