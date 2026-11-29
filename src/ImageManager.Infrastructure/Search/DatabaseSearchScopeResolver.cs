using Dapper;
using ImageManager.Core.Catalog;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 基于 SQLite 覆盖索引的轻量整型范围解析器：
/// - 物理目录（已纳管根目录 + 递归）优先走 idx_imagemeta_folderid_id(FolderId, Id) 覆盖索引，零磁盘扫盘、零路径拷贝；
/// - 非递归或未独立纳管子目录走 idx_imagemeta_filepath_nocase 索引前缀过滤；
/// - 虚拟合集直接走 VirtualFolderMember 递归 CTE 生成压缩位图（百万图仅约 130 KB）。
/// </summary>
public sealed class DatabaseSearchScopeResolver(IDbContextFactory dbFactory) : ISearchScopeResolver
{
    private const int PathHydrationChunkSize = 500;
    private readonly IDbContextFactory _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));

    public async Task<SearchIdScope> ResolveIdScopeAsync(
        BrowseLocation? location,
        bool recursive,
        CancellationToken ct = default)
    {
        if (location is null)
            return SearchIdScope.Unrestricted;

        using var conn = _dbFactory.CreateConnection();
        if (location.Kind == BrowseLocationKind.Virtual && location.VirtualFolderId is { } virtualId)
            return await ResolveVirtualScopeAsync(conn, virtualId, recursive, ct).ConfigureAwait(false);

        if (location.PhysicalPath is { Length: > 0 } physicalPath)
            return await ResolvePhysicalScopeAsync(conn, physicalPath, recursive, ct).ConfigureAwait(false);

        return SearchIdScope.Empty;
    }

    public async Task<Dictionary<long, string>> GetPathsByIdsAsync(
        IReadOnlyCollection<long> imageMetaIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<long, string>(imageMetaIds.Count);
        if (imageMetaIds.Count == 0)
            return result;

        var distinctIds = imageMetaIds.Distinct().ToArray();
        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctIds.Chunk(PathHydrationChunkSize))
        {
            ct.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<(long Id, string FilePath)>(
                new CommandDefinition(
                    "SELECT Id, FilePath FROM ImageMeta WHERE Id IN @Ids",
                    new { Ids = chunk },
                    cancellationToken: ct)).ConfigureAwait(false);
            foreach (var row in rows)
                result[row.Id] = row.FilePath;
        }

        return result;
    }

    public async Task<long?> GetImageIdByPathAsync(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        using var conn = _dbFactory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<long?>(
            new CommandDefinition(
                "SELECT Id FROM ImageMeta WHERE FilePath = @Path COLLATE NOCASE LIMIT 1",
                new { Path = Path.GetFullPath(filePath) },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    private static async Task<SearchIdScope> ResolvePhysicalScopeAsync(
        SqliteConnection conn,
        string folderPath,
        bool recursive,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(folderPath);
        var trimmedRoot = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPrefix = SqlPathHelper.NormalizeFolderPath(fullPath);
        var prefixLike = SqlPathHelper.GetFolderLikePattern(normalizedPrefix);

        if (recursive)
        {
            var matchedFolders = (await conn.QueryAsync<(long Id, string Path)>(
                new CommandDefinition(
                    """
                    SELECT Id, Path FROM Folder
                    WHERE rtrim(rtrim(Path, '\'), '/') = @Trimmed COLLATE NOCASE
                       OR Path LIKE @PrefixLike ESCAPE '\' COLLATE NOCASE
                    """,
                    new { Trimmed = trimmedRoot, PrefixLike = prefixLike },
                    cancellationToken: ct)).ConfigureAwait(false)).AsList();

            var hasExactRoot = matchedFolders.Any(f => string.Equals(
                f.Path.TrimEnd('\\', '/'),
                trimmedRoot,
                StringComparison.OrdinalIgnoreCase));

            if (hasExactRoot && matchedFolders.Count > 0)
            {
                var bitmaps = new List<CompressedIdBitmap>(matchedFolders.Count + 1);
                foreach (var folder in matchedFolders)
                {
                    ct.ThrowIfCancellationRequested();
                    var bmp = await StreamSortedIdsAsync(
                        conn,
                        "SELECT Id FROM ImageMeta WHERE FolderId = $fid ORDER BY Id",
                        cmd =>
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = "$fid";
                            p.Value = folder.Id;
                            cmd.Parameters.Add(p);
                        },
                        ct).ConfigureAwait(false);
                    if (!bmp.IsEmpty)
                        bitmaps.Add(bmp);
                }

                // 兼容历史库中极少数 FolderId IS NULL 的记录，确保 100% 召回不漏图。
                var unassigned = await StreamSortedIdsAsync(
                    conn,
                    "SELECT Id FROM ImageMeta WHERE FolderId IS NULL AND FilePath LIKE $like ESCAPE '\\' COLLATE NOCASE ORDER BY Id",
                    cmd =>
                    {
                        var p = cmd.CreateParameter();
                        p.ParameterName = "$like";
                        p.Value = prefixLike;
                        cmd.Parameters.Add(p);
                    },
                    ct).ConfigureAwait(false);
                if (!unassigned.IsEmpty)
                    bitmaps.Add(unassigned);

                return SearchIdScope.FromBitmap(CompressedIdBitmap.OrMany(bitmaps));
            }
        }

        // 非递归目录或未单独纳管的物理子目录：使用统一路径边界谓词直出有序 ID 位图。
        var (predicate, _) = SqlPathHelper.CreateFolderPredicate("FilePath", fullPath, recursive);
        var sql = $"SELECT Id FROM ImageMeta WHERE {predicate} ORDER BY Id";
        var pathBitmap = await StreamSortedIdsAsync(
            conn,
            sql,
            cmd =>
            {
                var pLike = cmd.CreateParameter();
                pLike.ParameterName = "@ScopeLike";
                pLike.Value = prefixLike;
                cmd.Parameters.Add(pLike);

                if (!recursive)
                {
                    var pPrefix = cmd.CreateParameter();
                    pPrefix.ParameterName = "@ScopePrefix";
                    pPrefix.Value = normalizedPrefix;
                    cmd.Parameters.Add(pPrefix);
                }
            },
            ct).ConfigureAwait(false);

        return SearchIdScope.FromBitmap(pathBitmap);
    }

    private static async Task<SearchIdScope> ResolveVirtualScopeAsync(
        SqliteConnection conn,
        long virtualFolderId,
        bool recursive,
        CancellationToken ct)
    {
        var sql = recursive
            ? """
              WITH RECURSIVE SubFolders(Id) AS (
                  SELECT $rootId
                  UNION ALL
                  SELECT vf.Id
                  FROM VirtualFolder vf
                  INNER JOIN SubFolders sf ON vf.ParentId = sf.Id
              )
              SELECT DISTINCT vfm.ImageMetaId
              FROM VirtualFolderMember vfm
              INNER JOIN SubFolders sf ON sf.Id = vfm.VirtualFolderId
              ORDER BY vfm.ImageMetaId
              """
            : """
              SELECT ImageMetaId
              FROM VirtualFolderMember
              WHERE VirtualFolderId = $rootId
              ORDER BY ImageMetaId
              """;

        var bitmap = await StreamSortedIdsAsync(
            conn,
            sql,
            cmd =>
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "$rootId";
                p.Value = virtualFolderId;
                cmd.Parameters.Add(p);
            },
            ct).ConfigureAwait(false);

        return SearchIdScope.FromBitmap(bitmap);
    }

    private static async Task<CompressedIdBitmap> StreamSortedIdsAsync(
        SqliteConnection conn,
        string sql,
        Action<SqliteCommand> bindParameters,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        bindParameters(cmd);
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return CompressedIdBitmap.FromSortedIds(ReadSortedIds(reader, ct));
    }

    private static IEnumerable<long> ReadSortedIds(SqliteDataReader reader, CancellationToken ct)
    {
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return reader.GetInt64(0);
        }
    }
}
