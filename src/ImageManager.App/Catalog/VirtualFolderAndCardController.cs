using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ImageManager.App.Gallery;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.App.Views.Settings;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;

namespace ImageManager.App.Catalog;

/// <summary>
/// Manages virtual folder tree operations, tree drag-and-drop targets, and folder card context actions.
/// </summary>
internal sealed class VirtualFolderAndCardController
{
    private readonly Window _owner;
    private readonly ListBox _lstFolders;
    private readonly ListBox _lstVirtualFolders;
    private readonly Func<MainWindowViewModel> _getVm;
    private readonly Func<bool> _isWindowClosing;
    private readonly Func<DragEventArgs, IReadOnlyCollection<MediaReference>?> _getInternalDragSelection;
    private readonly Action<FolderTreeNode?> _setRightClickedFolder;

    private Border? _virtualDropTarget;
    private CancellationTokenSource? _virtualTreeSelection;
    private bool _syncingVirtualTreeSelection;
    private string? _folderCardPath;
    private string? _folderCardName;

    public VirtualFolderAndCardController(
        Window owner, ListBox lstFolders, ListBox lstVirtualFolders,
        Func<MainWindowViewModel> getVm, Func<bool> isWindowClosing,
        Func<DragEventArgs, IReadOnlyCollection<MediaReference>?> getInternalDragSelection,
        Action<FolderTreeNode?> setRightClickedFolder)
    {
        _owner = owner;
        _lstFolders = lstFolders;
        _lstVirtualFolders = lstVirtualFolders;
        _getVm = getVm;
        _isWindowClosing = isWindowClosing;
        _getInternalDragSelection = getInternalDragSelection;
        _setRightClickedFolder = setRightClickedFolder;
    }

    public bool IsSyncingVirtualTreeSelection => _syncingVirtualTreeSelection;
    public string? FolderCardPath => _folderCardPath;
    public void CancelVirtualTreeSelection() => _virtualTreeSelection?.Cancel();

    public async Task SyncVirtualTreeSelectionAsync()
    {
        var vm = _getVm();
        _virtualTreeSelection?.Cancel();
        using var request = new CancellationTokenSource();
        _virtualTreeSelection = request;
        var ct = request.Token;
        try
        {
            VirtualFolderTreeNode? node = null;
            if (vm.CurrentLocation?.VirtualFolderId is { } id && vm.VirtualFolderRepository is { } repository)
            {
                var ancestors = await repository.GetAncestorsAsync(id, ct);
                node = await VirtualFolderTreeNode.FindAndExpandAsync(vm.VirtualFolderTree, ancestors, repository, ct);
            }
            ct.ThrowIfCancellationRequested();
            _syncingVirtualTreeSelection = true;
            try
            {
                _lstVirtualFolders.SelectedItem = node;
                if (node != null)
                    _lstVirtualFolders.ScrollIntoView(node);
            }
            finally { _syncingVirtualTreeSelection = false; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { ReportVirtualFolderError("定位合集失败", ex); }
        finally { if (ReferenceEquals(_virtualTreeSelection, request)) _virtualTreeSelection = null; }
    }

    public async Task NavigateToVirtualFolderAsync(long id)
    {
        try { await _getVm().NavigateToLocationAsync(BrowseLocation.ForVirtual(id)); }
        catch (Exception ex) { ReportVirtualFolderError("打开合集失败", ex); }
    }

    public static VirtualFolderTreeNode? GetClickedVirtualFolder(object? sender) =>
        sender is MenuItem { DataContext: VirtualFolderTreeNode { Id: > 0 } node } ? node : null;

    // Only visit materialized nodes: unloaded descendants have no expansion state to clear.
    public static IEnumerable<T> EnumerateTreeBranch<T>(T root, Func<T, IEnumerable<T>> children)
    {
        var pending = new Stack<T>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            yield return node;
            foreach (var child in children(node)) pending.Push(child);
        }
    }

    public static void CollapseBranch<T>(T root, Func<T, IEnumerable<T>> children, Action<T> collapse)
    {
        foreach (var descendant in EnumerateTreeBranch(root, children).Reverse()) collapse(descendant);
    }

    public void VirtualFolderContextMenuOpened(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>().Where(i => i.Classes.Contains("collapse-branch")))
            item.IsEnabled = GetClickedVirtualFolder(item) is { } node &&
                EnumerateTreeBranch(node, n => n.Children).Any(n => n.IsExpanded);
    }

