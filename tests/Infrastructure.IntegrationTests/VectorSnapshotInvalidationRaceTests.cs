using System.Collections;
using System.Reflection;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class VectorSnapshotInvalidationRaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "IM2-VectorInvalidation-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelinkDuringEmbeddingReadRetriesBeforeReturningOrCaching(bool regenerateEmbedding)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "image.png");
        File.WriteAllBytes(path, [1, 2, 3]);
        var info = new FileInfo(path);
        var factory = new DbContextFactory(Path.Combine(_root, "test.db"));
        using (var connection = factory.CreateConnection()) DatabaseInitializer.Initialize(connection);
        var metadata = new ImageMetaRepository(factory);
        var id = await metadata.UpsertAsync(new ImageMeta
        {
            FilePath = path, FileSize = info.Length, LastWriteTicks = info.LastWriteTimeUtc.Ticks
        });
        var embeddings = new ImageEmbeddingRepository(factory, new CharacterTagSuppressionRepository(factory));
        await embeddings.UpsertSearchBatchAsync([new(id, info.Length, info.LastWriteTimeUtc.Ticks, [1, 0])], "test", "v1");

        var proxyRepository = DispatchProxy.Create<IImageEmbeddingRepository, GatedEmbeddingReadProxy>();
        var gate = (GatedEmbeddingReadProxy)proxyRepository;
        gate.Inner = embeddings;
        using var clip = new Qwen3VlEmbeddingService(Path.Combine(_root, "models"));
        using var similarity = new SimilarImageService(metadata, proxyRepository, clip);
        var manager = typeof(SimilarImageService).GetField("_snapshotManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(similarity)!;
        var pending = LoadSnapshotAsync(manager, path);
        try
        {
            // The first repository read already holds old rows. Keep it in flight while
            // same-path relink commits and invalidates; file length/timestamp never change.
            await gate.ReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await new MediaRelinkService(factory, similarImageService: similarity)
                .RelinkAsync(new(id, path, path));
            if (regenerateEmbedding)
                await embeddings.UpsertSearchBatchAsync([
                    new(id, info.Length, info.LastWriteTimeUtc.Ticks, [0, 1], 1)
                ], "test", "v1");
        }
        finally
        {
            gate.ReleaseRead.TrySetResult();
        }

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, gate.ReadCount);
        Assert.False(ReadCacheHit(result));
        AssertCurrentVector(result, regenerateEmbedding);

        // The retried result is also the one cached. No third repository read is needed,
        // and the old [1,0] vector must not reappear on the following cache hit.
        var cached = await LoadSnapshotAsync(manager, path);
        Assert.True(ReadCacheHit(cached));
        Assert.Equal(2, gate.ReadCount);
        AssertCurrentVector(cached, regenerateEmbedding);
    }

    private static async Task<object> LoadSnapshotAsync(object manager, string path)
    {
        var keyType = manager.GetType().Assembly.GetType("ImageManager.Infrastructure.Services.VectorSnapshotKey")!;
        var key = Activator.CreateInstance(keyType, "test", "v1")!;
        var task = (Task)manager.GetType().GetMethod("GetVectorSnapshotAsync")!
            .Invoke(manager, [key, new[] { path }, 2, CancellationToken.None])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool ReadCacheHit(object result)
        => (bool)result.GetType().GetProperty("CacheHit")!.GetValue(result)!;

    private static void AssertCurrentVector(object result, bool regenerated)
    {
        var snapshot = result.GetType().GetProperty("Snapshot")!.GetValue(result)!;
        var entries = ((IEnumerable)snapshot.GetType().GetProperty("Entries")!.GetValue(snapshot)!).Cast<object>().ToArray();
        if (!regenerated)
        {
            Assert.Empty(entries);
            return;
        }
        var entry = Assert.Single(entries);
        Assert.Equal(new float[] { 0, 1 }, (float[])entry.GetType().GetProperty("Embedding")!.GetValue(entry)!);
    }

    public class GatedEmbeddingReadProxy : DispatchProxy
    {
        public IImageEmbeddingRepository Inner { get; set; } = null!;
        public TaskCompletionSource ReadCaptured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _readCount;
        public int ReadCount => Volatile.Read(ref _readCount);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(Inner, args);
            return targetMethod.Name == nameof(IImageEmbeddingRepository.GetValidSearchEmbeddingsByPathsAsync)
                ? CaptureReadAsync((Task<List<ImageEmbeddingRecord>>)result!) : result;
        }

        private async Task<List<ImageEmbeddingRecord>> CaptureReadAsync(Task<List<ImageEmbeddingRecord>> read)
        {
            var ordinal = Interlocked.Increment(ref _readCount);
            var rows = await read;
            if (ordinal == 1)
            {
                ReadCaptured.TrySetResult();
                await ReleaseRead.Task;
            }
            return rows;
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
