using ImageManager.App.Models;
using ImageManager.Common.Constants;
using ImageManager.Core.Catalog;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    private enum FolderNavigationOrigin { User, Automatic, Back, Parent }
    private enum FolderAvailability { Available, Missing, Unavailable }

    private sealed record FolderNavigationRequest(long Version, FolderNavigationOrigin Origin)
    {
        public bool IsShortcut => Origin is FolderNavigationOrigin.Back or FolderNavigationOrigin.Parent;
        public bool TargetMissing { get; set; }
    }

    private readonly Stack<BrowseLocation> _folderHistory = new();
    private long _folderLocationRequestVersion;
    private bool _folderShortcutInProgress;

    public bool CanUseFolderNavigationShortcuts => CurrentLocation is not null &&
        !IsShowingSearchResult && !IsRegionSearchActive && !SearchCoordinator.HasSimilarityScores;

    private FolderNavigationRequest BeginFolderLocationRequest(FolderNavigationOrigin origin)
        => new(Interlocked.Increment(ref _folderLocationRequestVersion), origin);

    private bool IsFolderLocationRequestCurrent(FolderNavigationRequest? navigation)
        => navigation is null || (navigation.Version == Volatile.Read(ref _folderLocationRequestVersion) &&
            (!navigation.IsShortcut || CanUseFolderNavigationShortcuts));

    private void CommitFolderHistory(BrowseLocation destination, FolderNavigationRequest? navigation)
    {
        if (navigation is null || SameLocation(CurrentLocation, destination)) return;
        if (navigation.Origin == FolderNavigationOrigin.Back)
        {
            if (_folderHistory.TryPeek(out var expected) && SameLocation(expected, destination))
                _folderHistory.Pop();
        }
        else if (navigation.Origin is (FolderNavigationOrigin.User or FolderNavigationOrigin.Parent) &&
            CurrentLocation is { } previous)
        {
            _folderHistory.Push(previous);
        }
    }

    private void CommitPhysicalFolderLocation(string folder, BrowseLocation location, FolderNavigationRequest? navigation)
    {
        // CurrentFolder's generated change callback projects the same BrowseLocation.
        CommitFolderHistory(location, navigation);
        CurrentFolder = folder;
        SetCurrentLocation(location);
    }

    public Task NavigateBackAsync() => RunFolderShortcutAsync(NavigateBackCoreAsync);

    public Task NavigateToParentAsync() => RunFolderShortcutAsync(async () =>
    {
        var location = CurrentLocation!;
        if (location.PhysicalPath is { } path && FindImportedRoot(path) is null)
            return;
        var breadcrumbs = FolderBreadcrumbs;
        if (breadcrumbs.Count <= 1) return;
        var parent = breadcrumbs[^2];
        var target = parent.VirtualFolderId is { } id
            ? BrowseLocation.ForVirtual(id) : BrowseLocation.ForPhysical(parent.Path);
        await NavigateToLocationCoreAsync(target, BeginFolderLocationRequest(FolderNavigationOrigin.Parent),
            CancellationToken.None);
    });

    private async Task RunFolderShortcutAsync(Func<Task> navigate)
    {
        if (_folderShortcutInProgress || !CanUseFolderNavigationShortcuts) return;
        _folderShortcutInProgress = true;
        try { await navigate(); }
        finally { _folderShortcutInProgress = false; }
    }

    private async Task NavigateBackCoreAsync()
    {
        if (_folderHistory.Count == 0) return;
        var navigation = BeginFolderLocationRequest(FolderNavigationOrigin.Back);
        var original = CurrentLocation;
        var skippedMissingTarget = false;
        bool IsCurrent() => IsFolderLocationRequestCurrent(navigation) &&
            SameLocation(original, CurrentLocation) && CanUseFolderNavigationShortcuts;

        while (IsCurrent() && _folderHistory.TryPeek(out var target))
        {
            if (SameLocation(original, target))
            {
                _folderHistory.Pop();
                continue;
            }

            navigation.TargetMissing = false;
            await NavigateToLocationCoreAsync(target, navigation, CancellationToken.None);
            if (!IsCurrent() || !navigation.TargetMissing) return;
            // An authoritative missing result during the target's own preparation.
            _folderHistory.Pop();
            skippedMissingTarget = true;
        }
        if (IsCurrent() && skippedMissingTarget) StatusText = "没有可返回的历史位置";
    }

    private static List<string> EnumerateShortcutMedia(string folder, bool recursive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IEnumerable<string> candidates;
        if (recursive)
        {
            // Verify access to the root before applying the normal recursive policy of skipping inaccessible children.
            using var rootEntries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            _ = rootEntries.MoveNext();
            candidates = Directory.EnumerateFiles(folder, "*.*",
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 });
        }
        else
        {
            candidates = Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly);
        }

        var files = new List<string>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (FileTypeConstants.IsMediaFile(candidate)) files.Add(candidate);
        }
        token.ThrowIfCancellationRequested();
        return files;
    }

    private static FolderAvailability ProbeBackTarget(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.Directory)
                ? FolderAvailability.Available : FolderAvailability.Missing;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // A missing entry on a reachable volume differs from an unavailable volume.
            for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
            {
                try
                {
                    if (File.GetAttributes(parent).HasFlag(FileAttributes.Directory))
                        return FolderAvailability.Missing;
                }
                catch (Exception parentError) when (parentError is FileNotFoundException or DirectoryNotFoundException)
                {
                    continue;
                }
                catch (Exception parentError) when (parentError is IOException or UnauthorizedAccessException)
                {
                    return FolderAvailability.Unavailable;
                }
            }
            return FolderAvailability.Unavailable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FolderAvailability.Unavailable;
        }
    }
}
