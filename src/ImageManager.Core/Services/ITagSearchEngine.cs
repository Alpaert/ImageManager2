using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.Core.Models;
using ImageManager.Core.Search;

namespace ImageManager.Core.Services;

public interface ITagSearchEngine : IDisposable
{
    bool SupportsIdScopeSearch => false;
    bool IsSuggestionCoTagMode { get; }
    TagSearchQuery LastExecutedQuery { get; }
    List<string> SearchResultFiles { get; set; }
    List<TagCount> AllTagCounts { get; set; }

    void SetAllTagCounts(List<TagCount> counts);
    IReadOnlyList<TagCount> GetTypedSuggestions(string keyword);
    Task<IReadOnlyList<TagCount>> GetCoTagSuggestionsAsync(
        IReadOnlyCollection<string> filePaths,
        IReadOnlyCollection<string>? excludedTags = null,
        string? nameFilter = null);
    void ClearSearchResults();
    void NotifySearchResultFilesChanged();
    Task SearchByTagAsync(
        TagSearchQuery query,
        List<string> allFiles,
        CancellationToken cancellationToken = default);
    Task SearchByTagInScopeAsync(
        TagSearchQuery query,
        SearchIdScope scope,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("ID-scope tag search is not supported by this implementation.");
    Task SearchCoTagsAsync(string keyword);
    Task RefreshCurrentCoTagSuggestionsAsync();
    Task<IReadOnlyList<TagCount>> QueryCurrentCoTagSuggestionsAsync(
        string keyword,
        CancellationToken cancellationToken = default);
}
