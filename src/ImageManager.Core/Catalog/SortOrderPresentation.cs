namespace ImageManager.Core.Catalog;

/// <summary>
/// Pure UI-free presentation labels and state transitions for gallery sort orders and scopes.
/// </summary>
public static class SortOrderPresentation
{
    public static bool IsAscending(ImageSortOrder order) => order is
        ImageSortOrder.FileNameAsc or
        ImageSortOrder.ModifiedAsc or
        ImageSortOrder.FileSizeAsc or
        ImageSortOrder.ResolutionAsc or
        ImageSortOrder.PersonalRatingAsc;

    public static string GetFieldLabel(ImageSortOrder order) => order switch
    {
        ImageSortOrder.FileNameAsc or ImageSortOrder.FileNameDesc => "文件名",
        ImageSortOrder.ModifiedAsc or ImageSortOrder.ModifiedDesc => "修改时间",
        ImageSortOrder.FileSizeAsc or ImageSortOrder.FileSizeDesc => "文件大小",
        ImageSortOrder.PersonalRatingAsc or ImageSortOrder.PersonalRatingDesc => "个人评分",
        _ => "分辨率"
    };

    public static string FormatMenuHeader(ImageSortOrder order) =>
        $"排序：{GetFieldLabel(order)} {(IsAscending(order) ? "↑" : "↓")}";

    public static string FormatStatus(ImageSortOrder order, ImageSortScope scope, bool showAllSubfolders)
    {
        var scopeLabel = showAllSubfolders
            ? (scope == ImageSortScope.AllFiles ? "全部文件混排" : "按文件夹分组") + " · "
            : string.Empty;
        return $"排序：{scopeLabel}{GetFieldLabel(order)} {(IsAscending(order) ? "↑" : "↓")}";
    }

    public static ImageSortOrder WithField(ImageSortOrder current, string? field)
    {
        var ascending = IsAscending(current);
        return field switch
        {
            "FileName" => ascending ? ImageSortOrder.FileNameAsc : ImageSortOrder.FileNameDesc,
            "Modified" => ascending ? ImageSortOrder.ModifiedAsc : ImageSortOrder.ModifiedDesc,
            "FileSize" => ascending ? ImageSortOrder.FileSizeAsc : ImageSortOrder.FileSizeDesc,
            "PersonalRating" => ascending ? ImageSortOrder.PersonalRatingAsc : ImageSortOrder.PersonalRatingDesc,
            "Resolution" => ascending ? ImageSortOrder.ResolutionAsc : ImageSortOrder.ResolutionDesc,
            _ => current
        };
    }

    public static ImageSortOrder WithDirection(ImageSortOrder current, bool ascending) => current switch
    {
        ImageSortOrder.FileNameAsc or ImageSortOrder.FileNameDesc =>
            ascending ? ImageSortOrder.FileNameAsc : ImageSortOrder.FileNameDesc,
        ImageSortOrder.ModifiedAsc or ImageSortOrder.ModifiedDesc =>
            ascending ? ImageSortOrder.ModifiedAsc : ImageSortOrder.ModifiedDesc,
        ImageSortOrder.FileSizeAsc or ImageSortOrder.FileSizeDesc =>
            ascending ? ImageSortOrder.FileSizeAsc : ImageSortOrder.FileSizeDesc,
        ImageSortOrder.PersonalRatingAsc or ImageSortOrder.PersonalRatingDesc =>
            ascending ? ImageSortOrder.PersonalRatingAsc : ImageSortOrder.PersonalRatingDesc,
        _ => ascending ? ImageSortOrder.ResolutionAsc : ImageSortOrder.ResolutionDesc
    };
}
