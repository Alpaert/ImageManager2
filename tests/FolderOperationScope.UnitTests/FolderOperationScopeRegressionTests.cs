using ImageManager.Core.Catalog;
using Xunit;
using ScopeType = ImageManager.Core.Catalog.FolderOperationScope;

namespace FolderOperationScope.UnitTests;

/// <summary>
/// 迁移自原 FolderOperationScope.Tests 控制台回归程序的全部 9 项回归用例。
/// </summary>
public sealed class FolderOperationScopeRegressionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SameDirectoryOverlapsInEveryRecursionCombination(bool leftRecursive, bool rightRecursive)
    {
        const string path = @"C:\Pictures\Events";
        Assert.True(ScopeType.ForFolder(path, leftRecursive).Overlaps(ScopeType.ForFolder(path, rightRecursive)));
    }

    [Fact]
    public void ParentChildRecursionIsDirectional()
    {
        const string parent = @"C:\Pictures\Events";
        const string child = @"C:\Pictures\Events\2026";

        Assert.False(ScopeType.ForFolder(parent, false).Overlaps(ScopeType.ForFolder(child, false)));
        Assert.True(ScopeType.ForFolder(parent, true).Overlaps(ScopeType.ForFolder(child, false)));
        Assert.False(ScopeType.ForFolder(parent, false).Overlaps(ScopeType.ForFolder(child, true)));
    }

    [Fact]
    public void DifferentDirectoriesAndSimilarPrefixesDoNotOverlap()
    {
        var left = ScopeType.ForFolder(@"C:\Pictures\Events", true);
        Assert.False(left.Overlaps(ScopeType.ForFolder(@"C:\Pictures\Event", true)));
        Assert.False(left.Overlaps(ScopeType.ForFolder(@"C:\Pictures\Events2", true)));
        Assert.False(left.Overlaps(ScopeType.ForFolder(@"D:\Pictures\Events", true)));
    }

    [Fact]
    public void FolderAndFileScopesHonorCasingTrailingSeparatorsAndSelectionMode()
    {
        var recursive = ScopeType.ForFolder(@"C:\Pictures\Events\", true);
        var direct = ScopeType.ForFolder(@"C:\Pictures\Events\", false);
        var directFile = ScopeType.ForFiles([@"c:\pictures\events\cover.jpg", @"C:\Pictures\Events\COVER.jpg"]);
        var nestedFile = ScopeType.ForFiles([@"C:\Pictures\Events\2026\cover.jpg"]);
        var outsideFile = ScopeType.ForFiles([@"C:\Pictures\Event\cover.jpg"]);

        Assert.True(recursive.Overlaps(directFile));
        Assert.True(recursive.Overlaps(nestedFile));
        Assert.True(direct.Overlaps(directFile));
        Assert.False(direct.Overlaps(nestedFile));
        Assert.False(recursive.Overlaps(outsideFile));
        Assert.False(directFile.Overlaps(nestedFile));
        Assert.True(ScopeType.ForFiles([@"C:\Pictures\Events\cover.jpg"]).Overlaps(directFile));
    }

    [Fact]
    public void WindowsDriveRootHandlesDescendants()
    {
        var root = Path.GetPathRoot(Environment.CurrentDirectory);
        Assert.True(!string.IsNullOrEmpty(root) && Path.IsPathRooted(root) && root.Length >= 3 && root[1] == ':',
            $"Expected a Windows drive root, got '{root ?? "<null>"}'.");

        var child = Path.Combine(root!, "ImageManagerScopeRegression", "child");
        Assert.True(ScopeType.ForFolder(root!, true).Overlaps(ScopeType.ForFolder(child, false)));
    }

    [Fact]
    public void UncShareRootHandlesDescendants()
    {
        const string share = @"\\server\share\";
        var child = share + @"folder\child";
        Assert.True(ScopeType.ForFolder(share, true).Overlaps(ScopeType.ForFolder(child, false)));
    }

    [Fact]
    public void PathHelpersRespectDirectoryBoundaries()
    {
        var parent = Path.Combine(Path.GetTempPath(), "ImageManagerScopeRegression");
        Assert.True(FolderContentOperations.IsPathInside(Path.Combine(parent, "child"), parent));
        Assert.True(FolderContentOperations.IsPathInside(parent, parent));
        Assert.False(FolderContentOperations.IsPathInside(parent + "2", parent));
    }

    [Fact]
    public void MediaEnumerationAndCountsHonorRecursion()
    {
        var root = Path.Combine(Path.GetTempPath(), "ImageManagerScopeRegression", Guid.NewGuid().ToString("N"));
        var child = Path.Combine(root, "child");
        Directory.CreateDirectory(child);
        try
        {
            File.WriteAllText(Path.Combine(root, "a.JPG"), "image");
            File.WriteAllText(Path.Combine(root, "song.MP3"), "music");
            File.WriteAllText(Path.Combine(root, "notes.txt"), "text");
            File.WriteAllText(Path.Combine(child, "b.MP4"), "video");

            Assert.Equal(2, FolderContentOperations.GetDisplayCount(root));
            Assert.Equal(3, FolderContentOperations.GetDisplayCount(root, true));
            Assert.Equal(3, FolderContentOperations.EnumerateMediaFiles(root, true).Count);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void CopyAndMoveDestinationsRejectSourceDescendants()
    {
        var source = Path.Combine(Path.GetTempPath(), "ImageManagerScopeRegression", "source");
        Assert.False(FolderContentOperations.IsSafeCopyOrMoveDestination(source, source));
        Assert.False(FolderContentOperations.IsSafeCopyOrMoveDestination(source, Path.Combine(source, "child")));
        Assert.True(FolderContentOperations.IsSafeCopyOrMoveDestination(source, source + "2"));
        Assert.True(FolderContentOperations.IsSafeCopyOrMoveDestination(source, Path.Combine(Path.GetDirectoryName(source)!, "target")));
    }
}
