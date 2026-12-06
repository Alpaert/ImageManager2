using CommunityToolkit.Mvvm.Messaging;
using ImageManager.Common.Helpers;
using ImageManager.Core.Messages;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// 基于强类型 <see cref="TagSearchQuery"/>（绿·必含 / 蓝·任选 / 红·排除 / 无标签）的标签检索引擎。
/// 位于 Infrastructure 层，不依赖 Avalonia UI，通过 <see cref="IMessenger"/> 发布检索完成与共现更新消息。
/// </summary>
public class TagSearchEngine : ITagSearchEngine, IDisposable
{
    private readonly IImageMetaRepository _metaRepo;
    private readonly IMessenger _messenger;

    private bool _coTagMode;
    private TagSearchQuery _lastQuery = TagSearchQuery.Empty;
    private List<TagCount> _fullCoTags = new();
    private int _coTagContextVersion;
    private readonly SemaphoreSlim _coTagSessionGate = new(1, 1);
    private readonly object _coTagSessionCtsSync = new();
    private ICoTagQuerySession? _coTagQuerySession;
    private int _coTagQuerySessionVersion = -1;
    private CancellationTokenSource _coTagSessionCts = new();
    private bool _disposed;

    public bool SupportsIdScopeSearch => _metaRepo.SupportsScopedTagQuery;
    public bool IsSuggestionCoTagMode => _coTagMode;
    public TagSearchQuery LastExecutedQuery => _lastQuery;
    public List<string> SearchResultFiles { get; set; } = new();
    public List<TagCount> AllTagCounts { get; set; } = new();

    public TagSearchEngine(IImageMetaRepository metaRepo, IMessenger messenger, int pageSize = 200)
    {
        _metaRepo = metaRepo;
        _messenger = messenger;
        _ = pageSize;
    }

    public void SetAllTagCounts(List<TagCount> counts) => AllTagCounts = counts;

