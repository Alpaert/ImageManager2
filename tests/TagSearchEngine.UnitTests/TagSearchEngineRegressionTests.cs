using System.Reflection;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using Xunit;
using EngineType = ImageManager.Infrastructure.Services.TagSearchEngine;

namespace TagSearchEngine.UnitTests;

/// <summary>
/// 迁移自原 TagSearchEngine.Tests 控制台回归程序的全部 9 项回归用例。
/// </summary>
public sealed class TagSearchEngineRegressionTests
{
    private static EngineType CreateEngine(out RepositoryProxy repository)
    {
        var proxy = DispatchProxy.Create<IImageMetaRepository, RepositoryProxy>();
        repository = (RepositoryProxy)(object)proxy;
        return new EngineType(proxy, new WeakReferenceMessenger());
    }

    [Fact]
    public void TypedSuggestions_UsePrefixPriorityCountOrderAnd300Limit()
    {
        using var engine = CreateEngine(out _);
        var counts = Enumerable.Range(0, 305)
            .Select(i => new TagCount { Name = i == 0 ? "cat" : $"wildcat-{i:000}", Count = i == 0 ? 1 : 305 - i })
            .ToList();
        counts.Add(new TagCount { Name = "cater", Count = 999 });
        engine.SetAllTagCounts(counts);

        var results = engine.GetTypedSuggestions("ca");
        Assert.Equal(300, results.Count);
        Assert.Equal("cater", results[0].Name);
        Assert.Equal("cat", results[1].Name);
        Assert.All(results, t => Assert.Contains("ca", t.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TypedSuggestions_ReturnEmptyForBlankInputOrEmptyCounts()
    {
        using var engine = CreateEngine(out _);
        engine.SetAllTagCounts([new TagCount { Name = "cat", Count = 1 }]);
        Assert.Empty(engine.GetTypedSuggestions(""));

        engine.SetAllTagCounts([]);
        Assert.Empty(engine.GetTypedSuggestions("cat"));
    }

    [Fact]
    public void ClearSearchResults_PreservesLoadedAutocompleteCounts()
    {
        using var engine = CreateEngine(out _);
        engine.SetAllTagCounts([new TagCount { Name = "cat", Count = 1 }]);
        engine.SearchResultFiles.Add("a.jpg");

        engine.ClearSearchResults();

        Assert.Empty(engine.SearchResultFiles);
        Assert.Single(engine.GetTypedSuggestions("cat"));
    }

    [Fact]
    public async Task CoTagSuggestions_ExcludeQueryTagsPassFilterAndLimitResults()
    {
        using var engine = CreateEngine(out var repository);
        repository.Results = Enumerable.Range(0, 305)
            .Select(i => new TagCount { Name = $"co-{i:000}", Count = 305 - i })
            .ToList();

        var results = await engine.GetCoTagSuggestionsAsync(["a.jpg", "b.jpg"], ["cat", "dog", "bird"], "co-");
        Assert.Equal(300, results.Count);
        Assert.Equal(1, repository.Calls);
        Assert.Equal(["a.jpg", "b.jpg"], repository.Paths);
        Assert.Equal(["cat", "dog", "bird"], repository.Excludes);
        Assert.Equal("co-", repository.NameFilter);
    }

    [Fact]
    public async Task CoTagSuggestions_SkipRepositoryForEmptyFiles()
    {
        using var engine = CreateEngine(out var repository);
        var results = await engine.GetCoTagSuggestionsAsync(Array.Empty<string>(), ["cat"], "c");
        Assert.Empty(results);
        Assert.Equal(0, repository.Calls);
    }

    [Fact]
    public async Task TypedCoTagLookup_UsesCompleteSearchResultSet()
    {
        using var engine = CreateEngine(out var repository);
        repository.SearchResults = Enumerable.Range(0, 6001)
            .Select(i => $"image-{i:0000}.jpg")
            .ToList();
        repository.Results = [new TagCount { Name = "common", Count = 5000 }];

        await engine.SearchByTagAsync(TagSearchQuery.FromSingleTag("base"), repository.SearchResults);
        await engine.RefreshCurrentCoTagSuggestionsAsync();
        Assert.Equal(5000, repository.Paths.Count);

        await engine.SearchCoTagsAsync("rare");

        Assert.Equal(2, repository.Calls);
        Assert.Equal(6001, repository.Paths.Count);
        Assert.Equal("rare", repository.NameFilter);
    }

    [Fact]
    public async Task ChangedSearchResultScope_RebuildsTypedCoTagSession()
    {
        using var engine = CreateEngine(out var repository);
        repository.SearchResults = ["a.jpg", "b.jpg"];
        repository.Results = [new TagCount { Name = "rare", Count = 1 }];

        await engine.SearchByTagAsync(TagSearchQuery.FromSingleTag("base"), repository.SearchResults);
        await engine.QueryCurrentCoTagSuggestionsAsync("rare");
        Assert.Equal(["a.jpg", "b.jpg"], repository.Paths);

        engine.SearchResultFiles.Remove("b.jpg");
        engine.NotifySearchResultFilesChanged();
        await engine.QueryCurrentCoTagSuggestionsAsync("rare");

        Assert.Equal(["a.jpg"], repository.Paths);
        Assert.Equal(2, repository.SessionCreations);
    }

    [Fact]
    public async Task TagSearch_DoesNotImplicitlyQueryCoTags()
    {
        using var engine = CreateEngine(out var repository);
        repository.SearchResults = ["a.jpg"];

        await engine.SearchByTagAsync(TagSearchQuery.FromSingleTag("cat"), ["a.jpg"]);

        Assert.Equal(1, repository.SearchCalls);
        Assert.Equal(0, repository.Calls);
    }

    [Fact]
    public void PendingInputParser_PreservesSpacesParenthesesAndHyphens()
    {
        Assert.True(TagSearchQuery.TryParsePendingInput("anon (画师)", out var artistPill, out var untagged));
        Assert.False(untagged);
        Assert.Equal(new TagFilterPill("anon (画师)", TagFilterKind.IncludeAll), artistPill);

        Assert.True(TagSearchQuery.TryParsePendingInput("R-18", out var ratingPill, out untagged));
        Assert.False(untagged);
        Assert.Equal(new TagFilterPill("R-18", TagFilterKind.IncludeAll), ratingPill);

        Assert.True(TagSearchQuery.TryParsePendingInput("-模糊", out var excludePill, out untagged));
        Assert.False(untagged);
        Assert.Equal(new TagFilterPill("模糊", TagFilterKind.Exclude), excludePill);
    }

    public class RepositoryProxy : DispatchProxy
    {
        public List<TagCount> Results { get; set; } = new();
        public List<string> Paths { get; private set; } = new();
        public List<string> Excludes { get; private set; } = new();
        public string? NameFilter { get; private set; }
        public int Calls { get; private set; }
        public int SearchCalls { get; private set; }
        public int SessionCreations { get; private set; }
        public List<string> SearchResults { get; set; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IImageMetaRepository.GetCoOccurringTagsAsync))
            {
                Calls++;
                Paths = ((List<string>)args![0]!).ToList();
                Excludes = ((List<string>?)args[1] ?? new()).ToList();
                NameFilter = (string?)args[2];
                return Task.FromResult(Results);
            }

            if (targetMethod?.Name == nameof(IImageMetaRepository.CreateCoTagQuerySessionAsync))
            {
                SessionCreations++;
                Paths = ((IReadOnlyCollection<string>)args![0]!).ToList();
                Excludes = ((IReadOnlyCollection<string>?)args[1] ?? Array.Empty<string>()).ToList();
                return Task.FromResult<ICoTagQuerySession>(new QuerySession(this));
            }

            if (targetMethod?.Name == nameof(IImageMetaRepository.GetFilePathsByTagAsync))
            {
                SearchCalls++;
                return Task.FromResult(SearchResults);
            }

            throw new NotSupportedException($"Unexpected repository call: {targetMethod?.Name}");
        }

        private sealed class QuerySession(RepositoryProxy owner) : ICoTagQuerySession
        {
            public Task<IReadOnlyList<TagCount>> QueryAsync(
                string nameFilter,
                int limit = 300,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                owner.Calls++;
                owner.NameFilter = nameFilter;
                return Task.FromResult<IReadOnlyList<TagCount>>(owner.Results.Take(limit).ToList());
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
