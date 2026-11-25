using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Messages;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Search;

public enum TagSuggestionMode { None, FocusCoTags, TypedSuggestions, SearchResultCoTags }

/// <summary>
/// Manages Tag search autocomplete, focus/result co-tag suggestion state, and suggestion message handling.
/// </summary>
public sealed class TagSuggestionCoordinator
{
    private readonly ITagSearchEngine _tagSearch;
    private readonly IMessenger _messenger;
    private readonly IDispatcher _dispatcher;
    private readonly Func<TagSuggestionMode> _getMode;
    private readonly Action<TagSuggestionMode> _setMode;
    private readonly Func<int> _getSearchResultVersion;
    private readonly Action<int> _setSearchResultVersion;
    private readonly Func<int> _getVersion;
    private readonly Func<int> _incrementVersion;
    private readonly Func<string> _getTagSearchText;
    private readonly Action<string> _setTagSearchText;
    private readonly Func<string> _getCoTagFilterText;
    private readonly Action<string> _setCoTagFilterText;
    private readonly Action<ObservableCollection<TagCount>> _setSuggestions;
    private readonly Action<bool> _setIsPopupOpen;
    private readonly Func<bool> _getIsRegionSearchActive;
    private readonly Func<(bool Valid, MediaScopeSnapshot? Scope)> _tryMatchPendingTagSearchScope;
    private readonly Action<MediaScopeSnapshot?> _setSearchScopeSnapshot;
    private readonly Func<Task> _applyTagSearchDisplayAsync;
    private readonly Func<Task> _executeTagSearchAsync;
    private readonly Action _notifySuggestionCoTagModeChanged;
    private readonly Action _notifySearchBoxBorderColorChanged;

    private readonly List<TagCount> _coTagSuggestionBase = new();
    private List<string> _coTagSuggestionFiles = new();
    private bool _coTagSuggestionBaseLoaded;
    private CancellationTokenSource? _tagSuggestionCts;
    private CancellationTokenSource? _coTagFilterCts;
    private readonly object _coTagFilterCtsSync = new();
    private int _coTagFilterVersion;
    private bool _isTagSearchInputFocused;
    private bool _suppressCoTagFilterChange;
    private bool _suppressTagSearchTextChange;

    public TagSuggestionCoordinator(
        ITagSearchEngine tagSearch,
        IMessenger messenger,
        IDispatcher dispatcher,
        Func<TagSuggestionMode> getMode,
        Action<TagSuggestionMode> setMode,
        Func<int> getSearchResultVersion,
        Action<int> setSearchResultVersion,
        Func<int> getVersion,
        Func<int> incrementVersion,
        Func<string> getTagSearchText,
        Action<string> setTagSearchText,
        Func<string> getCoTagFilterText,
        Action<string> setCoTagFilterText,
        Action<ObservableCollection<TagCount>> setSuggestions,
        Action<bool> setIsPopupOpen,
        Func<bool> getIsRegionSearchActive,
        Func<(bool Valid, MediaScopeSnapshot? Scope)> tryMatchPendingTagSearchScope,
        Action<MediaScopeSnapshot?> setSearchScopeSnapshot,
        Func<Task> applyTagSearchDisplayAsync,
        Func<Task> executeTagSearchAsync,
        Action notifySuggestionCoTagModeChanged,
        Action notifySearchBoxBorderColorChanged)
    {
        _tagSearch = tagSearch;
        _messenger = messenger;
        _dispatcher = dispatcher;
        _getMode = getMode;
        _setMode = setMode;
        _getSearchResultVersion = getSearchResultVersion;
        _setSearchResultVersion = setSearchResultVersion;
        _getVersion = getVersion;
        _incrementVersion = incrementVersion;
        _getTagSearchText = getTagSearchText;
        _setTagSearchText = setTagSearchText;
        _getCoTagFilterText = getCoTagFilterText;
        _setCoTagFilterText = setCoTagFilterText;
        _setSuggestions = setSuggestions;
        _setIsPopupOpen = setIsPopupOpen;
        _getIsRegionSearchActive = getIsRegionSearchActive;
        _tryMatchPendingTagSearchScope = tryMatchPendingTagSearchScope;
        _setSearchScopeSnapshot = setSearchScopeSnapshot;
        _applyTagSearchDisplayAsync = applyTagSearchDisplayAsync;
        _executeTagSearchAsync = executeTagSearchAsync;
        _notifySuggestionCoTagModeChanged = notifySuggestionCoTagModeChanged;
        _notifySearchBoxBorderColorChanged = notifySearchBoxBorderColorChanged;
    }

