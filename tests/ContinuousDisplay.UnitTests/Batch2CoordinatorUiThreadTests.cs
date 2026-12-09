using ImageManager.App.Recognition;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

[Collection("MainWindowStaticSerial")]
public sealed class Batch2CoordinatorUiThreadTests
{
    [Fact]
    public async Task RemoveFolderAsync_UsesPathOnlyQuery_NeverCallsGetByFolderAsync_AndOffloads()
    {
        using var ctx = new MainWindowTestContext();
        var folderPath = Path.Combine(ctx.TempCacheDirectory, "removed_folder");
        Directory.CreateDirectory(folderPath);
        await ctx.FolderRepo.AddAsync(folderPath);

        var node = new FolderTreeNode
        {
            DbId = 42,
            Path = folderPath,
            DisplayName = "removed_folder"
        };
        ctx.ViewModel.FolderTree.Add(node);
        ctx.ViewModel.SelectedFolderNode = node;

        using var releaseWorker = new ManualResetEventSlim(false);
        var workerEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool pathOnlyCalled = false;
        bool fullMetaCalled = false;

        ctx.MetaProxy.CustomHandler = (method, _) =>
        {
            if (method.Name == nameof(IImageMetaReadRepository.GetByFolderAsync))
            {
                fullMetaCalled = true;
                throw new InvalidOperationException("RemoveFolderAsync must not hydrate full metadata/tags via GetByFolderAsync.");
            }
            if (method.Name == nameof(IImageMetaReadRepository.GetFilePathsByFolderIdAsync))
            {
                pathOnlyCalled = true;
                workerEntered.TrySetResult(Environment.CurrentManagedThreadId);
                releaseWorker.Wait(TimeSpan.FromSeconds(5));
                return Task.FromResult<IReadOnlyList<string>>([Path.Combine(folderPath, "a.png")]);
            }
            return null;
        };

        var callerReturned = new TaskCompletionSource<(int CallerId, Task Pending)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new Thread(() =>
        {
            var callerId = Environment.CurrentManagedThreadId;
            try { callerReturned.TrySetResult((callerId, ctx.ViewModel.RemoveFolderCommand.ExecuteAsync(null))); }
            catch (Exception ex) { callerReturned.TrySetException(ex); }
        }) { IsBackground = true };

        caller.Start();
        Task? pending = null;
        try
        {
            var (callerId, task) = await callerReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));
            pending = task;
            Assert.False(pending.IsCompleted);

            var workerId = await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(callerId, workerId);
        }
        finally
        {
            releaseWorker.Set();
            if (pending is not null)
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(pathOnlyCalled);
        Assert.False(fullMetaCalled);
        Assert.DoesNotContain(node, ctx.ViewModel.FolderTree);
    }

    [Fact]
    public async Task ImageTagCatalogCoordinator_DeleteAndBatchOperations_OffloadOffCallingThread()
    {
        using var ctx = new MainWindowTestContext();
        var path = Path.Combine(ctx.TempCacheDirectory, "tag_target.png");

        using var releaseWorker = new ManualResetEventSlim(false);
        var workerEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        ctx.MetaProxy.CustomHandler = (method, _) =>
        {
            if (method.Name == nameof(IImageMetaReadRepository.GetIdsByPathsAsync))
            {
                workerEntered.TrySetResult(Environment.CurrentManagedThreadId);
                releaseWorker.Wait(TimeSpan.FromSeconds(5));
                return Task.FromResult(new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [path] = 7 });
            }
            return null;
        };

        var callerReturned = new TaskCompletionSource<(int CallerId, Task Pending)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new Thread(() =>
        {
            var callerId = Environment.CurrentManagedThreadId;
            try { callerReturned.TrySetResult((callerId, ctx.ViewModel.AddTagToImagesBatchAsync([path], "test_tag"))); }
            catch (Exception ex) { callerReturned.TrySetException(ex); }
        }) { IsBackground = true };

        caller.Start();
        Task? pending = null;
        try
        {
            var (callerId, task) = await callerReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));
            pending = task;
            Assert.False(pending.IsCompleted);

            var workerId = await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(callerId, workerId);
        }
        finally
        {
            releaseWorker.Set();
            if (pending is not null)
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Single(ctx.MetaProxy.AddTagToImagesCalls);
    }

    [Fact]
    public async Task ReleaseKaloscopeSessionAsync_OffloadsReleaseAndReportsProgressStatus()
    {
        using var ctx = new MainWindowTestContext();
        using var releaseWorker = new ManualResetEventSlim(false);
        var workerEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeKaloscope = new BlockingKaloscopeService(workerEntered, releaseWorker);
        var factory = new AiWorkspaceDialogFactory(
            ctx.ArtistStore,
            ctx.CharacterStore,
            ctx.CacheService,
            kaloscopeArtistService: fakeKaloscope);

        var statuses = new List<string>();
        var callerReturned = new TaskCompletionSource<(int CallerId, Task Pending)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var caller = new Thread(() =>
        {
            var callerId = Environment.CurrentManagedThreadId;
            try { callerReturned.TrySetResult((callerId, factory.ReleaseKaloscopeSessionAsync(statuses.Add))); }
            catch (Exception ex) { callerReturned.TrySetException(ex); }
        }) { IsBackground = true };

        caller.Start();
        Task? pending = null;
        try
        {
            var (callerId, task) = await callerReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));
            pending = task;
            Assert.False(pending.IsCompleted);

            var workerId = await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(callerId, workerId);
            Assert.Contains("正在释放 Kaloscope 3.0 显存会话…", statuses);
        }
        finally
        {
            releaseWorker.Set();
            if (pending is not null)
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal("已释放 Kaloscope 3.0 显存会话", statuses[^1]);
    }

    private sealed class BlockingKaloscopeService(
        TaskCompletionSource<int> entered,
        ManualResetEventSlim release) : IKaloscopeArtistService
    {
        public bool IsAvailable => true;
        public bool IsModelLoaded => true;
        public int BuiltInClassCount => 0;
        public void ConfigureGpuMemLimitMb(int gpuMemLimitMb) { }
        public string? GetBuiltInClassName(int classId) => null;
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<KaloscopeInferenceResult?> InferAsync(string imagePath, CancellationToken ct = default)
            => Task.FromResult<KaloscopeInferenceResult?>(null);
        public Task<IReadOnlyList<KaloscopeInferenceResult?>> InferBatchAsync(IReadOnlyList<string> imagePaths, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<KaloscopeInferenceResult?>>([]);
        public void ReleaseSession()
        {
            entered.TrySetResult(Environment.CurrentManagedThreadId);
            release.Wait(TimeSpan.FromSeconds(5));
        }
    }
}
