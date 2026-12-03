using ImageManager.Core.Models;
using ImageManager.Infrastructure.Catalog;
using ImageManager.Infrastructure.Catalog.Duplicates;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class UiThreadOffloadBatch2Tests : IAsyncLifetime
{
    private readonly string _root;
    private readonly DbContextFactory _dbFactory;

    public UiThreadOffloadBatch2Tests()
    {
        _root = Path.Combine(Path.GetTempPath(), "IM2-OffloadBatch2-" + Guid.NewGuid().ToString("N"));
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
    public async Task TagAndSuppressionRepositories_OffloadOffCallingThread()
    {
        var metaRepo = new ImageMetaRepository(_dbFactory);
        var path = Path.Combine(_root, "t1.png");
        var imgId = await metaRepo.UpsertAsync(new ImageMeta { FilePath = path, FileHash = "th1" });

        // ImageTagRepository.AddTagToImagesAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tagRepo = new ImageTagRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => tagRepo.AddTagToImagesAsync([imgId], "solo"), entered, release);
        }

        // ImageTagRepository.GetTagMapByPathsAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tagRepo = new ImageTagRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => tagRepo.GetTagMapByPathsAsync([path]), entered, release);
        }

        // ImageTagRepository.RemoveTagFromImagesAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var tagRepo = new ImageTagRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => tagRepo.RemoveTagFromImagesAsync([imgId], "solo"), entered, release);
        }

        // TagRepository.DeleteTagAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new TagRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.DeleteTagAsync("solo"), entered, release);
        }

        // ArtistTagSuppressionRepository.RenameTagAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new ArtistTagSuppressionRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.RenameTagAsync("artist_a", "artist_b"), entered, release);
        }
    }

    [Fact]
    public async Task FolderAndSettingsRepositories_OffloadOffCallingThread()
    {
        var folderRepo = new FolderRepository(_dbFactory);
        var oldDir = Path.Combine(_root, "old_folder");
        var newDir = Path.Combine(_root, "new_folder");
        await folderRepo.AddAsync(oldDir);
        var folder = await folderRepo.GetByPathAsync(oldDir);
        Assert.NotNull(folder);

        // FolderRepository.GetAllAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new FolderRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.GetAllAsync(), entered, release);
        }

        // FolderRepository.SetArchivedAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new FolderRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.SetArchivedAsync(folder!.Id, true), entered, release);
        }

        // FolderRepository.RelocateFolderAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new FolderRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.RelocateFolderAsync(folder!.Id, newDir), entered, release);
        }

        // SettingsRepository.LoadAsync & SaveAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var repo = new SettingsRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.LoadAsync(), entered, release);
        }

        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var repo = new SettingsRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.SaveAsync(new AppSettings()), entered, release);
        }
    }

    [Fact]
    public async Task EmbeddingRecognitionIgnoreAndTagMappingRepositories_OffloadOffCallingThread()
    {
        var charSupp = new CharacterTagSuppressionRepository(_dbFactory);

        // ImageEmbeddingRepository.GetTagHitCountsBySourceAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new ImageEmbeddingRepository(new BlockingDbContextFactory(_dbFactory, entered, release), charSupp);
            await AssertOffloadedAsync(
                () => repo.GetTagHitCountsBySourceAsync(["CharacterEmbedding"]),
                entered,
                release);
        }

        // ImageEmbeddingRepository.DeleteTagsByNameAndSourcesAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new ImageEmbeddingRepository(new BlockingDbContextFactory(_dbFactory, entered, release), charSupp);
            await AssertOffloadedAsync(
                () => repo.DeleteTagsByNameAndSourcesAsync("test_char", ["CharacterEmbedding"]),
                entered,
                release);
        }

        // RecognitionLibraryRepository.ImportRootFoldersAsEntriesAsync
        var importRoot = Path.Combine(_root, "import_root");
        Directory.CreateDirectory(Path.Combine(importRoot, "ArtistOne"));
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingFactory = new BlockingDbContextFactory(_dbFactory, entered, release);
            var embRepo = new ImageEmbeddingRepository(_dbFactory, charSupp);
            var recRepo = new RecognitionLibraryRepository(blockingFactory, embRepo);
            await AssertOffloadedAsync(
                () => recRepo.ImportRootFoldersAsEntriesAsync(LibraryBuildTarget.Artist, importRoot),
                entered,
                release);
        }

        // DuplicateIgnoreRepository.GetIgnoredPairsAsync / RemoveIgnoredPairAsync / ClearAllAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new DuplicateIgnoreRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.GetIgnoredPairsAsync(), entered, release);
        }

        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new DuplicateIgnoreRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.RemoveIgnoredPairAsync(1, 2), entered, release);
        }

        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new DuplicateIgnoreRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.ClearAllAsync(), entered, release);
        }

        // TagMappingRepository.GetAllAsync
        using (var release = new ManualResetEventSlim(false))
        {
            var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = new TagMappingRepository(new BlockingDbContextFactory(_dbFactory, entered, release));
            await AssertOffloadedAsync(() => repo.GetAllAsync(), entered, release);
        }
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
}
