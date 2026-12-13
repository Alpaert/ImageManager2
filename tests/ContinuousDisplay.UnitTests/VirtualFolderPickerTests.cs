using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public class VirtualFolderPickerTests
{
    [Fact]
    public async Task PrefixLocatesDeepMatchesInOrderWithoutConfirmingTarget()
    {
        var root = Folder(1, null, "收藏", true);
        var child = Folder(2, 1, "风景", true);
        var beach = Folder(3, 2, "海边");
        var posters = Folder(4, null, "海报");
        var repository = new PickerRepository(root, child, beach, posters)
        {
            Search = (prefix, _) =>
            {
                Assert.Equal("海", prefix);
                return Task.FromResult<IReadOnlyList<VirtualFolderMatch>>(
                    [new(3, "海边", [root, child, beach]), new(4, "海报", [posters])]);
            }
        };
        var added = new List<long>();
        using var model = new VirtualFolderPickerViewModel(repository, 2, (id, _) =>
        {
            added.Add(id);
            return Task.CompletedTask;
        });
        await model.InitializeAsync();
        var located = new List<VirtualFolderTreeNode>();
        model.MatchLocated += (node, _) => located.Add(node);

        model.Prefix = "  海  ";
        var beachNode = Assert.Single(located);
        Assert.True(model.Roots[0].IsExpanded);
        Assert.True(model.Roots[0].Children[0].IsExpanded);
        Assert.Equal("收藏 / 风景 / 海边", beachNode.FullPath);
        Assert.True(beachNode.IsSearchHighlight);
        Assert.False(model.CanAdd);
        Assert.False(await model.TryAddAsync());

        await model.MoveMatchAsync(-1);
        Assert.False(beachNode.IsSearchHighlight);
        Assert.Equal(4, located[^1].Id);
        Assert.Null(model.SelectedTarget);
        await model.MoveMatchAsync(1);
        Assert.Same(beachNode, located[^1]);
        model.SelectedTarget = beachNode;
        Assert.Equal("收藏 / 风景 / 海边", model.TargetPath);
        Assert.True(await model.TryAddAsync());
        Assert.Equal(new[] { 3L }, added);

        model.Prefix = "";
        Assert.Null(model.SelectedTarget);
        Assert.False(beachNode.IsSearchHighlight);
        Assert.Empty(model.MatchText);
        Assert.Equal(2, model.Roots.Count);
    }

    [Fact]
    public async Task NewInputAndDisposalCancelPendingSearchWithoutSelectingOrHighlighting()
    {
        var root = Folder(1, null, "收藏");
        var oldRequest = new TaskCompletionSource<IReadOnlyList<VirtualFolderMatch>>();
        CancellationToken oldToken = default;
        CancellationToken closeToken = default;
        var repository = new PickerRepository(root)
        {
            Search = async (prefix, token) =>
            {
                if (prefix == "收")
                {
                    oldToken = token;
                    return await oldRequest.Task;
                }
                if (prefix == "关")
                {
                    closeToken = token;
                    await Task.Delay(Timeout.Infinite, token);
                }
                return [];
            }
        };
        using var model = new VirtualFolderPickerViewModel(repository, 1, (_, _) => Task.CompletedTask);
        await model.InitializeAsync();
        model.SelectedTarget = model.Roots[0];

        model.Prefix = "收";
        model.Prefix = "missing";
        Assert.True(oldToken.IsCancellationRequested);
        oldRequest.SetResult([new(1, "收藏", [root])]);
        await Task.Yield();
        Assert.False(model.Roots[0].IsSearchHighlight);
        Assert.False(model.HasMatches);
        Assert.False(model.CanAdd);

        model.Prefix = "关";
        model.Dispose();
        Assert.True(closeToken.IsCancellationRequested);
    }

    [Fact]
    public async Task DeletedPickerTargetCannotBeRetriedAndOtherErrorsKeepTheSelection()
    {
        var root = Folder(1, null, "收藏");
        var repository = new PickerRepository(root);
        bool deleted = false;
        using var model = new VirtualFolderPickerViewModel(repository, 1, (_, _) =>
        {
            if (!deleted) throw new InvalidOperationException("write failed");
            repository.Folders = [];
            throw new VirtualFolderOperationException(VirtualFolderError.FolderNotFound, "gone");
        });
        await model.InitializeAsync();
        model.SelectedTarget = model.Roots[0];

        Assert.False(await model.TryAddAsync());
        Assert.Equal("write failed", model.ErrorText);
        Assert.True(model.CanAdd);

        deleted = true;
        Assert.False(await model.TryAddAsync());
        Assert.False(model.CanAdd);
        Assert.True(model.HasNoFolders);
        Assert.Null(model.SelectedTarget);
    }

    [Fact]
    public async Task AutoSelectOptionSelectsDeepMatchesOnSearchAndNavigationAndBlocksAlreadyBound()
    {
        var root = Folder(1, null, "人物", true);
        var game = Folder(2, 1, "终末地", true);
        var perlica = Folder(3, 2, "佩丽卡");
        var alreadyBound = Folder(4, null, "终末地总览");
        var repository = new PickerRepository(root, game, perlica, alreadyBound)
        {
            KeywordSearch = (keyword, _, _) =>
            {
                Assert.Equal("丽卡", keyword);
                return Task.FromResult<IReadOnlyList<VirtualFolderMatch>>(
                    [new(3, "佩丽卡", [root, game, perlica]), new(4, "终末地总览", [alreadyBound])]);
            }
        };

        var bound = new List<long>();
        var options = new VirtualFolderPickerOptions(
            WindowTitle: "选择要关联的合集",
            HeaderText: "为「角色A」选择要动态关联的合集",
            ConfirmButtonText: "关联",
            SearchPlaceholder: "搜索合集名称或路径…",
            AutoSelectLocatedMatch: true,
            DisabledFolderIds: new HashSet<long> { 4 },
            DisabledFolderHint: "已关联",
            AllowCreateRoot: false);

        using var model = new VirtualFolderPickerViewModel(repository, 0, (id, _) =>
        {
            bound.Add(id);
            return Task.CompletedTask;
        }, options);

        await model.InitializeAsync();
        Assert.Equal("选择要关联的合集", model.WindowTitle);
        Assert.Equal("为「角色A」选择要动态关联的合集", model.SelectionText);
        Assert.Equal("关联", model.ConfirmButtonText);
        Assert.False(model.AllowCreateRoot);

        model.Prefix = "丽卡";
        Assert.NotNull(model.SelectedTarget);
        Assert.Equal(3, model.SelectedTarget!.Id);
        Assert.True(model.SelectedTarget.IsSearchHighlight);
        Assert.True(model.Roots[0].IsExpanded);
        Assert.True(model.Roots[0].Children[0].IsExpanded);
        Assert.True(model.CanAdd);
        Assert.Equal("人物 / 终末地 / 佩丽卡", model.TargetPath);

        // Moving to an already-bound match auto-selects it, shows hint, and blocks duplicate binding
        await model.MoveMatchAsync(1);
        Assert.NotNull(model.SelectedTarget);
        Assert.Equal(4, model.SelectedTarget!.Id);
        Assert.True(model.IsSelectedTargetDisabled);
        Assert.False(model.CanAdd);
        Assert.Equal("终末地总览（已关联）", model.TargetPath);
        Assert.False(await model.TryAddAsync());

        // Moving back restores selection and allows immediate binding
        await model.MoveMatchAsync(-1);
        Assert.Equal(3, model.SelectedTarget!.Id);
        Assert.True(model.CanAdd);
        Assert.True(await model.TryAddAsync());
        Assert.Equal(new[] { 3L }, bound);
    }

    private static VirtualFolderInfo Folder(long id, long? parentId, string name, bool hasChildren = false) =>
        new() { Id = id, ParentId = parentId, Name = name, HasChildren = hasChildren };

    private sealed class PickerRepository(params VirtualFolderInfo[] folders) : IVirtualFolderRepository
    {
        public IReadOnlyList<VirtualFolderInfo> Folders { get; set; } = folders;
        public Func<string, CancellationToken, Task<IReadOnlyList<VirtualFolderMatch>>> Search { get; init; } =
            (_, _) => Task.FromResult<IReadOnlyList<VirtualFolderMatch>>([]);
        public Func<string, int, CancellationToken, Task<IReadOnlyList<VirtualFolderMatch>>>? KeywordSearch { get; init; }

        public Task<IReadOnlyList<VirtualFolderInfo>> GetChildrenAsync(long? parentId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<VirtualFolderInfo>>(Folders.Where(folder => folder.ParentId == parentId).ToArray());
        public Task<IReadOnlyList<VirtualFolderMatch>> FindByPrefixAsync(string prefix, CancellationToken ct = default) => Search(prefix, ct);
        public Task<IReadOnlyList<VirtualFolderMatch>> SearchByKeywordAsync(string keyword, int maxResults = 50, CancellationToken ct = default) =>
            KeywordSearch != null ? KeywordSearch(keyword, maxResults, ct) : Search(keyword, ct);
        public Task<VirtualFolderInfo?> GetByIdAsync(long folderId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VirtualFolderInfo>> GetAncestorsAsync(long folderId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VirtualFolderInfo> CreateAsync(long? parentId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(long folderId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetLastPageIndexAsync(long folderId, int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VirtualMediaEntry>> GetMembersAsync(long folderId, bool recursive, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VirtualFolderMembership>> GetMembershipsAsync(long root, bool recursive, IReadOnlyCollection<long> mediaIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VirtualFolderAddResult> AddMembersAsync(long folderId, IReadOnlyCollection<MediaReference> media, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> RemoveMembersAsync(long root, bool recursive, IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VirtualFolderDeletePlan> PreviewDeleteAsync(long folderId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteSubtreeAsync(long folderId, string expectedToken, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
