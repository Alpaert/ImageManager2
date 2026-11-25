using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Models;
using ImageManager.App.Recognition;
using ImageManager.App.Services;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly ISettingsRepository _settingsRepo;
    private readonly IFolderRepository _folderRepo;
    private readonly IImageMetaRepository _metaRepo;
    private readonly ISimilarImageService _similarService;
    private readonly IRegionSearchService? _regionSearchService;
    private readonly IThumbnailCacheService _thumbCache;

    // ==================== Settings ====================
    [ObservableProperty] private AppSettings _appSettings = new();

    // Observable mirror properties for UI bindings (AppSettings is POCO, no INPC)
    [ObservableProperty] private string _waterfallMode = "None";
    [ObservableProperty] private bool _showFileName = true;
    [ObservableProperty] private bool _showTags = true;
    [ObservableProperty] private bool _showOrientation = true;
    [ObservableProperty] private string _thumbnailBorderColor = "#FF808080";
    [ObservableProperty] private string _thumbnailBackgroundColor = "#CCFFFFFF";
    [ObservableProperty] private double _thumbnailOpacity = 1.0;
    [ObservableProperty] private bool _keepPadding = true;
    [ObservableProperty] private double _cornerRadiusDip;

    public Thickness ThumbnailPadding => KeepPadding ? new Thickness(3) : new Thickness(0);
    public CornerRadius ThumbnailCornerRadius => new CornerRadius(CornerRadiusDip);
    public double ThumbnailBorderThickness => KeepPadding ? 1 : 0;
    public Stretch ThumbnailImageStretch => KeepPadding ? Stretch.Uniform : Stretch.UniformToFill;
    public CornerRadius ThumbnailInnerCornerRadius =>
        new CornerRadius(Math.Max(0, CornerRadiusDip - (KeepPadding ? 3 : 0)));
    public CornerRadius ThumbnailSelectionCornerRadius =>
        new CornerRadius(CornerRadiusDip - 3);

    public PageManager PageManager => _pageManager;
    public IFolderRepository FolderRepository => _folderRepo;
    public IThumbnailCacheService ThumbnailCache => _thumbCache;
    public Task ClearThumbnailCacheAsync() => _thumbCache.ClearAsync();

    public void SyncUISettingsFromAppData()
    {
        ShowThumbnailRating = AppSettings.ShowThumbnailPersonalRating;
        UseRegionSearchOnImageDrop = AppSettings.UseRegionSearchOnImageDrop;
        AppSettings.ImageDisplayMode = NormalizeImageDisplayMode(AppSettings.ImageDisplayMode);
        CurrentSortScope = Enum.TryParse<ImageSortScope>(AppSettings.ImageSortScope, true, out var sortScope) &&
                           Enum.IsDefined(typeof(ImageSortScope), sortScope)
            ? sortScope
            : ImageSortScope.FolderGrouped;
        CurrentSortOrder = Enum.TryParse<ImageSortOrder>(AppSettings.ImageSortOrder, true, out var sortOrder) &&
                           Enum.IsDefined(typeof(ImageSortOrder), sortOrder)
            ? sortOrder
            : ImageSortOrder.FileNameAsc;
        AppSettings.ImageSortScope = CurrentSortScope.ToString();
        AppSettings.ImageSortOrder = CurrentSortOrder.ToString();
        WaterfallMode = AppSettings.WaterfallMode;
        ZoomTick = AppSettings.WaterfallMode switch
        {
            "Vertical" => AppSettings.VerticalZoomLevel,
            "Horizontal" => AppSettings.HorizontalZoomLevel,
            _ => AppSettings.GridZoomLevel
        };
        ShowFileName = AppSettings.ShowThumbnailFileName;
        ShowTags = AppSettings.ShowThumbnailTags;
        ShowOrientation = AppSettings.ShowThumbnailOrientation;
        ThumbnailBorderColor = AppSettings.ThumbnailBorderColor;
        ThumbnailBackgroundColor = AppSettings.ThumbnailBackgroundColor;
        ThumbnailOpacity = AppSettings.ThumbnailOpacity;
        KeepPadding = AppSettings.ThumbnailNoTextKeepPadding;
        CornerRadiusDip = AppSettings.ThumbnailCornerRadius;
        DisplayMode = Enum.Parse<ImageDisplayMode>(AppSettings.ImageDisplayMode);
        SyncDetailsPaneSettings();
        OnPropertyChanged(nameof(IsPagedDisplay));
    }

    private string NormalizeImageDisplayMode(string? mode) =>
        IsContinuousDisplayAvailable &&
        string.Equals(mode, nameof(ImageDisplayMode.Continuous), StringComparison.OrdinalIgnoreCase)
            ? nameof(ImageDisplayMode.Continuous)
            : nameof(ImageDisplayMode.Paged);

    /// <summary>Save current zoom to AppSettings for the given mode</summary>
    private void SaveZoomForMode(string? mode)
    {
        switch (mode)
        {
            case "Vertical": AppSettings.VerticalZoomLevel = ZoomTick; break;
            case "Horizontal": AppSettings.HorizontalZoomLevel = ZoomTick; break;
            default: AppSettings.GridZoomLevel = ZoomTick; break;
        }
    }

    /// <summary>Switch waterfall mode, saving old zoom and restoring new mode's zoom</summary>
    public void SwitchWaterfallMode(string newMode)
    {
        SaveZoomForMode(WaterfallMode);
        WaterfallMode = newMode;
        ZoomTick = newMode switch
        {
            "Vertical" => AppSettings.VerticalZoomLevel,
            "Horizontal" => AppSettings.HorizontalZoomLevel,
            _ => AppSettings.GridZoomLevel
        };
    }

    // ==================== Folder Panel ====================
    [ObservableProperty] private ObservableCollection<FolderTreeNode> _folderTree = new();
    [ObservableProperty] private FolderTreeNode? _selectedFolderNode;
    private readonly IFolderTreeCacheService? _folderTreeCache;
    private readonly FlattenedTreeSource<FolderTreeNode> _flattenedFolderTreeSource;
    private readonly FlattenedTreeSource<VirtualFolderTreeNode> _flattenedVirtualFolderTreeSource;
    private readonly FolderTreeIndex _folderTreeIndex;
    [ObservableProperty] private string _folderSearchText = string.Empty;
    [ObservableProperty] private ObservableCollection<FolderTreeNode> _folderSearchSuggestions = new();
    [ObservableProperty] private bool _isFolderSearchPopupOpen;
    [ObservableProperty] private int _searchScope; // 0=current folder, 1=recursive
    [ObservableProperty] private bool _showAllSubfolders;
    [ObservableProperty] private int _selectedSimilarityMode;
    [ObservableProperty] private string _naturalLanguageQuery = string.Empty;
    private static readonly SimilaritySearchMode[] SimilaritySearchModeValues =
        [SimilaritySearchMode.Perceptual, SimilaritySearchMode.Semantic, SimilaritySearchMode.Atmosphere, SimilaritySearchMode.Color];
    public IReadOnlyList<string> SimilaritySearchModes { get; } =
        ["感知相似", "语义相似", "氛围相似", "颜色相似"];
    private int _currentResultIndex;
    private readonly Dictionary<string, float> _similarityScores = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SimilarityMatchKind> _similarityMatchKinds = new(StringComparer.OrdinalIgnoreCase);
    public string SearchResultInfo => _tagSearch.SearchResultFiles.Count > 0 ? FormatSearchResultInfo() : "";
    public bool HasSearchResults => _tagSearch.SearchResultFiles.Count > 0;
    public event Action? ScrollToSelectedRequested;
    public event Action? ScrollSearchResultsToTopRequested;
    public event Action<FolderTreeNode>? TreeScrollToNodeRequested;

    private Task<MediaScopeSnapshot?> GetSearchScopeAsync(CancellationToken cancellationToken) =>
        ResolveSearchScopeAsync(CurrentLocation, SearchScope != 0, cancellationToken);

    private FolderTreeNode? FindNodeByPath(string path) => _folderTreeIndex.FindByPath(path);
    partial void OnFolderTreeChanged(ObservableCollection<FolderTreeNode> value) => _folderTreeIndex.Attach(value);
    private static string NormalizePath(string path) => FolderContentOperations.NormalizeComparisonPath(path);

    // ==================== Image Display & Paging ====================
    [ObservableProperty] private ObservableCollection<ImageViewItem> _images = new();
    [ObservableProperty] private string _currentFolder = string.Empty;

    private List<string> _allFiles = new();
    private int _fileListMutationVersion;
    private FileSortSnapshot? _fileSortSnapshot;
    private readonly FileSortSnapshotBuilder _fileSortSnapshotBuilder = new();
    [ObservableProperty] private int _currentPage;
    [ObservableProperty] private int _totalPages;
    [ObservableProperty] private ObservableCollection<int> _pageNumbers = new();
    [ObservableProperty] private ImageDisplayMode _displayMode = ImageDisplayMode.Paged;

    public bool IsContinuousDisplayAvailable => true;
    public bool IsPagedDisplay => DisplayMode == ImageDisplayMode.Paged;
    public List<string> ActiveFileList => _displayFilteredFiles;

    private readonly ContinuousDisplayGeometryBuilder _continuousDisplayGeometryBuilder = new();
    private CancellationTokenSource? _continuousDisplayGeometryCts;
    private CancellationTokenSource? _continuousDimensionRepairCts;
    private readonly ConcurrentDictionary<string, (int Width, int Height)> _continuousResolvedDimensions =
        new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _continuousViewportThumbnailCts;
    private ContinuousImageItemSource? _continuousViewportSource;
    private ImageDisplayRange _continuousVisibleRange;
    private ImageDisplayRange _continuousPrefetchRange;
    private int _continuousDisplayGeometryVersion;
    [ObservableProperty] private ContinuousDisplayGeometrySnapshot? _continuousDisplayGeometrySnapshot;
    [ObservableProperty] private ImageDisplayGeometryIndex? _continuousDisplayGeometryIndex;
    [ObservableProperty] private ContinuousImageItemSource? _continuousImageItemSource;
    [ObservableProperty] private bool _isContinuousGeometryBuilding;

    // ==================== Thumbnail Zoom ====================
    [ObservableProperty] private double _thumbnailBaseWidth = 160.0;
    [ObservableProperty] private double _zoomTick = 1;

    public double GridThumbnailHeight =>
        WaterfallMode == "None"
            ? ThumbnailBaseWidth / Math.Max(0.01, AppSettings.ThumbnailAspectRatio)
            : double.NaN;

    public bool ShowAnyThumbnailText => ShowFileName || ShowTags || ShowOrientation;

    // ==================== Filters & Status ====================
    [ObservableProperty] private string _tagSearchText = string.Empty;
    [ObservableProperty] private string _currentTagFilter = string.Empty;
    [ObservableProperty] private ObservableCollection<TagCount> _tagSearchSuggestions = new();
    [ObservableProperty] private bool _isTagSearchPopupOpen;
    [ObservableProperty] private string _coTagFilterText = string.Empty;
    private enum TagSuggestionMode { None, FocusCoTags, TypedSuggestions, SearchResultCoTags }
    private readonly List<TagCount> _coTagSuggestionBase = new();
    private List<string> _coTagSuggestionFiles = new();
    private bool _coTagSuggestionBaseLoaded;
    private CancellationTokenSource? _tagSuggestionCts;
    private int _tagSuggestionVersion;
    private CancellationTokenSource? _coTagFilterCts;
    private readonly object _coTagFilterCtsSync = new();
    private int _coTagFilterVersion;
    private int _searchResultSuggestionVersion = -1;
    private TagSuggestionMode _tagSuggestionMode;
    private bool _isTagSearchInputFocused;
    private bool _suppressCoTagFilterChange;
    private bool _suppressTagSearchTextChange;

    [ObservableProperty] private string _statusText = "就绪";
    [ObservableProperty] private string _backgroundStatusText = string.Empty;
    [ObservableProperty] private string _loadedInfoText = string.Empty;
    [ObservableProperty] private bool _isShowingSearchResult;

    public bool IsSuggestionCoTagMode =>
        _tagSuggestionMode is TagSuggestionMode.FocusCoTags or TagSuggestionMode.SearchResultCoTags;

    public int GetCoTagState(string tagName) => _tagSearch.GetCoTagState(tagName);
    public string SearchBoxBorderColor => _tagSearch.SearchBoxBorderColor(TagSearchText);

    // ==================== Core Collaborators & Sub-Workspaces ====================
    private readonly PageManager _pageManager;
    private readonly ITagSearchEngine _tagSearch;
    private readonly IMessenger _messenger;
    private readonly IHashService? _hashService;
    private readonly ImageManager.Core.Services.IDispatcher _dispatcher;
    private readonly IVideoService? _videoService;
    private readonly RecognitionTagSyncService _recognitionTagSync;

    public AiWorkspaceDialogFactory AiWorkspace { get; }
    public BackgroundTaskCenterViewModel BackgroundTasks { get; }
    public MediaFileTransferCoordinator MediaTransfers { get; }
    public ImageTagCatalogCoordinator TagCatalog { get; }

    // ==================== Cache & Selection ====================
    private readonly ConcurrentDictionary<string, string> _phashCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ImageMeta> _metaCache = new(StringComparer.OrdinalIgnoreCase);
    [ObservableProperty] private ImageSortOrder _currentSortOrder = ImageSortOrder.FileNameAsc;
    [ObservableProperty] private ImageSortScope _currentSortScope = ImageSortScope.FolderGrouped;
    private int _folderViewRequestVersion;
    private int _sortRequestVersion;
    private CancellationTokenSource _sortCts = new();
    private CancellationTokenSource? _searchCts;
    private int _searchRequestVersion;
    private readonly SemaphoreSlim _hashGate = new(1, 1);
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private CancellationTokenSource? _hashCts;
    private CancellationTokenSource _folderWorkCts = new();
    private DispatcherTimer? _idleTimer;
    private DateTime _deferMaintenanceUntilUtc = DateTime.MinValue;
    private FileSystemWatcher? _folderWatcher;
    private CancellationTokenSource? _folderWatchDebounceCts;
    private int _resultNavigationVersion;
    private HashSet<string>? _pendingSelectionRestorePaths;
    private readonly HashSet<string> _selectedFilePaths = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource<bool>? _imagesUpdatedTcs;

    public IReadOnlyCollection<string> SelectedFilePaths => _selectedFilePaths;

    public bool IsFileSelected(string? filePath) =>
        !string.IsNullOrWhiteSpace(filePath) && _selectedFilePaths.Contains(filePath);

    public void ReplaceSelectedFiles(IEnumerable<string> filePaths)
    {
        var paths = filePaths.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
        _selectedFilePaths.Clear();
        foreach (var filePath in paths)
            _selectedFilePaths.Add(filePath);
        ApplySelectionToRealizedItems();
        QueueDetailsSelectionRefresh();
    }

    public void SetFileSelected(string filePath, bool selected)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        if (selected) _selectedFilePaths.Add(filePath);
        else _selectedFilePaths.Remove(filePath);
        ApplySelectionToRealizedItems();
        if (selected) _preferredDetailFilePath = filePath;
        QueueDetailsSelectionRefresh();
    }

    public IReadOnlyList<ImageViewItem> GetSelectedRealizedItems() =>
        Images.Where(item => IsFileSelected(item.FilePath)).ToList();

    public void ApplySelectionToRealizedItems()
    {
        foreach (var item in Images)
            item.IsSelected = IsFileSelected(item.FilePath);
        if (ContinuousImageItemSource is not null)
            foreach (var item in ContinuousImageItemSource.GetAllCachedItems())
                item.IsSelected = IsFileSelected(item.FilePath);
    }

    public MainWindowViewModel(
        ISettingsRepository settingsRepo,
        IFolderRepository folderRepo,
        IImageMetaRepository metaRepo,
        ITagRepository tagRepo,
        ICharacterTagSuppressionRepository characterTagSuppressionRepo,
        ISimilarImageService similarService,
        IDuplicateService duplicateService,
        IThumbnailCacheService thumbCache,
        PageManager pageManager,
        ITagSearchEngine tagSearch,
        IArtistEmbeddingStore artistStore,
        IChineseTagLibrary chineseLib,
        ICharacterEmbeddingStore characterStore,
        IMessenger messenger,
        ImageManager.Core.Services.IDispatcher dispatcher,
        IMediaMoveService? mediaMoveService = null,
        IVideoService? videoService = null,
        IHashService? hashService = null,
        IFolderDetailsService? folderDetailsService = null,
        IRegionSearchService? regionSearchService = null,
        IVirtualFolderRepository? virtualFolderRepository = null,
        IMediaRelinkService? mediaRelinkService = null,
        IFolderTreeCacheService? folderTreeCacheService = null,
        AiWorkspaceDialogFactory? aiWorkspace = null,
        BackgroundTaskCenterViewModel? backgroundTasks = null)
    {
        _settingsRepo = settingsRepo;
        _folderRepo = folderRepo;
        _metaRepo = metaRepo;
        _similarService = similarService;
        _regionSearchService = regionSearchService;
        VirtualFolderRepository = virtualFolderRepository;
        MediaRelinkService = mediaRelinkService;
        _thumbCache = thumbCache;
        _pageManager = pageManager;
        _pageManager.ConfigureSourceAvailability(PopulateMediaIdentity, RememberMediaAvailability);
        _tagSearch = tagSearch;
        _messenger = messenger;
        _dispatcher = dispatcher;
        _folderDetailsService = folderDetailsService;
        _videoService = videoService;
        _hashService = hashService;
        _folderTreeCache = folderTreeCacheService;

        DetailsPane = new DetailPaneViewModel(new DetailPaneDataLoader(_metaRepo, _thumbCache, folderDetailsService), dispatcher,
            source => !_pageManager.UseViewportLoading || _pageManager.IsViewportThumbnailPending(source));
        DetailsPane.ConfigureRatingEditor(CreateSingleRatingEditor);

        AiWorkspace = aiWorkspace ?? new AiWorkspaceDialogFactory(artistStore, characterStore, thumbCache);
        _recognitionTagSync = new RecognitionTagSyncService(
            characterTagSuppressionRepo,
            AiWorkspace.ArtistTagSuppressionRepository,
            artistStore,
            chineseLib,
            characterStore,
            thumbCache);
        TagCatalog = new ImageTagCatalogCoordinator(
            metaRepo: _metaRepo,
            tagRepo: tagRepo,
            tagSearch: _tagSearch,
            dispatcher: _dispatcher,
            recognitionSync: _recognitionTagSync,
            getDisplayedImages: () => Images,
            getContinuousCachedItems: () => ContinuousImageItemSource?.GetAllCachedItems() ?? [],
            getMaterializedThumbnailItems: GetMaterializedThumbnailItems,
            getActiveDetailFilePath: () => !DetailsPane.IsFolder ? DetailsPane.CurrentPath : null,
            refreshDetailsForFiles: paths => RefreshDetailsForFiles(paths),
            refreshTypedSuggestionsIfFocusedAsync: () =>
            {
                if (_isTagSearchInputFocused &&
                    _tagSuggestionMode == TagSuggestionMode.TypedSuggestions &&
                    !string.IsNullOrWhiteSpace(TagSearchText))
                {
                    return _dispatcher.InvokeAsync(() => UpdateTagSuggestions(TagSearchText));
                }
                return Task.CompletedTask;
            },
            invalidateCoTagSuggestionCache: InvalidateCoTagSuggestionCache);
        MediaTransfers = new MediaFileTransferCoordinator(
            mediaMoveService: mediaMoveService,
            metaRepo: _metaRepo,
            thumbCache: _thumbCache,
            folderDetailsService: _folderDetailsService,
            pageManager: _pageManager,
            getCurrentFolder: () => CurrentFolder,
            getShowAllSubfolders: () => ShowAllSubfolders,
            getIsShowingSearchResult: () => IsShowingSearchResult,
            getIsVirtualLocation: () => IsVirtualLocation,
            setStatusText: text => StatusText = text,
            suppressDeletedEvent: SuppressDeletedEvent,
            restoreDeletedEvent: RestoreDeletedEvent,
            removeFilesFromViewAsync: RemoveFilesFromViewAsync,
            refreshVirtualLocationAsync: () => RefreshVirtualLocationAsync(preserveState: true),
            refreshCurrentFolderFromDiskAsync: RefreshCurrentFolderFromDiskAsync,
            loadFolderPreserveCoverAsync: folder => LoadFolderAsync(folder, preserveCoverSelection: true),
            handleLocalFolderMovedAsync: (src, dst) => HandleLocalFolderMovedAsync(src, dst),
            refreshTagsAfterExternalWriteAsync: files => RefreshTagsAfterExternalWriteAsync(files));
        BackgroundTasks = backgroundTasks ?? new BackgroundTaskCenterViewModel(duplicateService, messenger, dispatcher);
        BackgroundTasks.AttachHost(
            getAppSettings: () => AppSettings,
            getCurrentFolder: () => CurrentFolder,
            getAllFiles: () => _allFiles,
            getThumbnailDecodeWidth: () => _pageManager.ThumbnailDecodeWidth,
            setStatusText: text => StatusText = text,
            setBackgroundStatusText: text => BackgroundStatusText = text,
            refreshTagsAfterWriteAsync: RefreshTagsAfterExternalWriteAsync,
            reloadCurrentFolderAfterDuplicatesAsync: () => LoadFolderAsync(CurrentFolder, preserveCoverSelection: true));

        _flattenedFolderTreeSource = new FlattenedTreeSource<FolderTreeNode>(
            node => node.Children,
            node => node.IsExpanded,
            node => node.Depth,
            (node, depth) => node.Depth = depth,
            FolderTreeNode.IsPlaceholderNode);
        _flattenedVirtualFolderTreeSource = new FlattenedTreeSource<VirtualFolderTreeNode>(
            node => node.Children,
            node => node.IsExpanded,
            node => node.Depth,
            (node, depth) => node.Depth = depth,
            node => node.IsPlaceholder,
            EnsureVirtualNodeChildrenSafe);
        _folderTreeIndex = new FolderTreeIndex(_folderTreeCache, _flattenedFolderTreeSource);
        _folderTreeIndex.Attach(_folderTree);
        _flattenedVirtualFolderTreeSource.SetRoots(VirtualFolderTree);

        _pageManager.PageChanged += args =>
        {
            Images = new ObservableCollection<ImageViewItem>(args.Items);
            _ = HydratePersonalRatingsAsync(args.Items);
            RestorePendingSelection(Images);
            ApplySelectionToRealizedItems();
            QueueDetailsSelectionRefresh();
            _isNavigating = true;
            CurrentPage = args.PageIndex;
            _isNavigating = false;
            LoadedInfoText = args.LoadedInfoText;
            RememberVirtualPage(args.PageIndex);
            _imagesUpdatedTcs?.TrySetResult(true);
        };
        _pageManager.ThumbnailRefreshRequested += RefreshContinuousViewportThumbnailsAfterZoom;

        messenger.Register<MainWindowViewModel, ImageManager.Core.Messages.TagSearchCompletedMessage>(this, (r, msg) =>
        {
            void PublishSearchCompletion()
            {
                if (IsRegionSearchActive || !ReferenceEquals(msg.ResultFiles, _tagSearch.SearchResultFiles)) return;
                if (_pendingTagSearchScope is not { } pending || pending.Version != Volatile.Read(ref _searchRequestVersion))
                    return;
                _searchScopeSnapshot = pending.Scope;
                InvalidateTagSuggestionRequest();
                _searchResultSuggestionVersion = _tagSuggestionVersion;
                SetCoTagFilterTextWithoutRefresh(string.Empty);
                _tagSuggestionMode = _tagSearch.IsSuggestionCoTagMode && msg.ResultFiles.Count > 0
                    ? TagSuggestionMode.SearchResultCoTags
                    : TagSuggestionMode.None;
                _coTagSuggestionBase.Clear();
                _coTagSuggestionBaseLoaded = false;
                _coTagSuggestionFiles = msg.ResultFiles.ToList();
                OnPropertyChanged(nameof(IsSuggestionCoTagMode));

                _ = ApplyTagSearchDisplayAsync();

                if (_tagSuggestionMode == TagSuggestionMode.SearchResultCoTags)
                    _ = _tagSearch.RefreshCurrentCoTagSuggestionsAsync();
            }
            if (Dispatcher.UIThread.CheckAccess()) PublishSearchCompletion();
            else _dispatcher.Post(PublishSearchCompletion);
        });

        messenger.Register<MainWindowViewModel, ImageManager.Core.Messages.TagSearchSuggestionsChangedMessage>(this, (r, msg) =>
        {
            _dispatcher.Post(() =>
            {
                if (!_tagSearch.IsSuggestionCoTagMode ||
                    _tagSuggestionMode != TagSuggestionMode.SearchResultCoTags ||
                    _tagSuggestionVersion != _searchResultSuggestionVersion)
                    return;

                _tagSuggestionMode = TagSuggestionMode.SearchResultCoTags;
                _coTagSuggestionBase.Clear();
                _coTagSuggestionBase.AddRange(msg.Suggestions);
                _coTagSuggestionBaseLoaded = true;
                _coTagSuggestionFiles = _tagSearch.SearchResultFiles.ToList();
                if (_isTagSearchInputFocused)
                {
                    if (string.IsNullOrWhiteSpace(CoTagFilterText))
                        PublishTagSuggestions(msg.Suggestions);
                    else
                        FilterCoTagSuggestions(CoTagFilterText);
                }
                OnPropertyChanged(nameof(IsSuggestionCoTagMode));
            });
        });

        messenger.Register<MainWindowViewModel, ImageManager.Core.Messages.CoTagCycledMessage>(this, (r, msg) =>
        {
            OnPropertyChanged(nameof(SearchBoxBorderColor));
        });

        messenger.Register<MainWindowViewModel, ImageManager.Core.Messages.CoTagModeExitedMessage>(this, (r, msg) =>
        {
            SetCoTagFilterTextWithoutRefresh(string.Empty);
            if (_tagSuggestionMode != TagSuggestionMode.TypedSuggestions)
                _tagSuggestionMode = TagSuggestionMode.None;
            _coTagSuggestionBase.Clear();
            _coTagSuggestionBaseLoaded = false;
            _coTagSuggestionFiles.Clear();
            OnPropertyChanged(nameof(SearchBoxBorderColor));
            OnPropertyChanged(nameof(IsSuggestionCoTagMode));
        });
    }

    public async Task InitializeAsync()
    {
        AppSettings = await _settingsRepo.LoadAsync();
        _pageManager.InitializeDecodeWidth(0);
        AppSettings.ImagesPerPage = ImagePaging.Clamp(AppSettings.ImagesPerPage);
        _pageManager.PageSize = AppSettings.ImagesPerPage;

        var diskCacheNeedsSync = !string.Equals(AppSettings.DiskCacheDirectory,
            App.CacheDirectoryPath, StringComparison.OrdinalIgnoreCase);
        if (diskCacheNeedsSync)
        {
            AppSettings.DiskCacheDirectory = App.CacheDirectoryPath;
            try { await _settingsRepo.SaveAsync(AppSettings); }
            catch (Exception ex) { AppLogger.Warn($"修复缓存目录设置失败: {ex.Message}"); }
        }
        _thumbCache.CacheDirectory = AppSettings.DiskCacheDirectory;

        var folders = await _folderRepo.GetAllAsync();
        var nodes = folders.Where(f => !f.IsArchived).Select(_folderTreeIndex.CreateRootNode).ToList();
        await Task.WhenAll(nodes.Select(n => n.EnsureExpanderVisibleAsync()));
        FolderTree = new ObservableCollection<FolderTreeNode>(nodes);

        SyncUISettingsFromAppData();
        await RefreshVirtualFolderTreeAsync();

        RunBackgroundSafe("initial-orphan-cleanup", CancellationToken.None, async _ =>
        {
            var orphanFolders = await _metaRepo.UnlinkOrphanFolderIdsAsync();
            if (orphanFolders > 0)
                AppLogger.Info($"ImageMeta orphan FolderId unlinked count={orphanFolders}");

            var unlinked = await _metaRepo.GetAllUnlinkedAsync();
            foreach (var m in unlinked)
                _thumbCache.InvalidateThumbnail(m.FilePath);
        });

        _ = RefreshTagCountsAsync();

        var virtualStartup = string.Equals(AppSettings.LastLocationKind, nameof(BrowseLocationKind.Virtual),
            StringComparison.OrdinalIgnoreCase);
        if (virtualStartup && AppSettings.LastVirtualFolderId is > 0 &&
            VirtualFolderRepository is { } virtualRepository)
        {
            var id = AppSettings.LastVirtualFolderId.Value;
            if (await Task.Run(() => virtualRepository.GetByIdAsync(id)) is not null)
            {
                await LoadVirtualLocationAsync(BrowseLocation.ForVirtual(id), preserveState: false, newLocation: false, default);
                if (IsVirtualLocation) return;
            }
        }

        if (!string.IsNullOrEmpty(AppSettings.LastFolder) && Directory.Exists(AppSettings.LastFolder))
        {
            await LoadFolderCoreAsync(AppSettings.LastFolder, null, null, CancellationToken.None, false, navigation: null);
            FolderTreeNode? expandedNode = null;
            if (FindImportedRoot(AppSettings.LastFolder) != null)
            {
                expandedNode = await ExpandAndHighlightFolderAsync(AppSettings.LastFolder, syncSelection: true);
                ClearSearchHighlight();
            }
            if (expandedNode == null)
            {
                var normalizedLast = NormalizePath(AppSettings.LastFolder);
                _isProgrammaticFolderSelection = true;
                SelectedFolderNode = FolderTree.FirstOrDefault(f =>
                    string.Equals(NormalizePath(f.Path), normalizedLast, StringComparison.OrdinalIgnoreCase));
                _isProgrammaticFolderSelection = false;
            }
        }
        else
        {
            StatusText = virtualStartup ? "未选择合集" : "未选择文件夹";
        }
    }

    public Task FlushFolderTreeCacheAsync() => _folderTreeCache?.FlushAsync() ?? Task.CompletedTask;

    public void ShutdownBackgroundWork()
    {
        BackgroundTasks.MarkShuttingDown();
        CancelFolderCardWork();
        ResetFolderCovers();
        _ = FlushFolderTreeCacheAsync();
        SuspendRegionSearch();
        ReleaseRegionModelLease();
        ShutdownDetailsPane();
        _automaticMaintenance.Dispose();
        CancelActiveBackgroundTasks();
        CancelDisplayFilter();
        InvalidateContinuousDisplayGeometry();
        StopWatchingCurrentFolder();
        _idleTimer?.Stop();
        _pageManager.CancelCurrentLoads();
        _folderWorkCts.Cancel();
        _sortCts.Cancel();
        _hashCts?.Cancel();
        _searchCts?.Cancel();
        InvalidateTagSuggestionRequest();
        _tagSearch.Dispose();
    }

    private bool IsFolderViewRequestCurrent(int requestVersion, string folderPath, bool showAllSubfolders) =>
        Volatile.Read(ref _folderViewRequestVersion) == requestVersion
        && string.Equals(CurrentFolder, folderPath, StringComparison.OrdinalIgnoreCase)
        && ShowAllSubfolders == showAllSubfolders;

    private async Task SortFilesAsync(
        List<string> files,
        ImageSortOrder order,
        bool showAllSubfolders,
        ImageSortScope sortScope,
        CancellationToken cancellationToken,
        MediaScopeSnapshot? mediaScope = null)
    {
        var snapshot = await BuildFileSortSnapshotAsync(
            files,
            showAllSubfolders,
            Volatile.Read(ref _fileListMutationVersion),
            useFolderQuery: false,
            cancellationToken, mediaScope).ConfigureAwait(false);
        await SortFilesAsync(files, order, showAllSubfolders, sortScope, snapshot, cancellationToken).ConfigureAwait(false);
    }

    private async Task SortFilesAsync(
        List<string> files,
        ImageSortOrder order,
        bool showAllSubfolders,
        ImageSortScope sortScope,
        FileSortSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        await Task.Run(() =>
        {
            var sorted = snapshot.SortPaths(
                files,
                order,
                showAllSubfolders && sortScope == ImageSortScope.FolderGrouped,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            files.Clear();
            files.AddRange(sorted);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FileSortSnapshot> SortFilesUsingCurrentSettingsAsync(
        List<string> files,
        bool showAllSubfolders,
        CancellationToken cancellationToken = default,
        MediaScopeSnapshot? mediaScope = null,
        BrowseLocation? destination = null)
    {
        var snapshotStopwatch = Stopwatch.StartNew();
        while (true)
        {
            var order = CurrentSortOrder;
            var scope = CurrentSortScope;
            var metadataVersion = Volatile.Read(ref _fileSortMetadataVersion);
            var snapshot = await BuildFileSortSnapshotAsync(
                files,
                showAllSubfolders,
                Volatile.Read(ref _fileListMutationVersion) + (destination is null ? 1 : 2),
                useFolderQuery: true,
                cancellationToken, mediaScope, destination).ConfigureAwait(false);
            PerfLogger.Log($"[SortPerf] metadata_snapshot_ms={snapshotStopwatch.ElapsedMilliseconds} count={files.Count}");
            var sortStopwatch = Stopwatch.StartNew();
            await SortFilesAsync(files, order, showAllSubfolders, scope, snapshot, cancellationToken).ConfigureAwait(false);
            PerfLogger.Log($"[SortPerf] sort_ms={sortStopwatch.ElapsedMilliseconds} count={files.Count}");
            if (order == CurrentSortOrder && scope == CurrentSortScope &&
                metadataVersion == Volatile.Read(ref _fileSortMetadataVersion))
                return snapshot;
        }
    }

    public Task SaveSettingsAsync() => Task.Run(() => _settingsRepo.SaveAsync(AppSettings));

    public async Task JumpToTagSearchAsync(string tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName)) return;
        TagSearchText = tagName.Trim();
        await SearchByTagCommand.ExecuteAsync(null);
    }

    internal void EnsureCharacterStoreLoaded() => _recognitionTagSync.EnsureCharacterStoreLoaded();

    // ==================== Sub-Workspace Forwarders ====================
    [RelayCommand]
    public Task DetectDuplicatesAsync(string targetDir, CancellationToken ct = default) =>
        BackgroundTasks.DetectDuplicatesAsync(targetDir, ct);

    public void CancelActiveBackgroundTasks()
    {
        SuspendRegionSearch();
        BackgroundTasks.CancelAll();
        MediaTransfers.CancelAll();
    }

    public static string FormatMoveBatchResult(MediaMoveBatchResult result, string targetDir) =>
        MediaMoveResultFormatter.Format(result, targetDir);

    public Task MoveFilesAsync(IReadOnlyList<string> filePaths, string targetDir, CancellationToken ct = default) =>
        MediaTransfers.MoveFilesAsync(filePaths, targetDir, ct);

    public Task<MediaMoveItemResult> MoveDirectoryAsync(string sourceDir, string targetParentDir, CancellationToken ct = default) =>
        MediaTransfers.MoveDirectoryAsync(sourceDir, targetParentDir, ct);

    public Task CopyFilesAsync(IReadOnlyList<string> filePaths, string targetDir, CancellationToken ct = default) =>
        MediaTransfers.CopyFilesAsync(filePaths, targetDir, ct);

    public Task DeleteFilesAsync(IEnumerable<string> filePaths, CancellationToken ct = default) =>
        MediaTransfers.DeleteFilesAsync(filePaths, ct);

    public void InvalidatePageCache() => _pageManager.InvalidateCache();
    public Task<RenameResult> RenameTagAsync(string oldName, string newName) => TagCatalog.RenameTagAsync(oldName, newName);
    public Task MergeTagsAsync(string oldName, string newName) => TagCatalog.MergeTagsAsync(oldName, newName);
    public Task RefreshTagCountsAsync(bool forceRefresh = false) => TagCatalog.RefreshTagCountsAsync(forceRefresh);
    public Task RefreshTagsAfterExternalWriteAsync(IEnumerable<string> affectedPaths, bool refreshCounts = true) =>
        TagCatalog.RefreshTagsAfterExternalWriteAsync(affectedPaths, refreshCounts);
    public List<TagCount> GetAllTagCounts() => TagCatalog.GetAllTagCounts();
    public List<TagCount> GetAllTagCountsSnapshot() => TagCatalog.GetAllTagCountsSnapshot();
    public Task DeleteTagFromAllImagesAsync(string tagName) => TagCatalog.DeleteTagFromAllImagesAsync(tagName);
    public Task RefreshImageTagsAsync(string filePath) => TagCatalog.RefreshImageTagsAsync(filePath);
    public Task SetImageTagsAsync(string filePath, List<string> tags) => TagCatalog.SetImageTagsAsync(filePath, tags);
    public Task AddTagToImageAsync(string filePath, string tag) => TagCatalog.AddTagToImageAsync(filePath, tag);
    public Task RemoveTagFromImageAsync(string filePath, string tag) => TagCatalog.RemoveTagFromImageAsync(filePath, tag);
    public Task AddTagToImagesBatchAsync(List<string> filePaths, string tag) => TagCatalog.AddTagToImagesBatchAsync(filePaths, tag);
    public Task RemoveTagFromImagesBatchAsync(List<string> filePaths, string tag) => TagCatalog.RemoveTagFromImagesBatchAsync(filePaths, tag);
    public Task ClearTagsFromImagesBatchAsync(List<string> filePaths) => TagCatalog.ClearTagsFromImagesBatchAsync(filePaths);
    public List<string> GetTagsForFile(string filePath) => TagCatalog.GetTagsForFile(filePath);
    public Task PreloadTagsForFilesAsync(List<string> paths) => TagCatalog.PreloadTagsForFilesAsync(paths);
    public void ClearTagCacheForPath(string filePath) => TagCatalog.ClearTagCacheForPath(filePath);
    public Task<List<string>> GetTagsForFileAsync(string filePath) => TagCatalog.GetTagsForFileAsync(filePath);
    public Task<Dictionary<string, List<string>>> EnsureTagsLoadedAsync(List<string> filePaths) => TagCatalog.EnsureTagsLoadedAsync(filePaths);
}