    public bool IsSuggestionCoTagMode =>
        _getMode() is TagSuggestionMode.FocusCoTags or TagSuggestionMode.SearchResultCoTags;

    public void RegisterMessages(object recipient)
    {
        _messenger.Register<TagSearchCompletedMessage>(recipient, (_, msg) =>
        {
            void PublishSearchCompletion()
            {
                if (_getIsRegionSearchActive() || !ReferenceEquals(msg.ResultFiles, _tagSearch.SearchResultFiles))
                    return;
                var pending = _tryMatchPendingTagSearchScope();
                if (!pending.Valid) return;

                _setSearchScopeSnapshot(pending.Scope);
                InvalidateRequest();
                _setSearchResultVersion(_getVersion());
                SetCoTagFilterTextWithoutRefresh(string.Empty);
                var mode = _tagSearch.IsSuggestionCoTagMode && msg.ResultFiles.Count > 0
                    ? TagSuggestionMode.SearchResultCoTags
                    : TagSuggestionMode.None;
                _setMode(mode);
                _coTagSuggestionBase.Clear();
                _coTagSuggestionBaseLoaded = false;
                _coTagSuggestionFiles = msg.ResultFiles.ToList();
                _notifySuggestionCoTagModeChanged();

                _ = _applyTagSearchDisplayAsync();
                if (mode == TagSuggestionMode.SearchResultCoTags)
                    _ = _tagSearch.RefreshCurrentCoTagSuggestionsAsync();
            }

            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) PublishSearchCompletion();
            else _dispatcher.Post(PublishSearchCompletion);
        });

        _messenger.Register<TagSearchSuggestionsChangedMessage>(recipient, (_, msg) =>
        {
            _dispatcher.Post(() =>
            {
                if (!_tagSearch.IsSuggestionCoTagMode ||
                    _getMode() != TagSuggestionMode.SearchResultCoTags ||
                    _getVersion() != _getSearchResultVersion())
                    return;

                _setMode(TagSuggestionMode.SearchResultCoTags);
                _coTagSuggestionBase.Clear();
                _coTagSuggestionBase.AddRange(msg.Suggestions);
                _coTagSuggestionBaseLoaded = true;
                _coTagSuggestionFiles = _tagSearch.SearchResultFiles.ToList();
                if (_isTagSearchInputFocused)
                {
                    var filter = _getCoTagFilterText();
                    if (string.IsNullOrWhiteSpace(filter)) PublishTagSuggestions(msg.Suggestions);
                    else FilterCoTagSuggestions(filter);
                }
                _notifySuggestionCoTagModeChanged();
            });
        });

        _messenger.Register<CoTagCycledMessage>(recipient, (_, _) => _notifySearchBoxBorderColorChanged());

