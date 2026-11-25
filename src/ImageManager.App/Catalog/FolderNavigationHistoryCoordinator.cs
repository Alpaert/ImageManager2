using System.IO;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Core.Catalog;

namespace ImageManager.App.Catalog;

internal enum FolderNavigationOrigin { User, Automatic, Back, Parent }

internal enum FolderAvailability { Available, Missing, Unavailable }

internal sealed record FolderNavigationRequest(long Version, FolderNavigationOrigin Origin)
{
    public bool IsShortcut => Origin is FolderNavigationOrigin.Back or FolderNavigationOrigin.Parent;
    public bool TargetMissing { get; set; }
}

/// <summary>
/// 目录浏览历史栈、快捷键返回上一位置/上一级防重入调度及目标可读性探测协作者。
/// </summary>
internal sealed class FolderNavigationHistoryCoordinator
{
    private readonly Func<BrowseLocation?> _getCurrentLocation;
    private readonly Action<string> _setCurrentFolder;
    private readonly Action<BrowseLocation> _setCurrentLocation;
    private readonly Func<bool> _getCanUseShortcuts;
    private readonly Func<string, FolderTreeNode?> _findImportedRoot;
    private readonly Func<IReadOnlyList<FolderTreeNode>> _getBreadcrumbs;
    private readonly Func<BrowseLocation, FolderNavigationRequest, CancellationToken, Task> _navigateToLocationCoreAsync;
    private readonly Action<string> _setStatusText;
    private readonly Func<BrowseLocation?, BrowseLocation?, bool> _sameLocation;

    private readonly Stack<BrowseLocation> _history = new();
    private long _locationRequestVersion;
    private bool _shortcutInProgress;

    public FolderNavigationHistoryCoordinator(
        Func<BrowseLocation?> getCurrentLocation,
        Action<string> setCurrentFolder,
        Action<BrowseLocation> setCurrentLocation,
        Func<bool> getCanUseShortcuts,
        Func<string, FolderTreeNode?> findImportedRoot,
        Func<IReadOnlyList<FolderTreeNode>> getBreadcrumbs,
        Func<BrowseLocation, FolderNavigationRequest, CancellationToken, Task> navigateToLocationCoreAsync,
        Action<string> setStatusText,
        Func<BrowseLocation?, BrowseLocation?, bool> sameLocation)
    {
        _getCurrentLocation = getCurrentLocation;
        _setCurrentFolder = setCurrentFolder;
        _setCurrentLocation = setCurrentLocation;
        _getCanUseShortcuts = getCanUseShortcuts;
        _findImportedRoot = findImportedRoot;
        _getBreadcrumbs = getBreadcrumbs;
        _navigateToLocationCoreAsync = navigateToLocationCoreAsync;
        _setStatusText = setStatusText;
        _sameLocation = sameLocation;
    }

    public FolderNavigationRequest BeginRequest(FolderNavigationOrigin origin)
        => new(Interlocked.Increment(ref _locationRequestVersion), origin);

    public bool IsRequestCurrent(FolderNavigationRequest? navigation)
        => navigation is null || (navigation.Version == Volatile.Read(ref _locationRequestVersion) &&
            (!navigation.IsShortcut || _getCanUseShortcuts()));

    public void CommitHistory(BrowseLocation destination, FolderNavigationRequest? navigation)
    {
        var current = _getCurrentLocation();
        if (navigation is null || _sameLocation(current, destination))
            return;

        if (navigation.Origin == FolderNavigationOrigin.Back)
        {
            if (_history.TryPeek(out var expected) && _sameLocation(expected, destination))
                _history.Pop();
        }
        else if (navigation.Origin is (FolderNavigationOrigin.User or FolderNavigationOrigin.Parent) &&
                 current is { } previous)
        {
            _history.Push(previous);
        }
    }

    public void CommitPhysicalLocation(string folder, BrowseLocation location, FolderNavigationRequest? navigation)
    {
        CommitHistory(location, navigation);
        _setCurrentFolder(folder);
        _setCurrentLocation(location);
    }

    public Task NavigateBackAsync() => RunShortcutAsync(NavigateBackCoreAsync);

    public Task NavigateToParentAsync() => RunShortcutAsync(async () =>
    {
        var location = _getCurrentLocation()!;
        if (location.PhysicalPath is { } path && _findImportedRoot(path) is null)
            return;

        var breadcrumbs = _getBreadcrumbs();
        if (breadcrumbs.Count <= 1)
            return;

        var parent = breadcrumbs[^2];
        var target = parent.VirtualFolderId is { } id
            ? BrowseLocation.ForVirtual(id)
            : BrowseLocation.ForPhysical(parent.Path);
        await _navigateToLocationCoreAsync(target, BeginRequest(FolderNavigationOrigin.Parent), CancellationToken.None);
    });

    private async Task RunShortcutAsync(Func<Task> navigate)
    {
        if (_shortcutInProgress || !_getCanUseShortcuts())
            return;

        _shortcutInProgress = true;
        try { await navigate(); }
        finally { _shortcutInProgress = false; }
    }

    private async Task NavigateBackCoreAsync()
    {
        if (_history.Count == 0)
            return;

        var navigation = BeginRequest(FolderNavigationOrigin.Back);
        var original = _getCurrentLocation();
        var skippedMissingTarget = false;
        bool IsCurrent() => IsRequestCurrent(navigation) &&
            _sameLocation(original, _getCurrentLocation()) && _getCanUseShortcuts();

        while (IsCurrent() && _history.TryPeek(out var target))
        {
            if (_sameLocation(original, target))
            {
                _history.Pop();
                continue;
            }

            navigation.TargetMissing = false;
            await _navigateToLocationCoreAsync(target, navigation, CancellationToken.None);
            if (!IsCurrent() || !navigation.TargetMissing)
                return;

            _history.Pop();
            skippedMissingTarget = true;
        }

        if (IsCurrent() && skippedMissingTarget)
            _setStatusText("没有可返回的历史位置");
    }

    public static List<string> EnumerateShortcutMedia(string folder, bool recursive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IEnumerable<string> candidates;
        if (recursive)
        {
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
            if (FileTypeConstants.IsMediaFile(candidate))
                files.Add(candidate);
        }

        token.ThrowIfCancellationRequested();
        return files;
    }

    public static FolderAvailability ProbeBackTarget(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.Directory)
                ? FolderAvailability.Available : FolderAvailability.Missing;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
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
