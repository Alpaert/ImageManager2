using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Core.Search;

namespace ImageManager.App.Search;

/// <summary>
/// 搜索栏中的单个三色标签筛选胶囊（绿·必含 / 蓝·任选 / 红·排除 / 灰·无标签）。
/// </summary>
public sealed partial class TagFilterChipItem : ObservableObject
{
    public const string UntaggedLabel = "无标签";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIncludeAll))]
    [NotifyPropertyChangedFor(nameof(IsIncludeAny))]
    [NotifyPropertyChangedFor(nameof(IsExclude))]
    [NotifyPropertyChangedFor(nameof(ToolTipText))]
    private TagFilterKind _kind;

    public TagFilterChipItem(string tagName, TagFilterKind kind, bool isOnlyUntagged = false)
    {
        TagName = isOnlyUntagged ? UntaggedLabel : tagName;
        _kind = kind;
        IsOnlyUntagged = isOnlyUntagged;
    }

    public string TagName { get; }
    public bool IsOnlyUntagged { get; }

    public bool IsIncludeAll => !IsOnlyUntagged && Kind == TagFilterKind.IncludeAll;
    public bool IsIncludeAny => !IsOnlyUntagged && Kind == TagFilterKind.IncludeAny;
    public bool IsExclude => !IsOnlyUntagged && Kind == TagFilterKind.Exclude;

    public string ToolTipText => IsOnlyUntagged
        ? "仅显示无任何标签的文件（点击 × 移除）"
        : Kind switch
        {
            TagFilterKind.IncludeAll => "必含（绿·AND）：点击切换为「或（蓝·任选）」",
            TagFilterKind.IncludeAny => "任选（蓝·OR，与绿组交集）：点击切换为「排除（红·NOT）」",
            TagFilterKind.Exclude => "排除（红·NOT）：点击切换为「必含（绿·AND）」",
            _ => string.Empty
        };
}
