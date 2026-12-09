using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using TagEditWindow = ImageManager.App.Views.Settings.TagEditWindow;

namespace ImageManager.App.Gallery;

/// <summary>
/// Coordinates single-item and batch tag/rating editing dialogs and screen-clamped placement.
/// </summary>
internal sealed class TagEditDialogCoordinator
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private readonly Window _owner;
    private readonly Func<MainWindowViewModel> _getVm;

    public TagEditDialogCoordinator(Window owner, Func<MainWindowViewModel> getVm)
    {
        _owner = owner;
        _getVm = getVm;
    }

    public async Task<bool> EditTagForItemAsync(ImageViewItem item, Point? placement, Point? lastClickScreenPos)
    {
        var vm = _getVm();
        var allTags = vm.GetAllTagCountsSnapshot();

        var currentTags = item.Tags;
        if (currentTags.Count == 0)
        {
            var tagsFromDb = await vm.GetTagsForFileAsync(item.FilePath);
            if (tagsFromDb.Count > 0)
            {
                item.Tags = tagsFromDb;
                item.NotifyAll();
                currentTags = tagsFromDb;
            }
        }

        using var ratingEditor = vm.CreateSingleRatingEditor(item.FilePath);
        var tagVm = new TagEditViewModel(
            string.Join(", ", currentTags),
            allTags,
            vm.AppSettings.FavoriteTags,
            vm.AppSettings.MaxTagSuggestionCount,
            onRenameTag: (oldName, newName) => vm.RenameTagAsync(oldName, newName),
            onMergeTags: (oldName, newName) => vm.MergeTagsAsync(oldName, newName))
        {
            RatingEditor = ratingEditor
        };

        var win = new TagEditWindow { DataContext = tagVm };
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.Position = ComputeClampedPosition(placement ?? lastClickScreenPos, (int)win.Width, (int)win.Height);
        var result = await win.ShowDialog<bool>(_owner);

        if (result)
        {
            var newTags = tagVm.ResultText
                .Split(',')
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (tagVm.WasClearedAllTags && newTags.Count == 0)
            {
                await vm.ClearTagsFromImagesBatchAsync([item.FilePath]);
            }
            else
            {
                await vm.SetImageTagsAsync(
                    item.FilePath,
                    newTags,
                    resetAutoTagAndSuppressions: tagVm.WasClearedAllTags);
                await vm.RefreshTagCountsAsync(forceRefresh: true);
            }

            item.Tags = newTags;
            item.NotifyAll();
            await vm.SaveSettingsAsync();
        }

        return result;
    }

    public async Task EditTagsForItemsAsync(List<ImageViewItem> items)
    {
        var vm = _getVm();
        var allTags = vm.GetAllTagCountsSnapshot();
        var filePaths = items.Select(i => i.FilePath).ToList();
        var tagsDict = await vm.EnsureTagsLoadedAsync(filePaths);

        foreach (var item in items)
        {
            if (item.Tags.Count == 0 && tagsDict.TryGetValue(item.FilePath, out var tags) && tags.Count > 0)
            {
                item.Tags = tags;
                item.NotifyAll();
            }
        }

        var tagSets = items.Select(i => new HashSet<string>(i.Tags, StringComparer.OrdinalIgnoreCase)).ToList();
        var intersection = new List<string>();
        if (tagSets.Count > 0)
        {
            foreach (var tag in tagSets[0])
            {
                if (tagSets.Skip(1).All(s => s.Contains(tag)))
                    intersection.Add(tag);
            }
        }

        using var ratingEditor = vm.CreateBatchRatingEditor(filePaths);
        var tagVm = new TagEditViewModel(
            intersection,
            allTags,
            vm.AppSettings.FavoriteTags,
            vm.AppSettings.MaxTagSuggestionCount,
            onAddTagToAll: async tag =>
            {
                foreach (var item in items)
                {
                    if (!item.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                        item.Tags.Add(tag);
                }
                await vm.AddTagToImagesBatchAsync(items.Select(i => i.FilePath).ToList(), tag);
            },
            onRemoveTagFromAll: async tag =>
            {
                foreach (var item in items)
                    item.Tags.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
                await vm.RemoveTagFromImagesBatchAsync(items.Select(i => i.FilePath).ToList(), tag);
            },
            onClearAllTags: async () =>
            {
                foreach (var item in items)
                    item.Tags.Clear();
                await vm.ClearTagsFromImagesBatchAsync(items.Select(i => i.FilePath).ToList());
            })
        {
            RatingEditor = ratingEditor
        };

        var win = new TagEditWindow { DataContext = tagVm };
        win.Title = $"编辑 Tag — {items.Count} 张图片";
        await win.ShowDialog<bool>(_owner);

        foreach (var item in items)
            item.NotifyAll();
        await vm.RefreshTagCountsAsync(forceRefresh: true);
    }

    private PixelPoint ComputeClampedPosition(Point? relativePlacement, int windowWidth, int windowHeight)
    {
        PixelPoint screenPos;
        if (relativePlacement is { } position)
        {
            screenPos = _owner.PointToScreen(position);
        }
        else if (OperatingSystem.IsWindows() && GetCursorPos(out var pt))
        {
            screenPos = new PixelPoint(pt.X, pt.Y);
        }
        else
        {
            screenPos = _owner.Position;
        }

        var screen = _owner.Screens.ScreenFromPoint(screenPos) ?? _owner.Screens.Primary;
        var bounds = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        return ClampToWorkingArea(screenPos, windowWidth, windowHeight, bounds);
    }

    internal static PixelPoint ClampToWorkingArea(PixelPoint desired, int windowWidth, int windowHeight, PixelRect bounds)
    {
        int x = desired.X;
        int y = desired.Y;
        if (x + windowWidth > bounds.X + bounds.Width) x = bounds.X + bounds.Width - windowWidth;
        if (y + windowHeight > bounds.Y + bounds.Height) y = bounds.Y + bounds.Height - windowHeight;
        if (x < bounds.X) x = bounds.X;
        if (y < bounds.Y) y = bounds.Y;
        return new PixelPoint(x, y);
    }
}
