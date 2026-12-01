using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ImageManager.App.Catalog.Duplicates;
using ImageManager.App.Views.Settings;
using ImageManager.Common.Helpers;

namespace ImageManager.App.Views;

public partial class DuplicateReviewWindow : Window
{
    private readonly Dictionary<Control, DuplicateGroupItemViewModel> _realizedGroupContainers = new();
    private bool _lastCheckBoxShiftHeld;
    private TaskCompletionSource<bool>? _pendingConfirmTcs;
    private DuplicateReviewViewModel? Vm => DataContext as DuplicateReviewViewModel;

    public DuplicateReviewWindow()
    {
        InitializeComponent();
        LstDuplicateGroups.AddHandler(
            InputElement.PointerPressedEvent,
            (_, e) => _lastCheckBoxShiftHeld = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
            RoutingStrategies.Tunnel);
        KeyDown += OnWindowKeyDown;
        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ConfirmOverlay.IsVisible)
        {
            CompleteConfirm(false);
            e.Handled = true;
        }
    }

    private void DuplicateGroups_ContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (Vm is not { } vm)
            return;

        // ListBoxItem 承载项位于 Content 而非 DataContext，需显式映射物理容器 -> 组，保证 ContainerClearing 时可靠回收
        var group = (e.Container as ContentControl)?.Content as DuplicateGroupItemViewModel
            ?? e.Container.DataContext as DuplicateGroupItemViewModel
            ?? (e.Index >= 0 && e.Index < vm.VisibleGroups.Count ? vm.VisibleGroups[e.Index] : null);

        if (_realizedGroupContainers.TryGetValue(e.Container, out var previous) && !ReferenceEquals(previous, group))
            vm.NotifyGroupHidden(previous);

        if (group is not null)
        {
            _realizedGroupContainers[e.Container] = group;
            vm.NotifyGroupVisible(group);
        }
        else
        {
            _realizedGroupContainers.Remove(e.Container);
        }
    }

    private void DuplicateGroups_ContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (_realizedGroupContainers.Remove(e.Container, out var group) && Vm is { } vm)
            vm.NotifyGroupHidden(group);
    }

    private void GroupCheckBox_Click(object? sender, RoutedEventArgs e)
    {
        var shiftHeld = _lastCheckBoxShiftHeld;
        _lastCheckBoxShiftHeld = false;
        if (sender is Control { Tag: DuplicateGroupItemViewModel group } && Vm is { } vm)
            vm.ToggleGroupBatchSelection(group, shiftHeld);
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (Vm is not { } vm)
            return;

        vm.PickFolderAsync = PickFolderWithDialogAsync;
        vm.ConfirmActionAsync = ShowConfirmDialogAsync;
        await vm.InitializeAsync();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        CompleteConfirm(false);
        _realizedGroupContainers.Clear();
        if (Vm is { } vm)
        {
            vm.PickFolderAsync = null;
            vm.ConfirmActionAsync = null;
            vm.Dispose();
        }
    }

    private void SetKeepCard_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: DuplicateCandidateCardViewModel card } && Vm is { } vm)
            vm.SetCardAsPrimaryKeep(card);
    }

    private void CardPreview_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { Tag: DuplicateCandidateCardViewModel card } || Vm?.SelectedGroup is not { } group)
            return;

        var paths = group.Items
            .Select(i => i.FilePath)
            .Where(File.Exists)
            .ToList();
        if (paths.Count == 0)
            return;

        var idx = paths.FindIndex(p => string.Equals(p, card.FilePath, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = 0;

        try
        {
            var preview = PreviewWindow.Create(paths, idx);
            preview.Show(this);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateReviewWindow] 打开大图对比失败: {ex.Message}");
        }
    }

    private void RevealFile_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: DuplicateCandidateCardViewModel card })
            return;
        if (!File.Exists(card.FilePath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{card.FilePath}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateReviewWindow] 定位文件失败 ({card.FilePath}): {ex.Message}");
        }
    }

    private void OpenQuarantineFolder_Click(object? sender, RoutedEventArgs e)
    {
        var dir = Vm?.QuarantineDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            return;

        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateReviewWindow] 打开隔离文件夹失败 ({dir}): {ex.Message}");
        }
    }

    private void RestoreIgnoredPair_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: DuplicateIgnoredPairItemViewModel item } && Vm is { } vm)
            _ = vm.IgnoredManager.RestorePairCommand.ExecuteAsync(item);
    }

    private async Task<string?> PickFolderWithDialogAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        return folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }

    private Task<bool> ShowConfirmDialogAsync(string title, string message)
    {
        CompleteConfirm(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingConfirmTcs = tcs;
        ConfirmTitleText.Text = title;
        ConfirmMessageText.Text = message;
        ConfirmOverlay.IsVisible = true;
        return tcs.Task;
    }

    private void ConfirmAccept_Click(object? sender, RoutedEventArgs e) => CompleteConfirm(true);

    private void ConfirmCancel_Click(object? sender, RoutedEventArgs e) => CompleteConfirm(false);

    private void CompleteConfirm(bool accepted)
    {
        ConfirmOverlay.IsVisible = false;
        var tcs = _pendingConfirmTcs;
        _pendingConfirmTcs = null;
        tcs?.TrySetResult(accepted);
    }
}
