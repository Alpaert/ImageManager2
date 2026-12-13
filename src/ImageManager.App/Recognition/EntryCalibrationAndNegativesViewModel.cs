using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Converters;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Services;

namespace ImageManager.App.Recognition;

/// <summary>
/// Child ViewModel for the right-hand "阈值校准与负样本" panel inside <c>CustomLibraryManagerWindow</c>.
/// Coordinates per-entry LOO threshold calibration, Three-Lock Guarded Negative Cache configuration,
/// full-library dry-run impact preview, and delegates visual suppressed-sample review to <see cref="SuppressedVm"/>.
/// </summary>
public sealed partial class EntryCalibrationAndNegativesViewModel : ObservableObject, IDisposable
{
    private readonly IRecognitionFeedbackRepository? _feedbackRepo;
    private readonly IRecognitionCalibrationService? _calibrationService;
    private readonly IRecognitionDryRunService? _dryRunService;
    private readonly IThumbnailCacheService? _thumbCache;
    private readonly Func<LibraryBuildTarget, double> _getGlobalThreshold;
    private readonly Func<double> _getArtistMarginThreshold;
    private readonly Func<bool> _getArtistEnableBuiltInFallback;
    private readonly Func<double> _getArtistBuiltInProbThreshold;
    private readonly Func<int> _getCharacterMaxMatches;
    private readonly Func<long?, Task>? _onReloadLibraryAsync;
    private readonly Func<Task>? _onTagsMutatedAsync;
    private readonly Action<string>? _setParentStatus;
    private readonly Func<string, Task>? _reportErrorAsync;

