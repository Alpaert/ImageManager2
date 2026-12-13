using ImageManager.App.Catalog.Duplicates;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.App.Recognition;

/// <summary>
/// Owns AI, vector-index, duplicate-workbench, and custom recognition-library dependencies and constructs their child ViewModels.
/// </summary>
public sealed class AiWorkspaceDialogFactory
{
    private readonly IArtistEmbeddingStore _artistStore;
    private readonly ICharacterEmbeddingStore _characterStore;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly ILibraryBuilderService? _libraryBuilderService;
    private readonly IAiRecommendService? _aiRecommendService;
    private readonly ITagMappingRepository? _tagMappingRepo;
    private readonly IVectorIndexService? _vectorIndexService;
    private readonly ISemanticEmbeddingService? _semanticEmbeddingService;
    private readonly IKaloscopeArtistService? _kaloscopeArtistService;
    private readonly IImageEmbeddingRepository? _imageEmbeddingRepo;
    private readonly IVectorStorageMaintenanceService? _vectorStorageMaintenance;
    private readonly IDuplicateWorkbenchService? _duplicateWorkbenchService;
    private readonly IDuplicateIgnoreRepository? _duplicateIgnoreRepository;
    private readonly IFolderRepository? _folderRepository;
    private readonly IVirtualFolderRepository? _virtualFolderRepository;
    private readonly ICharacterTagSuppressionRepository? _characterTagSuppressionRepo;
    private readonly IRecognitionFeedbackRepository? _recognitionFeedbackRepo;
    private readonly IRecognitionCalibrationService? _recognitionCalibrationService;
    private readonly IRecognitionDryRunService? _recognitionDryRunService;
    private int _releasingKaloscope;

    public AiWorkspaceDialogFactory(
        IArtistEmbeddingStore artistStore,
        ICharacterEmbeddingStore characterStore,
        IThumbnailCacheService thumbCache,
        ILibraryBuilderService? libraryBuilderService = null,
        IAiRecommendService? aiRecommendService = null,
        ITagMappingRepository? tagMappingRepo = null,
        IVectorIndexService? vectorIndexService = null,
        ISemanticEmbeddingService? semanticEmbeddingService = null,
        IKaloscopeArtistService? kaloscopeArtistService = null,
        IRecognitionLibraryRepository? recognitionLibraryRepository = null,
        IImageEmbeddingRepository? imageEmbeddingRepository = null,
        IArtistTagSuppressionRepository? artistTagSuppressionRepo = null,
        ICharacterTagSuppressionRepository? characterTagSuppressionRepo = null,
        IChineseTagLibrary? chineseLib = null,
        IVectorStorageMaintenanceService? vectorStorageMaintenance = null,
        IDuplicateWorkbenchService? duplicateWorkbenchService = null,
        IDuplicateIgnoreRepository? duplicateIgnoreRepository = null,
        IFolderRepository? folderRepository = null,
        IVirtualFolderRepository? virtualFolderRepository = null,
        IRecognitionFeedbackRepository? recognitionFeedbackRepo = null,
        IRecognitionCalibrationService? recognitionCalibrationService = null,
        IRecognitionDryRunService? recognitionDryRunService = null)
    {
        _artistStore = artistStore;
        _characterStore = characterStore;
        _thumbCache = thumbCache;
        _libraryBuilderService = libraryBuilderService;
        _aiRecommendService = aiRecommendService;
        _tagMappingRepo = tagMappingRepo;
        _vectorIndexService = vectorIndexService;
        _semanticEmbeddingService = semanticEmbeddingService;
        _kaloscopeArtistService = kaloscopeArtistService;
        RecognitionLibraryRepository = recognitionLibraryRepository;
        _imageEmbeddingRepo = imageEmbeddingRepository;
        _vectorStorageMaintenance = vectorStorageMaintenance;
        _duplicateWorkbenchService = duplicateWorkbenchService;
        _duplicateIgnoreRepository = duplicateIgnoreRepository;
        _folderRepository = folderRepository;
        _virtualFolderRepository = virtualFolderRepository;
        _characterTagSuppressionRepo = characterTagSuppressionRepo;
        _recognitionFeedbackRepo = recognitionFeedbackRepo;
        _recognitionCalibrationService = recognitionCalibrationService;
        _recognitionDryRunService = recognitionDryRunService;
        ArtistTagSuppressionRepository = artistTagSuppressionRepo;
        RecognitionTagSync = new RecognitionTagSyncService(
            characterTagSuppressionRepo,
            artistTagSuppressionRepo,
            artistStore,
            chineseLib,
            characterStore,
            thumbCache);
    }

    internal RecognitionTagSyncService RecognitionTagSync { get; }
    internal IArtistTagSuppressionRepository? ArtistTagSuppressionRepository { get; }
    public IRecognitionLibraryRepository? RecognitionLibraryRepository { get; }
    public bool HasLegacyArtistStoreDimensionMismatch => _artistStore?.IsLegacyDimensionMismatch == true;
    public int LoadedArtistStoreDimension => _artistStore?.LoadedEmbeddingDim ?? 0;