    /// <summary>
    /// 按当前输入区文本进行前缀优先 + 包含匹配（保留空格/括号/词中横杠，若以 "-" 开头则自动去掉前导 "-" 联想排除词）。
    /// </summary>
    public IReadOnlyList<TagCount> GetTypedSuggestions(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword) || AllTagCounts.Count == 0)
            return Array.Empty<TagCount>();

        var token = keyword.Trim();
        if (token.StartsWith('-') && token.Length > 1)
            token = token[1..].TrimStart();
        if (token.Length == 0)
            return Array.Empty<TagCount>();

        return AllTagCounts
            .Where(t => t.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Name.StartsWith(token, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(t => t.Count)
            .Take(300)
            .ToList();
    }

    public async Task<IReadOnlyList<TagCount>> GetCoTagSuggestionsAsync(
        IReadOnlyCollection<string> filePaths,
        IReadOnlyCollection<string>? excludedTags = null,
        string? nameFilter = null)
    {
        if (filePaths.Count == 0)
            return Array.Empty<TagCount>();

        var results = await _metaRepo.GetCoOccurringTagsAsync(
            filePaths.ToList(),
            excludedTags?.ToList(),
            nameFilter);
        return results.Take(300).ToList();
    }

    public void ClearSearchResults()
    {
        Interlocked.Increment(ref _coTagContextVersion);
        _coTagMode = false;
        _lastQuery = TagSearchQuery.Empty;
        InvalidateCoTagQuerySession();
        SearchResultFiles = new List<string>();
        _fullCoTags.Clear();
    }

    public void NotifySearchResultFilesChanged()
    {
        Interlocked.Increment(ref _coTagContextVersion);
        InvalidateCoTagQuerySession();
        _fullCoTags.Clear();
    }

    public async Task SearchByTagAsync(
        TagSearchQuery query,
        List<string> allFiles,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _coTagContextVersion);
        _coTagMode = false;
        _lastQuery = TagSearchQuery.Empty;
        InvalidateCoTagQuerySession();
        _fullCoTags.Clear();

        if (allFiles.Count == 0 || query.IsEmpty)
        {
            SearchResultFiles = new();
            SendSearchCompleted(statusText: "", opName: "");
            return;
        }

        var filesSnapshot = allFiles.ToArray();

        if (query.OnlyUntagged)
        {
            var matches = await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fileSet = new HashSet<string>(filesSnapshot, StringComparer.OrdinalIgnoreCase);
                var untagged = await _metaRepo.GetFilePathsWithNoTagsAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var filtered = untagged.Where(fileSet.Contains).ToList();
                filtered.Sort(StringComparer.OrdinalIgnoreCase);
                return filtered;
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            SearchResultFiles = matches;
            _lastQuery = query;
            SendSearchCompleted(statusText: "", opName: "");
            return;
        }

        var includeAll = query.IncludeAllTags.ToList();
        var includeAny = query.IncludeAnyTags.ToList();
        var exclude = query.ExcludeTags.ToList();

        var taggedMatches = await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileSet = new HashSet<string>(filesSnapshot, StringComparer.OrdinalIgnoreCase);
            List<string> taggedPaths;
            if (includeAll.Count == 0 && includeAny.Count == 0 && exclude.Count > 0)
            {
                // 纯排除模式：排除包含任一红胶囊标签的文件
                taggedPaths = await _metaRepo.GetFilePathsExcludingTagsAsync(exclude, requireAll: false).ConfigureAwait(false);
            }
            else if (includeAll.Count > 0 && includeAny.Count > 0)
            {
                // 绿(全满足) AND 蓝(任满足) AND NOT 红(任满足)
                taggedPaths = await _metaRepo.GetFilePathsByTagAndEachAsync(
                    includeAll,
                    requireAllBase: true,
                    includeAny,
                    exclude.Count > 0 ? exclude : null).ConfigureAwait(false);
            }
            else if (includeAll.Count > 0)
            {
                // 仅绿(全满足) + 可选红(排除)
                taggedPaths = exclude.Count > 0
                    ? await _metaRepo.GetFilePathsByTagsExcludingAsync(includeAll, requireAll: true, exclude).ConfigureAwait(false)
                    : includeAll.Count == 1
                        ? await _metaRepo.GetFilePathsByTagAsync(includeAll[0]).ConfigureAwait(false)
                        : await _metaRepo.GetFilePathsByTagsAsync(includeAll, requireAll: true).ConfigureAwait(false);
            }
            else
            {
                // 仅蓝(任满足) + 可选红(排除)
                taggedPaths = exclude.Count > 0
                    ? await _metaRepo.GetFilePathsByTagsExcludingAsync(includeAny, requireAll: false, exclude).ConfigureAwait(false)
                    : includeAny.Count == 1
                        ? await _metaRepo.GetFilePathsByTagAsync(includeAny[0]).ConfigureAwait(false)
                        : await _metaRepo.GetFilePathsByTagsAsync(includeAny, requireAll: false).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var filtered = taggedPaths.Where(fileSet.Contains).ToList();
            filtered.Sort(StringComparer.OrdinalIgnoreCase);
            return filtered;
        }, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        SearchResultFiles = taggedMatches;
        _lastQuery = query;
        _coTagMode = taggedMatches.Count > 0;

        SendSearchCompleted(statusText: "", opName: "");
    }

    public async Task SearchByTagInScopeAsync(
        TagSearchQuery query,
        SearchIdScope scope,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _coTagContextVersion);
        _coTagMode = false;
        _lastQuery = TagSearchQuery.Empty;
        InvalidateCoTagQuerySession();
        _fullCoTags.Clear();

        if (query is null || query.IsEmpty || scope is null || scope.IsEmpty)
        {
            SearchResultFiles = new();
            SendSearchCompleted(statusText: "", opName: "");
            return;
        }

        var matched = await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var results = await _metaRepo.ExecuteScopedTagQueryAsync(query, scope, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            results.Sort(StringComparer.OrdinalIgnoreCase);
            return results;
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        SearchResultFiles = matched;
        _lastQuery = query;
        _coTagMode = !query.OnlyUntagged && matched.Count > 0;
        SendSearchCompleted(statusText: "", opName: "");
    }

    public async Task SearchCoTagsAsync(string keyword)
    {
        var results = await QueryCurrentCoTagSuggestionsAsync(keyword);
        _messenger.Send(new TagSearchSuggestionsChangedMessage(results));
    }

    /// <summary>
    /// 返回当前搜索结果上下文中的共现标签建议。空筛选使用快速概览缓存，有输入词时查询完整结果集。
    /// </summary>
    public async Task<IReadOnlyList<TagCount>> QueryCurrentCoTagSuggestionsAsync(
        string keyword,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return _fullCoTags;

        var contextVersion = Volatile.Read(ref _coTagContextVersion);
        CancellationTokenSource linkedCts;
        lock (_coTagSessionCtsSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _coTagSessionCts.Token);
        }
        using (linkedCts)
        {
            await _coTagSessionGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            try
            {
                linkedCts.Token.ThrowIfCancellationRequested();
                if (contextVersion != Volatile.Read(ref _coTagContextVersion)
                    || !_coTagMode
                    || SearchResultFiles.Count == 0)
                    return Array.Empty<TagCount>();

                if (_coTagQuerySession == null || _coTagQuerySessionVersion != contextVersion)
                {
                    if (_coTagQuerySession != null)
                        await _coTagQuerySession.DisposeAsync().ConfigureAwait(false);

                    _coTagQuerySession = await _metaRepo.CreateCoTagQuerySessionAsync(
                        SearchResultFiles,
                        _lastQuery.AllReferencedTags,
                        linkedCts.Token).ConfigureAwait(false);
                    _coTagQuerySessionVersion = contextVersion;
                }

                var results = await _coTagQuerySession.QueryAsync(
                    keyword,
                    cancellationToken: linkedCts.Token).ConfigureAwait(false);
                linkedCts.Token.ThrowIfCancellationRequested();
                if (contextVersion != Volatile.Read(ref _coTagContextVersion))
                    return Array.Empty<TagCount>();
                return results;
            }
            finally
            {
                _coTagSessionGate.Release();
            }
        }
    }

    public Task RefreshCurrentCoTagSuggestionsAsync()
    {
        if (!_coTagMode)
            return Task.CompletedTask;

        return Task.Run(() => RefreshCoTagSuggestionsAsync(Volatile.Read(ref _coTagContextVersion)));
    }

    private void SendSearchCompleted(string statusText, string opName)
    {
        _messenger.Send(new TagSearchCompletedMessage(
            SearchResultFiles, 0, statusText,
            hasResults: SearchResultFiles.Count > 0, opName));
    }

    private async Task RefreshCoTagSuggestionsAsync(int coTagContextVersion)
    {
        try
        {
            var samplePaths = SearchResultFiles.Count > 5000
                ? SearchResultFiles.Take(5000).ToList()
                : SearchResultFiles;
            var coTags = await GetCoTagSuggestionsAsync(samplePaths, _lastQuery.AllReferencedTags);
            if (coTagContextVersion != Volatile.Read(ref _coTagContextVersion))
                return;

            _fullCoTags = coTags.ToList();
            _messenger.Send(new TagSearchSuggestionsChangedMessage(_fullCoTags));
        }
        catch (Exception ex)
        {
            if (coTagContextVersion != Volatile.Read(ref _coTagContextVersion))
                return;

            AppLogger.Warn($"Co-tag query failed: {ex.Message}");
            _messenger.Send(new TagSearchSuggestionsChangedMessage(new List<TagCount>()));
        }
    }

    private void InvalidateCoTagQuerySession()
    {
        var currentContextVersion = Volatile.Read(ref _coTagContextVersion);
        CancellationTokenSource previousCts;
        lock (_coTagSessionCtsSync)
        {
            if (_disposed)
                return;
            previousCts = _coTagSessionCts;
            _coTagSessionCts = new CancellationTokenSource();
            previousCts.Cancel();
        }
        previousCts.Dispose();

        _ = DisposeStaleCoTagQuerySessionAsync(currentContextVersion);
    }

    private async Task DisposeStaleCoTagQuerySessionAsync(int currentContextVersion)
    {
        await _coTagSessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_coTagQuerySession != null
                && _coTagQuerySessionVersion != currentContextVersion)
            {
                await _coTagQuerySession.DisposeAsync().ConfigureAwait(false);
                _coTagQuerySession = null;
                _coTagQuerySessionVersion = -1;
            }
        }
        finally
        {
            _coTagSessionGate.Release();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource sessionCts;
        lock (_coTagSessionCtsSync)
        {
            if (_disposed)
                return;

            _disposed = true;
            sessionCts = _coTagSessionCts;
            sessionCts.Cancel();
        }

        _coTagSessionGate.Wait();
        try
        {
            if (_coTagQuerySession != null)
                _coTagQuerySession.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _coTagQuerySession = null;
            _coTagQuerySessionVersion = -1;
        }
        finally
        {
            _coTagSessionGate.Release();
            sessionCts.Dispose();
        }
    }
}
