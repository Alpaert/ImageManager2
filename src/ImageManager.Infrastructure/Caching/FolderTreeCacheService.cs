using System.Text.Json;
using ImageManager.Common.Helpers;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Caching;

/// <summary>
/// Persists discovered direct-child folder summaries to a debounced local JSON cache
/// so folder tree expansion avoids re-probing grandchild directories across sessions.
/// </summary>
public sealed class FolderTreeCacheService : IFolderTreeCacheService, IDisposable
{
    private const string CacheFileName = "folder-tree-cache.json";
    private const int CurrentFormatVersion = 1;
    private static readonly TimeSpan DefaultSaveDebounce = TimeSpan.FromMilliseconds(350);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _cacheDirectory;
    private readonly string _cacheFilePath;
    private readonly TimeSpan _saveDebounce;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _timerGate = new();
    private readonly Timer _debounceTimer;
    private readonly Dictionary<string, CachedFolderChild[]> _entries = new(StringComparer.OrdinalIgnoreCase);

    private bool _loaded;
    private bool _stopScheduling;
    private long _dirtyVersion;
    private long _persistedVersion;
    private Task _backgroundFlushTask = Task.CompletedTask;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="FolderTreeCacheService"/> storing cache state under <paramref name="cacheDirectory"/>.
    /// </summary>
    public FolderTreeCacheService(string cacheDirectory, TimeSpan? saveDebounce = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);

        var debounce = saveDebounce ?? DefaultSaveDebounce;
        ArgumentOutOfRangeException.ThrowIfLessThan(debounce, TimeSpan.Zero);