    public void CollapseVirtualFolderBranch(object? sender)
    {
        if (GetClickedVirtualFolder(sender) is { } node)
            CollapseBranch(node, n => n.Children, n => n.IsExpanded = false);
    }

    public async Task<bool> CreateVirtualFolderAsync(Window owner, VirtualFolderTreeNode? parent)
    {
        var vm = _getVm();
        if (vm.VirtualFolderRepository == null) return false;
        return await ShowVirtualFolderNameDialogAsync(owner, parent == null ? "新建合集" : "新建子合集",
            parent?.FullPath, null, name => vm.CreateVirtualFolderAsync(parent?.Id, name));
    }

    public async Task CreateVirtualChildAsync(object? sender)
    {
        if (GetClickedVirtualFolder(sender) is { } parent) await CreateVirtualFolderAsync(_owner, parent);
    }

    public async Task RenameVirtualFolderAsync(object? sender)
    {
        if (GetClickedVirtualFolder(sender) is { } node)
            await ShowVirtualFolderNameDialogAsync(_owner, "重命名合集", node.FullPath,
                node.Name, name => _getVm().RenameVirtualFolderAsync(node.Id, name));
    }

    private async Task<bool> ShowVirtualFolderNameDialogAsync(
        Window owner, string title, string? path, string? initialName, Func<string, Task> saveAsync)
    {
        var window = new Window
        {
            Title = title, Width = 410, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var name = new TextBox { Text = initialName, PlaceholderText = "输入合集名称" };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var save = new Button { Content = "保存", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(20) };
        if (path != null) body.Children.Add(new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(name);
        body.Children.Add(error);
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, save }
        });
        window.Content = body;
        window.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        window.Closing += (_, args) => { if (!save.IsEnabled) args.Cancel = true; };
        cancel.Click += (_, _) => window.Close(false);
        save.Click += async (_, _) =>
        {
            save.IsEnabled = cancel.IsEnabled = name.IsEnabled = false;
            error.IsVisible = false;
            var saved = false;
            try { await saveAsync(name.Text ?? string.Empty); saved = true; }
            catch (Exception ex)
            {
                AppLogger.Error($"{title}失败：{ex}");
                error.Text = MainWindowViewModel.DescribeVirtualFolderError(ex);
                error.IsVisible = true;
            }
            finally { save.IsEnabled = cancel.IsEnabled = name.IsEnabled = true; }
            if (saved) window.Close(true);
            else name.Focus();
        };
        return await window.ShowDialog<bool>(owner);
    }

    public async Task DeleteVirtualFolderAsync(object? sender)
    {
        var vm = _getVm();
        if (GetClickedVirtualFolder(sender) is not { } node || vm.VirtualFolderRepository is not { } repository) return;
        try
        {
            var changed = false;
            while (!_isWindowClosing())
            {
                var ancestors = await repository.GetAncestorsAsync(node.Id);
                var plan = await repository.PreviewDeleteAsync(node.Id);
                var description = $"将删除此合集、{plan.DescendantCount} 个子合集和 {plan.MembershipCount} 条关联，涉及 {plan.MediaCount} 项媒体。源文件会保留。";
                if (changed) description = $"删除范围已变化，请重新确认。\n{description}";
                if (!await FolderActionDialog.ShowConfirmAsync(_owner, "删除合集", "确认删除",
                        string.Join(" / ", ancestors.Select(folder => folder.Name)), description, "删除合集")) return;
                try
                {
                    await vm.DeleteVirtualFolderAsync(node.Id, plan.SnapshotToken,
                        ancestors.Where(folder => folder.Id != node.Id).Select(folder => folder.Id).ToArray());
                    return;
                }
                catch (VirtualFolderOperationException ex) when (ex.Code == VirtualFolderError.ScopeChanged) { changed = true; }
            }
        }
        catch (Exception ex) { ReportVirtualFolderError("删除合集失败", ex); }
    }

    public void ReportVirtualFolderError(string operation, Exception ex)
    {
        AppLogger.Error($"{operation}：{ex}");
        if (!_isWindowClosing()) _getVm().StatusText = $"{operation}：{MainWindowViewModel.DescribeVirtualFolderError(ex)}";
    }

    public void OnFoldersDragOver(object? sender, DragEventArgs e)
    {
        if (ReferenceEquals(sender, _lstVirtualFolders))
        {
            var row = GetVirtualDropRow(e);
            var canDrop = row?.DataContext is VirtualFolderTreeNode { Id: > 0 } && _getInternalDragSelection(e) != null;
            SetVirtualDropTarget(canDrop ? row : null);
            e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        }
        else
        {
            SetVirtualDropTarget(null);
            e.DragEffects = GetPhysicalDropNode(e) is { Path.Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None;
        }
        e.Handled = true;
    }

    public async Task OnFoldersDropAsync(object? sender, DragEventArgs e)
    {
        var vm = _getVm();
        e.Handled = true;
        try
        {
            if (ReferenceEquals(sender, _lstVirtualFolders))
            {
                var target = GetVirtualDropRow(e)?.DataContext as VirtualFolderTreeNode;
                var selection = _getInternalDragSelection(e);
                SetVirtualDropTarget(null);
                if (target is { Id: > 0 } && selection is not null) await vm.AddToVirtualFolderAsync(target.Id, selection);
                return;
            }

            var targetFolder = GetPhysicalDropNode(e)?.Path;
            var filePaths = string.IsNullOrEmpty(targetFolder) ? [] : ExtractAllFilePaths(e);
            if (string.IsNullOrEmpty(targetFolder) || filePaths.Count == 0) return;

            var copied = await CopyDroppedFilesAsync(targetFolder, filePaths);
            if (IsFolderWithinCurrentView(vm, targetFolder)) await vm.RefreshCurrentFolderFromDiskAsync("folder-drop");
            vm.StatusText = copied == filePaths.Count
                ? $"已复制 {copied} 个文件到目标文件夹"
                : $"已复制 {copied} 个文件，{filePaths.Count - copied} 个文件未能复制。";
        }
        catch (Exception ex) { ReportVirtualFolderError("添加或复制媒体失败", ex); }
    }

    private static Task<int> CopyDroppedFilesAsync(string targetFolder, List<string> filePaths) => Task.Run(() =>
    {
        if (!Directory.Exists(targetFolder)) return 0;
        var count = 0;
        foreach (var sourcePath in filePaths)
        {
            if (!File.Exists(sourcePath)) continue;
            try
            {
                File.Copy(sourcePath, PathHelper.GetNonConflictingPath(Path.Combine(targetFolder, Path.GetFileName(sourcePath))));
                count++;
            }
            catch (Exception ex) { AppLogger.Warn($"复制文件失败：{sourcePath}，{ex.Message}"); }
        }
        return count;
    });

    public void SetVirtualDropTarget(Border? border)
    {
        if (ReferenceEquals(_virtualDropTarget, border)) return;
        _virtualDropTarget?.Classes.Remove("virtual-drop-target");
        _virtualDropTarget = border;
        _virtualDropTarget?.Classes.Add("virtual-drop-target");
    }

    private FolderTreeNode? GetPhysicalDropNode(DragEventArgs e) =>
        (_lstFolders.InputHitTest(e.GetPosition(_lstFolders)) as Visual)?
            .FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FolderTreeNode;

    private Border? GetVirtualDropRow(DragEventArgs e)
    {
        var hit = _lstVirtualFolders.InputHitTest(e.GetPosition(_lstVirtualFolders)) as Visual;
        for (var element = hit; element != null && !ReferenceEquals(element, _lstVirtualFolders); element = element.GetVisualParent())
        {
            if (element is Border border && border.Classes.Contains("virtual-folder-row")) return border;
            if (element is ListBoxItem item)
                return item.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("virtual-folder-row"));
        }
        return null;
    }

    private static bool IsFolderWithinCurrentView(MainWindowViewModel vm, string targetFolder)
    {
        if (string.IsNullOrWhiteSpace(vm.CurrentFolder)) return false;
        try
        {
            var target = Path.GetFullPath(targetFolder).TrimEnd('\\', '/');
            var current = Path.GetFullPath(vm.CurrentFolder).TrimEnd('\\', '/');
            return string.Equals(target, current, StringComparison.OrdinalIgnoreCase)
                || (vm.ShowAllSubfolders && (target.StartsWith(current + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith(current + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) { AppLogger.Warn($"校验目录是否在当前视图失败: {targetFolder}, {ex.Message}"); return false; }
    }

    private static List<string> ExtractAllFilePaths(DragEventArgs e)
    {
        var data = e.DataTransfer;
        var storagePaths = data.TryGetFiles()?.Select(item => item.TryGetLocalPath()).OfType<string>() ?? [];
        var textPaths = data.TryGetText()?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        return storagePaths.Concat(textPaths).Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<bool> TryOpenFolderPathAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        await _getVm().OpenFolderFromCardAsync(path);
        return true;
    }

    public FolderViewItem? CaptureFolderCard(object? source)
    {
        var control = source as Control;
        var data = control?.DataContext;
        // Menu items live in a popup, so their DataContext is not the card. Resolve
        // the placement target every time a command is invoked instead of relying on
        // an earlier pointer event (which can be stale after card virtualization).
        for (var ancestor = control; data is not FolderViewItem && ancestor != null; ancestor = ancestor.Parent as Control)
            if (ancestor is ContextMenu contextMenu) data = contextMenu.PlacementTarget?.DataContext;

        if (data is not FolderViewItem folder) return null;
        _folderCardPath = GetObjectString(data, "Path");
        _folderCardName = GetObjectString(data, "DisplayName") ??
            (string.IsNullOrWhiteSpace(_folderCardPath) ? null : Path.GetFileName(_folderCardPath));
        if (!string.IsNullOrWhiteSpace(_folderCardPath))
            _setRightClickedFolder(new FolderTreeNode { Path = _folderCardPath, DisplayName = _folderCardName ?? _folderCardPath, DbId = 0 });
        return folder;
    }

    public async Task FolderCardDoubleTappedAsync(object? sender, TappedEventArgs e)
    {
        if (CaptureFolderCard(sender)?.VirtualFolderId is { } id) { e.Handled = true; await NavigateToVirtualFolderAsync(id); return; }
        if (await TryOpenFolderPathAsync(_folderCardPath)) e.Handled = true;
    }

    public void FolderCardContextMenuOpened(ContextMenu menu, Action<FolderViewItem> selectFolderCard)
    {
        var folder = CaptureFolderCard(menu.PlacementTarget);
        foreach (var item in menu.Items.OfType<Control>()) item.IsVisible = folder?.VirtualFolderId.HasValue != true;
        if (folder != null) selectFolderCard(folder);
    }

    public async Task RegenerateFolderCardThumbnailsAsync(object? sender)
    {
        var vm = _getVm();
        CaptureFolderCard(sender);
        if (string.IsNullOrWhiteSpace(_folderCardPath)) return;
        var recursive = await FolderActionDialog.ShowScopeAsync(
            _owner, "重新生成缩略图", _folderCardName ?? "文件夹", _folderCardPath,
            "选择要重新生成缩略图的文件夹范围。", "开始生成", true);
        if (recursive == null) return;

        vm.StatusText = "正在扫描文件夹媒体…";
        var mediaPaths = await Task.Run(() => FolderContentOperations.EnumerateMediaFiles(_folderCardPath, recursive.Value));
        var items = MediaContextActionCoordinator.CreateTemporaryImageItems(mediaPaths);
        vm.StatusText = $"正在重新生成 {items.Count} 个缩略图…";
        await vm.PageManager.RegenerateThumbnailsAsync(items);
        vm.RefreshDetailsForFiles(items.Select(item => item.FilePath), reloadThumbnail: true);
        await vm.RefreshFolderItemsAsync();
        vm.StatusText = $"已重新生成 {items.Count} 个缩略图";
    }

    public void OpenFolderCardInExplorer(object? sender)
    {
        CaptureFolderCard(sender);
        if (!string.IsNullOrWhiteSpace(_folderCardPath) && Directory.Exists(_folderCardPath))
            MediaContextActionCoordinator.OpenInExplorer(_folderCardPath);
    }

    public async Task DeleteFolderCardAsync(object? sender)
    {
        var vm = _getVm();
        CaptureFolderCard(sender);
        if (string.IsNullOrWhiteSpace(_folderCardPath) || !Directory.Exists(_folderCardPath)) return;
        if (!await FolderActionDialog.ShowConfirmAsync(_owner, "删除文件夹", _folderCardName ?? "文件夹", _folderCardPath,
            "将从磁盘删除该文件夹及其中的全部内容，此操作不可撤销。", "删除")) return;

        var path = _folderCardPath;
        try
        {
            vm.SuppressDeletedEvent();
            await Task.Run(() => Directory.Delete(path, recursive: true));
            await vm.HandleLocalFolderDeletedAsync(path);
            if (string.Equals(vm.CurrentFolder, path, StringComparison.OrdinalIgnoreCase))
                await vm.LoadFolderAfterDeletionAsync(Path.GetDirectoryName(path) ?? vm.CurrentFolder);
            else await vm.SyncCurrentFolderAsync();
            vm.StatusText = $"已删除文件夹：{Path.GetFileName(path)}";
        }
        catch (Exception ex) { vm.StatusText = $"删除文件夹失败：{ex.Message}"; }
        finally { vm.RestoreDeletedEvent(); }
    }

    public async Task CopyFolderCardAsync(object? sender)
    {
        var vm = _getVm();
        var picked = await PickSafeFolderCardDestinationAsync(sender, "选择要复制到的目标文件夹", "不能复制到文件夹自身或其子文件夹");
        if (picked is not var (sourcePath, targetRoot)) return;
        var destination = Path.Combine(targetRoot, Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        try
        {
            await Task.Run(() => CopyDirectory(sourcePath, destination));
            await vm.HandleLocalFolderCreatedOrCopiedAsync(destination);
            vm.StatusText = $"已复制文件夹到：{targetRoot}";
        }
        catch (Exception ex) { vm.StatusText = $"复制文件夹失败：{ex.Message}"; }
    }

    public async Task MoveFolderCardAsync(object? sender)
    {
        var picked = await PickSafeFolderCardDestinationAsync(sender, "选择要移动到的目标文件夹", "不能移动到文件夹自身或其子文件夹");
        if (picked is var (sourcePath, targetRoot)) await _getVm().MoveDirectoryAsync(sourcePath, targetRoot);
    }

    private async Task<(string SourcePath, string TargetRoot)?> PickSafeFolderCardDestinationAsync(
        object? sender, string dialogTitle, string unsafeStatusText)
    {
        CaptureFolderCard(sender);
        if (string.IsNullOrWhiteSpace(_folderCardPath) || !Directory.Exists(_folderCardPath)) return null;
        var folders = await _owner.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = dialogTitle, AllowMultiple = false });
        if (folders.Count == 0) return null;
        var targetRoot = folders[0].Path.LocalPath;
        if (!FolderContentOperations.IsSafeCopyOrMoveDestination(_folderCardPath, targetRoot))
        {
            _getVm().StatusText = unsafeStatusText;
            return null;
        }
        return (_folderCardPath, targetRoot);
    }

    private static string? GetObjectString(object? value, string propertyName)
    {
        if (value == null) return null;
        try { return value.GetType().GetProperty(propertyName)?.GetValue(value)?.ToString(); }
        catch { return null; }
    }

    private static void CopyDirectory(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("不支持复制包含目录联接或符号链接的文件夹");
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不支持复制包含目录联接或符号链接的文件夹");
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
