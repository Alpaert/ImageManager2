using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// Manages state, debounced async search, popups, and selection navigation for both
/// the physical folder search box and the collapsible virtual collection search box.
/// </summary>
public sealed partial class SidebarSearchViewModel : ViewModelBase, IDisposable
{
    private readonly IPhysicalFolderSearchService? _physicalSearchService;
    private readonly IVirtualFolderRepository? _virtualFolderRepository;
    private readonly IDispatcher _dispatcher;
    private readonly Func<IReadOnlyList<PhysicalFolderSearchRoot>> _getPhysicalRoots;
    private readonly Func<string, Task> _onSelectPhysicalFolderAsync;
    private readonly Func<long, Task> _onSelectVirtualFolderAsync;
    private readonly int _folderDebounceMs;
    private readonly int _virtualDebounceMs;

    private CancellationTokenSource? _folderSearchCts;
    private CancellationTokenSource? _virtualSearchCts;
    private long _folderSearchVersion;
    private long _virtualSearchVersion;
    private bool _suppressFolderSearch;
    private bool _suppressVirtualSearch;
    private bool _disposed;

    public SidebarSearchViewModel(
        IPhysicalFolderSearchService? physicalSearchService,
        IVirtualFolderRepository? virtualFolderRepository,
        IDispatcher dispatcher,
        Func<IReadOnlyList<PhysicalFolderSearchRoot>> getPhysicalRoots,
        Func<string, Task> onSelectPhysicalFolderAsync,
        Func<long, Task> onSelectVirtualFolderAsync,
        int folderDebounceMs = 150,
        int virtualDebounceMs = 120)
    {
        _physicalSearchService = physicalSearchService;
        _virtualFolderRepository = virtualFolderRepository;
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _getPhysicalRoots = getPhysicalRoots ?? throw new ArgumentNullException(nameof(getPhysicalRoots));
        _onSelectPhysicalFolderAsync = onSelectPhysicalFolderAsync ?? throw new ArgumentNullException(nameof(onSelectPhysicalFolderAsync));
        _onSelectVirtualFolderAsync = onSelectVirtualFolderAsync ?? throw new ArgumentNullException(nameof(onSelectVirtualFolderAsync));
        _folderDebounceMs = Math.Max(0, folderDebounceMs);
        _virtualDebounceMs = Math.Max(0, virtualDebounceMs);
    }

    // ==================== Physical Folder Search ====================

    [ObservableProperty] private string _folderSearchText = string.Empty;
    [ObservableProperty] private bool _isFolderSearchPopupOpen;
    [ObservableProperty] private bool _isFolderSearching;

    public BatchObservableCollection<PhysicalFolderSearchResult> FolderSearchSuggestions { get; } = new();

    partial void OnFolderSearchTextChanged(string value)
    {
        if (_suppressFolderSearch)
            return;

        TriggerPhysicalFolderSearch(value);
    }

    public void OpenFolderSearchPopupIfHasResults()
    {
        if (!string.IsNullOrWhiteSpace(FolderSearchText) && (FolderSearchSuggestions.Count > 0 || IsFolderSearching))
            IsFolderSearchPopupOpen = true;
    }

    public void CloseFolderSearchPopup() => IsFolderSearchPopupOpen = false;

    [RelayCommand]
    private async Task SelectFolderSuggestionAsync(PhysicalFolderSearchResult? result)
    {
        if (result == null || string.IsNullOrWhiteSpace(result.Path))
            return;

        ClearFolderSearchState();
        await _onSelectPhysicalFolderAsync(result.Path);
    }

    // ==================== Virtual Collection Search ====================

    [ObservableProperty] private bool _isVirtualSearchVisible;
    [ObservableProperty] private string _virtualSearchText = string.Empty;
    [ObservableProperty] private bool _isVirtualSearchPopupOpen;

    public BatchObservableCollection<VirtualFolderMatch> VirtualSearchSuggestions { get; } = new();

    partial void OnIsVirtualSearchVisibleChanged(bool value)
    {
        if (!value)
            ClearVirtualSearchState();
    }

    partial void OnVirtualSearchTextChanged(string value)
    {
        if (_suppressVirtualSearch)
            return;

        TriggerVirtualFolderSearch(value);
    }

    public void OpenVirtualSearchPopupIfHasResults()
    {
        if (IsVirtualSearchVisible && !string.IsNullOrWhiteSpace(VirtualSearchText) && VirtualSearchSuggestions.Count > 0)
            IsVirtualSearchPopupOpen = true;
    }

    public void CloseVirtualSearchPopup() => IsVirtualSearchPopupOpen = false;

    public void DismissVirtualSearch()
    {
        if (IsVirtualSearchPopupOpen)
        {
            IsVirtualSearchPopupOpen = false;
            return;
        }

        IsVirtualSearchVisible = false;
    }

    [RelayCommand]
    private async Task SelectVirtualSuggestionAsync(VirtualFolderMatch? match)
    {
        if (match == null || match.Id <= 0)
            return;

        ClearVirtualSearchState();
        await _onSelectVirtualFolderAsync(match.Id);
    }

    // ==================== Lifecycle ====================

    public void CancelPendingSearches()
    {
        Interlocked.Increment(ref _folderSearchVersion);
        Interlocked.Increment(ref _virtualSearchVersion);
        CancelAndDisposeCts(ref _folderSearchCts);
        CancelAndDisposeCts(ref _virtualSearchCts);
        IsFolderSearching = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelPendingSearches();
    }

    // ==================== Internal Search Execution ====================

