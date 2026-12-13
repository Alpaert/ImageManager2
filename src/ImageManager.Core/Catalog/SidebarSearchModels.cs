namespace ImageManager.Core.Catalog;

/// <summary>
/// Describes an imported, active physical root folder to include in deep sidebar folder search.
/// </summary>
public sealed record PhysicalFolderSearchRoot(
    string RootPath,
    string DisplayName,
    string? Alias = null);

/// <summary>
/// Represents a matched physical folder returned by deep sidebar folder search.
/// </summary>
public sealed record PhysicalFolderSearchResult(
    string Path,
    string DisplayName,
    string? Alias,
    int Depth,
    string? RelativeSearchPath = null);

/// <summary>
/// Pure, UI-free matching and relevance ranking rules shared by physical folder search
/// and virtual collection search.
/// </summary>
public static class SidebarSearchMatcher
{
    public const int DefaultMaxResults = 50;

    private static readonly char[] TokenSeparators = [' ', '\t', '/', '\\'];

    public static string[] SplitTokens(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return [];

        return keyword.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// Computes a relevance tier for a candidate (0 = exact name, 1 = prefix, 2 = name substring,
    /// 3 = secondary/path match), or -1 if the candidate does not match.
    /// </summary>
    public static int EvaluateRank(
        string name,
        string? alias,
        string? fullPath,
        string trimmedKeyword,
        IReadOnlyList<string> tokens,
        bool allowSingleTokenPathMatch)
    {
        if (string.IsNullOrWhiteSpace(trimmedKeyword) || tokens.Count == 0)
            return -1;

        if (tokens.Count == 1)
        {
            var token = tokens[0];
            if (!string.IsNullOrEmpty(name))
            {
                if (string.Equals(name, token, StringComparison.OrdinalIgnoreCase))
                    return 0;
                if (name.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    return 1;
                if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return 2;
            }

            if (!string.IsNullOrEmpty(alias))
            {
                if (string.Equals(alias, token, StringComparison.OrdinalIgnoreCase))
                    return 0;
                if (alias.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    return 1;
                if (alias.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return 2;
            }

            if (allowSingleTokenPathMatch &&
                !string.IsNullOrEmpty(fullPath) &&
                fullPath.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return 3;
            }

            return -1;
        }

        // Multi-token search: every token must match name, alias, or fullPath.
        var allInNameOrAlias = true;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var inName = !string.IsNullOrEmpty(name) && name.Contains(token, StringComparison.OrdinalIgnoreCase);
            var inAlias = !string.IsNullOrEmpty(alias) && alias.Contains(token, StringComparison.OrdinalIgnoreCase);
            if (inName || inAlias)
                continue;

            allInNameOrAlias = false;
            var inPath = !string.IsNullOrEmpty(fullPath) && fullPath.Contains(token, StringComparison.OrdinalIgnoreCase);
            if (!inPath)
                return -1;
        }

        if (allInNameOrAlias)
        {
            var startsFirst = (!string.IsNullOrEmpty(name) && name.StartsWith(tokens[0], StringComparison.OrdinalIgnoreCase)) ||
                              (!string.IsNullOrEmpty(alias) && alias.StartsWith(tokens[0], StringComparison.OrdinalIgnoreCase));
            return startsFirst ? 1 : 2;
        }

        var lastToken = tokens[^1];
        var leafMatchesLast = (!string.IsNullOrEmpty(name) && name.Contains(lastToken, StringComparison.OrdinalIgnoreCase)) ||
                              (!string.IsNullOrEmpty(alias) && alias.Contains(lastToken, StringComparison.OrdinalIgnoreCase));
        return leafMatchesLast ? 2 : 3;
    }

    /// <summary>
    /// Filters, deduplicates, and ranks physical folder candidates without UI dependencies.
    /// </summary>
    public static IReadOnlyList<PhysicalFolderSearchResult> RankPhysicalFolders(
        IEnumerable<PhysicalFolderSearchResult> candidates,
        string keyword,
        int maxResults = DefaultMaxResults)
    {
        var trimmed = keyword?.Trim() ?? string.Empty;
        var tokens = SplitTokens(trimmed);
        if (tokens.Length == 0 || maxResults <= 0)
            return Array.Empty<PhysicalFolderSearchResult>();

        var bestByPath = new Dictionary<string, (PhysicalFolderSearchResult Item, int Rank)>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.Path))
                continue;

            var rank = EvaluateRank(
                candidate.DisplayName,
                candidate.Alias,
                candidate.RelativeSearchPath ?? candidate.Path,
                trimmed,
                tokens,
                allowSingleTokenPathMatch: false);
            if (rank < 0)
                continue;

            var key = FolderContentOperations.NormalizeComparisonPath(candidate.Path);
            if (!bestByPath.TryGetValue(key, out var existing) ||
                rank < existing.Rank ||
                (rank == existing.Rank && candidate.Depth < existing.Item.Depth))
            {
                bestByPath[key] = (candidate, rank);
            }
        }

        return bestByPath.Values
            .OrderBy(entry => entry.Rank)
            .ThenBy(entry => entry.Item.Depth)
            .ThenBy(entry => entry.Item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Item.Path, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .Select(entry => entry.Item)
            .ToArray();
    }
}
