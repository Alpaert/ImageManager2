using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.App.Search;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class SearchScopePickerViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public SearchScopePickerViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ImageManager_ScopePickerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task ExpandSubfolders_ParentCheckCoversChild_AndDirectToggleUnlocksChild()
    {
        var rootA = Path.Combine(_tempRoot, "RootA");
        var childA1 = Path.Combine(rootA, "2026");
        var rootB = Path.Combine(_tempRoot, "RootB");
        var archivedRoot = Path.Combine(_tempRoot, "OldArchive");
        Directory.CreateDirectory(childA1);
        Directory.CreateDirectory(rootB);
        Directory.CreateDirectory(archivedRoot);

        var folderRepo = new StubFolderRepository([
            new FolderInfo { Id = 1, Path = rootA, Alias = "插画主库", IsArchived = false },
            new FolderInfo { Id = 2, Path = rootB, Alias = "画师合集", IsArchived = false },
            new FolderInfo { Id = 3, Path = archivedRoot, Alias = "旧壁纸", IsArchived = true }
        ]);
        var virtualRepo = new StubVirtualFolderRepository([
            new VirtualFolderInfo { Id = 10, ParentId = null, Name = "我的收藏", HasChildren = true },
            new VirtualFolderInfo { Id = 11, ParentId = 10, Name = "构图参考", HasChildren = false }
        ]);

        var vm = new SearchScopePickerViewModel(folderRepo, virtualRepo);
        var events = new List<SearchScopeSelection>();
        vm.SelectionChanged += sel => events.Add(sel);

        await vm.RefreshTreeAsync();
        Assert.Equal(3, vm.VisiblePhysicalNodes.Count);
        Assert.Single(vm.VisibleVirtualNodes);
        Assert.True(vm.HasArchivedFolders);

        // 展开物理根文件夹 RootA（验证 2A 子目录展开能力）
        var rootNodeA = vm.VisiblePhysicalNodes.First(n => n.DisplayName == "插画主库");
        Assert.True(rootNodeA.HasChildren);
        await vm.ToggleExpandAsync(rootNodeA);
        Assert.Equal(4, vm.VisiblePhysicalNodes.Count);
        var childNode = vm.VisiblePhysicalNodes.First(n => n.DisplayName == "2026");
        Assert.Equal(1, childNode.Depth);

        // 勾选 RootA（默认递归）：自动切到 Custom 模式，且子目录 2026 自动标记「已包含于上级」并禁用重复勾选
        vm.ToggleNodeChecked(rootNodeA);
        Assert.Equal(SearchScopeMode.Custom, vm.CurrentSelection.Mode);
        Assert.True(vm.IsCrossLocationLocked);
        Assert.True(rootNodeA.IsChecked);
        Assert.True(childNode.IsCoveredByAncestor);
        Assert.False(childNode.IsCheckboxEnabled);
        Assert.Equal("自选范围 (1)", vm.ButtonLabel);

        // 将 RootA 切换为「仅直属」：子目录 2026 自动解除覆盖并可独立勾选
        vm.ToggleNodeRecursive(rootNodeA);
        Assert.False(rootNodeA.Recursive);
        Assert.False(childNode.IsCoveredByAncestor);
        Assert.True(childNode.IsCheckboxEnabled);

        // 混选物理子目录 + 虚拟合集
        vm.ToggleNodeChecked(childNode);
        var favNode = vm.VisibleVirtualNodes.First();
        vm.ToggleNodeChecked(favNode);
        Assert.Equal(3, vm.CurrentSelection.EffectiveCustomTargets.Count);
        Assert.Equal("自选范围 (3)", vm.ButtonLabel);

        // 切换左侧位置不会丢失已锁定的自选范围
        vm.UpdateCurrentLocation(BrowseLocation.ForPhysical(rootB), "画师合集");
        Assert.Equal(SearchScopeMode.Custom, vm.CurrentSelection.Mode);
        Assert.Equal("自选范围 (3)", vm.ButtonLabel);

        // 关键词过滤
        vm.FilterText = "构图";
        await vm.ToggleExpandAsync(favNode);
        Assert.Contains(vm.VisibleVirtualNodes, n => n.DisplayName == "构图参考");
        vm.FilterText = string.Empty;

        // 全选根目录自动跳过归档目录
        vm.SelectAllActiveRoots();
        Assert.Equal(2, vm.CurrentSelection.EffectiveCustomTargets.Count);
        Assert.DoesNotContain(vm.CurrentSelection.EffectiveCustomTargets, t => t.DisplayName == "旧壁纸");

        // 一键解锁恢复跟随当前及子项
        vm.UnlockToCurrentRecursive();
        Assert.Equal(SearchScopeMode.CurrentRecursive, vm.CurrentSelection.Mode);
        Assert.False(vm.IsCrossLocationLocked);
        Assert.NotEmpty(events);
    }

    private sealed class StubFolderRepository(List<FolderInfo> folders) : IFolderRepository
    {
        public Task<List<FolderInfo>> GetAllAsync() => Task.FromResult(folders);
        public Task<FolderInfo?> GetByPathAsync(string path) => Task.FromResult(folders.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)));
        public Task AddAsync(string path) => Task.CompletedTask;
        public Task UpdateAliasAsync(string path, string? alias) => Task.CompletedTask;
        public Task RemoveAsync(string path) => Task.CompletedTask;
        public Task SetLastPageIndexAsync(string path, int pageIndex) => Task.CompletedTask;
        public Task<int?> GetLastPageIndexAsync(string path) => Task.FromResult<int?>(0);
        public Task SetArchivedAsync(long folderId, bool archived) => Task.CompletedTask;
        public Task RelocateFolderAsync(long folderId, string newFolderPath) => Task.CompletedTask;
    }

    private sealed class StubVirtualFolderRepository(List<VirtualFolderInfo> items) : IVirtualFolderRepository
    {
        public Task<IReadOnlyList<VirtualFolderInfo>> GetChildrenAsync(long? parentId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VirtualFolderInfo>>(items.Where(i => i.ParentId == parentId).ToList());
        public Task<VirtualFolderInfo?> GetByIdAsync(long folderId, CancellationToken cancellationToken = default)
            => Task.FromResult(items.FirstOrDefault(i => i.Id == folderId));
        public Task<IReadOnlyList<VirtualFolderInfo>> GetAncestorsAsync(long folderId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VirtualFolderInfo>>([]);
        public Task<IReadOnlyList<VirtualFolderMatch>> FindByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VirtualFolderMatch>>([]);
        public Task<VirtualFolderInfo> CreateAsync(long? parentId, string name, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task RenameAsync(long folderId, string name, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetLastPageIndexAsync(long folderId, int pageIndex, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<VirtualMediaEntry>> GetMembersAsync(long folderId, bool recursive, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VirtualMediaEntry>>([]);
        public Task<IReadOnlyList<VirtualFolderMembership>> GetMembershipsAsync(long rootFolderId, bool recursive, IReadOnlyCollection<long> mediaIds, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VirtualFolderMembership>>([]);
        public Task<VirtualFolderAddResult> AddMembersAsync(long folderId, IReadOnlyCollection<MediaReference> media, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<int> RemoveMembersAsync(long rootFolderId, bool recursive, IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken cancellationToken = default)
            => Task.FromResult(0);
        public Task<VirtualFolderDeletePlan> PreviewDeleteAsync(long folderId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task DeleteSubtreeAsync(long folderId, string expectedSnapshotToken, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
