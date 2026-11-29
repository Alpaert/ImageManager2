using System.Text.Json;
using ImageManager.Core.Catalog;

namespace ImageManager.Core.Search;

public enum SearchScopeMode
{
    CurrentDirect = 0,
    CurrentRecursive = 1,
    AllLibrary = 2,
    Custom = 3
}

/// <summary>
/// 自定义搜索范围中的单个目标节点（物理文件夹或虚拟合集，支持节点级递归开关）。
/// </summary>
public sealed record SearchScopeTarget(
    BrowseLocationKind Kind,
    string? PhysicalPath,
    long? VirtualFolderId,
    bool Recursive = true,
    string? DisplayName = null)
{
    public static SearchScopeTarget ForPhysical(string path, bool recursive = true, string? displayName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = NormalizePhysicalPath(path);
        return new SearchScopeTarget(
            BrowseLocationKind.Physical,
            normalized,
            null,
            recursive,
            string.IsNullOrWhiteSpace(displayName) ? ExtractFolderName(normalized) : displayName.Trim());
    }

    public static SearchScopeTarget ForVirtual(long virtualFolderId, bool recursive = true, string? displayName = null)
    {
        if (virtualFolderId <= 0)
            throw new ArgumentOutOfRangeException(nameof(virtualFolderId));
        return new SearchScopeTarget(
            BrowseLocationKind.Virtual,
            null,
            virtualFolderId,
            recursive,
            string.IsNullOrWhiteSpace(displayName) ? $"合集 #{virtualFolderId}" : displayName.Trim());
    }

    public BrowseLocation? ToBrowseLocation() => Kind switch
    {
        BrowseLocationKind.Physical when !string.IsNullOrWhiteSpace(PhysicalPath) => BrowseLocation.ForPhysical(PhysicalPath),
        BrowseLocationKind.Virtual when VirtualFolderId is > 0 => BrowseLocation.ForVirtual(VirtualFolderId.Value),
        _ => null
    };

    public string EffectiveDisplayName =>
        !string.IsNullOrWhiteSpace(DisplayName)
            ? DisplayName!
            : Kind == BrowseLocationKind.Physical && !string.IsNullOrWhiteSpace(PhysicalPath)
                ? ExtractFolderName(PhysicalPath!)
                : VirtualFolderId is > 0
                    ? $"合集 #{VirtualFolderId.Value}"
                    : "未知位置";

    public static string NormalizePhysicalPath(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static bool IsStrictPhysicalDescendant(string candidatePath, string ancestorPath)
    {
        var candidate = NormalizePhysicalPath(candidatePath);
        var ancestor = NormalizePhysicalPath(ancestorPath);
        if (candidate.Length <= ancestor.Length)
            return false;

        var prefix = ancestor.EndsWith(Path.DirectorySeparatorChar) || ancestor.EndsWith(Path.AltDirectorySeparatorChar)
            ? ancestor
            : ancestor + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractFolderName(string normalizedPath)
    {
        var name = Path.GetFileName(normalizedPath);
        return string.IsNullOrWhiteSpace(name) ? normalizedPath : name;
    }
}

/// <summary>
/// 全局统一搜索范围选择（覆盖 Tag 布尔、自然语言、以图搜图、截图与局部框选全部搜索入口）。
/// </summary>
public sealed record SearchScopeSelection(
    SearchScopeMode Mode,
    bool IncludeArchivedFolders = false,
    IReadOnlyList<SearchScopeTarget>? CustomTargets = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static SearchScopeSelection Default { get; } = new(SearchScopeMode.CurrentDirect, false, []);

    public static SearchScopeSelection CurrentDirect { get; } = new(SearchScopeMode.CurrentDirect, false, []);

    public static SearchScopeSelection CurrentRecursive { get; } = new(SearchScopeMode.CurrentRecursive, false, []);

    public static SearchScopeSelection AllLibrary(bool includeArchived = false)
        => new(SearchScopeMode.AllLibrary, includeArchived, []);

    public static SearchScopeSelection Custom(IEnumerable<SearchScopeTarget> targets, bool includeArchived = false)
        => new(SearchScopeMode.Custom, includeArchived, NormalizeCustomTargets(targets));

    public IReadOnlyList<SearchScopeTarget> EffectiveCustomTargets => CustomTargets ?? [];

    /// <summary>
    /// 处于全图库或自定义多选模式时，切换左侧浏览目录不会覆盖当前搜索范围。
    /// </summary>
    public bool IsLockedCrossLocation => Mode is SearchScopeMode.AllLibrary or SearchScopeMode.Custom;

    public string FormatButtonLabel(BrowseLocation? currentLocation)
    {
        var isVirtual = currentLocation?.Kind == BrowseLocationKind.Virtual;
        return Mode switch
        {
            SearchScopeMode.CurrentDirect => isVirtual ? "当前合集" : "当前文件夹",
            SearchScopeMode.CurrentRecursive => isVirtual ? "当前及子合集" : "当前及子文件夹",
            SearchScopeMode.AllLibrary => IncludeArchivedFolders ? "全图库(含归档)" : "全图库",
            SearchScopeMode.Custom => EffectiveCustomTargets.Count == 0
                ? "自选(未选)"
                : $"自选范围 ({EffectiveCustomTargets.Count})",
            _ => "当前文件夹"
        };
    }

    public string FormatTooltip(BrowseLocation? currentLocation)
    {
        return Mode switch
        {
            SearchScopeMode.CurrentDirect => currentLocation?.Kind == BrowseLocationKind.Virtual
                ? "搜索范围：仅当前合集（不含子合集）"
                : $"搜索范围：仅当前文件夹（{currentLocation?.PhysicalPath ?? "未选择"}）",
            SearchScopeMode.CurrentRecursive => currentLocation?.Kind == BrowseLocationKind.Virtual
                ? "搜索范围：当前合集及所有子合集"
                : $"搜索范围：当前及所有子文件夹（{currentLocation?.PhysicalPath ?? "未选择"}）",
            SearchScopeMode.AllLibrary => IncludeArchivedFolders
                ? "搜索范围：全图库所有文件夹（包含已归档文件夹）"
                : "搜索范围：全图库所有活跃文件夹（自动排除已归档文件夹）",
            SearchScopeMode.Custom => EffectiveCustomTargets.Count == 0
                ? "搜索范围：自定义多选（尚未勾选任何文件夹或合集）"
                : "自定义搜索范围（并集）：\n" + string.Join("\n", EffectiveCustomTargets.Select(t =>
                    $"• {(t.Kind == BrowseLocationKind.Virtual ? "[合集] " : "")}{t.EffectiveDisplayName}（{(t.Recursive ? "含子项" : "仅直属")}）")),
            _ => "搜索范围"
        };
    }

    /// <summary>
    /// 规范化自定义目标列表：合并重复项并消除已被递归父物理目录完全覆盖的子物理目录。
    /// </summary>
    public static IReadOnlyList<SearchScopeTarget> NormalizeCustomTargets(IEnumerable<SearchScopeTarget>? targets)
    {
        if (targets is null)
            return [];

        var physicalMap = new Dictionary<string, SearchScopeTarget>(StringComparer.OrdinalIgnoreCase);
        var virtualMap = new Dictionary<long, SearchScopeTarget>();

        foreach (var target in targets)
        {
            if (target is null)
                continue;

            if (target.Kind == BrowseLocationKind.Physical && !string.IsNullOrWhiteSpace(target.PhysicalPath))
            {
                var normalized = SearchScopeTarget.NormalizePhysicalPath(target.PhysicalPath!);
                if (physicalMap.TryGetValue(normalized, out var existing))
                {
                    physicalMap[normalized] = existing with
                    {
                        Recursive = existing.Recursive || target.Recursive,
                        DisplayName = string.IsNullOrWhiteSpace(existing.DisplayName) ? target.DisplayName : existing.DisplayName
                    };
                }
                else
                {
                    physicalMap[normalized] = SearchScopeTarget.ForPhysical(normalized, target.Recursive, target.DisplayName);
                }
            }
            else if (target.Kind == BrowseLocationKind.Virtual && target.VirtualFolderId is > 0)
            {
                var id = target.VirtualFolderId.Value;
                if (virtualMap.TryGetValue(id, out var existing))
                {
                    virtualMap[id] = existing with
                    {
                        Recursive = existing.Recursive || target.Recursive,
                        DisplayName = string.IsNullOrWhiteSpace(existing.DisplayName) ? target.DisplayName : existing.DisplayName
                    };
                }
                else
                {
                    virtualMap[id] = SearchScopeTarget.ForVirtual(id, target.Recursive, target.DisplayName);
                }
            }
        }

        // 若某物理目录以 Recursive=true 选中，自动折叠掉其下所有物理子目录，避免重复扫索引。
        var recursiveAncestors = physicalMap.Values
            .Where(t => t.Recursive && !string.IsNullOrWhiteSpace(t.PhysicalPath))
            .Select(t => t.PhysicalPath!)
            .ToArray();

        var result = new List<SearchScopeTarget>(physicalMap.Count + virtualMap.Count);
        foreach (var item in physicalMap.Values.OrderBy(t => t.PhysicalPath, StringComparer.OrdinalIgnoreCase))
        {
            var covered = false;
            foreach (var ancestor in recursiveAncestors)
            {
                if (SearchScopeTarget.IsStrictPhysicalDescendant(item.PhysicalPath!, ancestor))
                {
                    covered = true;
                    break;
                }
            }

            if (!covered)
                result.Add(item);
        }

        foreach (var item in virtualMap.Values.OrderBy(t => t.VirtualFolderId))
            result.Add(item);

        return result;
    }

    public string Serialize()
    {
        var dto = new PersistedSelectionDto
        {
            Mode = (int)Mode,
            IncludeArchived = IncludeArchivedFolders,
            Targets = EffectiveCustomTargets.Select(t => new PersistedTargetDto
            {
                Kind = (int)t.Kind,
                Path = t.PhysicalPath,
                VirtualId = t.VirtualFolderId,
                Recursive = t.Recursive,
                Name = t.DisplayName
            }).ToList()
        };
        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    public static SearchScopeSelection Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Default;

        try
        {
            var dto = JsonSerializer.Deserialize<PersistedSelectionDto>(json, JsonOptions);
            if (dto is null)
                return Default;

            var mode = Enum.IsDefined(typeof(SearchScopeMode), dto.Mode)
                ? (SearchScopeMode)dto.Mode
                : SearchScopeMode.CurrentDirect;

            var targets = new List<SearchScopeTarget>();
            if (dto.Targets is not null)
            {
                foreach (var t in dto.Targets)
                {
                    if (t.Kind == (int)BrowseLocationKind.Physical && !string.IsNullOrWhiteSpace(t.Path))
                        targets.Add(SearchScopeTarget.ForPhysical(t.Path!, t.Recursive, t.Name));
                    else if (t.Kind == (int)BrowseLocationKind.Virtual && t.VirtualId is > 0)
                        targets.Add(SearchScopeTarget.ForVirtual(t.VirtualId.Value, t.Recursive, t.Name));
                }
            }

            return new SearchScopeSelection(mode, dto.IncludeArchived, NormalizeCustomTargets(targets));
        }
        catch
        {
            return Default;
        }
    }

    private sealed class PersistedSelectionDto
    {
        public int Mode { get; set; }
        public bool IncludeArchived { get; set; }
        public List<PersistedTargetDto>? Targets { get; set; }
    }

    private sealed class PersistedTargetDto
    {
        public int Kind { get; set; }
        public string? Path { get; set; }
        public long? VirtualId { get; set; }
        public bool Recursive { get; set; } = true;
        public string? Name { get; set; }
    }
}
