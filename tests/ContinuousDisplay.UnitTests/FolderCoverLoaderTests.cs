using ImageManager.App.Services;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class FolderCoverLoaderTests
{
    [Fact]
    public async Task ResolveOrdersAndDeduplicatesCandidatesAndStopsAtFirstUsablePreview()
    {
        var cache = new PreviewCache(path => Path.GetFileName(path) switch
        {
            "Same.jpg" => throw new IOException("Unreadable image"),
            "same.jpg" => new(MediaPreviewState.Ready, []),
            "a.mp4" => new(MediaPreviewState.Failed, [1]),
            "a.mp3" => new(MediaPreviewState.NoArtwork),
            _ => new(MediaPreviewState.Ready, [3], 32, 16, PreviewPersistence.MemoryOnly)
        });

        var resolution = await FolderCoverLoader.ResolveAsync(cache,
            ["c.mp3", "b.mp3", "z/same.jpg", "a/same.jpg", "a/Same.jpg", "a.mp3", "a.mp4", "a.txt"],
            32, CancellationToken.None);

        Assert.Equal(Path.GetFullPath("b.mp3"), resolution.Path);
        Assert.Equal(PreviewPersistence.MemoryOnly, resolution.Preview!.Persistence);
        Assert.Equal(new[] { "a/Same.jpg", "z/same.jpg", "a.mp4", "a.mp3", "b.mp3" }.Select(Path.GetFullPath),
            cache.Loaded);
    }

    [Fact]
    public async Task ResolveWithThumbnailOnlyCacheAttemptsEveryCandidate()
    {
        var paths = Enumerable.Range(0, 300).Select(index => $"{index:D3}.mp4").ToArray();
        var cache = new ThumbnailCache(path => path == Path.GetFullPath(paths[^1]) ? [1] : null);

        var resolution = await FolderCoverLoader.ResolveAsync(cache, paths, 32, CancellationToken.None);

        Assert.Equal(Path.GetFullPath(paths[^1]), resolution.Path);
        Assert.Equal(paths.Length, cache.Loaded.Count);
    }

    [Fact]
    public async Task LoadSelectedReturnsFailureWithoutTryingAnotherPath()
    {
        var cache = new PreviewCache(_ => new(MediaPreviewState.Ready, []));

        var result = await FolderCoverLoader.LoadSelectedAsync(cache, "selected.mp4", 64, CancellationToken.None);

        Assert.Equal(MediaPreviewState.Failed, result.State);
        Assert.Equal("selected.mp4", Assert.Single(cache.Loaded));
    }

    [Fact]
    public async Task ResolveReturnsAnEmptyResolutionWhenAllCandidatesLackArtwork()
    {
        var cache = new PreviewCache(_ => new(MediaPreviewState.NoArtwork));

        var result = await FolderCoverLoader.ResolveAsync(cache, ["a.mp3"], 32, CancellationToken.None);

        Assert.Null(result.Path);
        Assert.Null(result.Preview);
    }

    [Fact]
    public async Task ResolvePropagatesCancellationEvenWhenPreviewServiceReturnsNormally()
    {
        using var cancellation = new CancellationTokenSource();
        var cache = new PreviewCache(_ =>
        {
            cancellation.Cancel();
            return new(MediaPreviewState.Ready, [1]);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FolderCoverLoader.ResolveAsync(cache, ["a.jpg", "b.jpg"], 32, cancellation.Token));

        Assert.Equal(Path.GetFullPath("a.jpg"), Assert.Single(cache.Loaded));
    }

    private class ThumbnailCache(Func<string, byte[]?> thumbnail) : IThumbnailCacheService
    {
        public List<string> Loaded { get; } = [];
        public string CacheDirectory { get; set; } = string.Empty;
        public long EstimatedMemoryBytes => 0;

        public Task<(byte[]? Data, int Width, int Height)> GetOrCreateThumbnailAsync(
            string path, int decodeWidth, CancellationToken ct = default)
        {
            Loaded.Add(path);
            return Task.FromResult((thumbnail(path), 32, 16));
        }

        public Task ClearAsync() => throw new NotSupportedException();
        public void Trim(long maxBytes, string? protectedKey = null) => throw new NotSupportedException();
        public void MoveDiskCache(string oldPath, string newPath) => throw new NotSupportedException();
        public void InvalidateThumbnail(string path) => throw new NotSupportedException();
        public (int Width, int Height) GetDimensions(string filePath) => throw new NotSupportedException();
        public (int Width, int Height) GetDimensionsOrUnknown(string filePath) => throw new NotSupportedException();
        public byte[]? DecodeForHashInput(string filePath, int maxSize = 256) => throw new NotSupportedException();
        public Task<Dictionary<string, (int Width, int Height)>> GetCachedDimensionsAsync(
            IReadOnlyCollection<string> filePaths, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class PreviewCache(Func<string, MediaPreviewResult> preview)
        : ThumbnailCache(_ => throw new InvalidOperationException("Expected the media preview service")),
            IMediaPreviewService
    {
        public Task<MediaPreviewResult> LoadPreviewAsync(string path, int decodeWidth, CancellationToken ct = default)
        {
            Loaded.Add(path);
            return Task.FromResult(preview(path));
        }

        public Task<MediaPreviewResult> RetrySavePreviewAsync(string path, string retryToken,
            CancellationToken ct = default) => throw new NotSupportedException();
    }
}
