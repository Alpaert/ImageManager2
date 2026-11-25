using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Messages;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.AutoTag;

/// <summary>
/// Coordinates long-running background inference, prewarming, and duplicate detection tasks.
/// </summary>
public partial class BackgroundTaskCenterViewModel : ViewModelBase
{
    private readonly IDuplicateService _duplicateService;
    private readonly IMessenger _messenger;
    private readonly IDispatcher _dispatcher;
    private readonly ICharacterMatchingService? _characterMatchingService;
    private readonly IArtistMatchingService? _artistMatchingService;
    private readonly IMediaThumbnailPrewarmService? _mediaThumbnailPrewarmService;
    private readonly IVideoOriginalFrameCacheService? _videoOriginalFrameCacheService;
    private readonly IAutoTagOrchestrator? _autoTagOrchestrator;

    private readonly object _lock = new();
    private CancellationTokenSource? _characterMatchCts;
    private long _characterMatchOpId;
    private CancellationTokenSource? _artistMatchCts;
    private Task? _activeArtistMatchTask;
    private long _artistMatchOpId;
    private CancellationTokenSource? _duplicateDetectCts;
    private volatile bool _isShuttingDown;

    private Func<AppSettings> _getAppSettings = () => new AppSettings();
    private Func<string> _getCurrentFolder = () => string.Empty;
    private Func<List<string>> _getAllFiles = () => [];
    private Func<int> _getThumbnailDecodeWidth = () => 320;
    private Action<string> _setStatusText = _ => { };
    private Action<string> _setBackgroundStatusText = _ => { };
    private Func<IEnumerable<string>, bool, Task> _refreshTagsAfterWriteAsync = (_, _) => Task.CompletedTask;
    private Func<Task> _reloadCurrentFolderAfterDuplicatesAsync = () => Task.CompletedTask;

    [ObservableProperty] private bool _isAutoTagRunning;
    [ObservableProperty] private bool _isArtistMatchRunning;

    public BackgroundTaskCenterViewModel(
        IDuplicateService duplicateService,
        IMessenger messenger,
        IDispatcher dispatcher,
        ICharacterMatchingService? characterMatchingService = null,
        IArtistMatchingService? artistMatchingService = null,
        IMediaThumbnailPrewarmService? mediaThumbnailPrewarmService = null,
        IVideoOriginalFrameCacheService? videoOriginalFrameCacheService = null,
        IAutoTagOrchestrator? autoTagOrchestrator = null)
    {
        _duplicateService = duplicateService;
        _messenger = messenger;
        _dispatcher = dispatcher;
        _characterMatchingService = characterMatchingService;
        _artistMatchingService = artistMatchingService;
        _mediaThumbnailPrewarmService = mediaThumbnailPrewarmService;
        _videoOriginalFrameCacheService = videoOriginalFrameCacheService;
        _autoTagOrchestrator = autoTagOrchestrator;
    }

    internal void AttachHost(
        Func<AppSettings> getAppSettings, Func<string> getCurrentFolder, Func<List<string>> getAllFiles,
        Func<int> getThumbnailDecodeWidth, Action<string> setStatusText, Action<string> setBackgroundStatusText,
        Func<IEnumerable<string>, bool, Task> refreshTagsAfterWriteAsync, Func<Task> reloadCurrentFolderAfterDuplicatesAsync)
    {
        _getAppSettings = getAppSettings; _getCurrentFolder = getCurrentFolder; _getAllFiles = getAllFiles;
        _getThumbnailDecodeWidth = getThumbnailDecodeWidth; _setStatusText = setStatusText;
        _setBackgroundStatusText = setBackgroundStatusText;
        _refreshTagsAfterWriteAsync = refreshTagsAfterWriteAsync;
        _reloadCurrentFolderAfterDuplicatesAsync = reloadCurrentFolderAfterDuplicatesAsync;
    }

    private void CompleteWithStatus(string status) { _setBackgroundStatusText(""); _setStatusText(status); }

    public void MarkShuttingDown() => _isShuttingDown = true;

    public void CancelAll()
    {
        lock (_lock)
        {
            CancelSafely(_characterMatchCts);
            CancelSafely(_artistMatchCts);
            CancelSafely(_duplicateDetectCts);
        }
    }

    public void CancelArtistMatch()
    {
        lock (_lock) CancelSafely(_artistMatchCts);
    }

