namespace ImageManager.App.Models;

public sealed record MediaScopeMember(
    long? MediaId,
    string FilePath,
    IReadOnlyList<long> MembershipFolderIds,
    long? GroupFolderId = null,
    int GroupOrder = 0);

/// <summary>Media identities and their projected groups for one captured browse source.</summary>
public sealed class MediaScopeSnapshot
{
    public MediaScopeSnapshot(BrowseLocation location, bool recursive, int contentVersion,
        IEnumerable<MediaScopeMember> members)
    {
        Location = location;
        Recursive = recursive;
        ContentVersion = contentVersion;
        Members = members.ToArray();
        ByPath = Members.ToDictionary(member => member.FilePath, StringComparer.OrdinalIgnoreCase);
    }

    public BrowseLocation Location { get; }
    public bool Recursive { get; }
    public int ContentVersion { get; }
    public IReadOnlyList<MediaScopeMember> Members { get; }
    public IReadOnlyDictionary<string, MediaScopeMember> ByPath { get; }

    internal IReadOnlyDictionary<string, string> MatchPathsById(MediaScopeSnapshot next)
    {
        var nextById = next.Members.Where(member => member.MediaId.HasValue)
            .ToDictionary(member => member.MediaId!.Value);
        return Members.Where(member => member.MediaId.HasValue && nextById.ContainsKey(member.MediaId.Value))
            .ToDictionary(member => member.FilePath, member => nextById[member.MediaId!.Value].FilePath,
                StringComparer.OrdinalIgnoreCase);
    }

    internal List<string> PreserveRelativeOrder(MediaScopeSnapshot previous, IReadOnlyList<string> previousOrder,
        IReadOnlyList<string> sortedPaths, bool grouped)
    {
        var pathUpdates = previous.MatchPathsById(this);
        int Group(MediaScopeMember member) => grouped ? member.GroupOrder : 0;
        var retained = new Dictionary<int, List<string>>();
        var keptPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var oldPath in previousOrder)
        {
            if (!pathUpdates.TryGetValue(oldPath, out var path)) continue;
            var before = previous.ByPath[oldPath];
            var after = ByPath[path];
            if (grouped && before.GroupFolderId != after.GroupFolderId) continue;
            var group = Group(after);
            if (!retained.TryGetValue(group, out var groupPaths))
                retained[group] = groupPaths = new();
            groupPaths.Add(path);
            keptPaths.Add(path);
        }

        var rank = sortedPaths.Select((path, index) => (path, index))
            .ToDictionary(pair => pair.path, pair => pair.index, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(sortedPaths.Count);
        foreach (var grouping in sortedPaths.GroupBy(path => Group(ByPath[path])))
        {
            if (!retained.TryGetValue(grouping.Key, out var anchors))
            {
                result.AddRange(grouping);
                continue;
            }
            var anchor = 0;
            foreach (var path in grouping)
            {
                if (keptPaths.Contains(path)) continue;
                while (anchor < anchors.Count && rank[anchors[anchor]] < rank[path])
                    result.Add(anchors[anchor++]);
                result.Add(path);
            }
            while (anchor < anchors.Count) result.Add(anchors[anchor++]);
        }
        return result;
    }
}
