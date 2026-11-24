using System.Diagnostics;
using ImageManager.Common.Constants;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Services;

internal sealed record FolderCoverResolution(string? Path, MediaPreviewResult? Preview);

internal static class FolderCoverLoader
{
    public static Task<FolderCoverResolution> ResolveAsync(
        IThumbnailCacheService cache, IReadOnlyList<string> directMediaPaths, int width, CancellationToken ct)
        => Task.Run(async () =>
        {
            var candidates = new List<string>(directMediaPaths.Count);
            foreach (var path in directMediaPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (!FileTypeConstants.IsMediaFile(path))
                    continue;

                try
                {
                    candidates.Add(Path.GetFullPath(path));
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
                {
                    Trace.TraceWarning("Cannot normalize folder cover candidate '{0}': {1}", path, ex.Message);
                }
            }

            var ordered = candidates.OrderBy(GetPriority)
                .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in ordered)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(path))
                    continue;

                var preview = await LoadPreviewAsync(cache, path, width, ct).ConfigureAwait(false);
                if (preview.State == MediaPreviewState.Ready)
                    return new FolderCoverResolution(path, preview);
            }

            ct.ThrowIfCancellationRequested();
            return new FolderCoverResolution(null, null);
        }, ct);

    public static Task<MediaPreviewResult> LoadSelectedAsync(
        IThumbnailCacheService cache, string path, int width, CancellationToken ct)
        => Task.Run(() => LoadPreviewAsync(cache, path, width, ct), ct);

    public static async Task<(byte[]? Data, int Width, int Height)> LoadAsync(
        IThumbnailCacheService cache, string path, int width, CancellationToken ct)
    {
        var result = await LoadSelectedAsync(cache, path, width, ct).ConfigureAwait(false);
        return result.State == MediaPreviewState.Ready
            ? (result.Data, result.Width, result.Height)
            : (null, 0, 0);
    }

    private static int GetPriority(string path)
        => FileTypeConstants.IsImageFile(path) ? 0 : FileTypeConstants.IsVideoFile(path) ? 1 : 2;

    private static async Task<MediaPreviewResult> LoadPreviewAsync(
        IThumbnailCacheService cache, string path, int width, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MediaPreviewResult result;
        try
        {
            if (cache is IMediaPreviewService mediaPreview)
            {
                result = await mediaPreview.LoadPreviewAsync(path, width, ct).ConfigureAwait(false);
            }
            else
            {
                var thumbnail = await cache.GetOrCreateThumbnailAsync(path, width, ct).ConfigureAwait(false);
                result = new MediaPreviewResult(MediaPreviewState.Ready,
                    thumbnail.Data, thumbnail.Width, thumbnail.Height);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or TimeoutException)
        {
            result = new MediaPreviewResult(MediaPreviewState.Failed, Error: ex.Message);
        }

        ct.ThrowIfCancellationRequested();
        if (result.State == MediaPreviewState.Ready && result.Data is not { Length: > 0 })
            result = new MediaPreviewResult(MediaPreviewState.Failed, Error: "Preview contains no image data.");

        if (result.State == MediaPreviewState.Failed && result.Error is not null)
            Trace.TraceWarning("Cannot load folder cover candidate '{0}': {1}", path, result.Error);

        return result;
    }
}