    private void TriggerPhysicalFolderSearch(string? rawValue)
    {
        var version = Interlocked.Increment(ref _folderSearchVersion);
        CancelAndDisposeCts(ref _folderSearchCts);

        var keyword = rawValue?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(keyword) || _disposed)
        {
            FolderSearchSuggestions.Clear();
            IsFolderSearching = false;
            IsFolderSearchPopupOpen = false;
            return;
        }

        var roots = _getPhysicalRoots();
        if (roots.Count == 0)
        {
            FolderSearchSuggestions.Clear();
            IsFolderSearching = false;
            IsFolderSearchPopupOpen = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _folderSearchCts = cts;
        var ct = cts.Token;

        TaskHelper.FireAndForget(
            () => RunPhysicalFolderSearchAsync(version, roots, keyword, ct),
            "SidebarSearch.PhysicalFolder");
    }

    private async Task RunPhysicalFolderSearchAsync(
        long version,
        IReadOnlyList<PhysicalFolderSearchRoot> roots,
        string keyword,
        CancellationToken ct)
    {
        try
        {
            if (_folderDebounceMs > 0)
                await Task.Delay(_folderDebounceMs, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || version != Volatile.Read(ref _folderSearchVersion))
                return;

            if (_physicalSearchService == null)
            {
                var fallback = SidebarSearchMatcher.RankPhysicalFolders(
                    roots.Select(r => new PhysicalFolderSearchResult(r.RootPath, r.DisplayName, r.Alias, 0, r.DisplayName)),
                    keyword,
                    SidebarSearchMatcher.DefaultMaxResults);
                await PublishPhysicalResultsAsync(version, fallback, isScanning: false, ct).ConfigureAwait(false);
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (version != Volatile.Read(ref _folderSearchVersion))
                    return;
                IsFolderSearching = true;
            }).ConfigureAwait(false);

            var finalResults = await _physicalSearchService.SearchAsync(
                roots,
                keyword,
                SidebarSearchMatcher.DefaultMaxResults,
                partial =>
                {
                    if (ct.IsCancellationRequested || version != Volatile.Read(ref _folderSearchVersion))
                        return;

                    _dispatcher.Post(() =>
                    {
                        if (ct.IsCancellationRequested || version != Volatile.Read(ref _folderSearchVersion))
                            return;

                        FolderSearchSuggestions.ReplaceAll(partial);
                        IsFolderSearchPopupOpen = partial.Count > 0 || IsFolderSearching;
                    });
                },
                ct).ConfigureAwait(false);

            await PublishPhysicalResultsAsync(version, finalResults, isScanning: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"文件夹深层搜索失败: keyword={keyword} | {ex.Message}");
            await _dispatcher.InvokeAsync(() =>
            {
                if (version == Volatile.Read(ref _folderSearchVersion))
                    IsFolderSearching = false;
            }).ConfigureAwait(false);
        }
    }

    private Task PublishPhysicalResultsAsync(
        long version,
        IReadOnlyList<PhysicalFolderSearchResult> results,
        bool isScanning,
        CancellationToken ct)
    {
        return _dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || version != Volatile.Read(ref _folderSearchVersion))
                return;

            FolderSearchSuggestions.ReplaceAll(results);
            IsFolderSearching = isScanning;
            IsFolderSearchPopupOpen = results.Count > 0 || isScanning;
        });
    }

    private void TriggerVirtualFolderSearch(string? rawValue)
    {
        var version = Interlocked.Increment(ref _virtualSearchVersion);
        CancelAndDisposeCts(ref _virtualSearchCts);

        var keyword = rawValue?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(keyword) || _virtualFolderRepository == null || _disposed)
        {
            VirtualSearchSuggestions.Clear();
            IsVirtualSearchPopupOpen = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _virtualSearchCts = cts;
        var ct = cts.Token;

        TaskHelper.FireAndForget(
            () => RunVirtualFolderSearchAsync(version, keyword, ct),
            "SidebarSearch.VirtualFolder");
    }

    private async Task RunVirtualFolderSearchAsync(long version, string keyword, CancellationToken ct)
    {
        try
        {
            if (_virtualDebounceMs > 0)
                await Task.Delay(_virtualDebounceMs, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || version != Volatile.Read(ref _virtualSearchVersion))
                return;

            var matches = await _virtualFolderRepository!.SearchByKeywordAsync(
                keyword,
                SidebarSearchMatcher.DefaultMaxResults,
                ct).ConfigureAwait(false);

            await _dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || version != Volatile.Read(ref _virtualSearchVersion))
                    return;

                VirtualSearchSuggestions.ReplaceAll(matches);
                IsVirtualSearchPopupOpen = IsVirtualSearchVisible && matches.Count > 0;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"合集搜索失败: keyword={keyword} | {ex.Message}");
        }
    }

    private void ClearFolderSearchState()
    {
        Interlocked.Increment(ref _folderSearchVersion);
        CancelAndDisposeCts(ref _folderSearchCts);
        _suppressFolderSearch = true;
        try
        {
            FolderSearchText = string.Empty;
        }
        finally
        {
            _suppressFolderSearch = false;
        }

        IsFolderSearching = false;
        IsFolderSearchPopupOpen = false;
        FolderSearchSuggestions.Clear();
    }

    private void ClearVirtualSearchState()
    {
        Interlocked.Increment(ref _virtualSearchVersion);
        CancelAndDisposeCts(ref _virtualSearchCts);
        _suppressVirtualSearch = true;
        try
        {
            VirtualSearchText = string.Empty;
        }
        finally
        {
            _suppressVirtualSearch = false;
        }

        IsVirtualSearchPopupOpen = false;
        VirtualSearchSuggestions.Clear();
    }

    private static void CancelAndDisposeCts(ref CancellationTokenSource? cts)
    {
        var previous = Interlocked.Exchange(ref cts, null);
        if (previous == null)
            return;

        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }
}