        _messenger.Register<CoTagModeExitedMessage>(recipient, (_, _) =>
        {
            SetCoTagFilterTextWithoutRefresh(string.Empty);
            if (_getMode() != TagSuggestionMode.TypedSuggestions)
                _setMode(TagSuggestionMode.None);
            _coTagSuggestionBase.Clear();
            _coTagSuggestionBaseLoaded = false;
            _coTagSuggestionFiles.Clear();
            _notifySearchBoxBorderColorChanged();
            _notifySuggestionCoTagModeChanged();
        });
    }

    public Task SelectSuggestion(TagCount tag)
    {
        var wasCoTagMode = _tagSearch.IsSuggestionCoTagMode;
        _tagSearch.SelectSuggestion(tag, _getTagSearchText(),
            name =>
            {
                if (!wasCoTagMode) { _setTagSearchText(name); return; }
                _suppressTagSearchTextChange = true;
                try { _setTagSearchText(name); }
                finally { _suppressTagSearchTextChange = false; }
            },
            open => _setIsPopupOpen(open),
            () => _executeTagSearchAsync());
        return Task.CompletedTask;
    }

    public void OnTagSearchTextChanged(string value)
    {
        if (_suppressTagSearchTextChange) return;
        if (string.IsNullOrWhiteSpace(value) && _isTagSearchInputFocused)
        {
            PublishFocusTagSuggestions();
            return;
        }

        InvalidateRequest();
        _setMode(TagSuggestionMode.TypedSuggestions);
        SetCoTagFilterTextWithoutRefresh(string.Empty);
        _coTagSuggestionBase.Clear();
        _coTagSuggestionBaseLoaded = false;
        _coTagSuggestionFiles.Clear();
        _notifySuggestionCoTagModeChanged();
        _tagSearch.OnTextChanged(value, _getTagSearchText(), _notifySearchBoxBorderColorChanged, UpdateTagSuggestions);
    }

    public void UpdateTagSuggestions(string keyword)
    {
        _setMode(TagSuggestionMode.TypedSuggestions);
        PublishTagSuggestions(_tagSearch.GetTypedSuggestions(keyword));
        _notifySuggestionCoTagModeChanged();
    }

    public void OnCoTagFilterTextChanged(string value)
    {
        if (!_suppressCoTagFilterChange && IsSuggestionCoTagMode)
            FilterCoTagSuggestions(value);
    }

    public Task OnGotFocusAsync(bool preserveCurrentMode, bool isPopupOpen)
    {
        _isTagSearchInputFocused = true;
        if (preserveCurrentMode && isPopupOpen) return Task.CompletedTask;
        PublishFocusTagSuggestions();
        return Task.CompletedTask;
    }

    public void Dismiss()
    {
        _isTagSearchInputFocused = false;
        InvalidateRequest();
        _setIsPopupOpen(false);
    }

    public void ResetContext()
    {
        Dismiss();
        SetCoTagFilterTextWithoutRefresh(string.Empty);
        _setMode(TagSuggestionMode.None);
        _coTagSuggestionBase.Clear();
        _coTagSuggestionBaseLoaded = false;
        _coTagSuggestionFiles.Clear();
        _setSuggestions(new ObservableCollection<TagCount>());
        _notifySuggestionCoTagModeChanged();
    }

    public void InvalidateCoTagCache()
    {
        CancelCoTagFilterRequest();
        _coTagSuggestionBase.Clear();
        _coTagSuggestionBaseLoaded = false;
        _coTagSuggestionFiles.Clear();
        if (_getMode() == TagSuggestionMode.SearchResultCoTags && _isTagSearchInputFocused)
            PublishTagSuggestions(GetImmediateTagSuggestions(_getTagSearchText()), keepOpen: true);
    }

    public void InvalidateRequest()
    {
        CancelCoTagFilterRequest();
        _incrementVersion();
        _tagSuggestionCts?.Cancel();
        _tagSuggestionCts?.Dispose();
        _tagSuggestionCts = null;
    }

    public Task RefreshTypedSuggestionsIfFocusedAsync()
    {
        if (_isTagSearchInputFocused &&
            _getMode() == TagSuggestionMode.TypedSuggestions &&
            !string.IsNullOrWhiteSpace(_getTagSearchText()))
        {
            return _dispatcher.InvokeAsync(() => UpdateTagSuggestions(_getTagSearchText()));
        }
        return Task.CompletedTask;
    }

    private void PublishFocusTagSuggestions()
    {
        InvalidateRequest();
        var hasSearchResultContext = _tagSearch.IsSuggestionCoTagMode && _coTagSuggestionFiles.Count > 0;
        _setMode(hasSearchResultContext ? TagSuggestionMode.SearchResultCoTags : TagSuggestionMode.FocusCoTags);
        if (hasSearchResultContext) _setSearchResultVersion(_getVersion());
        SetCoTagFilterTextWithoutRefresh(string.Empty);
        var suggestions = _coTagSuggestionBaseLoaded ? _coTagSuggestionBase : GetImmediateTagSuggestions(_getTagSearchText());
        PublishTagSuggestions(suggestions, keepOpen: true);
        _notifySuggestionCoTagModeChanged();
        if (hasSearchResultContext && !_coTagSuggestionBaseLoaded)
            _ = _tagSearch.RefreshCurrentCoTagSuggestionsAsync();
    }

    private void FilterCoTagSuggestions(string value)
    {
        if (!IsSuggestionCoTagMode) return;

        IReadOnlyList<TagCount> filtered;
        if (_getMode() == TagSuggestionMode.FocusCoTags && !string.IsNullOrWhiteSpace(value))
            filtered = _tagSearch.GetTypedSuggestions(value);
        else
        {
            var baseSuggestions = _coTagSuggestionBaseLoaded ? _coTagSuggestionBase : GetImmediateTagSuggestions(_getTagSearchText());
            filtered = string.IsNullOrWhiteSpace(value)
                ? baseSuggestions
                : baseSuggestions.Where(tag => tag.Name.Contains(value, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        PublishTagSuggestions(filtered, keepOpen: true);

        CancelCoTagFilterRequest();
        if (string.IsNullOrWhiteSpace(value) || _getMode() != TagSuggestionMode.SearchResultCoTags)
            return;

        var requestVersion = ++_coTagFilterVersion;
        var requestCts = new CancellationTokenSource();
        lock (_coTagFilterCtsSync) _coTagFilterCts = requestCts;
        _ = RefreshFilteredCoTagsAsync(value, requestVersion, requestCts);
    }

    private async Task RefreshFilteredCoTagsAsync(string filter, int requestVersion, CancellationTokenSource requestCts)
    {
        try
        {
            await Task.Delay(200, requestCts.Token).ConfigureAwait(false);
            var suggestions = await _tagSearch.QueryCurrentCoTagSuggestionsAsync(filter, requestCts.Token).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
            {
                if (requestCts.IsCancellationRequested || requestVersion != _coTagFilterVersion ||
                    !_isTagSearchInputFocused || _getMode() != TagSuggestionMode.SearchResultCoTags ||
                    !string.Equals(_getCoTagFilterText(), filter, StringComparison.Ordinal))
                    return;
                PublishTagSuggestions(suggestions, keepOpen: true);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLogger.Warn($"共现 Tag 联想查询失败: {ex.Message}"); }
        finally
        {
            lock (_coTagFilterCtsSync)
            {
                if (ReferenceEquals(_coTagFilterCts, requestCts)) _coTagFilterCts = null;
                requestCts.Dispose();
            }
        }
    }

    private void CancelCoTagFilterRequest()
    {
        ++_coTagFilterVersion;
        lock (_coTagFilterCtsSync)
        {
            var previous = _coTagFilterCts;
            _coTagFilterCts = null;
            previous?.Cancel();
        }
    }

    private IReadOnlyList<TagCount> GetImmediateTagSuggestions(string keyword) =>
        !string.IsNullOrWhiteSpace(keyword)
            ? _tagSearch.GetTypedSuggestions(keyword)
            : _tagSearch.AllTagCounts.OrderByDescending(tag => tag.Count).Take(300).ToList();

    private void PublishTagSuggestions(IEnumerable<TagCount> suggestions, bool keepOpen = false)
    {
        var snapshot = suggestions.ToList();
        _setSuggestions(new ObservableCollection<TagCount>(snapshot));
        _setIsPopupOpen(keepOpen || snapshot.Count > 0);
    }

    private void SetCoTagFilterTextWithoutRefresh(string value)
    {
        _suppressCoTagFilterChange = true;
        try { _setCoTagFilterText(value); }
        finally { _suppressCoTagFilterChange = false; }
    }
}