    public AiRecommendViewModel CreateAiRecommendViewModel() => new(
        _aiRecommendService ?? throw new InvalidOperationException("IAiRecommendService is not registered."),
        _tagMappingRepo ?? throw new InvalidOperationException("ITagMappingRepository is not registered."));

    public VectorIndexViewModel CreateVectorIndexViewModel() => new(
        _vectorIndexService ?? throw new InvalidOperationException("IVectorIndexService is not registered."),
        _semanticEmbeddingService ?? throw new InvalidOperationException("ISemanticEmbeddingService is not registered."));

    public VectorStorageHealthViewModel? CreateVectorStorageHealthViewModel(Func<Task>? onStorageChangedAsync = null) =>
        _vectorStorageMaintenance is not null
            ? new VectorStorageHealthViewModel(_vectorStorageMaintenance, onStorageChangedAsync)
            : null;

    public DuplicateReviewViewModel CreateDuplicateReviewViewModel(
        AppSettings appSettings,
        Func<Task> saveSettingsAsync,
        BrowseLocation? currentLocation,
        string? currentLocationName,
        Func<DuplicateDisposalResult, Task>? onLibraryMutatedAsync = null) => new(
        _duplicateWorkbenchService ?? throw new InvalidOperationException("IDuplicateWorkbenchService is not registered."),
        _duplicateIgnoreRepository ?? throw new InvalidOperationException("IDuplicateIgnoreRepository is not registered."),
        _folderRepository,
        _virtualFolderRepository,
        _thumbCache,
        appSettings,
        saveSettingsAsync,
        currentLocation,
        currentLocationName,
        onLibraryMutatedAsync);

    public async Task ReleaseKaloscopeSessionAsync(Action<string> setStatus)
    {
        if (Interlocked.CompareExchange(ref _releasingKaloscope, 1, 0) != 0)
            return;

        try
        {
            if (_kaloscopeArtistService is null)
            {
                setStatus("已释放 Kaloscope 3.0 显存会话");
                return;
            }

            setStatus("正在释放 Kaloscope 3.0 显存会话…");
            await Task.Run(() => _kaloscopeArtistService.ReleaseSession());
            setStatus("已释放 Kaloscope 3.0 显存会话");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Release Kaloscope session failed: {ex.Message}");
            setStatus($"释放 Kaloscope 3.0 显存会话失败: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _releasingKaloscope, 0);
        }
    }

    public async Task EnsureRecognitionStoreSyncedAsync(
        LibraryBuildTarget target,
        Action ensureCharacterStoreLoaded,
        CancellationToken ct = default)
    {
        if (target == LibraryBuildTarget.Character)
            await Task.Run(ensureCharacterStoreLoaded, ct);

        await CustomLibraryManagerViewModel.SyncStoreEntriesAsync(
            RecognitionLibraryRepository,
            target,
            _artistStore,
            _characterStore,
            ct);
    }

    public ArtistDbBuilderViewModel CreateArtistDbBuilderViewModel(
        AppSettings appSettings,
        LibraryBuildTarget target) => new(
        _libraryBuilderService,
        _artistStore,
        _kaloscopeArtistService,
        () => appSettings.KaloscopeBatchSize,
        () => appSettings.KaloscopeGpuMemLimitMb,
        () => appSettings.KaloscopeAutoReleaseSessionOnIdle)
    {
        Target = target
    };

    public CustomLibraryManagerViewModel CreateCustomLibraryManagerViewModel(
        AppSettings appSettings,
        Func<Task> saveSettingsAsync,
        Func<LibraryBuildTarget, CancellationToken, Task> runGlobalRematchAsync,
        Func<string, string, Task<RenameResult>> onRenameLibraryTagAsync,
        Func<string, Task> onJumpToTagSearchAsync,
        Func<Task> onTagsMutatedAsync,
        LibraryBuildTarget initialTab) => new(
        recognitionLibraryRepo: RecognitionLibraryRepository,
        libraryBuilderService: _libraryBuilderService,
        artistStore: _artistStore,
        characterStore: _characterStore,
        embeddingRepo: _imageEmbeddingRepo,
        kaloscopeArtistService: _kaloscopeArtistService,
        thumbCache: _thumbCache,
        appSettings: appSettings,
        saveSettingsAsync: saveSettingsAsync,
        runGlobalRematchAsync: runGlobalRematchAsync,
        onRenameLibraryTagAsync: onRenameLibraryTagAsync,
        onJumpToTagSearchAsync: onJumpToTagSearchAsync,
        onTagsMutatedAsync: onTagsMutatedAsync,
        artistTagSuppressionRepo: ArtistTagSuppressionRepository,
        initialTab: initialTab,
        characterTagSuppressionRepo: _characterTagSuppressionRepo,
        feedbackRepo: _recognitionFeedbackRepo,
        calibrationService: _recognitionCalibrationService,
        dryRunService: _recognitionDryRunService,
        virtualFolderRepo: _virtualFolderRepository);
}
