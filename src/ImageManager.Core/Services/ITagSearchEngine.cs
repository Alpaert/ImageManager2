using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.Core.Models;
using ImageManager.Core.Search;

namespace ImageManager.Core.Services;

public interface ITagSearchEngine : IDisposable
{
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
    Task SearchCoTagsAsync(string keyword);
    Task RefreshCurrentCoTagSuggestionsAsync();
    Task<IReadOnlyList<TagCount>> QueryCurrentCoTagSuggestionsAsync(
        string keyword,
        CancellationToken cancellationToken = default);
}
