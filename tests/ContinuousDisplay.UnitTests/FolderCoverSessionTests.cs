using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Core.Catalog;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class FolderCoverSessionTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private readonly string _directory = Directory.CreateTempSubdirectory("folder-cover-session-").FullName;

    [Fact]
    public async Task HigherPriorityAdditionDoesNotReplaceCoverUntilReset()
    {
        var video = CreateMedia("source.mp4");
        var image = CreateMedia("new.jpg");
        using var session = new FolderCoverSession(new PreviewCache());
        var location = BrowseLocation.ForPhysical(_directory);

        var initial = await session.GetAsync(location, _ => Candidates(video), 32, default);
        var unchanged = await session.GetAsync(location, _ => Candidates(image, video), 64, default,
            validateMembership: true);

        Assert.Equal(video, initial.Path);
        Assert.Equal(video, unchanged.Path);
        session.Reset(location);
        Assert.Equal(image, (await session.GetAsync(location, _ => Candidates(image, video), 32, default)).Path);
    }

    [Fact]
    public async Task RemovedMembershipInvalidatesOnlyTheAffectedTargetUntilReset()
    {
        var source = CreateMedia("a.jpg");
        var fallback = CreateMedia("b.mp4");
        using var session = new FolderCoverSession(new PreviewCache());
        var affected = BrowseLocation.ForVirtual(1);
        var other = BrowseLocation.ForVirtual(2);

        await session.GetAsync(affected, _ => Candidates(source, fallback), 32, default);
        await session.GetAsync(other, _ => Candidates(source), 32, default);

        Assert.Null((await session.GetAsync(affected, _ => Candidates(fallback), 32, default,
            validateMembership: true)).Path);
        Assert.Null((await session.GetAsync(affected, _ => throw new InvalidOperationException("Unexpected rescan"),
            64, default)).Path);
        Assert.Equal(source, (await session.GetAsync(other, _ => Candidates(source), 64, default,
            validateMembership: true)).Path);

        session.Reset(affected);
        Assert.Equal(fallback, (await session.GetAsync(affected, _ => Candidates(fallback), 32, default)).Path);
    }

    [Fact]
    public async Task NoUsableCoverIsRememberedAcrossConsumers()
    {
        using var session = new FolderCoverSession(new PreviewCache());
        var location = BrowseLocation.ForVirtual(1);

        Assert.Null((await session.GetAsync(location, _ => Candidates(), 32, default)).Path);
        Assert.Null((await session.GetAsync(location, _ => throw new InvalidOperationException("Unexpected rescan"),
            64, default, validateMembership: true)).Path);
    }

    [Fact]
    public async Task CancellingOneWaiterDoesNotCancelSharedSelection()
    {
        var path = CreateMedia("source.jpg");
        using var session = new FolderCoverSession(new PreviewCache());
        using var waiterCancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var location = BrowseLocation.ForVirtual(1);
        var first = session.GetAsync(location, async ct =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TestTimeout, ct);
            return [path];
        }, 32, waiterCancellation.Token);

        await entered.Task.WaitAsync(TestTimeout);
        var second = session.GetAsync(location, _ => throw new InvalidOperationException("Unexpected rescan"),
            32, default);
        waiterCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TestTimeout));
        release.SetResult();

        Assert.Equal(path, (await second.WaitAsync(TestTimeout)).Path);
    }

    [Fact]
    public async Task ResetCancelsAnOldSelectionAndAllowsNewSelectionForSameTarget()
    {
        var path = CreateMedia("new.jpg");
        using var session = new FolderCoverSession(new PreviewCache());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var location = BrowseLocation.ForVirtual(1);
        var old = session.GetAsync(location, async ct =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        }, 32, default);

        await entered.Task.WaitAsync(TestTimeout);
        session.Reset();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old.WaitAsync(TestTimeout));
        Assert.Equal(path, (await session.GetAsync(location, _ => Candidates(path), 32, default)).Path);
    }

    [Fact]
    public async Task ConcurrentSelectionsUseAtMostFourWorkers()
    {
        using var session = new FolderCoverSession(new PreviewCache());
        var fourEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var entered = 0;
        var tasks = Enumerable.Range(1, 12).Select(id => session.GetAsync(BrowseLocation.ForVirtual(id),
            async ct =>
            {
                var concurrency = Interlocked.Increment(ref active);
                try
                {
                    Assert.InRange(concurrency, 1, 4);
                    if (Interlocked.Increment(ref entered) == 4)
                        fourEntered.SetResult();
                    await release.Task.WaitAsync(TestTimeout, ct);
                    return [];
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }, 32, default)).ToArray();

        await fourEntered.Task.WaitAsync(TestTimeout);
        release.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TestTimeout);
        Assert.Equal(12, entered);
    }

    [Fact]
    public async Task CandidateReadFailureIsRememberedUntilReset()
    {
        var path = CreateMedia("cover.jpg");
        var failure = new IOException("Cannot enumerate members");
        using var session = new FolderCoverSession(new PreviewCache());
        var location = BrowseLocation.ForVirtual(1);

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() =>
            session.GetAsync(location, _ => Task.FromException<IReadOnlyList<string>>(failure), 32, default)));
        var remembered = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.GetAsync(location, _ => Candidates(path), 64, default));
        Assert.Same(failure, remembered.InnerException);

        session.Reset(location);
        Assert.Equal(path, (await session.GetAsync(location, _ => Candidates(path), 32, default)).Path);
    }

    [Fact]
    public async Task ResetCancelsOldSelectionEvenWhenMembershipReadIgnoresCancellation()
    {
        var original = CreateMedia("original.jpg");
        var replacement = CreateMedia("replacement.jpg");
        using var session = new FolderCoverSession(new PreviewCache());
        var location = BrowseLocation.ForVirtual(1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var selected = await session.GetAsync(location, _ => Candidates(original), 32, default);
        var old = session.GetAsync(location, async _ =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TestTimeout);
            return [original];
        }, 32, default, validateMembership: true);

        await entered.Task.WaitAsync(TestTimeout);
        session.Reset(location);
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old.WaitAsync(TestTimeout));
        Assert.Equal(replacement, (await session.GetAsync(location, _ => Candidates(replacement), 32, default)).Path);

        // Keep the old preview alive to exercise the cached-preview return path.
        GC.KeepAlive(selected);
    }

    [Fact]
    public async Task FailedLargerPreviewRetainsBytesStillHeldByConsumer()
    {
        var path = CreateMedia("original.jpg");
        using var session = new FolderCoverSession(new PreviewCache(maxWidth: 32));
        var location = BrowseLocation.ForVirtual(1);
        var originalData = await ReadPreviewDataAsync(session, location, path);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var enlarged = await session.GetAsync(location, _ => Candidates(path), 64, default);

        Assert.Equal(path, enlarged.Path);
        Assert.Same(originalData, enlarged.Preview!.Data);
    }

    private static async Task<byte[]> ReadPreviewDataAsync(
        FolderCoverSession session, BrowseLocation location, string path)
    {
        var result = await session.GetAsync(location, _ => Candidates(path), 32, default);
        return Assert.IsType<byte[]>(result.Preview?.Data);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string CreateMedia(string name)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, [1]);
        return path;
    }

    private static Task<IReadOnlyList<string>> Candidates(params string[] paths)
        => Task.FromResult<IReadOnlyList<string>>(paths);

    private sealed class PreviewCache(int maxWidth = int.MaxValue) : IThumbnailCacheService
    {
        public string CacheDirectory { get; set; } = string.Empty;
        public long EstimatedMemoryBytes => 0;
        public Task<(byte[]? Data, int Width, int Height)> GetOrCreateThumbnailAsync(
            string path, int decodeWidth, CancellationToken ct = default)
            => Task.FromResult<(byte[]?, int, int)>(decodeWidth <= maxWidth
                ? ([1], decodeWidth, decodeWidth)
                : (null, 0, 0));

        public Task ClearAsync() => throw new NotSupportedException();
        public void Trim(long maxBytes, string? protectedKey = null) => throw new NotSupportedException();
        public void MoveDiskCache(string oldPath, string newPath) => throw new NotSupportedException();
        public void InvalidateThumbnail(string filePath) => throw new NotSupportedException();
        public (int Width, int Height) GetDimensions(string filePath) => throw new NotSupportedException();
        public (int Width, int Height) GetDimensionsOrUnknown(string filePath) => throw new NotSupportedException();
        public byte[]? DecodeForHashInput(string filePath, int maxSize = 256) => throw new NotSupportedException();
        public Task<Dictionary<string, (int Width, int Height)>> GetCachedDimensionsAsync(
            IReadOnlyCollection<string> filePaths, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
