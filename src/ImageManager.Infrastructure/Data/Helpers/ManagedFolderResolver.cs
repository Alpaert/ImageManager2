using ImageManager.Core.Models;

namespace ImageManager.Infrastructure.Data.Helpers;

internal static class ManagedFolderResolver
{
    public static long? Resolve(string filePath, IEnumerable<FolderInfo> folders)
    {
        var directory = SqlPathHelper.NormalizeFolderPath(Path.GetDirectoryName(filePath) ?? filePath);
        return folders.Select(folder => (folder.Id, Path: SqlPathHelper.NormalizeFolderPath(folder.Path)))
            .Where(folder => directory.StartsWith(folder.Path, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(folder => folder.Path.Length).Select(folder => (long?)folder.Id).FirstOrDefault();
    }
}
