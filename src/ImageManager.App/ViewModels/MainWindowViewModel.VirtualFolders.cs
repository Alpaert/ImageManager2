using System.Collections.ObjectModel;
using ImageManager.App.Models;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    public ObservableCollection<VirtualFolderTreeNode> VirtualFolderTree { get; } =
        new BatchObservableCollection<VirtualFolderTreeNode>();
    public BatchObservableCollection<VirtualFolderTreeNode> FlattenedVirtualFolderTree =>
        _flattenedVirtualFolderTreeSource.VisibleNodes;
    private bool _addingToVirtualFolder;
    private int _virtualTreeVersion;

    private async void EnsureVirtualNodeChildrenSafe(VirtualFolderTreeNode node)
    {
        if (node.Id <= 0 || VirtualFolderRepository is not { } repository) return;
        try { await node.EnsureChildrenAsync(repository); }
        catch (Exception ex) { AppLogger.Warn($"加载子合集失败：{ex.Message}"); }
    }

    public async Task RefreshVirtualFolderTreeAsync(CancellationToken ct = default)
    {
        if (VirtualFolderRepository is not { } repository) return;
        var version = ++_virtualTreeVersion;
        var expanded = new HashSet<long>();
        var oldNodes = new Stack<VirtualFolderTreeNode>(VirtualFolderTree);
        while (oldNodes.TryPop(out var node))
        {
            if (node.IsExpanded) expanded.Add(node.Id);
            foreach (var child in node.Children) oldNodes.Push(child);
        }

        var roots = (await repository.GetChildrenAsync(null, ct)).Select(folder => new VirtualFolderTreeNode(folder)).ToArray();
        var nodes = new Stack<VirtualFolderTreeNode>(roots);
        while (nodes.TryPop(out var node))
        {
            if (version != _virtualTreeVersion) return;
            ct.ThrowIfCancellationRequested();
            if (!expanded.Contains(node.Id)) continue;
            await node.EnsureChildrenAsync(repository, ct);
            node.IsExpanded = node.Children.Count > 0;
            foreach (var child in node.Children) nodes.Push(child);
        }

        ct.ThrowIfCancellationRequested();
        if (version != _virtualTreeVersion) return;
        ((BatchObservableCollection<VirtualFolderTreeNode>)VirtualFolderTree).ReplaceAll(roots);
        OnPropertyChanged(nameof(VirtualFolderTree));
    }

    public async Task AddToVirtualFolderAsync(long targetFolderId, IReadOnlyCollection<MediaReference> selection,
        CancellationToken ct = default)
    {
        if (selection.Count == 0) return;
        if (_addingToVirtualFolder) throw new InvalidOperationException("正在添加媒体，请等待当前操作完成。");
        var repository = RequireVirtualFolderRepository();
        _addingToVirtualFolder = true;
        try
        {
            var result = await repository.AddMembersAsync(targetFolderId, selection, ct);
            await RefreshAfterVirtualMembershipChangeAsync($"已新增 {result.AddedCount} 条关联，已有 {result.ExistingCount} 条。");
        }
        finally { _addingToVirtualFolder = false; }
    }

    internal async Task<VirtualFolderInfo> CreateVirtualFolderAsync(long? parentId, string name, CancellationToken ct = default)
    {
        var created = await RequireVirtualFolderRepository().CreateAsync(parentId, name, ct);
        await RefreshAfterVirtualTreeChangeAsync($"已创建合集「{created.Name}」。");
        return created;
    }

    internal async Task RenameVirtualFolderAsync(long id, string name, CancellationToken ct = default)
    {
        await RequireVirtualFolderRepository().RenameAsync(id, name, ct);
        await RefreshAfterVirtualTreeChangeAsync("已重命名合集。");
    }

    internal async Task DeleteVirtualFolderAsync(long id, string token, IReadOnlyList<long> ancestorIds,
        CancellationToken ct = default)
    {
        var repository = RequireVirtualFolderRepository();
        await repository.DeleteSubtreeAsync(id, token, ct);
        await RefreshAfterVirtualTreeChangeAsync("已删除合集及其中的关联，源文件已保留。", async () =>
        {
            if (CurrentLocation?.VirtualFolderId is { } currentId && await repository.GetByIdAsync(currentId) == null
                && CurrentLocation?.VirtualFolderId == currentId)
                await NavigateAfterVirtualFolderDeletionAsync(ancestorIds);
        });
    }

    internal async Task RemoveVirtualMembershipsAsync(long rootId, bool recursive,
        IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken ct = default)
    {
        var removed = await RequireVirtualFolderRepository().RemoveMembersAsync(rootId, recursive, memberships, ct);
        await RefreshAfterVirtualMembershipChangeAsync($"已移出 {removed} 条关联，源文件已保留。");
    }

    private IVirtualFolderRepository RequireVirtualFolderRepository() => VirtualFolderRepository ??
        throw new InvalidOperationException("合集当前不可用。");

    private async Task RefreshAfterVirtualMembershipChangeAsync(string successMessage)
    {
        try
        {
            if (IsVirtualLocation) await RefreshVirtualLocationAsync();
            StatusText = successMessage;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"合集关系已保存，刷新失败：{ex}");
            StatusText = $"{successMessage} 刷新失败，可手动刷新。";
        }
    }

    private async Task RefreshAfterVirtualTreeChangeAsync(string successMessage, Func<Task>? beforeRefresh = null)
    {
        try
        {
            if (beforeRefresh != null) await beforeRefresh();
            await RefreshVirtualFolderTreeAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"合集结构已保存，刷新失败：{ex}");
            successMessage += " 侧栏刷新失败。";
        }
        await RefreshAfterVirtualMembershipChangeAsync(successMessage);
    }

    internal static string DescribeVirtualFolderError(Exception ex) => ex switch
    {
        VirtualFolderOperationException { Code: VirtualFolderError.InvalidName } => "请输入有效的合集名称。名称不能仅含空白或包含斜杠、控制字符。",
        VirtualFolderOperationException { Code: VirtualFolderError.DuplicateName } => "同级已有同名合集。",
        VirtualFolderOperationException { Code: VirtualFolderError.FolderNotFound } => "合集已删除或无法找到。",
        VirtualFolderOperationException { Code: VirtualFolderError.ScopeChanged } => "操作范围已变化，请重新确认。",
        VirtualFolderOperationException { Code: VirtualFolderError.IdentityConflict } => "所选路径已属于另一条媒体记录。",
        _ => ex.Message
    };

    public async Task<IReadOnlyList<MediaReference>> ResolveMediaReferencesAsync(
        IEnumerable<string> paths, CancellationToken ct = default)
    {
        var selected = paths.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        ct.ThrowIfCancellationRequested();
        var result = selected.Select(path => new MediaReference(GetMediaId(path), path)).ToArray();
        var unresolved = result.Where(item => item.ImageMetaId is null).Select(item => item.FilePath).ToList();
        if (unresolved.Count > 0)
        {
            var ids = await Task.Run(() => _metaRepo.GetIdsByPathsAsync(unresolved), ct);
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < result.Length; i++)
                if (result[i].ImageMetaId is null && ids.TryGetValue(result[i].FilePath, out var id))
                    result[i] = result[i] with { ImageMetaId = id };
        }
        return result;
    }

    public async Task RelinkVirtualMediaAsync(long mediaId, string expectedOldPath, string newPath,
        CancellationToken ct = default)
    {
        var service = MediaRelinkService ?? throw new InvalidOperationException("媒体重新定位服务不可用。");
        var result = await service.RelinkAsync(new(mediaId, expectedOldPath, newPath), ct);
        // The commit may have completed even when the picker has since been closed.
        _folderDetailsService?.Invalidate(result.OldPath);
        _folderDetailsService?.Invalidate(result.NewPath);
        InvalidatePageCache();
        InvalidateFileSortSnapshot();
        if (IsVirtualLocation) await RefreshVirtualLocationAsync(preserveState: true);
        await RefreshVirtualFolderTreeAsync();
        StatusText = $"已重新定位：{Path.GetFileName(result.NewPath)}";
    }
}
