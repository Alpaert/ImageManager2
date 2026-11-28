using System;
using System.Collections.Generic;
using System.Linq;

namespace ImageManager.Core.Search;

/// <summary>
/// 三色标签筛选条件类型（与共现弹窗 1/2/3 状态码一致）。
/// </summary>
public enum TagFilterKind
{
    IncludeAll = 1, // 绿：必须全部包含（AND）
    IncludeAny = 2, // 蓝：至少包含其一（OR，与绿组做交集）
    Exclude = 3     // 红：排除（NOT）
}

/// <summary>
/// 单个结构化标签筛选胶囊。
/// </summary>
public sealed record TagFilterPill(string TagName, TagFilterKind Kind);

/// <summary>
/// 强类型结构化标签检索条件。
/// 唯一逻辑公式：(全部 IncludeAllTags) AND (任一 IncludeAnyTags) AND NOT (任一 ExcludeTags)。
/// </summary>
public sealed record TagSearchQuery(
    IReadOnlyList<string> IncludeAllTags,
    IReadOnlyList<string> IncludeAnyTags,
    IReadOnlyList<string> ExcludeTags,
    bool OnlyUntagged = false)
{
    public static TagSearchQuery Empty { get; } = new(
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<string>(),
        OnlyUntagged: false);

    public static TagSearchQuery Untagged { get; } = new(
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<string>(),
        OnlyUntagged: true);

    public bool IsEmpty =>
        !OnlyUntagged &&
        IncludeAllTags.Count == 0 &&
        IncludeAnyTags.Count == 0 &&
        ExcludeTags.Count == 0;

    public IReadOnlyList<string> AllReferencedTags =>
        IncludeAllTags
            .Concat(IncludeAnyTags)
            .Concat(ExcludeTags)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static TagSearchQuery FromSingleTag(string tagName, TagFilterKind kind = TagFilterKind.IncludeAll)
    {
        var trimmed = (tagName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return Empty;

        if (string.Equals(trimmed, "-every", StringComparison.OrdinalIgnoreCase))
            return Untagged;

        return kind switch
        {
            TagFilterKind.IncludeAll => new TagSearchQuery([trimmed], [], []),
            TagFilterKind.IncludeAny => new TagSearchQuery([], [trimmed], []),
            TagFilterKind.Exclude => new TagSearchQuery([], [], [trimmed]),
            _ => Empty
        };
    }

    public static TagSearchQuery FromPills(IEnumerable<TagFilterPill> pills, bool onlyUntagged = false)
    {
        if (onlyUntagged)
            return Untagged;

        var includeAll = new List<string>();
        var includeAny = new List<string>();
        var exclude = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pill in pills)
        {
            var name = (pill.TagName ?? string.Empty).Trim();
            if (name.Length == 0 || !seen.Add(name))
                continue;

            switch (pill.Kind)
            {
                case TagFilterKind.IncludeAll:
                    includeAll.Add(name);
                    break;
                case TagFilterKind.IncludeAny:
                    includeAny.Add(name);
                    break;
                case TagFilterKind.Exclude:
                    exclude.Add(name);
                    break;
            }
        }

        if (includeAll.Count == 0 && includeAny.Count == 0 && exclude.Count == 0)
            return Empty;

        return new TagSearchQuery(includeAll, includeAny, exclude);
    }

    /// <summary>
    /// 将末尾输入区中尚未点选的单个输入词解析为胶囊（不拆空格/括号/词中横杠，彻底避免与标签名冲突）。
    /// 支持：-every → 无标签；-词 → 红胶囊（排除）；普通词 → 绿胶囊（必含）。
    /// </summary>
    public static bool TryParsePendingInput(string? rawInput, out TagFilterPill? pill, out bool isOnlyUntagged)
    {
        pill = null;
        isOnlyUntagged = false;

        var trimmed = (rawInput ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return false;

        if (string.Equals(trimmed, "-every", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "无标签", StringComparison.Ordinal))
        {
            isOnlyUntagged = true;
            return true;
        }

        if (trimmed.StartsWith('-') && trimmed.Length > 1)
        {
            var excluded = trimmed[1..].Trim();
            if (excluded.Length == 0)
                return false;

            pill = new TagFilterPill(excluded, TagFilterKind.Exclude);
            return true;
        }

        pill = new TagFilterPill(trimmed, TagFilterKind.IncludeAll);
        return true;
    }

    public string ToDisplaySummary()
    {
        if (OnlyUntagged)
            return "无标签";
        if (IsEmpty)
            return string.Empty;

        var parts = new List<string>(IncludeAllTags.Count + IncludeAnyTags.Count + ExcludeTags.Count);
        foreach (var t in IncludeAllTags)
            parts.Add($"+{t}");
        foreach (var t in IncludeAnyTags)
            parts.Add($"或 {t}");
        foreach (var t in ExcludeTags)
            parts.Add($"-{t}");
        return string.Join(" ", parts);
    }
}