    private EntryListItemViewModel? _currentEntry;
    private IReadOnlyList<RecognitionEntrySummary> _sameTargetEntries = [];
    private EntryCalibrationAnalysis? _analysis;
    private DryRunImpactReport? _dryRunReport;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _thumbCts;
    private bool _suppressDraftUpdates;
    private bool _disposed;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isBuilt;
    [ObservableProperty] private string _looSummaryText = "选择条目后自动分析正样本分布";
    [ObservableProperty] private string _suggestedReasonText = string.Empty;
    [ObservableProperty] private double? _suggestedThreshold;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(EffectiveThresholdText), nameof(Lock1SummaryText), nameof(Lock3SummaryText))]
    private bool _useCustomThreshold;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(EffectiveThresholdText), nameof(Lock1SummaryText), nameof(Lock3SummaryText))]
    private double _customThresholdValue = 0.62;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Lock3SummaryText))]
    private bool _negativeCacheEnabled;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Lock3SummaryText))]
    private double _negativeMarginDelta = RecognitionEntryFeedbackConfig.DefaultNegativeMarginDelta;

    [ObservableProperty] private string _lock2SummaryText = "锁 2 防毒过滤：暂无抑制样本";
    [ObservableProperty] private string _globalThresholdHintText = string.Empty;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy), nameof(CanRunDryRun), nameof(CanApply))]
    private bool _isPreviewing;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy), nameof(CanRunDryRun), nameof(CanApply))]
    private bool _isApplying;

    [ObservableProperty] private bool _hasDryRunReport;
    [ObservableProperty] private string _dryRunSummaryHeadline = string.Empty;
    [ObservableProperty] private string _dryRunSubHeadline = string.Empty;
    [ObservableProperty] private int _dryRunBucketIndex;
    [ObservableProperty] private string _dryRunEmptyText = string.Empty;
    [ObservableProperty] private bool _isDryRunBucketEmpty;
    [ObservableProperty] private string _statusBannerText = string.Empty;

    public EntrySuppressedSamplesViewModel SuppressedVm { get; }
    public ObservableCollection<DryRunAffectedItemViewModel> VisibleDryRunItems { get; } = new();

    public IReadOnlyList<string> GetActiveDryRunPaths()
    {
        if (_dryRunReport == null)
            return Array.Empty<string>();

        var source = DryRunBucketIndex == 0 ? _dryRunReport.ToRevokePreview : _dryRunReport.ToAddPreview;
        return source.Select(i => i.FilePath).ToList();
    }

    public Func<PromoteSuppressedRequest, Task<PromoteSuppressedDecision?>>? OnPromptPromoteSuppressedAsync
    {
        get => SuppressedVm.OnPromptPromoteSuppressedAsync;
        set => SuppressedVm.OnPromptPromoteSuppressedAsync = value;
    }

    public bool IsServiceAvailable => _calibrationService != null && _feedbackRepo != null && _dryRunService != null;
    public bool HasSuggestedThreshold => SuggestedThreshold.HasValue;
    public string ApplySuggestedButtonText => SuggestedThreshold.HasValue
        ? $"采用建议值 ({SuggestedThreshold.Value:0.00})"
        : "采用建议值";

    public bool IsBusy => IsPreviewing || IsApplying;
    public bool CanRunDryRun => IsServiceAvailable && _currentEntry != null && IsBuilt && !IsBusy;
    public bool CanApply => IsServiceAvailable && _currentEntry != null && !IsBusy;
    public bool IsRevokeBucketActive => DryRunBucketIndex == 0;
    public bool IsAddBucketActive => DryRunBucketIndex == 1;

    public string RevokeTabText => _dryRunReport != null
        ? $"将撤销的命中图 ({_dryRunReport.TotalToRevokeCount})"
        : "将撤销的命中图 (0)";

    public string AddTabText => _dryRunReport != null
        ? $"将新增的命中图 ({_dryRunReport.TotalToAddCount})"
        : "将新增的命中图 (0)";

    public string EffectiveThresholdText
    {
        get
        {
            double eff = GetEffectiveThreshold();
            return UseCustomThreshold
                ? $"当前生效：独立阈值 {eff:0.00}（仅影响此条目）"
                : $"当前生效：沿用全局阈值 {eff:0.00}";
        }
    }

    public string Lock1SummaryText
    {
        get
        {
            double eff = GetEffectiveThreshold();
            double grayUpper = _analysis != null
                ? RecognitionFeedbackEvaluator.ComputeGrayZoneUpperBound(_analysis.LooStats, eff)
                : Math.Clamp(eff + 0.10, 0.50, 0.95);
            return $"锁 1 高分豁免：s+ ≥ {grayUpper:0.00} 的高置信图 100% 免检，绝不误杀";
        }
    }

    public string Lock3SummaryText => NegativeCacheEnabled
        ? $"锁 3 相对余量：仅对灰区图且 s- > s+ + {NegativeMarginDelta:0.00} 时拦截"
        : "锁 3 相对余量：当前未启用负缓存（仅按独立/全局阈值判定）";

    public EntryCalibrationAndNegativesViewModel(
        IRecognitionFeedbackRepository? feedbackRepo,
        IRecognitionCalibrationService? calibrationService,
        IRecognitionDryRunService? dryRunService,
        IRecognitionLibraryRepository? libraryRepo,
        IThumbnailCacheService? thumbCache,
        Func<LibraryBuildTarget, double> getGlobalThreshold,
        Func<double> getArtistMarginThreshold,
        Func<bool> getArtistEnableBuiltInFallback,
        Func<double> getArtistBuiltInProbThreshold,
        Func<int> getCharacterMaxMatches,
        Func<long?, Task>? onReloadLibraryAsync = null,
        Func<Task>? onTagsMutatedAsync = null,
        Action<string>? setParentStatus = null,
        Func<string, Task>? reportErrorAsync = null)
    {
        _feedbackRepo = feedbackRepo;
        _calibrationService = calibrationService;
        _dryRunService = dryRunService;
        _thumbCache = thumbCache;
        _getGlobalThreshold = getGlobalThreshold;
        _getArtistMarginThreshold = getArtistMarginThreshold;
        _getArtistEnableBuiltInFallback = getArtistEnableBuiltInFallback;
        _getArtistBuiltInProbThreshold = getArtistBuiltInProbThreshold;
        _getCharacterMaxMatches = getCharacterMaxMatches;
        _onReloadLibraryAsync = onReloadLibraryAsync;
        _onTagsMutatedAsync = onTagsMutatedAsync;
        _setParentStatus = setParentStatus;
        _reportErrorAsync = reportErrorAsync;

        SuppressedVm = new EntrySuppressedSamplesViewModel(
            feedbackRepo: feedbackRepo,
            libraryRepo: libraryRepo,
            thumbCache: thumbCache,
            onSyncPublishedConfigIfEnabledAsync: SyncPublishedConfigIfNegativeCacheEnabledAsync,
            onReloadLibraryAsync: onReloadLibraryAsync,
            onRefreshCurrentEntryAsync: () => LoadForEntryAsync(_currentEntry, _sameTargetEntries),
            setStatusBanner: msg => StatusBannerText = msg,
            setParentStatus: setParentStatus,
            reportErrorAsync: reportErrorAsync);
    }

    public async Task LoadForEntryAsync(
        EntryListItemViewModel? entry,
        IReadOnlyList<RecognitionEntrySummary> sameTargetEntries,
        CancellationToken externalCt = default)
    {
        CancelPendingLoads();
        _currentEntry = entry;
        _sameTargetEntries = sameTargetEntries;
        _dryRunReport = null;
        HasDryRunReport = false;
        VisibleDryRunItems.Clear();
        StatusBannerText = string.Empty;

        if (entry == null || _calibrationService == null)
        {
            _analysis = null;
            IsBuilt = false;
            SuppressedVm.BindAnalysis(null, sameTargetEntries, null);
            LooSummaryText = "选择条目后自动分析正样本分布";
            SuggestedThreshold = null;
            SuggestedReasonText = string.Empty;
            NotifyDynamicProperties();
            return;
        }

        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _loadCts.Token;
        IsLoading = true;
        IsBuilt = entry.IsBuilt;
        NotifyDynamicProperties();

        try
        {
            double globalThr = _getGlobalThreshold(entry.Target);
            GlobalThresholdHintText = $"当前全局阈值：{globalThr:0.00}";

            var analysis = await _calibrationService.AnalyzeEntryAsync(entry.Id, globalThr, ct);
            if (_disposed || ct.IsCancellationRequested || _currentEntry?.Id != entry.Id)
                return;

            _analysis = analysis;
            ApplyAnalysisToView(analysis, globalThr);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusBannerText = $"加载校准分析失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
            NotifyDynamicProperties();
        }
    }

    private void ApplyAnalysisToView(EntryCalibrationAnalysis? analysis, double globalThr)
    {
        SuppressedVm.BindAnalysis(_currentEntry, _sameTargetEntries, analysis);
        if (analysis == null)
            return;

        IsBuilt = analysis.IsBuilt;
        SuggestedThreshold = analysis.SuggestedThreshold;
        SuggestedReasonText = analysis.SuggestedThresholdReason;

        LooSummaryText = analysis.LooStats.HasEnoughSamples
            ? $"正样本留一自测（已缓存向量 {analysis.CachedPositiveSamples}/{analysis.TotalPositiveSamples} 张）：" +
              $"P05={analysis.LooStats.P05:0.00} · P10={analysis.LooStats.P10:0.00} · " +
              $"中位={analysis.LooStats.Median:0.00} · P80={analysis.LooStats.P80:0.00}"
            : $"已缓存正样本向量 {analysis.CachedPositiveSamples}/{analysis.TotalPositiveSamples} 张（满 3 张可自动计算留一分布与建议阈值）";

        Lock2SummaryText =
            $"锁 2 防毒过滤：可用负样本 {analysis.ActiveNegativeCount} 张 · 自动跳过近似正图 {analysis.AutoExcludedLeakCount} 张（防毒线 ≥ {analysis.ComputedLeakGuardThreshold:0.00}）· 手动排除 {analysis.ManuallyExcludedCount} 张";

        _suppressDraftUpdates = true;
        UseCustomThreshold = analysis.Config.CustomThreshold.HasValue;
        CustomThresholdValue = analysis.Config.CustomThreshold
            ?? analysis.SuggestedThreshold
            ?? globalThr;
        NegativeCacheEnabled = analysis.Config.NegativeCacheEnabled;
        NegativeMarginDelta = analysis.Config.NegativeMarginDelta;
        _suppressDraftUpdates = false;

        NotifyDynamicProperties();
    }

    private async Task SyncPublishedConfigIfNegativeCacheEnabledAsync()
    {
        if (_currentEntry == null || _calibrationService == null || !NegativeCacheEnabled)
            return;

        await _calibrationService.SaveAndPublishEntryConfigAsync(
            _currentEntry.Id,
            _getGlobalThreshold(_currentEntry.Target),
            UseCustomThreshold ? CustomThresholdValue : null,
            NegativeCacheEnabled,
            NegativeMarginDelta);
    }

    partial void OnUseCustomThresholdChanged(bool value) { if (!_suppressDraftUpdates) InvalidateStaleDryRunBanner(); }
    partial void OnCustomThresholdValueChanged(double value) { if (!_suppressDraftUpdates) InvalidateStaleDryRunBanner(); }
    partial void OnNegativeCacheEnabledChanged(bool value) { if (!_suppressDraftUpdates) InvalidateStaleDryRunBanner(); }
    partial void OnNegativeMarginDeltaChanged(double value) { if (!_suppressDraftUpdates) InvalidateStaleDryRunBanner(); }

    partial void OnDryRunBucketIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsRevokeBucketActive));
        OnPropertyChanged(nameof(IsAddBucketActive));
        RebuildVisibleDryRunItems();
    }

    private void InvalidateStaleDryRunBanner()
    {
        if (HasDryRunReport)
            StatusBannerText = "参数已修改，建议重新点击「全库影响预览」核对变化后再应用。";
    }

    private double GetEffectiveThreshold()
    {
        double globalThr = _currentEntry != null ? _getGlobalThreshold(_currentEntry.Target) : 0.62;
        return UseCustomThreshold
            ? Math.Clamp(CustomThresholdValue, RecognitionFeedbackEvaluator.MinCustomThreshold, RecognitionFeedbackEvaluator.MaxCustomThreshold)
            : globalThr;
    }

    [RelayCommand]
    private void ApplySuggestedThreshold()
    {
        if (!SuggestedThreshold.HasValue)
            return;
        UseCustomThreshold = true;
        CustomThresholdValue = SuggestedThreshold.Value;
        StatusBannerText = $"已填入建议阈值 {SuggestedThreshold.Value:0.00}，可点击「全库影响预览」确认效果。";
    }

    [RelayCommand]
    private void ResetToGlobalThreshold()
    {
        UseCustomThreshold = false;
        if (_currentEntry != null)
            CustomThresholdValue = _getGlobalThreshold(_currentEntry.Target);
        StatusBannerText = "已切换为沿用全局阈值。";
    }

    [RelayCommand]
    private void SwitchDryRunBucket(string bucket) =>
        DryRunBucketIndex = string.Equals(bucket, "add", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

    [RelayCommand]
    private async Task RunDryRunPreviewAsync()
    {
        if (!CanRunDryRun || _currentEntry == null || _dryRunService == null)
            return;

        CancelDryRun();
        _previewCts = new CancellationTokenSource();
        var ct = _previewCts.Token;

        IsPreviewing = true;
        StatusBannerText = "正在纯 CPU 扫描全库缓存向量（零显卡占用，不改任何标签）…";
        try
        {
            var req = new DryRunImpactRequest(
                EntryId: _currentEntry.Id,
                GlobalThreshold: _getGlobalThreshold(_currentEntry.Target),
                GlobalArtistMarginThreshold: _getArtistMarginThreshold(),
                ArtistEnableBuiltInFallback: _getArtistEnableBuiltInFallback(),
                ArtistBuiltInProbThreshold: _getArtistBuiltInProbThreshold(),
                CharacterMaxMatchesPerImage: _getCharacterMaxMatches(),
                CandidateCustomThreshold: UseCustomThreshold ? CustomThresholdValue : null,
                CandidateNegativeCacheEnabled: NegativeCacheEnabled,
                CandidateNegativeMarginDelta: NegativeMarginDelta,
                MaxPreviewItemsPerBucket: 120);

            var report = await Task.Run(() => _dryRunService.PreviewEntryImpactAsync(req, ct), ct);
            if (_disposed || ct.IsCancellationRequested)
                return;

            _dryRunReport = report;
            HasDryRunReport = true;
            DryRunSummaryHeadline =
                $"当前自动命中 {report.CurrentAutoMatchedCount} 张 → 试算命中 {report.CandidateAutoMatchedCount} 张 ｜ 将撤销 {report.TotalToRevokeCount} 张 · 将新增 {report.TotalToAddCount} 张";
            DryRunSubHeadline =
                $"已扫描 {report.ScannedImageCount:N0} 张缓存向量（耗时 {report.ElapsedMilliseconds} ms）· 历史抑制图自然拦截 {report.SuppressedSampleNaturalBlockedCount}/{report.SuppressedSampleTotalCount} 张 · 生效负样本 {report.ActiveNegativeVectorCount} 张";

            DryRunBucketIndex = report.TotalToRevokeCount > 0 || report.TotalToAddCount == 0 ? 0 : 1;
            OnPropertyChanged(nameof(RevokeTabText));
            OnPropertyChanged(nameof(AddTabText));
            RebuildVisibleDryRunItems();
            StatusBannerText = "预览完成！高分图排在最前，请优先检查上方缩略图确认无误杀后再保存应用。";
        }
        catch (OperationCanceledException)
        {
            StatusBannerText = "已取消影响预览";
        }
        catch (Exception ex)
        {
            StatusBannerText = $"预览失败：{ex.Message}";
            if (_reportErrorAsync != null)
                await _reportErrorAsync(ex.Message);
        }
        finally
        {
            IsPreviewing = false;
            NotifyDynamicProperties();
        }
    }

    [RelayCommand]
    private void CancelDryRun()
    {
        try { _previewCts?.Cancel(); } catch { }
        try { _previewCts?.Dispose(); } catch { }
        _previewCts = null;
    }

    [RelayCommand]
    private Task SaveAndSyncTagsAsync() => ApplyCalibrationInternalAsync(syncExistingAutoTags: true);

    [RelayCommand]
    private Task SaveConfigOnlyAsync() => ApplyCalibrationInternalAsync(syncExistingAutoTags: false);

    private async Task ApplyCalibrationInternalAsync(bool syncExistingAutoTags)
    {
        if (!CanApply || _currentEntry == null || _dryRunService == null)
            return;

        if (syncExistingAutoTags && !_currentEntry.IsBuilt)
        {
            StatusBannerText = "该条目尚未建库，已先保存配置（建库后生效）";
            syncExistingAutoTags = false;
        }

        IsApplying = true;
        StatusBannerText = syncExistingAutoTags
            ? "正在保存配置并同步刷新当前条目的自动标签（保留全部手动标签）…"
            : "正在保存配置并热更新内存规则…";
        try
        {
            var entryId = _currentEntry.Id;
            var req = new EntryCalibrationApplyRequest(
                EntryId: entryId,
                GlobalThreshold: _getGlobalThreshold(_currentEntry.Target),
                GlobalArtistMarginThreshold: _getArtistMarginThreshold(),
                ArtistEnableBuiltInFallback: _getArtistEnableBuiltInFallback(),
                ArtistBuiltInProbThreshold: _getArtistBuiltInProbThreshold(),
                CharacterMaxMatchesPerImage: _getCharacterMaxMatches(),
                CustomThreshold: UseCustomThreshold ? CustomThresholdValue : null,
                NegativeCacheEnabled: NegativeCacheEnabled,
                NegativeMarginDelta: NegativeMarginDelta,
                SyncExistingAutoTags: syncExistingAutoTags);

            var result = await Task.Run(() => _dryRunService.ApplyEntryCalibrationAsync(req));
            if (_disposed)
                return;

            string msg = syncExistingAutoTags
                ? $"已应用「{result.EntryName}」校准：撤销 {result.RevokedAutoTagCount} 条旧误判、新增 {result.AddedAutoTagCount} 条" +
                  (result.FallbackBuiltInArtistCount > 0 ? $"、内置兜底回补 {result.FallbackBuiltInArtistCount} 条" : string.Empty)
                : $"已保存「{result.EntryName}」校准配置并热更新（有效负样本 {result.ActiveNegativeCount} 张）";

            StatusBannerText = msg;
            _setParentStatus?.Invoke(msg);

            if (syncExistingAutoTags &&
                (result.RevokedAutoTagCount > 0 || result.AddedAutoTagCount > 0 || result.FallbackBuiltInArtistCount > 0) &&
                _onTagsMutatedAsync != null)
            {
                await _onTagsMutatedAsync();
            }

            if (_onReloadLibraryAsync != null)
                await _onReloadLibraryAsync(entryId);
        }
        catch (Exception ex)
        {
            StatusBannerText = $"保存应用失败：{ex.Message}";
            if (_reportErrorAsync != null)
                await _reportErrorAsync(ex.Message);
        }
        finally
        {
            IsApplying = false;
            NotifyDynamicProperties();
        }
    }

    private void RebuildVisibleDryRunItems()
    {
        CancelThumbnailLoads();
        VisibleDryRunItems.Clear();
        if (_dryRunReport == null)
        {
            IsDryRunBucketEmpty = true;
            DryRunEmptyText = string.Empty;
            return;
        }

        var source = DryRunBucketIndex == 0 ? _dryRunReport.ToRevokePreview : _dryRunReport.ToAddPreview;
        var created = new List<DryRunAffectedItemViewModel>(source.Count);
        foreach (var item in source)
        {
            var vm = new DryRunAffectedItemViewModel(item);
            VisibleDryRunItems.Add(vm);
            created.Add(vm);
        }

        IsDryRunBucketEmpty = created.Count == 0;
        DryRunEmptyText = DryRunBucketIndex == 0
            ? "当前试算参数不会撤销任何现有自动命中图。"
            : "当前试算参数不会新增自动命中图。";

        if (_thumbCache != null && created.Count > 0)
        {
            var cts = new CancellationTokenSource();
            _thumbCts = cts;
            _ = LoadDryRunThumbnailsAsync(created, cts.Token);
        }
    }

    private async Task LoadDryRunThumbnailsAsync(List<DryRunAffectedItemViewModel> items, CancellationToken ct)
    {
        var cache = _thumbCache;
        if (cache == null) return;

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = items.Select(async item =>
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var (data, _, _) = await Task.Run(async () =>
                {
                    var loaded = await cache.GetOrCreateThumbnailAsync(item.FilePath, 200, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && loaded.Data is { Length: > 0 })
                        ByteArrayToBitmapConverter.Predecode(loaded.Data);
                    return loaded;
                }, ct);
                if (!ct.IsCancellationRequested && data is { Length: > 0 })
                    item.ThumbnailData = data;
            }
            catch (OperationCanceledException) { }
            catch { /* Ignore broken thumbnail decode */ }
            finally { gate.Release(); }
        });

        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
    }

    private void NotifyDynamicProperties()
    {
        OnPropertyChanged(nameof(HasSuggestedThreshold));
        OnPropertyChanged(nameof(ApplySuggestedButtonText));
        OnPropertyChanged(nameof(EffectiveThresholdText));
        OnPropertyChanged(nameof(Lock1SummaryText));
        OnPropertyChanged(nameof(Lock3SummaryText));
        OnPropertyChanged(nameof(CanRunDryRun));
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(RevokeTabText));
        OnPropertyChanged(nameof(AddTabText));
    }

    private void CancelPendingLoads()
    {
        try { _loadCts?.Cancel(); } catch { }
        try { _loadCts?.Dispose(); } catch { }
        _loadCts = null;
        CancelDryRun();
        CancelThumbnailLoads();
        SuppressedVm.CancelThumbnailLoads();
    }

    private void CancelThumbnailLoads()
    {
        try { _thumbCts?.Cancel(); } catch { }
        try { _thumbCts?.Dispose(); } catch { }
        _thumbCts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingLoads();
        SuppressedVm.Dispose();
    }
}
