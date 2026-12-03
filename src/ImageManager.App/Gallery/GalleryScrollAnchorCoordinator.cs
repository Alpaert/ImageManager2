using Avalonia;
using Avalonia.Controls;
using ImageManager.App.Controls;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Core.Catalog;

namespace ImageManager.App.Gallery;

internal enum FolderScrollAnchorKind
{
    None,
    KeepTop,
    FolderCard,
    MediaSection
}

internal readonly record struct FolderScrollAnchor(
    FolderScrollAnchorKind Kind,
    string? FolderPath,
    int FallbackIndex,
    double RelativeY,
    double PreviousOffsetY,
    double PreviousMediaOffsetY);

internal readonly record struct ContinuousRefreshAnchor(
    bool KeepCurrentOffset,
    bool KeepTop,
    string? Path,
    int FallbackIndex,
    double RelativeY);

/// <summary>
/// 协调主画廊在后台同目录文件夹增删或连续流刷新时的滚动锚点捕获与恢复，避免滑块跳回顶部或错位。
/// </summary>
internal sealed class GalleryScrollAnchorCoordinator
{
    private const double TopThresholdDip = 1.0;

    private FolderScrollAnchor? _pendingFolderAnchor;

    public void ClearPendingFolderAnchor() => _pendingFolderAnchor = null;

    public void CaptureBeforeFolderItemsReplace(
        ScrollViewer viewer,
        ResponsiveFolderGridPanel? folderPanel,
        Control? activeMediaControl,
        IReadOnlyList<FolderViewItem> currentFolders)
    {
        _pendingFolderAnchor = null;
        if (viewer.Viewport.Height <= 0)
            return;

        var offsetY = viewer.Offset.Y;
        if (offsetY <= TopThresholdDip)
        {
            _pendingFolderAnchor = new FolderScrollAnchor(
                FolderScrollAnchorKind.KeepTop, null, 0, 0, 0, 0);
            return;
        }

        var mediaOffsetY = TryGetControlContentOffsetY(activeMediaControl, viewer);
        if (mediaOffsetY.HasValue && offsetY >= mediaOffsetY.Value - TopThresholdDip)
        {
            _pendingFolderAnchor = new FolderScrollAnchor(
                FolderScrollAnchorKind.MediaSection,
                null,
                0,
                0,
                offsetY,
                mediaOffsetY.Value);
            return;
        }

        if (folderPanel is null || currentFolders.Count == 0)
            return;

        var panelContentY = folderPanel.GetPanelContentOffsetY(viewer);
        var viewportY = Math.Max(0, offsetY - panelContentY);
        var viewportBottom = viewportY + viewer.Viewport.Height;
        var range = folderPanel.CurrentVisibleRange;
        var start = range.IsEmpty ? 0 : Math.Clamp(range.StartIndex, 0, currentFolders.Count);
        var end = range.IsEmpty ? currentFolders.Count : Math.Clamp(range.EndExclusive, start, currentFolders.Count);

        for (var i = start; i < end; i++)
        {
            if (folderPanel.TryGetItemRect(i, out var rect) &&
                rect.Bottom > viewportY && rect.Y < viewportBottom)
            {
                var path = currentFolders[i].FolderPath;
                if (!string.IsNullOrWhiteSpace(path))
                {
                    _pendingFolderAnchor = new FolderScrollAnchor(
                        FolderScrollAnchorKind.FolderCard,
                        path,
                        i,
                        rect.Y - viewportY,
                        offsetY,
                        mediaOffsetY ?? 0);
                    return;
                }
            }
        }
    }

    public double? RestoreAfterFolderItemsReplace(
        ScrollViewer viewer,
        ResponsiveFolderGridPanel? folderPanel,
        Control? activeMediaControl,
        IReadOnlyList<FolderViewItem> updatedFolders)
    {
        var anchor = _pendingFolderAnchor;
        _pendingFolderAnchor = null;
        if (anchor is null || viewer.Viewport.Height <= 0)
            return null;

        double targetY;
        switch (anchor.Value.Kind)
        {
            case FolderScrollAnchorKind.KeepTop:
                targetY = 0;
                break;

            case FolderScrollAnchorKind.MediaSection:
                var newMediaOffsetY = TryGetControlContentOffsetY(activeMediaControl, viewer);
                if (!newMediaOffsetY.HasValue)
                    return null;
                targetY = ComputeMediaSectionRestoredOffset(
                    anchor.Value.PreviousOffsetY,
                    anchor.Value.PreviousMediaOffsetY,
                    newMediaOffsetY.Value,
                    viewer.Extent.Height,
                    viewer.Viewport.Height);
                break;

            case FolderScrollAnchorKind.FolderCard:
                if (folderPanel is null || updatedFolders.Count == 0 || string.IsNullOrWhiteSpace(anchor.Value.FolderPath))
                    return null;
                var paths = new string[updatedFolders.Count];
                for (var i = 0; i < updatedFolders.Count; i++)
                    paths[i] = updatedFolders[i].FolderPath;
                var resolved = ResolveAnchorPathIndex(paths, anchor.Value.FolderPath, anchor.Value.FallbackIndex);
                if (resolved < 0 || !folderPanel.TryGetItemRect(resolved, out var rect))
                    return null;
                targetY = ComputeFolderCardRestoredOffset(
                    folderPanel.GetPanelContentOffsetY(viewer),
                    rect.Y,
                    anchor.Value.RelativeY,
                    viewer.Extent.Height,
                    viewer.Viewport.Height);
                break;

            default:
                return null;
        }

        if (Math.Abs(viewer.Offset.Y - targetY) >= 0.5)
            viewer.Offset = new Vector(viewer.Offset.X, targetY);
        return viewer.Offset.Y;
    }