    public Task WaitForArtistMatchShutdownAsync(TimeSpan timeout)
    {
        Task? active;
        lock (_lock) active = _activeArtistMatchTask;
        return active is { IsCompleted: false } ? active.WaitAsync(timeout) : Task.CompletedTask;
    }

    [RelayCommand]
    private async Task StopAutoTag()
    {
        _setStatusText("正在停止自动打标...");
        if (_autoTagOrchestrator != null)
            await _autoTagOrchestrator.CancelAsync();
    }

    [RelayCommand]
    private void StopArtistMatch()
    {
        _setStatusText("正在停止 Kaloscope 画师识别…");
        CancelArtistMatch();
    }

    public async Task DetectDuplicatesAsync(string targetDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetDir)) return;
        var cts = ReplaceCts(ref _duplicateDetectCts, ct, out var token);
        _setStatusText("全局查重中...");
        try
        {
            var (exact, fuzzy) = await _duplicateService.DetectAndMoveDuplicatesAsync(_getAllFiles(), targetDir, token);
            if (token.IsCancellationRequested)
            {
                _setStatusText("查重已取消");
                return;
            }

            _setStatusText($"查重完成: 精确 {exact} 张, 模糊 {fuzzy} 张");
            if (!string.IsNullOrEmpty(_getCurrentFolder()))
                await _reloadCurrentFolderAfterDuplicatesAsync();
        }
        catch (OperationCanceledException) { _setStatusText("查重已取消"); }
        catch (Exception ex) { _setStatusText($"查重失败: {ex.Message}"); AppLogger.Error($"Duplicate detection failed: {ex}"); }
        finally { ReleaseCts(ref _duplicateDetectCts, cts); }
    }

    public async Task RunCharacterMatchAsync(string? folderPath, CancellationToken ct = default)
    {
        var currentOpId = Interlocked.Increment(ref _characterMatchOpId);
        var cts = ReplaceCts(ref _characterMatchCts, ct, out var token);
        if (_characterMatchingService == null) { _setStatusText("人物匹配服务不可用"); ReleaseCts(ref _characterMatchCts, cts); return; }

        _setStatusText(string.IsNullOrWhiteSpace(folderPath) ? "正在对全库已有向量重匹配人物标签…" : "正在匹配人物 Embedding...");
        var progressWrapper = new Progress<CharacterMatchProgress>(p =>
        {
            var progress = p.OperationId == 0 ? p with { OperationId = currentOpId } : p;
            if (progress.OperationId != currentOpId || Volatile.Read(ref _characterMatchOpId) != currentOpId) return;
            _setBackgroundStatusText($"人物 Embedding 匹配 {progress.ProcessedCount}/{progress.TotalCount} | 命中 {progress.MatchedCount} / 缺失 {progress.MissingVectorCount}");
        });

        try
        {
            var settings = _getAppSettings();
            var request = new CharacterMatchRequest(folderPath, Recursive: true, settings.CharacterMatchThreshold, Math.Clamp(settings.CharacterMaxMatchesPerImage, 1, 5));
            var result = await _characterMatchingService.MatchCharactersAsync(request, progressWrapper, token);
            if (Volatile.Read(ref _characterMatchOpId) != currentOpId) return;

            _setBackgroundStatusText("");
            if (result.Cancelled)
            {
                _setStatusText("人物 Embedding 匹配已取消");
                if (!_isShuttingDown && result.WrittenTagsCount > 0) await _refreshTagsAfterWriteAsync(Array.Empty<string>(), true);
            }
            else if (!string.IsNullOrEmpty(result.ErrorMessage)) { _setStatusText($"人物 Embedding 匹配失败: {result.ErrorMessage}"); }
            else
            {
                _setStatusText("人物 Embedding 匹配已计算完毕，正在刷新标签显示…");
                if (!_isShuttingDown) await _refreshTagsAfterWriteAsync(Array.Empty<string>(), true);
                if (Volatile.Read(ref _characterMatchOpId) == currentOpId)
                    _setStatusText($"人物 Embedding 匹配完成: 图片 {result.TotalImages}, 有向量 {result.WithEmbeddings}, 缺失 {result.MissingEmbeddings}, 命中 {result.MatchedCount}, 写入 {result.WrittenTagsCount}");
            }
        }
        catch (OperationCanceledException) { if (Volatile.Read(ref _characterMatchOpId) == currentOpId) CompleteWithStatus("人物 Embedding 匹配已取消"); }
        catch (Exception ex) { if (Volatile.Read(ref _characterMatchOpId) == currentOpId) { CompleteWithStatus($"人物 Embedding 匹配失败: {ex.Message}"); AppLogger.Error($"Character embedding match failed: {ex}"); } }
        finally { if (Volatile.Read(ref _characterMatchOpId) == currentOpId) ReleaseCts(ref _characterMatchCts, cts); }
    }

    public Task RunArtistMatchAsync(
        string? folderPath,
        ArtistMatchComputeMode computeMode,
        bool recursive = true,
        CancellationToken ct = default)
    {
        var task = RunArtistMatchCoreAsync(folderPath, computeMode, recursive, ct);
        lock (_lock)
        {
            if (!task.IsCompleted)
                _activeArtistMatchTask = task;
        }
        return task;
    }

    private async Task RunArtistMatchCoreAsync(
        string? folderPath,
        ArtistMatchComputeMode computeMode,
        bool recursive,
        CancellationToken ct)
    {
        if (_artistMatchingService == null)
        {
            _setStatusText("Kaloscope 画师识别服务不可用");
            return;
        }

        var currentOpId = Interlocked.Increment(ref _artistMatchOpId);
        var cts = ReplaceCts(ref _artistMatchCts, ct, out var token);
        IsArtistMatchRunning = true;
        var scopeLabel = string.IsNullOrWhiteSpace(folderPath) ? "全库" : "文件夹";
        _setStatusText($"正在执行 Kaloscope 3.0 画师识别（{scopeLabel}）…");
        int lastWritten = 0, uiRefreshInFlight = 0;
        long lastUiRefreshTicks = 0, refreshIntervalTicks = Stopwatch.Frequency * 3;
        var progressWrapper = new Progress<ArtistMatchProgress>(p =>
        {
            if (_isShuttingDown) return;
            var progress = p.OperationId == 0 ? p with { OperationId = currentOpId } : p;
            if (progress.OperationId != currentOpId || Volatile.Read(ref _artistMatchOpId) != currentOpId)
                return;

            _setBackgroundStatusText($"Kaloscope 画师识别 {progress.ProcessedCount}/{progress.TotalCount} | 新算 {progress.ComputedCount} 缓存 {progress.CachedHitCount} | 自训练 {progress.MatchedSelfTrainedCount} 内置 {progress.MatchedBuiltInCount}");
            if (computeMode != ArtistMatchComputeMode.RematchCachedOnly && progress.WrittenTagsCount > lastWritten)
            {
                lastWritten = progress.WrittenTagsCount;
                var now = Stopwatch.GetTimestamp();
                var prevTicks = Interlocked.Read(ref lastUiRefreshTicks);
                if ((prevTicks == 0 || now - prevTicks >= refreshIntervalTicks) &&
                    Interlocked.CompareExchange(ref uiRefreshInFlight, 1, 0) == 0)
                {
                    _ = RefreshTagsThrottledAsync();
                }
            }
        });

        async Task RefreshTagsThrottledAsync()
        {
            try
            {
                if (_isShuttingDown || Volatile.Read(ref _artistMatchOpId) != currentOpId)
                    return;
                await _refreshTagsAfterWriteAsync(Array.Empty<string>(), false);
            }
            catch (Exception ex) { AppLogger.Warn($"画师识别中途刷新标签失败: {ex.Message}"); }
            finally
            {
                Interlocked.Exchange(ref lastUiRefreshTicks, Stopwatch.GetTimestamp());
                Interlocked.Exchange(ref uiRefreshInFlight, 0);
            }
        }

        try
        {
            var settings = _getAppSettings();
            var request = new ArtistMatchRequest(
                FolderPath: folderPath,
                Recursive: recursive,
                ComputeMode: computeMode,
                SimilarityThreshold: settings.KaloscopeArtistSimilarityThreshold,
                MarginThreshold: settings.KaloscopeArtistMarginThreshold,
                EnableBuiltInFallback: settings.KaloscopeEnableBuiltInFallback,
                BuiltInProbThreshold: settings.KaloscopeBuiltInProbThreshold,
                BatchSize: Math.Clamp(settings.KaloscopeBatchSize, 1, 8),
                GpuMemLimitMb: settings.KaloscopeGpuMemLimitMb > 0 ? settings.KaloscopeGpuMemLimitMb : 2048,
                AutoReleaseSessionAfterRun: settings.KaloscopeAutoReleaseSessionOnIdle);

            var result = await _artistMatchingService.MatchArtistsAsync(request, progressWrapper, token);
            if (Volatile.Read(ref _artistMatchOpId) != currentOpId) return;

            _setBackgroundStatusText("");
            if (result.Cancelled)
            {
                _setStatusText($"Kaloscope 画师识别已取消（新算 {result.ComputedCount} / 缓存 {result.CachedHitCount} / 写入 {result.WrittenTagsCount}）");
                if (!_isShuttingDown && (result.WrittenTagsCount > 0 || result.ComputedCount > 0 || result.CachedHitCount > 0))
                    await _refreshTagsAfterWriteAsync(Array.Empty<string>(), true);
            }
            else if (!string.IsNullOrEmpty(result.ErrorMessage))
            {
                _setStatusText($"Kaloscope 画师识别失败: {result.ErrorMessage}");
            }
            else
            {
                var missingSuffix = result.MissingCacheCount > 0 ? $", 缺缓存 {result.MissingCacheCount}" : string.Empty;
                var failSuffix = result.FailedCount > 0 ? $", 失败 {result.FailedCount}" : string.Empty;
                _setStatusText("Kaloscope 画师识别已计算完毕，正在刷新标签显示…");
                if (!_isShuttingDown)
                    await _refreshTagsAfterWriteAsync(Array.Empty<string>(), true);
                if (Volatile.Read(ref _artistMatchOpId) == currentOpId)
                    _setStatusText($"Kaloscope 画师识别完成: 图片 {result.TotalImages}, 新算 {result.ComputedCount}, 缓存 {result.CachedHitCount}{missingSuffix}, 自训练 {result.MatchedSelfTrainedCount}, 内置 {result.MatchedBuiltInCount}, 写入 {result.WrittenTagsCount}{failSuffix}");
            }
        }
        catch (OperationCanceledException) { if (Volatile.Read(ref _artistMatchOpId) == currentOpId) CompleteWithStatus("Kaloscope 画师识别已取消"); }
        catch (Exception ex) { if (Volatile.Read(ref _artistMatchOpId) == currentOpId) { CompleteWithStatus($"Kaloscope 画师识别失败: {ex.Message}"); AppLogger.Error($"Kaloscope artist match failed: {ex}"); } }
        finally
        {
            if (Volatile.Read(ref _artistMatchOpId) == currentOpId) IsArtistMatchRunning = false;
            lock (_lock)
            {
                if (_artistMatchCts == cts) { _artistMatchCts?.Dispose(); _artistMatchCts = null; _activeArtistMatchTask = null; }
            }
        }
    }

    public async Task<MediaThumbnailPrewarmResult?> PrewarmMediaThumbnailsAsync(
        IReadOnlyList<string> paths,
        IProgress<MediaThumbnailPrewarmProgress>? progress,
        CancellationToken token) =>
        _mediaThumbnailPrewarmService == null
            ? null
            : await _mediaThumbnailPrewarmService.PrewarmAsync(paths, _getThumbnailDecodeWidth(), progress, token);

    public async Task PrewarmVideoOriginalFramesAsync(List<string> videos, CancellationToken token)
    {
        if (videos.Count == 0)
        {
            _setStatusText("文件夹及子文件夹无视频");
            _setBackgroundStatusText("");
            return;
        }
        if (_videoOriginalFrameCacheService == null) return;

        int existing = 0, generated = 0, failed = 0;
        var missingVideos = new List<string>();
        _setStatusText($"正在检查 {videos.Count} 个视频的原始帧缓存...");
        _setBackgroundStatusText($"视频原始帧检查 0/{videos.Count}");
        for (var i = 0; i < videos.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (_videoOriginalFrameCacheService.Exists(videos[i])) existing++;
            else missingVideos.Add(videos[i]);
            if ((i + 1) % 100 == 0 || i + 1 == videos.Count)
                _setBackgroundStatusText($"视频原始帧检查 {i + 1}/{videos.Count} | 已有 {existing} / 缺失 {missingVideos.Count}");
        }

        var missing = missingVideos.Count;
        _setStatusText($"视频原始帧: 总数 {videos.Count}, 已有 {existing}, 缺失 {missing}");
        _setBackgroundStatusText(missing == 0 ? "" : $"视频原始帧生成 0/{missing} | 已有 {existing} / 新增 0 / 失败 0");
        if (missing == 0) return;

        for (var i = 0; i < missingVideos.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            VideoOriginalFrameResult result;
            try
            {
                result = await _videoOriginalFrameCacheService.EnsureAsync(missingVideos[i], token, cancelExtractionOnCancellation: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { result = new VideoOriginalFrameResult(false, false, null, ex.Message); }

            if (result.Success) { if (!result.AlreadyExisted) generated++; }
            else { failed++; AppLogger.Warn($"VideoOriginalFrames batch failed file={missingVideos[i]} error={result.Error}"); }
            _setBackgroundStatusText($"视频原始帧生成 {i + 1}/{missing} | 已有 {existing} / 新增 {generated} / 失败 {failed}");
        }
        _setStatusText($"视频原始帧预生成完成: 总数 {videos.Count}, 已有 {existing}, 新增 {generated}, 失败 {failed}");
    }

    public async Task RunAutoTagAsync(long? folderDbId, string? folderPath, List<string>? filePaths, bool recursive)
    {
        if (_autoTagOrchestrator == null) return;
        var msgToken = new object();
        var terminalMessage = 0;
        _messenger?.Register<AutoTagProgressMessage>(msgToken, (_, m) =>
        {
            if (m.Phase is "Done" or "Stopped" or "Error")
                Interlocked.Exchange(ref terminalMessage, 1);
            _dispatcher.Post(() => _setStatusText(m.StatusText));
        });

        try
        {
            var settings = _getAppSettings();
            _autoTagOrchestrator.Configure(
                (TagMode)settings.TagMode, settings.SingleModelMinConfidence, 75,
                settings.EnsemblePixaiMinConfidence, settings.ArtistMatchThreshold,
                settings.EnableCharacterRecognition, settings.CharacterMatchThreshold,
                settings.CharacterMaxMatchesPerImage, settings.DeepSeekApiKey);
            _autoTagOrchestrator.ConfigureKaloscope(new KaloscopeAutoTagOptions(
                Enabled: settings.EnableKaloscopeAutoTagIntegration,
                ArtistSimilarityThreshold: settings.KaloscopeArtistSimilarityThreshold,
                ArtistMarginThreshold: settings.KaloscopeArtistMarginThreshold,
                EnableBuiltInFallback: settings.KaloscopeEnableBuiltInFallback,
                BuiltInProbThreshold: settings.KaloscopeBuiltInProbThreshold,
                GpuMemLimitMb: settings.KaloscopeGpuMemLimitMb,
                AutoReleaseSessionOnIdle: settings.KaloscopeAutoReleaseSessionOnIdle));

            _setStatusText("正在准备自动打标...");
            if (folderDbId.HasValue && !string.IsNullOrEmpty(folderPath))
                await _autoTagOrchestrator.RunFolderAsync(folderDbId.Value, folderPath, recursive);
            else
                await _autoTagOrchestrator.RunSelectedImagesAsync(filePaths ?? new List<string>());

            var processed = _autoTagOrchestrator.LastProcessedPaths?.ToList() ?? new List<string>();
            if (processed.Count > 0)
            {
                await _refreshTagsAfterWriteAsync(processed, true);
                AppLogger.Info($"AutoTag tag counts refreshed processed={processed.Count}");
            }

            if (Volatile.Read(ref terminalMessage) == 0)
            {
                var total = filePaths?.Count ?? 0;
                _setStatusText(_autoTagOrchestrator.LastRunCancelled
                    ? "自动打标已停止"
                    : processed.Count > 0
                        ? $"打标完成 ({processed.Count}/{(total > 0 ? total : processed.Count)} 张)"
                        : _autoTagOrchestrator.LastPreparationFailed > 0
                            ? $"打标完成（准备失败 {_autoTagOrchestrator.LastPreparationFailed} 张，跳过 {_autoTagOrchestrator.LastSkippedCount} 张）"
                            : $"打标完成（跳过 {_autoTagOrchestrator.LastSkippedCount} 张）");
            }
        }
        finally
        {
            if (_messenger != null)
            {
                try { _messenger.Unregister<AutoTagProgressMessage>(msgToken); }
                catch (Exception ex) { AppLogger.Warn($"AutoTag unregister failed: {ex.Message}"); }
            }
        }
    }

    private CancellationTokenSource ReplaceCts(ref CancellationTokenSource? field, CancellationToken ct, out CancellationToken token)
    {
        lock (_lock)
        {
            field?.Cancel();
            field?.Dispose();
            var cts = ct.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
            field = cts;
            token = cts.Token;
            return cts;
        }
    }

    private void ReleaseCts(ref CancellationTokenSource? field, CancellationTokenSource cts)
    {
        lock (_lock)
        {
            if (field == cts)
            {
                field?.Dispose();
                field = null;
            }
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
