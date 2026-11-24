using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;

namespace ImageManager.App.Services;

/// <summary>One browsing round. Consumers cancel their waits, not another consumer's selection.</summary>
internal sealed class FolderCoverSession(IThumbnailCacheService cache) : IDisposable
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly CancellationTokenSource Lifetime = new();
        public bool Resolved;
        public bool Invalidated;
        public Exception? Failure;
        public string? Path;
        public string? Version;
        public int Width;
        public WeakReference<byte[]>? Bytes;
        public MediaPreviewResult? Metadata;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _workers = new(4, 4);
    private bool _disposed;

    public static bool IsSourceCurrent(IThumbnailCacheService cache, string path, string? version) =>
        File.Exists(path) && (cache is not ThumbnailCacheService versioned || versioned.IsPreviewVersionCurrent(path, version));

    public void Reset(BrowseLocation? location = null)
    {
        lock (_gate)
        {
            var keys = location == null ? _entries.Keys.ToArray() : [location.CacheKey];
            foreach (var key in keys)
                if (_entries.Remove(key, out var entry)) entry.Lifetime.Cancel();
        }
    }

    public async Task<FolderCoverResolution> GetAsync(BrowseLocation location,
        Func<CancellationToken, Task<IReadOnlyList<string>>> readCandidates, int width,
        CancellationToken ct, bool validateMembership = false)
    {
        ct.ThrowIfCancellationRequested();
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(location.CacheKey, out entry!))
                _entries.Add(location.CacheKey, entry = new());
        }
        // Entry work runs off the UI thread, including cache version/file probes.
        return await Task.Run(() => GetCoreAsync(entry, readCandidates, width, validateMembership),
            entry.Lifetime.Token).WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<FolderCoverResolution> GetCoreAsync(Entry entry,
        Func<CancellationToken, Task<IReadOnlyList<string>>> readCandidates, int width, bool validate)
    {
        var ct = entry.Lifetime.Token;
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Failure != null) throw new InvalidOperationException("Folder cover snapshot failed; refresh to retry.", entry.Failure);
            if (entry.Invalidated) return new(null, null);
            if (entry.Resolved && entry.Path == null) return new(null, null);
            await _workers.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!entry.Resolved)
                {
                    var candidates = await readCandidates(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    var selected = await FolderCoverLoader.ResolveAsync(cache, candidates, width, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    entry.Resolved = true;
                    entry.Path = selected.Path;
                    Remember(entry, selected.Preview, width);
                    return selected;
                }

                var path = entry.Path!;
                if (validate)
                {
                    var candidates = await readCandidates(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
                        return Invalidate(entry);
                }
                if (!File.Exists(path)) return Invalidate(entry);
                var currentVersion = cache is ThumbnailCacheService versioned ? versioned.GetPreviewVersion(path) : null;
                if (cache is ThumbnailCacheService && currentVersion == null) return Invalidate(entry);
                var sameVersion = entry.Version == currentVersion;
                byte[]? bytes = null;
                entry.Bytes?.TryGetTarget(out bytes);
                var previous = bytes == null ? null : entry.Metadata! with { Data = bytes };
                ct.ThrowIfCancellationRequested();
                if (sameVersion && entry.Width >= width && previous?.Data is { Length: > 0 })
                    return new(path, previous);
                var preview = await FolderCoverLoader.LoadSelectedAsync(cache, path, width, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (preview.State == MediaPreviewState.Ready)
                {
                    Remember(entry, preview, width);
                    return new(path, preview);
                }
                if (sameVersion && previous?.Data is { Length: > 0 } && File.Exists(path) &&
                    (cache is not ThumbnailCacheService currentCache || currentCache.IsPreviewVersionCurrent(path, entry.Version)))
                    return new(path, previous);
                return Invalidate(entry);
            }
            finally { _workers.Release(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            entry.Failure ??= ex;
            throw;
        }
        finally { entry.Gate.Release(); }
    }

    private static void Remember(Entry entry, MediaPreviewResult? preview, int width)
    {
        entry.Version = preview?.Version;
        entry.Width = width;
        entry.Bytes = preview?.Data is { } bytes ? new(bytes) : null;
        entry.Metadata = preview is null ? null : preview with { Data = null };
    }

    private static FolderCoverResolution Invalidate(Entry entry)
    {
        entry.Invalidated = true;
        entry.Path = null;
        entry.Bytes = null;
        entry.Metadata = null;
        return new(null, null);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Reset();
        }
    }
}
