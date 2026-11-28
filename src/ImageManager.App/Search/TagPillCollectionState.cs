using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Core.Search;

namespace ImageManager.App.Search;

/// <summary>
/// 管理搜索栏中的三色标签胶囊集合，维护“绿 → 蓝 → 红”自动归组顺序与共现四态同步。
/// </summary>
public sealed partial class TagPillCollectionState : ObservableObject
{
    public ObservableCollection<TagFilterChipItem> Chips { get; } = new();

    public bool HasChips => Chips.Count > 0;
    public bool IsOnlyUntagged => Chips.Count == 1 && Chips[0].IsOnlyUntagged;
    public string InputPlaceholderText => HasChips ? "继续添加 Tag..." : "输入 Tag，点选联想或回车添加...";

    public event Action? ChipsChanged;

    public int GetChipState(string tagName)
    {
        var chip = FindTagChip(tagName);
        return chip is null ? 0 : (int)chip.Kind;
    }

    public void AddOrUpdateChip(string tagName, TagFilterKind kind)
    {
        var trimmed = (tagName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return;

        ClearUntaggedChipIfPresent();

        var existing = FindTagChip(trimmed);
        if (existing is not null)
        {
            if (existing.Kind == kind)
                return;
            existing.Kind = kind;
            ReorderGrouped();
            NotifyChanged();
            return;
        }

        Chips.Add(new TagFilterChipItem(trimmed, kind));
        ReorderGrouped();
        NotifyChanged();
    }

    /// <summary>
    /// 点击搜索栏内已有胶囊本体：在 绿(必含) → 蓝(任选) → 红(排除) → 绿 之间循环切换。
    /// </summary>
    public void CycleChipKind(TagFilterChipItem chip)
    {
        if (chip.IsOnlyUntagged || !Chips.Contains(chip))
            return;

        chip.Kind = chip.Kind switch
        {
            TagFilterKind.IncludeAll => TagFilterKind.IncludeAny,
            TagFilterKind.IncludeAny => TagFilterKind.Exclude,
            _ => TagFilterKind.IncludeAll
        };
        ReorderGrouped();
        NotifyChanged();
    }

    /// <summary>
    /// 共现弹窗中点击候选 Tag：在 未选(0) → 绿(1) → 蓝(2) → 红(3) → 移除(0) 之间循环。
    /// </summary>
    public int CycleCoTagChip(string tagName)
    {
        var trimmed = (tagName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return 0;

        ClearUntaggedChipIfPresent();
        var existing = FindTagChip(trimmed);
        if (existing is null)
        {
            Chips.Add(new TagFilterChipItem(trimmed, TagFilterKind.IncludeAll));
            ReorderGrouped();
            NotifyChanged();
            return (int)TagFilterKind.IncludeAll;
        }

        switch (existing.Kind)
        {
            case TagFilterKind.IncludeAll:
                existing.Kind = TagFilterKind.IncludeAny;
                ReorderGrouped();
                NotifyChanged();
                return (int)TagFilterKind.IncludeAny;
            case TagFilterKind.IncludeAny:
                existing.Kind = TagFilterKind.Exclude;
                ReorderGrouped();
                NotifyChanged();
                return (int)TagFilterKind.Exclude;
            default:
                Chips.Remove(existing);
                NotifyChanged();
                return 0;
        }
    }

    public void RemoveChip(TagFilterChipItem chip)
    {
        if (Chips.Remove(chip))
            NotifyChanged();
    }

    public bool RemoveLastChip()
    {
        if (Chips.Count == 0)
            return false;

        Chips.RemoveAt(Chips.Count - 1);
        NotifyChanged();
        return true;
    }

    public void SetOnlyUntagged()
    {
        if (IsOnlyUntagged)
            return;

        Chips.Clear();
        Chips.Add(new TagFilterChipItem(TagFilterChipItem.UntaggedLabel, TagFilterKind.IncludeAll, isOnlyUntagged: true));
        NotifyChanged();
    }

    public void SetSingleTag(string tagName, TagFilterKind kind = TagFilterKind.IncludeAll)
    {
        var trimmed = (tagName ?? string.Empty).Trim();
        Chips.Clear();
        if (trimmed.Length > 0)
        {
            if (string.Equals(trimmed, "-every", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, TagFilterChipItem.UntaggedLabel, StringComparison.Ordinal))
            {
                Chips.Add(new TagFilterChipItem(TagFilterChipItem.UntaggedLabel, TagFilterKind.IncludeAll, isOnlyUntagged: true));
            }
            else
            {
                Chips.Add(new TagFilterChipItem(trimmed, kind));
            }
        }
        NotifyChanged();
    }

    public void Clear()
    {
        if (Chips.Count == 0)
            return;
        Chips.Clear();
        NotifyChanged();
    }

    /// <summary>
    /// 将末尾输入区中尚未点选的文字提交为胶囊（按回车或点搜索时调用）。
    /// </summary>
    public bool CommitPendingInput(string? rawInput)
    {
        if (!TagSearchQuery.TryParsePendingInput(rawInput, out var pill, out var isOnlyUntagged))
            return false;

        if (isOnlyUntagged)
        {
            SetOnlyUntagged();
            return true;
        }

        if (pill is not null)
        {
            AddOrUpdateChip(pill.TagName, pill.Kind);
            return true;
        }

        return false;
    }

    public TagSearchQuery BuildQuery()
    {
        if (IsOnlyUntagged)
            return TagSearchQuery.Untagged;

        if (Chips.Count == 0)
            return TagSearchQuery.Empty;

        return TagSearchQuery.FromPills(
            Chips.Where(c => !c.IsOnlyUntagged).Select(c => new TagFilterPill(c.TagName, c.Kind)));
    }

    private TagFilterChipItem? FindTagChip(string tagName)
    {
        foreach (var chip in Chips)
        {
            if (!chip.IsOnlyUntagged &&
                string.Equals(chip.TagName, tagName, StringComparison.OrdinalIgnoreCase))
            {
                return chip;
            }
        }

        return null;
    }

    private void ClearUntaggedChipIfPresent()
    {
        if (IsOnlyUntagged)
            Chips.Clear();
    }

    private void ReorderGrouped()
    {
        if (Chips.Count <= 1)
            return;

        // 按 绿(IncludeAll=1) → 蓝(IncludeAny=2) → 红(Exclude=3) 稳定归组
        var ordered = Chips
            .Select((chip, index) => (chip, index))
            .OrderBy(item => item.chip.IsOnlyUntagged ? 0 : (int)item.chip.Kind)
            .ThenBy(item => item.index)
            .Select(item => item.chip)
            .ToList();

        for (var targetIndex = 0; targetIndex < ordered.Count; targetIndex++)
        {
            var currentIndex = Chips.IndexOf(ordered[targetIndex]);
            if (currentIndex != targetIndex && currentIndex >= 0)
                Chips.Move(currentIndex, targetIndex);
        }
    }

    private void NotifyChanged()
    {
        OnPropertyChanged(nameof(HasChips));
        OnPropertyChanged(nameof(IsOnlyUntagged));
        OnPropertyChanged(nameof(InputPlaceholderText));
        ChipsChanged?.Invoke();
    }
}
