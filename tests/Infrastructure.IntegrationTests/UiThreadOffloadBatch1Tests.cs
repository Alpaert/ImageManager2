using ImageManager.Core.Catalog;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Catalog.Duplicates;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Media;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Video;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class UiThreadOffloadBatch1Tests : IAsyncLifetime
{
    private readonly string _root;
    private readonly DbContextFactory _dbFactory;

    public UiThreadOffloadBatch1Tests()
    {
        _root = Path.Combine(Path.GetTempPath(), "IM2-OffloadBatch1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dbFactory = new DbContextFactory(Path.Combine(_root, "test.db"));
        using var conn = _dbFactory.CreateConnection();
        DatabaseInitializer.Initialize(conn);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
        return Task.CompletedTask;
    }

    private string CreatePng(string relativeName)
    {
        var path = Path.Combine(_root, relativeName);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var bmp = new SKBitmap(32, 32);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.SteelBlue);
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 90);
        using var stream = File.Create(path);
        encoded.SaveTo(stream);
        return path;
    }

    private static async Task AssertOffloadedAsync(
        Func<Task> invokeOnCaller,
        TaskCompletionSource<int> workerEntered,
        ManualResetEventSlim releaseWorker)
    {
        var callerReturned = new TaskCompletionSource<(int CallerThreadId, Task PendingTask)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var caller = new Thread(() =>
        {
            var callerId = Environment.CurrentManagedThreadId;
            try
            {
                callerReturned.TrySetResult((callerId, invokeOnCaller()));
            }
            catch (Exception ex)
            {
                callerReturned.TrySetException(ex);
            }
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
    }

    [Fact]
    public async Task FileSortSnapshotBuilder_And_SortMetadataQueries_OffloadOffCallingThread()
    {
        var img = CreatePng("sort/a.png");
        var metaRepo = new ImageMetaRepository(_dbFactory);
        await metaRepo.UpsertAsync(new ImageMeta { FilePath = img, FileHash = "h1", Width = 32, Height = 32, FileSize = 128 });

        using var releaseWorker = new ManualResetEventSlim(false);
        var workerEntered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingFactory = new BlockingDbContextFactory(_dbFactory, workerEntered, releaseWorker);
        var readRepo = new ImageMetaReadRepository(blockingFactory);
        var builder = new FileSortSnapshotBuilder();

        await AssertOffloadedAsync(
            () => builder.BuildAsync([img], Path.Combine(_root, "sort"), recursive: true, mutationVersion: 1, readRepo, useFolderQuery: true),
            workerEntered,
            releaseWorker);
    }

    [Fact]
    public async Task MediaMoveService_MoveFilesMoveDirectoryAndRecover_OffloadOffCallingThread()
    {
        var srcDir = Path.Combine(_root, "move_src");
        var destDir = Path.Combine(_root, "move_dest");
        var img = CreatePng("move_src/item.png");
        var metaRepo = new ImageMetaRepository(_dbFactory);
        var folderRepo = new FolderRepository(_dbFactory);
        var moveCacheRoot = Path.Combine(_root, "move_cache");
        using var moveFrames = new VideoOriginalFrameCacheService(moveCacheRoot);
        using var thumbCache = new ThumbnailCacheService(new MediaProcessorFactory(moveFrames), moveCacheRoot, 160);

        // 1. MoveFilesAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fs = new BlockingFileSystem(entered, release);
            var svc = new MediaMoveService(_dbFactory, metaRepo, folderRepo, thumbCache, fileSystem: fs);
            await AssertOffloadedAsync(
                () => svc.MoveFilesAsync(new MediaMoveRequest([img], destDir)),
                entered,
                release);
        }

        // 2. MoveDirectoryAsync
        var dirToMove = Path.Combine(_root, "dir_src");
        var dirTargetParent = Path.Combine(_root, "dir_dest");
        CreatePng("dir_src/child.png");
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fs = new BlockingFileSystem(entered, release);
            var svc = new MediaMoveService(_dbFactory, metaRepo, folderRepo, thumbCache, fileSystem: fs);
            await AssertOffloadedAsync(
                () => svc.MoveDirectoryAsync(new DirectoryMoveRequest(dirToMove, dirTargetParent)),
                entered,
                release);
        }

        // 3. RecoverPendingMovesAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingFactory = new BlockingDbContextFactory(_dbFactory, entered, release);
            var svc = new MediaMoveService(blockingFactory, metaRepo, folderRepo, thumbCache);
            await AssertOffloadedAsync(
                () => svc.RecoverPendingMovesAsync(),
                entered,
                release);
        }

        Assert.True(Directory.Exists(srcDir));
    }

    [Fact]
    public async Task DatabaseSearchScopeResolver_And_DuplicateScanCoordinator_OffloadOffCallingThread()
    {
        var img = CreatePng("scope/s1.png");
        var metaRepo = new ImageMetaRepository(_dbFactory);
        await metaRepo.UpsertAsync(new ImageMeta { FilePath = img, FileHash = "sh1", Width = 32, Height = 32, FileSize = 128 });

        // 1. DatabaseSearchScopeResolver.ResolveSelectionAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resolver = new DatabaseSearchScopeResolver(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(
                () => resolver.ResolveSelectionAsync(
                    new SearchScopeSelection(SearchScopeMode.AllLibrary, IncludeArchivedFolders: false),
                    currentLocation: null),
                entered,
                release);
        }

        // 2. DuplicateScanCoordinator.ScanAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingScope = new BlockingScopeResolver(entered, release);
            var ignoreRepo = new DuplicateIgnoreRepository(_dbFactory);
            var coordinator = new DuplicateScanCoordinator(_dbFactory, blockingScope, ignoreRepo);
            var request = new DuplicateScanRequest(
                ScopeMode: DuplicateScopeMode.SingleScope,
                SingleScope: new SearchScopeSelection(SearchScopeMode.AllLibrary, IncludeArchivedFolders: false),
                CurrentLocation: null);

            await AssertOffloadedAsync(
                () => coordinator.ScanAsync(request),
                entered,
                release);
        }
    }

    [Fact]
    public async Task MediaThumbnailPrewarmService_PrewarmAsync_OffloadsOffCallingThread()
    {
        var img = CreatePng("prewarm/p1.png");
        var cacheRoot = Path.Combine(_root, "prewarm_cache");
        using var frames = new VideoOriginalFrameCacheService(cacheRoot);
        using var cache = new ThumbnailCacheService(new MediaProcessorFactory(frames), cacheRoot, 160);
        var prewarm = new MediaThumbnailPrewarmService(cache, frames);

        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new SyncProgress<MediaThumbnailPrewarmProgress>(_ =>
        {
            entered.TrySetResult(Environment.CurrentManagedThreadId);
            release.Wait(TimeSpan.FromSeconds(5));
        });

        await AssertOffloadedAsync(
            () => prewarm.PrewarmAsync([img], 160, progress),
            entered,
            release);
    }

    [Fact]
    public async Task ImageHashRepository_ResetFailedHashStatusByFolderAsync_OffloadsOffCallingThread()
    {
        var img = CreatePng("hash_reset/h1.png");
        var metaRepo = new ImageMetaRepository(_dbFactory);
        await metaRepo.UpsertAsync(new ImageMeta { FilePath = img, FileHash = "hr1", HashStatus = -1, Width = 32, Height = 32, FileSize = 64 });

        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hashRepo = new ImageHashRepository(new BlockingDbContextFactory(_dbFactory, entered, release));

        await AssertOffloadedAsync(
            () => hashRepo.ResetFailedHashStatusByFolderAsync(Path.Combine(_root, "hash_reset")),
            entered,
            release);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class BlockingDbContextFactory(
        IDbContextFactory inner,
        TaskCompletionSource<int> entered,
        ManualResetEventSlim release) : IDbContextFactory
    {
        private int _armed = 1;

        public SqliteConnection CreateConnection(int commandTimeout = 30)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                entered.TrySetResult(Environment.CurrentManagedThreadId);
                release.Wait(TimeSpan.FromSeconds(5));
            }
            return inner.CreateConnection(commandTimeout);
        }
    }

    private sealed class BlockingFileSystem(
        TaskCompletionSource<int> entered,
        ManualResetEventSlim release) : IFileSystemOperations
    {
        private int _armed = 1;

        private void SignalOnce()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                entered.TrySetResult(Environment.CurrentManagedThreadId);
                release.Wait(TimeSpan.FromSeconds(5));
            }
        }

        public bool FileExists(string path) { SignalOnce(); return File.Exists(path); }
        public bool DirectoryExists(string path) { SignalOnce(); return Directory.Exists(path); }
        public void CreateDirectory(string path) { SignalOnce(); Directory.CreateDirectory(path); }
        public void MoveFile(string source, string destination) { SignalOnce(); File.Move(source, destination); }
        public void MoveDirectory(string source, string destination) { SignalOnce(); Directory.Move(source, destination); }
        public void DeleteFile(string path) { SignalOnce(); File.Delete(path); }
    }

    private sealed class BlockingScopeResolver(
        TaskCompletionSource<int> entered,
        ManualResetEventSlim release) : ISearchScopeResolver
    {
        public Task<SearchIdScope> ResolveIdScopeAsync(BrowseLocation? location, bool recursive, CancellationToken ct = default)
            => Task.FromResult(SearchIdScope.Empty);

        public Task<SearchIdScope> ResolveSelectionAsync(SearchScopeSelection selection, BrowseLocation? currentLocation, CancellationToken ct = default)
        {
            entered.TrySetResult(Environment.CurrentManagedThreadId);
            release.Wait(TimeSpan.FromSeconds(5));
            return Task.FromResult(SearchIdScope.Empty);
        }

        public Task<Dictionary<long, string>> GetPathsByIdsAsync(IReadOnlyCollection<long> imageMetaIds, CancellationToken ct = default)
            => Task.FromResult(new Dictionary<long, string>());

        public Task<long?> GetImageIdByPathAsync(string filePath, CancellationToken ct = default)
            => Task.FromResult<long?>(null);
    }
}
