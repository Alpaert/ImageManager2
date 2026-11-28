using Dapper;
using ImageManager.Core.Models;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Data.Helpers;

internal static class ManagedFolderResolver
{
    public static async Task<IReadOnlyList<FolderInfo>> LoadFoldersAsync(
        SqliteConnection conn,
        SqliteTransaction? txn = null,
        CancellationToken ct = default)
    {
        var folders = await conn.QueryAsync<FolderInfo>(new CommandDefinition(
            "SELECT Id, Path FROM Folder",
            transaction: txn,
            cancellationToken: ct)).ConfigureAwait(false);
        return folders.ToList();
    }

    public static long? Resolve(string filePath, IEnumerable<FolderInfo> folders)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        var rawDirectory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(rawDirectory))
            return null;

        var directory = SqlPathHelper.NormalizeFolderPath(rawDirectory);
        return folders
            .Where(folder => !string.IsNullOrWhiteSpace(folder.Path))
            .Select(folder => (folder.Id, Path: SqlPathHelper.NormalizeFolderPath(folder.Path)))
            .Where(folder => directory.StartsWith(folder.Path, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(folder => folder.Path.Length)
            .Select(folder => (long?)folder.Id)
            .FirstOrDefault();
    }
}
