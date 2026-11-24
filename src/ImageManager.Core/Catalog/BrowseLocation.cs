namespace ImageManager.Core.Catalog;

public enum BrowseLocationKind { Physical, Virtual }

/// <summary>A navigation identity. Virtual locations never carry a filesystem path.</summary>
public sealed record BrowseLocation
{
    public BrowseLocationKind Kind { get; }
    public string? PhysicalPath { get; }
    public long? VirtualFolderId { get; }
    public string CacheKey => Kind == BrowseLocationKind.Virtual
        ? $"virtual:{VirtualFolderId}" : $"physical:{PhysicalPath?.ToUpperInvariant()}";

    private BrowseLocation(BrowseLocationKind kind, string? physicalPath, long? virtualFolderId)
        => (Kind, PhysicalPath, VirtualFolderId) = (kind, physicalPath, virtualFolderId);

    public static BrowseLocation ForPhysical(string path)
        => new(BrowseLocationKind.Physical, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), null);

    public static BrowseLocation ForVirtual(long id)
        => id > 0 ? new(BrowseLocationKind.Virtual, null, id) : throw new ArgumentOutOfRangeException(nameof(id));
}