    public static ContinuousRefreshAnchor CaptureContinuousRefreshAnchor(
        ScrollViewer viewer,
        Control? continuousPanel,
        ContinuousDisplayGeometrySnapshot? snapshot,
        ImageDisplayGeometryIndex? geometry)
    {
        var offsetY = viewer.Offset.Y;
        var viewportHeight = viewer.Viewport.Height;
        if (offsetY <= TopThresholdDip)
            return new ContinuousRefreshAnchor(KeepCurrentOffset: false, KeepTop: true, null, 0, 0);

        if (continuousPanel is null || snapshot is null || geometry is null || viewportHeight <= 0)
            return new ContinuousRefreshAnchor(KeepCurrentOffset: true, KeepTop: false, null, 0, 0);

        var panelContentY = TryGetControlContentOffsetY(continuousPanel, viewer);
        if (!panelContentY.HasValue)
            return new ContinuousRefreshAnchor(KeepCurrentOffset: true, KeepTop: false, null, 0, 0);

        if (!IsMediaPanelInViewport(offsetY, panelContentY.Value, viewportHeight))
            return new ContinuousRefreshAnchor(KeepCurrentOffset: true, KeepTop: false, null, 0, 0);

        var viewportY = offsetY - panelContentY.Value;
        var range = geometry.QueryViewport(viewportY, viewportHeight);
        var end = Math.Min(snapshot.Paths.Count, range.StartIndex + range.Count);
        for (var i = Math.Max(0, range.StartIndex); i < end; i++)
        {
            if (geometry.TryGetItemRect(i, out var rect) &&
                rect.Bottom > viewportY && rect.Y < viewportY + viewportHeight)
            {
                return new ContinuousRefreshAnchor(
                    KeepCurrentOffset: false,
                    KeepTop: false,
                    snapshot.Paths[i],
                    i,
                    rect.Y - viewportY);
            }
        }

        return new ContinuousRefreshAnchor(KeepCurrentOffset: true, KeepTop: false, null, 0, 0);
    }

    public static double? TryRestoreContinuousRefreshAnchor(
        ScrollViewer viewer,
        Control? continuousPanel,
        ContinuousDisplayGeometrySnapshot? snapshot,
        ImageDisplayGeometryIndex? geometry,
        ContinuousRefreshAnchor anchor)
    {
        if (anchor.KeepTop)
        {
            if (viewer.Offset.Y != 0)
                viewer.Offset = new Vector(viewer.Offset.X, 0);
            return 0;
        }

        if (anchor.KeepCurrentOffset)
            return viewer.Offset.Y;

        if (continuousPanel is null || snapshot is null || geometry is null ||
            snapshot.Paths.Count == 0 || string.IsNullOrWhiteSpace(anchor.Path))
            return null;

        var panelContentY = TryGetControlContentOffsetY(continuousPanel, viewer);
        if (!panelContentY.HasValue)
            return null;

        var index = ResolveAnchorPathIndex(snapshot.Paths, anchor.Path, anchor.FallbackIndex);
        if (index < 0 || !geometry.TryGetItemRect(index, out var rect))
            return null;

        var targetY = ComputeFolderCardRestoredOffset(
            panelContentY.Value,
            rect.Y,
            anchor.RelativeY,
            viewer.Extent.Height,
            viewer.Viewport.Height);
        if (Math.Abs(viewer.Offset.Y - targetY) >= 0.5)
            viewer.Offset = new Vector(viewer.Offset.X, targetY);
        return viewer.Offset.Y;
    }

    internal static bool IsMediaPanelInViewport(double offsetY, double mediaPanelContentY, double viewportHeight) =>
        viewportHeight > 0 && offsetY + viewportHeight > mediaPanelContentY + TopThresholdDip;

    internal static double ComputeFolderCardRestoredOffset(
        double panelContentY,
        double newItemY,
        double relativeY,
        double extentHeight,
        double viewportHeight)
    {
        var maxOffset = Math.Max(0, extentHeight - viewportHeight);
        return Math.Clamp(panelContentY + newItemY - relativeY, 0, maxOffset);
    }

    internal static double ComputeMediaSectionRestoredOffset(
        double previousOffsetY,
        double previousMediaOffsetY,
        double newMediaOffsetY,
        double extentHeight,
        double viewportHeight)
    {
        var maxOffset = Math.Max(0, extentHeight - viewportHeight);
        return Math.Clamp(previousOffsetY + (newMediaOffsetY - previousMediaOffsetY), 0, maxOffset);
    }

    internal static int ResolveAnchorPathIndex(
        IReadOnlyList<string> paths,
        string anchorPath,
        int fallbackIndex)
    {
        if (paths.Count == 0)
            return -1;

        var normalizedAnchor = FolderContentOperations.NormalizeComparisonPath(anchorPath);
        if ((uint)fallbackIndex < (uint)paths.Count &&
            string.Equals(
                FolderContentOperations.NormalizeComparisonPath(paths[fallbackIndex]),
                normalizedAnchor,
                StringComparison.OrdinalIgnoreCase))
        {
            return fallbackIndex;
        }

        for (var i = 0; i < paths.Count; i++)
        {
            if (string.Equals(
                FolderContentOperations.NormalizeComparisonPath(paths[i]),
                normalizedAnchor,
                StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return Math.Clamp(fallbackIndex, 0, paths.Count - 1);
    }

    private static double? TryGetControlContentOffsetY(Control? control, ScrollViewer viewer)
    {
        if (control is null || !control.IsEffectivelyVisible)
            return null;

        var origin = control.TranslatePoint(default, viewer);
        return origin.HasValue ? origin.Value.Y + viewer.Offset.Y : null;
    }
}
