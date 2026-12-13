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
/// Cohesive child ViewModel managing the visual negative-sample review ("错题本") grid:
/// filtering, multi-selection, excluding/re-including samples from negative cache,
/// full unsuppression, and promoting false-positive batches into a new or existing entry.
/// </summary>
public sealed partial class EntrySuppressedSamplesViewModel : ObservableObject, IDisposable
{
    private const int SuppressedPageSize = 48;

    private readonly IRecognitionFeedbackRepository? _feedbackRepo;
    private readonly IRecognitionLibraryRepository? _libraryRepo;
    private readonly IThumbnailCacheService? _thumbCache;
    private readonly Func<Task>? _onSyncPublishedConfigIfEnabledAsync;
    private readonly Func<long?, Task>? _onReloadLibraryAsync;
    private readonly Func<Task>? _onRefreshCurrentEntryAsync;
    private readonly Action<string>? _setStatusBanner;
    private readonly Action<string>? _setParentStatus;
    private readonly Func<string, Task>? _reportErrorAsync;

    private EntryListItemViewModel? _currentEntry;
    private IReadOnlyList<RecognitionEntrySummary> _sameTargetEntries = [];
    private EntryCalibrationAnalysis? _analysis;
    private CancellationTokenSource? _thumbCts;
    private int _suppressedDisplayLimit = SuppressedPageSize;
    private bool _disposed;

    [ObservableProperty] private int _suppressedFilterIndex;
    [ObservableProperty] private string _suppressedCountText = "历史抑制样本（0 张）";
    [ObservableProperty] private bool _hasSuppressedSamples;
    [ObservableProperty] private bool _hasMoreSuppressed;
    [ObservableProperty] private string _loadMoreSuppressedText = "加载更多";
    [ObservableProperty] private int _selectedSuppressedCount;

    public ObservableCollection<SuppressedSampleCardViewModel> FilteredSuppressedItems { get; } = new();

    public IReadOnlyList<string> GetFilteredSuppressedPaths()
        => GetFilteredSuppressedSamples().Select(s => s.FilePath).ToList();

    public Func<PromoteSuppressedRequest, Task<PromoteSuppressedDecision?>>? OnPromptPromoteSuppressedAsync { get; set; }

    public bool HasSelectedSuppressed => SelectedSuppressedCount > 0;

    public EntrySuppressedSamplesViewModel(
        IRecognitionFeedbackRepository? feedbackRepo,
        IRecognitionLibraryRepository? libraryRepo,
        IThumbnailCacheService? thumbCache,
        Func<Task>? onSyncPublishedConfigIfEnabledAsync,
        Func<long?, Task>? onReloadLibraryAsync,
        Func<Task>? onRefreshCurrentEntryAsync,
        Action<string>? setStatusBanner,
        Action<string>? setParentStatus,
        Func<string, Task>? reportErrorAsync)
    {
        _feedbackRepo = feedbackRepo;
        _libraryRepo = libraryRepo;
        _thumbCache = thumbCache;
        _onSyncPublishedConfigIfEnabledAsync = onSyncPublishedConfigIfEnabledAsync;
        _onReloadLibraryAsync = onReloadLibraryAsync;
        _onRefreshCurrentEntryAsync = onRefreshCurrentEntryAsync;
        _setStatusBanner = setStatusBanner;
        _setParentStatus = setParentStatus;
        _reportErrorAsync = reportErrorAsync;
    }

    public void BindAnalysis(
        EntryListItemViewModel? entry,
        IReadOnlyList<RecognitionEntrySummary> sameTargetEntries,
        EntryCalibrationAnalysis? analysis)
    {
        _currentEntry = entry;
        _sameTargetEntries = sameTargetEntries;
        _analysis = analysis;
        _suppressedDisplayLimit = SuppressedPageSize;
        RebuildList();
    }

    partial void OnSuppressedFilterIndexChanged(int value)
    {
        _suppressedDisplayLimit = SuppressedPageSize;
        RebuildList();
    }

