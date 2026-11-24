namespace ImageManager.Core.Catalog;

public enum ImageSortOrder
{
    FileNameAsc, FileNameDesc,
    ModifiedAsc, ModifiedDesc,
    FileSizeAsc, FileSizeDesc,
    ResolutionAsc, ResolutionDesc,
    PersonalRatingAsc, PersonalRatingDesc
}

public enum ImageSortScope
{
    AllFiles,
    FolderGrouped
}
