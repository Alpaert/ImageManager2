using System.Collections.Concurrent;
using System.Reflection;
using ImageManager.App.Gallery;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using SkiaSharp;
using Xunit;

namespace ContinuousDisplay.UnitTests;

/// <summary>
/// 端到端多步骤组合状态流（Workflow）回归测试，覆盖此前单点测试遗漏的状态串联缺陷：
/// 1. 窄宽启动 Prepare → Reflow 放大 → 调缩放 → 筛选 → 连续单删/批删(>16) → 切全展示 → 重置筛选 → 预览列表构建
/// 2. 虚拟合集 Missing 标记 → 预览列表过滤与 RequireMediaSources 拦截 → 重链恢复 → 再次可见
/// 3. 标签搜索 → 退出搜索恢复原列表与选区 → 连续删图
/// </summary>
[Collection("MainWindowStaticSerial")]
public sealed class ContinuousGalleryWorkflowTests
{
    private static void WriteSizedPng(string path, int width, int height, SKColor color)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bmp = new SKBitmap(width, height);
        bmp.Erase(color);
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 90);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    [Fact]
    public async Task NarrowStartup_ReflowWide_Zoom_SingleAndBulkDelete_PreservesFullContainerWidthAndBuildsPreview()
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        var root = ctx.CreateTempFolderWithImages(0, "wf-resize-del-");
        var files = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            var path = Path.Combine(root, $"photo_{i:D2}.png");
            var w = i % 2 == 0 ? 160 : 90;
            var h = i % 2 == 0 ? 90 : 160;
            WriteSizedPng(path, w, h, SKColors.CornflowerBlue);
            ctx.MetaProxy.MetaByPath[path] = new ImageMeta { FilePath = path, Width = w, Height = h };
            files.Add(path);
        }
        // Add a nested subfolder image to exercise ShowAllSubfolders toggle at the end.
        var nestedPath = Path.Combine(root, "sub", "nested_01.png");
        WriteSizedPng(nestedPath, 160, 90, SKColors.SeaGreen);
        ctx.MetaProxy.MetaByPath[nestedPath] = new ImageMeta { FilePath = nestedPath, Width = 160, Height = 90 };

        ctx.MetaProxy.CustomHandler = (method, args) =>
        {
            if (method.Name == "GetDimensionsByPathsAsync" && args?[0] is List<string> reqPaths)
            {
                var dict = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in reqPaths)
                {
                    if (ctx.MetaProxy.MetaByPath.TryGetValue(p, out var meta))
                        dict[p] = (meta.Width, meta.Height);
                }
                return Task.FromResult(dict);
            }
            return null;
        };

        double viewportWidth = 614;
        vm.ContinuousDisplayRefreshRequested += _ => vm.PrepareContinuousDisplayGeometryAsync(viewportWidth);
        vm.WaterfallMode = "Vertical";

        await vm.LoadFolderAsync(root);
        Assert.Equal(30, vm.ActiveFileList.Count);
        Assert.True(await vm.TrySetDisplayModeAsync(ImageDisplayMode.Continuous));
        Assert.Equal(614, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);
        Assert.Equal(614, vm.ContinuousDisplayGeometrySnapshot!.GeometryIndex.Options.ContainerWidth, precision: 1);

        // Step 1: Window maximizes / expands to saved StartupWidth -> Reflow to 1334 DIP.
        viewportWidth = 1334;
        Assert.True(await vm.ReflowContinuousDisplayGeometryAsync(viewportWidth));
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);
        Assert.Equal(1334, vm.ContinuousDisplayGeometrySnapshot!.GeometryIndex.Options.ContainerWidth, precision: 1);

        // Step 2: Single delete immediately after Reflow (exact repro of the half-width collapse bug).
        File.Delete(files[0]);
        await vm.RemoveFilesFromViewAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { files[0] });
        Assert.Equal(29, vm.ActiveFileList.Count);
        Assert.Equal(29, vm.ContinuousImageItemSource!.Count);
        Assert.Equal(29, vm.ContinuousDisplayGeometryIndex!.Count);
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);
        Assert.Equal(1334, vm.ContinuousDisplayGeometrySnapshot!.GeometryIndex.Options.ContainerWidth, precision: 1);

        // Step 3: Change zoom (ThumbnailBaseWidth) and reflow again, then repeat single delete.
        vm.ThumbnailBaseWidth = 260;
        Assert.True(await vm.ReflowContinuousDisplayGeometryAsync(viewportWidth));
        Assert.Equal(260, vm.ContinuousDisplayGeometryIndex!.Options.ThumbnailBaseWidth, precision: 1);
        Assert.Equal(1334, vm.ContinuousDisplayGeometrySnapshot!.GeometryIndex.Options.ContainerWidth, precision: 1);

        File.Delete(files[1]);
        await vm.RemoveFilesFromViewAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { files[1] });
        Assert.Equal(28, vm.ActiveFileList.Count);
        Assert.Equal(28, vm.ContinuousDisplayGeometryIndex!.Count);
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);
        Assert.Equal(260, vm.ContinuousDisplayGeometryIndex!.Options.ThumbnailBaseWidth, precision: 1);

        // Step 4: Bulk delete (>16 threshold triggering single Reset in ContinuousImageItemSource).
        var bulkDeleted = files.Skip(2).Take(18).ToList();
        foreach (var f in bulkDeleted) File.Delete(f);
        await vm.RemoveFilesFromViewAsync(new HashSet<string>(bulkDeleted, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(10, vm.ActiveFileList.Count);
        Assert.Equal(10, vm.ContinuousImageItemSource!.Count);
        Assert.Equal(10, vm.ContinuousDisplayGeometryIndex!.Count);
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);
        Assert.Equal(1334, vm.ContinuousDisplayGeometrySnapshot!.GeometryIndex.Options.ContainerWidth, precision: 1);

        // Step 5: Apply landscape orientation filter, delete 1 matching photo, then reset filter.
        await vm.ApplyDisplayFilterAsync(new DisplayFilterOptions(TypeId: "image", Orientation: MediaOrientation.Landscape));
        var landscapeCount = vm.ActiveFileList.Count;
        Assert.Equal(5, landscapeCount);
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);

        var landscapeTarget = vm.ActiveFileList[0];
        File.Delete(landscapeTarget);
        await vm.RemoveFilesFromViewAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { landscapeTarget });
        Assert.Equal(4, vm.ActiveFileList.Count);
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);

        await vm.ResetDisplayFilterAsync();
        Assert.Equal(9, vm.ActiveFileList.Count);
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);

        // Step 6: Toggle ShowAllSubfolders on and back off, verifying geometry updates cleanly.
        vm.ShowAllSubfolders = true;
        await vm.LoadFolderAsync(root);
        Assert.Equal(10, vm.ActiveFileList.Count);
        Assert.Contains(nestedPath, vm.ActiveFileList, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);

        vm.ShowAllSubfolders = false;
        await vm.LoadFolderAsync(root);
        Assert.Equal(9, vm.ActiveFileList.Count);
        Assert.DoesNotContain(nestedPath, vm.ActiveFileList, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1334, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);

        // Step 7: Build preview list from surviving ActiveFileList.
        var (previewList, targetIndex) = MediaContextActionCoordinator.BuildPreviewFileList(
            vm.ActiveFileList, vm.ActiveFileList[4], _ => true);
        Assert.Equal(9, previewList.Count);
        Assert.Equal(4, targetIndex);
    }

    [Fact]
    public async Task VirtualCollection_MissingAvailability_FiltersPreviewAndRestoresAfterRelink()
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        const string a = @"C:\virtual\a.png";
        const string b = @"C:\virtual\b.jpg";
        const string video = @"C:\virtual\clip.mp4";
        const string c = @"C:\virtual\c.webp";

        typeof(MainWindowViewModel)
            .GetProperty(nameof(MainWindowViewModel.CurrentLocation), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(vm, BrowseLocation.ForVirtual(42));
        typeof(MainWindowViewModel)
            .GetField("_displayFilteredFiles", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new List<string> { a, b, video, c });

        var availability = (ConcurrentDictionary<string, MediaAvailability>)typeof(MainWindowViewModel)
            .GetField("_virtualAvailability", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!;
        availability[a] = MediaAvailability.Available;
        availability[b] = MediaAvailability.Missing;
        availability[video] = MediaAvailability.Available;
        availability[c] = MediaAvailability.Available;

        var coordinator = new MediaContextActionCoordinator(
            owner: null!,
            getVm: () => vm,
            isWindowClosing: () => false,
            findActiveFileIndex: _ => 0,
            editSingleTagAsync: (_, _) => Task.FromResult(false),
            editBatchTagsAsync: _ => Task.CompletedTask,
            openRegionSearchAsync: _ => Task.CompletedTask,
            openRegionImageSearchAsync: _ => Task.CompletedTask,
            searchSimilarAsync: (_, _) => Task.CompletedTask,
            tryOpenFolderPathAsync: _ => Task.FromResult(false),
            createVirtualRootAsync: _ => Task.FromResult(false),
            reportVirtualFolderError: (_, _) => { });

        // Phase 1: b is Missing -> RequireMediaSources blocks b, preview skips b and video.
        Assert.False(coordinator.RequireMediaSources([b]));
        Assert.Contains("源文件缺失", vm.StatusText);

        var (beforeList, beforeIdx) = MediaContextActionCoordinator.BuildPreviewFileList(
            vm.ActiveFileList, c, p => vm.GetMediaAvailability(p) is MediaAvailability.Available or MediaAvailability.Unknown);
        Assert.Equal([a, c], beforeList);
        Assert.Equal(1, beforeIdx);

        // Phase 2: Relink restores b (now under a new path) as Available.
        const string relinkedB = @"D:\recovered\b.jpg";
        typeof(MainWindowViewModel)
            .GetField("_displayFilteredFiles", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new List<string> { a, relinkedB, video, c });
        availability.TryRemove(b, out _);
        availability[relinkedB] = MediaAvailability.Available;

        Assert.True(coordinator.RequireMediaSources([a, relinkedB, c]));
        var (afterList, afterIdx) = MediaContextActionCoordinator.BuildPreviewFileList(
            vm.ActiveFileList, relinkedB, p => vm.GetMediaAvailability(p) is MediaAvailability.Available or MediaAvailability.Unknown);
        Assert.Equal([a, relinkedB, c], afterList);
        Assert.Equal(1, afterIdx);

        // Also ensure deleting an all-missing set leaves OpenPreviewForFileAsync returning cleanly on ThreadPool.
        availability[a] = MediaAvailability.Missing;
        availability[relinkedB] = MediaAvailability.Missing;
        availability[c] = MediaAvailability.Missing;
        await coordinator.OpenPreviewForFileAsync(a);
    }

    [Fact]
    public async Task TagSearch_ExitSearch_RestoresFolderGalleryAndHandlesDeletion()
    {
        using var ctx = new MainWindowTestContext();
        var vm = ctx.ViewModel;
        var root = ctx.CreateTempFolderWithImages(6, "wf-tag-");
        var allPaths = Directory.GetFiles(root, "*.png").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        ctx.MetaProxy.TagMap[allPaths[1]] = ["favorite", "sky"];
        ctx.MetaProxy.TagMap[allPaths[4]] = ["favorite"];
        ctx.MetaProxy.CustomHandler = (method, args) =>
        {
            if (method.Name == "GetFilePathsByTagAsync" && args?[0] is string tag)
            {
                var scope = args.Length > 1 && args[1] is IEnumerable<string> candidates
                    ? candidates.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : null;
                var matches = ctx.MetaProxy.TagMap
                    .Where(kv => kv.Value.Contains(tag, StringComparer.OrdinalIgnoreCase) &&
                                 (scope is null || scope.Contains(kv.Key)))
                    .Select(kv => kv.Key)
                    .ToList();
                return Task.FromResult(matches);
            }
            return null;
        };

        double viewportWidth = 1080;
        vm.ContinuousDisplayRefreshRequested += _ => vm.PrepareContinuousDisplayGeometryAsync(viewportWidth);

        await vm.LoadFolderAsync(root);
        Assert.True(await vm.TrySetDisplayModeAsync(ImageDisplayMode.Continuous));
        Assert.Equal(6, vm.ActiveFileList.Count);
        vm.ReplaceSelectedFiles([allPaths[2]]);

        // Step 1: Run tag search for "favorite" (SearchCompletedMessage triggers async display filter rebuild).
        await vm.JumpToTagSearchAsync("favorite");
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (vm.ActiveFileList.Count != 2 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(vm.IsShowingSearchResult);
        Assert.Equal(2, vm.ActiveFileList.Count);
        Assert.Contains(allPaths[1], vm.ActiveFileList, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(allPaths[4], vm.ActiveFileList, StringComparer.OrdinalIgnoreCase);

        // Step 2: Delete one matched image while viewing search results.
        File.Delete(allPaths[1]);
        await vm.RemoveFilesFromViewAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { allPaths[1] });
        Assert.True(vm.IsShowingSearchResult);
        Assert.Single(vm.ActiveFileList);
        Assert.Equal(allPaths[4], vm.ActiveFileList[0], ignoreCase: true);

        // Step 3: Exit search back to the physical folder; deleted image must remain absent and geometry stays at 1080 DIP.
        await vm.BackFromSearchCommand.ExecuteAsync(null);
        Assert.False(vm.IsShowingSearchResult);
        Assert.Equal(5, vm.ActiveFileList.Count);
        Assert.DoesNotContain(allPaths[1], vm.ActiveFileList, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1080, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);

        // Step 4: Delete another image after exiting search.
        File.Delete(allPaths[0]);
        await vm.RemoveFilesFromViewAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { allPaths[0] });
        Assert.Equal(4, vm.ActiveFileList.Count);
        Assert.Equal(4, vm.ContinuousImageItemSource!.Count);
        Assert.Equal(1080, vm.ContinuousDisplayGeometryIndex!.Options.ContainerWidth, precision: 1);
    }
}