    private void RebuildList()
    {
        CancelThumbnailLoads();
        FilteredSuppressedItems.Clear();
        SelectedSuppressedCount = 0;
        OnPropertyChanged(nameof(HasSelectedSuppressed));

        if (_analysis == null || _analysis.SuppressedSamples.Count == 0)
        {
            HasSuppressedSamples = false;
            HasMoreSuppressed = false;
            SuppressedCountText = "历史抑制样本（0 张 — 平时手动删掉该条目的自动标签后会收集到这里）";
            return;
        }

        HasSuppressedSamples = true;
        var all = _analysis.SuppressedSamples;
        var filtered = GetFilteredSuppressedSamples();

        int shown = Math.Min(_suppressedDisplayLimit, filtered.Count);
        int remaining = Math.Max(0, filtered.Count - shown);
        SuppressedCountText = SuppressedFilterIndex == 0
            ? $"历史抑制样本（共 {all.Count} 张 · 可用负缓存 {_analysis.ActiveNegativeCount} 张）"
            : $"筛选结果 {filtered.Count} 张 / 共 {all.Count} 张";
        HasMoreSuppressed = remaining > 0;
        LoadMoreSuppressedText = $"加载更多（剩余 {remaining} 张）";

        var thumbBatch = new List<SuppressedSampleCardViewModel>(shown);
        for (int i = 0; i < shown; i++)
        {
            var card = new SuppressedSampleCardViewModel(filtered[i]);
            card.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(SuppressedSampleCardViewModel.IsSelected))
                    RecountSelected();
            };
            FilteredSuppressedItems.Add(card);
            thumbBatch.Add(card);
        }

        if (_thumbCache != null && thumbBatch.Count > 0)
        {
            var cts = new CancellationTokenSource();
            _thumbCts = cts;
            _ = LoadThumbnailsAsync(thumbBatch, cts.Token);
        }
    }

    private List<SuppressedSampleItem> GetFilteredSuppressedSamples()
    {
        if (_analysis == null || _analysis.SuppressedSamples.Count == 0)
            return [];

        var all = _analysis.SuppressedSamples;
        return SuppressedFilterIndex switch
        {
            1 => all.Where(s => s.CacheStatus == SuppressedSampleCacheStatus.ActiveInNegativeCache).ToList(),
            2 => all.Where(s => s.CacheStatus == SuppressedSampleCacheStatus.ManuallyExcluded).ToList(),
            3 => all.Where(s => s.CacheStatus == SuppressedSampleCacheStatus.AutoExcludedPositiveLeak).ToList(),
            _ => all.ToList()
        };
    }

    private void RecountSelected()
    {
        SelectedSuppressedCount = FilteredSuppressedItems.Count(c => c.IsSelected);
        OnPropertyChanged(nameof(HasSelectedSuppressed));
    }

    [RelayCommand]
    private void LoadMoreSuppressed()
    {
        _suppressedDisplayLimit += SuppressedPageSize;
        RebuildList();
    }

    [RelayCommand]
    private void SelectAllVisibleSuppressed()
    {
        foreach (var item in FilteredSuppressedItems)
            item.IsSelected = true;
        RecountSelected();
    }

    [RelayCommand]
    private void ClearSuppressedSelection()
    {
        foreach (var item in FilteredSuppressedItems)
            item.IsSelected = false;
        RecountSelected();
    }

    [RelayCommand]
    private Task ExcludeSelectedFromCacheAsync() =>
        SetExcludeForIdsAsync(GetSelectedIds(), excluded: true);

    [RelayCommand]
    private Task IncludeSelectedInCacheAsync() =>
        SetExcludeForIdsAsync(GetSelectedIds(), excluded: false);

    [RelayCommand]
    private Task ToggleSingleExcludeAsync(SuppressedSampleCardViewModel? card) =>
        card == null ? Task.CompletedTask : SetExcludeForIdsAsync([card.ImageMetaId], !card.ExcludeFromNegativeCache);

    [RelayCommand]
    private Task UnsuppressSelectedAsync() =>
        UnsuppressIdsAsync(GetSelectedIds());

    [RelayCommand]
    private Task UnsuppressSingleAsync(SuppressedSampleCardViewModel? card) =>
        card == null ? Task.CompletedTask : UnsuppressIdsAsync([card.ImageMetaId]);

    [RelayCommand]
    private async Task PromoteSelectedToEntryAsync()
    {
        if (_currentEntry == null || _libraryRepo == null || OnPromptPromoteSuppressedAsync == null)
            return;

        var selectedCards = FilteredSuppressedItems.Where(c => c.IsSelected).ToList();
        var selectedIds = selectedCards.Select(c => c.ImageMetaId).Distinct().ToList();
        if (selectedIds.Count == 0)
            return;

        var others = _sameTargetEntries
            .Where(e => e.Id != _currentEntry.Id)
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var decision = await OnPromptPromoteSuppressedAsync(new PromoteSuppressedRequest(
            _currentEntry.Target,
            _currentEntry.Name,
            selectedIds.Count,
            others));

        if (decision is not { Confirmed: true })
            return;

        try
        {
            long targetEntryId;
            string targetName;
            if (decision.CreateNewEntry)
            {
                var trimmed = decision.NewEntryName?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(trimmed))
                    return;
                var created = await _libraryRepo.CreateEntryAsync(_currentEntry.Target, trimmed);
                targetEntryId = created.Id;
                targetName = created.Name;
            }
            else if (decision.TargetExistingEntryId is > 0)
            {
                targetEntryId = decision.TargetExistingEntryId.Value;
                targetName = others.FirstOrDefault(e => e.Id == targetEntryId)?.Name ?? "目标条目";
            }
            else
            {
                return;
            }

            var mediaRefs = selectedCards
                .GroupBy(c => c.ImageMetaId)
                .Select(g => new MediaReference(g.Key, g.First().FilePath))
                .ToList();
            var addResult = await _libraryRepo.AddDirectImageLinksAsync(targetEntryId, mediaRefs);

            if (decision.ExcludeFromSourceNegativeCache && _feedbackRepo != null)
            {
                await _feedbackRepo.SetExcludeFromNegativeCacheAsync(
                    _currentEntry.Target,
                    _currentEntry.Name,
                    selectedIds,
                    excluded: true);
            }

            string msg = $"已将 {addResult.AddedCount} 张错图转为「{targetName}」的正样本直链（请点击底部「开始建库」生效）";
            _setStatusBanner?.Invoke(msg);
            _setParentStatus?.Invoke(msg);

            if (_onReloadLibraryAsync != null)
                await _onReloadLibraryAsync(_currentEntry.Id);
        }
        catch (Exception ex)
        {
            if (_reportErrorAsync != null)
                await _reportErrorAsync($"转建条目失败：{ex.Message}");
        }
    }

    private async Task SetExcludeForIdsAsync(IReadOnlyList<long> ids, bool excluded)
    {
        if (_currentEntry == null || _feedbackRepo == null || ids.Count == 0)
            return;

        try
        {
            await _feedbackRepo.SetExcludeFromNegativeCacheAsync(_currentEntry.Target, _currentEntry.Name, ids, excluded);
            if (_onSyncPublishedConfigIfEnabledAsync != null)
                await _onSyncPublishedConfigIfEnabledAsync();

            _setStatusBanner?.Invoke(excluded
                ? $"已将 {ids.Count} 张图移出负缓存（仍保留单图黑名单，不会再次自动打标）"
                : $"已将 {ids.Count} 张图重新纳入负缓存");

            if (_onRefreshCurrentEntryAsync != null)
                await _onRefreshCurrentEntryAsync();
        }
        catch (Exception ex)
        {
            if (_reportErrorAsync != null)
                await _reportErrorAsync(ex.Message);
        }
    }

    private async Task UnsuppressIdsAsync(IReadOnlyList<long> ids)
    {
        if (_currentEntry == null || _feedbackRepo == null || ids.Count == 0)
            return;

        try
        {
            await _feedbackRepo.UnsuppressSamplesAsync(_currentEntry.Target, _currentEntry.Name, ids);
            if (_onSyncPublishedConfigIfEnabledAsync != null)
                await _onSyncPublishedConfigIfEnabledAsync();

            _setStatusBanner?.Invoke($"已完全解除 {ids.Count} 张图的抑制记录");
            if (_onReloadLibraryAsync != null)
                await _onReloadLibraryAsync(_currentEntry.Id);
        }
        catch (Exception ex)
        {
            if (_reportErrorAsync != null)
                await _reportErrorAsync(ex.Message);
        }
    }

    private List<long> GetSelectedIds() =>
        FilteredSuppressedItems.Where(c => c.IsSelected).Select(c => c.ImageMetaId).Distinct().ToList();

    private async Task LoadThumbnailsAsync(List<SuppressedSampleCardViewModel> items, CancellationToken ct)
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

    public void CancelThumbnailLoads()
    {
        try { _thumbCts?.Cancel(); } catch { }
        try { _thumbCts?.Dispose(); } catch { }
        _thumbCts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelThumbnailLoads();
    }
}