        _cacheDirectory = cacheDirectory;
        _cacheFilePath = Path.Combine(cacheDirectory, CacheFileName);
        _saveDebounce = debounce;
        _debounceTimer = new Timer(OnDebounceTimerElapsed, this, Timeout.Infinite, Timeout.Infinite);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CachedFolderChild>?> TryGetChildrenAsync(
        string parentPath, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var normalizedPath = NormalizePath(parentPath);
        if (string.IsNullOrEmpty(normalizedPath))
            return null;

        await _stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await EnsureLoadedAsync(ct).ConfigureAwait(false);

            return _entries.TryGetValue(normalizedPath, out var children)
                ? CreateImmutableCopy(children)
                : null;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SaveChildrenAsync(
        string parentPath, IReadOnlyList<CachedFolderChild> children, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(children);
        ct.ThrowIfCancellationRequested();

        var normalizedPath = NormalizePath(parentPath);
        if (string.IsNullOrEmpty(normalizedPath))
            return;

        var copy = CopyChildren(children);

        await _stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            _entries[normalizedPath] = copy;
            MarkDirtyAndScheduleFlush();
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task InvalidateAsync(
        string path, bool includeDescendants = false, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var normalizedPath = NormalizePath(path);
        if (string.IsNullOrEmpty(normalizedPath))
            return;

        await _stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (RemoveEntries(normalizedPath, includeDescendants))
                MarkDirtyAndScheduleFlush();
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<CachedFolderChild>>> GetAllEntriesAsync(
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        await _stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await EnsureLoadedAsync(ct).ConfigureAwait(false);

            var snapshot = new Dictionary<string, IReadOnlyList<CachedFolderChild>>(_entries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, children) in _entries)
                snapshot[key] = CreateImmutableCopy(children);

            return snapshot;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task FlushAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        await FlushCoreAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops debounced scheduling, waits for active background writes, and persists any pending dirty changes.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_timerGate)
        {
            _stopScheduling = true;
            _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        var disposeTimeout = TimeSpan.FromMilliseconds(1500);
        using (var timerDisposed = new ManualResetEvent(false))
        {
            if (_debounceTimer.Dispose(timerDisposed) && !timerDisposed.WaitOne(disposeTimeout))
                AppLogger.Warn("Timed out waiting for folder tree cache debounce timer disposal.");
        }

        Task pendingBackground;
        lock (_timerGate)
        {
            pendingBackground = _backgroundFlushTask;
        }

        try
        {
            if (!pendingBackground.Wait(disposeTimeout))
                AppLogger.Warn("Timed out waiting for background folder tree cache flush during dispose.");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Background folder tree cache flush failed during dispose: {ex.Message}");
        }

        if (Volatile.Read(ref _dirtyVersion) > Volatile.Read(ref _persistedVersion))
        {
            try
            {
                using var flushCts = new CancellationTokenSource(disposeTimeout);
                FlushCoreAsync(flushCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                AppLogger.Warn("Final folder tree cache flush timed out during dispose.");
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Final folder tree cache flush failed during dispose: {ex.Message}");
            }
        }
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded)
            return;

        await LoadFromDiskAsync(ct).ConfigureAwait(false);
        _loaded = true;
    }

    private async Task LoadFromDiskAsync(CancellationToken ct)
    {
        _entries.Clear();

        if (!File.Exists(_cacheFilePath))
        {
            AppLogger.Warn($"Folder tree cache file does not exist, initializing empty cache: {_cacheFilePath}");
            return;
        }

        try
        {
            await using var stream = new FileStream(
                _cacheFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);

            if (stream.Length == 0)
            {
                AppLogger.Warn($"Folder tree cache file is empty, falling back to empty cache: {_cacheFilePath}");
                return;
            }

            var document = await JsonSerializer.DeserializeAsync<CacheFileDocument>(stream, JsonOptions, ct)
                .ConfigureAwait(false);

            if (document is null || document.Version != CurrentFormatVersion || document.Entries is null)
            {
                AppLogger.Warn($"Folder tree cache file has invalid schema or version, falling back to empty cache: {_cacheFilePath}");
                return;
            }

            foreach (var (rawKey, rawChildren) in document.Entries)
            {
                var normalizedKey = NormalizePath(rawKey);
                if (string.IsNullOrEmpty(normalizedKey) || rawChildren is null)
                    continue;

                _entries[normalizedKey] = MaterializeChildren(rawChildren);
            }
        }
        catch (OperationCanceledException)
        {
            _entries.Clear();
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _entries.Clear();
            AppLogger.Warn($"Failed to read folder tree cache '{_cacheFilePath}', falling back to empty cache: {ex.Message}");
        }
    }

    private async Task FlushCoreAsync(CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Dictionary<string, CachedFolderChild[]> snapshot;
            long snapshotVersion;

            await _stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var dirtyVersion = Volatile.Read(ref _dirtyVersion);
                var persistedVersion = Volatile.Read(ref _persistedVersion);
                if (dirtyVersion <= persistedVersion)
                    return;

                StopPendingDebounceTimer();
                snapshot = new Dictionary<string, CachedFolderChild[]>(_entries, StringComparer.OrdinalIgnoreCase);
                snapshotVersion = dirtyVersion;
            }
            finally
            {
                _stateGate.Release();
            }

            try
            {
                await WriteSnapshotToDiskAsync(snapshot, ct).ConfigureAwait(false);
                Volatile.Write(ref _persistedVersion, snapshotVersion);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Re-arm debounce so dirty changes are not stranded if an explicit FlushAsync is canceled.
                if (Volatile.Read(ref _dirtyVersion) > Volatile.Read(ref _persistedVersion))
                    ArmDebounceTimerIfActive();
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
            {
                AppLogger.Warn($"Failed to write folder tree cache '{_cacheFilePath}': {ex.Message}");
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task WriteSnapshotToDiskAsync(
        Dictionary<string, CachedFolderChild[]> snapshot, CancellationToken ct)
    {
        Directory.CreateDirectory(_cacheDirectory);

        var tempPath = Path.Combine(
            _cacheDirectory,
            $"{CacheFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            var document = new CacheFileDocument
            {
                Version = CurrentFormatVersion,
                Entries = snapshot.ToDictionary(
                    static kvp => kvp.Key,
                    static kvp => kvp.Value.Select(static child => new CachedFolderChildDto
                    {
                        Name = child.Name,
                        HasChildren = child.HasChildren
                    }).ToList(),
                    StringComparer.OrdinalIgnoreCase)
            };

            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, document, JsonOptions, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _cacheFilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private bool RemoveEntries(string normalizedPath, bool includeDescendants)
    {
        if (!includeDescendants)
            return _entries.Remove(normalizedPath);

        List<string>? keysToRemove = null;
        foreach (var key in _entries.Keys)
        {
            if (key.StartsWith(normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                keysToRemove ??= new List<string>();
                keysToRemove.Add(key);
            }
        }

        if (keysToRemove is null)
            return false;

        foreach (var key in keysToRemove)
            _entries.Remove(key);

        return true;
    }

    private void MarkDirtyAndScheduleFlush()
    {
        Interlocked.Increment(ref _dirtyVersion);
        ArmDebounceTimerIfActive();
    }

    private void ArmDebounceTimerIfActive()
    {
        lock (_timerGate)
        {
            if (_stopScheduling || Volatile.Read(ref _disposed) != 0)
                return;

            _debounceTimer.Change(_saveDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void StopPendingDebounceTimer()
    {
        lock (_timerGate)
        {
            if (_stopScheduling)
                return;

            _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private static void OnDebounceTimerElapsed(object? state)
    {
        var service = (FolderTreeCacheService)state!;
        service.StartBackgroundFlush();
    }

    private void StartBackgroundFlush()
    {
        lock (_timerGate)
        {
            if (_stopScheduling || Volatile.Read(ref _disposed) != 0)
                return;

            var flushTask = FlushBackgroundAsync();
            _backgroundFlushTask = _backgroundFlushTask.IsCompleted
                ? flushTask
                : Task.WhenAll(_backgroundFlushTask, flushTask);
        }
    }

    private async Task FlushBackgroundAsync()
    {
        try
        {
            await FlushCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Debounced folder tree cache flush failed: {ex.Message}");
        }
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        try
        {
            var candidate = path.Trim();
            if (candidate.Length == 2 && candidate[1] == Path.VolumeSeparatorChar)
                candidate += Path.DirectorySeparatorChar;
            return PathHelper.NormalizeFolderPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            var trimmed = path.Trim().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var stripped = trimmed.TrimEnd(Path.DirectorySeparatorChar);
            return stripped.Length == 0
                ? Path.DirectorySeparatorChar.ToString()
                : stripped + Path.DirectorySeparatorChar;
        }
    }

    private static CachedFolderChild[] CopyChildren(IReadOnlyList<CachedFolderChild> children)
    {
        if (children.Count == 0)
            return Array.Empty<CachedFolderChild>();

        var valid = new List<CachedFolderChild>(children.Count);
        for (var i = 0; i < children.Count; i++)
        {
            var item = children[i];
            if (item is not null && !string.IsNullOrEmpty(item.Name))
                valid.Add(item);
        }

        return valid.Count == 0 ? Array.Empty<CachedFolderChild>() : valid.ToArray();
    }

    private static CachedFolderChild[] MaterializeChildren(List<CachedFolderChildDto> rawChildren)
    {
        if (rawChildren.Count == 0)
            return Array.Empty<CachedFolderChild>();

        var valid = new List<CachedFolderChild>(rawChildren.Count);
        foreach (var dto in rawChildren)
        {
            if (dto is not null && !string.IsNullOrEmpty(dto.Name))
                valid.Add(new CachedFolderChild(dto.Name, dto.HasChildren));
        }

        return valid.Count == 0 ? Array.Empty<CachedFolderChild>() : valid.ToArray();
    }

    private static IReadOnlyList<CachedFolderChild> CreateImmutableCopy(CachedFolderChild[] children)
    {
        if (children.Length == 0)
            return Array.AsReadOnly(Array.Empty<CachedFolderChild>());

        var copy = new CachedFolderChild[children.Length];
        Array.Copy(children, copy, children.Length);
        return Array.AsReadOnly(copy);
    }

    private sealed class CacheFileDocument
    {
        public int Version { get; set; }
        public Dictionary<string, List<CachedFolderChildDto>>? Entries { get; set; }
    }

    private sealed class CachedFolderChildDto
    {
        public string? Name { get; set; }
        public bool HasChildren { get; set; }
    }
}
