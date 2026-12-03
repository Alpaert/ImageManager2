using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImageManager.Common.Constants;
using ImageManager.Core.Models;
using ImageManager.Infrastructure.Audio;

namespace ImageManager.Infrastructure.Caching;

/// <summary>
/// Per-cache-instance short-TTL version cache restricted strictly to directories currently
/// monitored by a live FileSystemWatcher. Non-watched directories (and tests) always run
/// fresh source stat checks; any watcher change/rename/delete/error immediately invalidates.
/// </summary>
internal sealed class WatchedVersionScope(long ttlMs = WatchedVersionScope.DefaultTtlMs)
{
    public const long DefaultTtlMs = 5000;
    private const int MaxEntries = 8192;

    private readonly object _gate = new();
    private readonly Dictionary<string, (string Version, long CachedAtTickMs, string Directory)> _entries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly long _ttlMs = Math.Max(0, ttlMs);
    private string? _rootDirectory;
    private string? _rootWithSeparator;
    private bool _includeSubdirectories;

    public void Configure(string? rootDirectory, bool includeSubdirectories)
    {
        string? normalized = null;
        if (!string.IsNullOrWhiteSpace(rootDirectory))
        {
            try
            {
                normalized = Path.GetFullPath(rootDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                normalized = null;
            }
        }

        lock (_gate)
        {
            if (string.Equals(_rootDirectory, normalized, StringComparison.OrdinalIgnoreCase) &&
                _includeSubdirectories == includeSubdirectories)
            {
                return;
            }

            _rootDirectory = normalized;
            _rootWithSeparator = normalized is null ? null : normalized + Path.DirectorySeparatorChar;
            _includeSubdirectories = includeSubdirectories;
            _entries.Clear();
        }
    }

    public bool TryGet(string normalizedFullPath, out string? version)
    {
        lock (_gate)
        {
            if (_ttlMs <= 0 || !IsCoveredLocked(normalizedFullPath) ||
                !_entries.TryGetValue(normalizedFullPath, out var entry))
            {
                version = null;
                return false;
            }

            if (Environment.TickCount64 - entry.CachedAtTickMs > _ttlMs)
            {
                _entries.Remove(normalizedFullPath);
                version = null;
                return false;
            }

            version = entry.Version;
            return true;
        }
    }

    public void Remember(string normalizedFullPath, string version)
    {
        lock (_gate)
        {
            if (_ttlMs <= 0 || !IsCoveredLocked(normalizedFullPath))
                return;

            if (_entries.Count >= MaxEntries)
                _entries.Clear();

            var dir = Path.GetDirectoryName(normalizedFullPath) ?? string.Empty;
            _entries[normalizedFullPath] = (version, Environment.TickCount64, dir);
        }
    }

    public void Invalidate(string? changedPath = null)
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
                return;

            if (string.IsNullOrWhiteSpace(changedPath))
            {
                _entries.Clear();
                return;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(changedPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                _entries.Clear();
                return;
            }

            _entries.Remove(normalized);

            // Sidecar cover image changes affect audio files in the same folder (or parent folder for Scans/).
            if (FileTypeConstants.IsImageFile(normalized))
            {
                var dir = Path.GetDirectoryName(normalized) ?? string.Empty;
                var parentDir = string.Equals(Path.GetFileName(dir), "Scans", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(dir) ?? string.Empty
                    : string.Empty;
                RemoveMatchingDirectoriesLocked(dir, parentDir);
                return;
            }

            // Directory renames/deletes invalidate all cached paths underneath.
            if (!FileTypeConstants.IsMediaFile(normalized))
            {
                var prefix = normalized + Path.DirectorySeparatorChar;
                var toRemove = new List<string>();
                foreach (var key in _entries.Keys)
                {
                    if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        toRemove.Add(key);
                }
                foreach (var key in toRemove)
                    _entries.Remove(key);
            }
        }
    }

    private void RemoveMatchingDirectoriesLocked(string dir, string parentDir)
    {
        var toRemove = new List<string>();
        foreach (var pair in _entries)
        {
            if ((!string.IsNullOrEmpty(dir) && string.Equals(pair.Value.Directory, dir, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(parentDir) && string.Equals(pair.Value.Directory, parentDir, StringComparison.OrdinalIgnoreCase)))
            {
                toRemove.Add(pair.Key);
            }
        }

        foreach (var key in toRemove)
            _entries.Remove(key);
    }

    private bool IsCoveredLocked(string normalizedFullPath)
    {
        if (_rootDirectory is null || _rootWithSeparator is null)
            return false;

        if (_includeSubdirectories)
            return normalizedFullPath.StartsWith(_rootWithSeparator, StringComparison.OrdinalIgnoreCase);

        var dir = Path.GetDirectoryName(normalizedFullPath);
        return !string.IsNullOrEmpty(dir) &&
               string.Equals(dir, _rootDirectory, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>A complete encoded image and metadata are atomically committed as one envelope.</summary>
internal sealed class VersionedMediaStore(string root, string? fallbackRoot = null, WatchedVersionScope? watchedScope = null)
{
    internal string? FallbackRoot { get; set; } = fallbackRoot;
    internal sealed record Entry(string Version, byte[]? Data, int Width, int Height,
        bool NoArtwork = false, ArtworkOrigin Origin = ArtworkOrigin.None, string? ContentHash = null);
    private sealed class KnownState(string key)
    {
        public readonly string Key = key;
        public string? Version;
        public bool Invalidating;
        public int InvalidationCount;
        public long LastCleanupTicks;
        public LinkedListNode<KnownState>? Node;
    }
    private static readonly object KnownGate = new();
    private static readonly Dictionary<string, KnownState> Known = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<KnownState> KnownLru = new();
    private static string VolatileEpoch = "0";
    private static int BlockedInvalidations;
    private const int KnownCapacity = 8192;
    private string DirectoryFor(string path) => Path.Combine(root, "media_v2", Hash(Path.GetFullPath(path).ToUpperInvariant()));
    private string TokenPath(string path) => Path.Combine(DirectoryFor(path), "epoch");
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // Caller holds KnownGate. Invalidating entries remain pinned; excessive concurrent invalidations fail closed.
    private static KnownState? GetState(string key)
    {
        if (Known.TryGetValue(key, out var state))
        {
            KnownLru.Remove(state.Node!);
            state.Node = KnownLru.AddFirst(state);
            return state;
        }
        if (Known.Count >= KnownCapacity)
        {
            var victim = KnownLru.Last;
            while (victim != null && victim.Value.Invalidating) victim = victim.Previous;
            if (victim == null) return null;
            Known.Remove(victim.Value.Key);
            KnownLru.Remove(victim);
        }
        state = new(key);
        state.Node = KnownLru.AddFirst(state);
        Known[key] = state;
        return state;
    }

    public string? Version(string path, bool allowWatchedCache = false)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var tokenPath = TokenPath(fullPath);
            KnownState? state;
            string volatileEpoch;
            if (allowWatchedCache && watchedScope is not null && watchedScope.TryGet(fullPath, out var cachedVersion) && cachedVersion is not null)
            {
                lock (KnownGate)
                {
                    if (BlockedInvalidations > 0) return null;
                    state = GetState(tokenPath);
                    if (state == null || state.Invalidating) return null;
                    state.Version = cachedVersion;
                }
                return cachedVersion;
            }
            lock (KnownGate)
            {
                if (BlockedInvalidations > 0) return null;
                state = GetState(tokenPath);
                if (state == null || state.Invalidating) return null;
                volatileEpoch = VolatileEpoch;
            }
            var file = new FileInfo(fullPath);
            if (!file.Exists) return null;
            var token = File.Exists(tokenPath) ? File.ReadAllText(tokenPath) : "0";
            var identity = $"{fullPath.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{token}|{volatileEpoch}";
            if (FileTypeConstants.IsMusicFile(fullPath))
            {
                var artwork = MusicArtworkResolver.FindSidecarArtwork(fullPath);
                if (artwork != null)
                {
                    var info = new FileInfo(artwork);
                    identity += $"|{info.FullName.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
                }
            }
            var version = Hash(identity);
            lock (KnownGate)
            {
                if (BlockedInvalidations > 0 || VolatileEpoch != volatileEpoch || state.Invalidating ||
                    !Known.TryGetValue(tokenPath, out var current) || !ReferenceEquals(current, state)) return null;
                state.Version = version;
            }
            watchedScope?.Remember(fullPath, version);
            return version;
        }
        catch { return null; }
    }

    public bool Invalidate(string path)
    {
        watchedScope?.Invalidate(path);
        var tokenPath = TokenPath(path);
        KnownState? state;
        lock (KnownGate)
        {
            var outstanding = 0;
            // Replace object identity: a pre-invalidation stat cannot reauthorize the new entry.
            if (Known.TryGetValue(tokenPath, out var previous))
            {
                outstanding = previous.InvalidationCount;
                Known.Remove(tokenPath);
                KnownLru.Remove(previous.Node!);
            }
            state = GetState(tokenPath);
            if (state != null) { state.Invalidating = true; state.InvalidationCount = outstanding + 1; }
            else BlockedInvalidations++;
        }
        var persisted = false;
        try
        {
            using var held = Lock(path);
            AtomicWrite(tokenPath, Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N")));
            persisted = true;
            return true;
        }
        catch { return false; }
        finally
        {
            lock (KnownGate)
            {
                if (!persisted)
                {
                    // No unbounded per-path tombstones when disk is unwritable. Conservatively revoke all
                    // current-process versions; caller reports that persistence did not survive restart.
                    VolatileEpoch = Guid.NewGuid().ToString("N");
                    foreach (var known in Known.Values) known.Version = null;
                    watchedScope?.Invalidate();
                }
                if (state != null && Known.TryGetValue(tokenPath, out var current))
                {
                    current.InvalidationCount--;
                    current.Invalidating = current.InvalidationCount > 0;
                    current.Version = null;
                }
                else BlockedInvalidations--;
            }
        }
    }

    public bool IsKnownCurrent(string path, string? version)
    {
        if (version == null) return false;
        var key = TokenPath(path);
        lock (KnownGate)
            return BlockedInvalidations == 0 && Known.TryGetValue(key, out var known) &&
                !known.Invalidating && known.Version == version;
    }

    public Entry? Load(string path, string kind, string version, bool verifySourceAfterRead = true)
    {
        var local = LoadAt(path, kind, version, DirectoryFor(path), verifySourceAfterRead);
        if (local != null || string.IsNullOrWhiteSpace(FallbackRoot)) return local;
        // Read-only fallback is reusable only if its committed version matches this root's current identity.
        var directory = Path.Combine(FallbackRoot, "media_v2", Hash(Path.GetFullPath(path).ToUpperInvariant()));
        return LoadAt(path, kind, version, directory, verifySourceAfterRead);
    }

    public Entry? LoadAnyWidth(string path, int preferredWidth, string version, Func<Entry, bool> validate)
    {
        return LoadBestWidth(path, preferredWidth, minAcceptableWidth: 1, version, validate)?.Entry;
    }

    public (Entry Entry, int Width)? LoadBestWidth(
        string path,
        int preferredWidth,
        int minAcceptableWidth,
        string version,
        Func<Entry, bool> validate)
    {
        var preferred = Load(path, "w" + preferredWidth, version, verifySourceAfterRead: false);
        if (preferred != null && validate(preferred))
            return (preferred, preferredWidth);

        var directories = new List<string> { DirectoryFor(path) };
        if (!string.IsNullOrWhiteSpace(FallbackRoot))
            directories.Add(Path.Combine(FallbackRoot, "media_v2", Hash(Path.GetFullPath(path).ToUpperInvariant())));

        var candidates = new List<(int Width, string Kind, string Directory)>();
        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.Exists(directory)) continue;
                foreach (var file in Directory.EnumerateFiles(directory, "w*.json"))
                {
                    var kind = Path.GetFileNameWithoutExtension(file);
                    if (!int.TryParse(kind.AsSpan(1), out var width) || width < minAcceptableWidth || width == preferredWidth)
                        continue;
                    candidates.Add((width, kind, directory));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // 优先选用 >= preferredWidth 中最接近目标的宽度（体积小、画质够），其次退而选用 < preferredWidth 中最清晰的宽度
        candidates.Sort((a, b) =>
        {
            var aEnough = a.Width >= preferredWidth;
            var bEnough = b.Width >= preferredWidth;
            if (aEnough != bEnough) return aEnough ? -1 : 1;
            return aEnough ? a.Width.CompareTo(b.Width) : b.Width.CompareTo(a.Width);
        });

        foreach (var (width, kind, directory) in candidates)
        {
            var entry = LoadAt(path, kind, version, directory, verifySourceAfterRead: false);
            if (entry != null && validate(entry))
                return (entry, width);
        }

        return null;
    }

    private Entry? LoadAt(string path, string kind, string version, string directory, bool verifySourceAfterRead)
    {
        try
        {
            var cache = Path.Combine(directory, kind + ".json");
            using var input = new FileStream(cache, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length > 48L * 1024 * 1024) return null;
            var entry = JsonSerializer.Deserialize<Entry>(input);
            if (entry?.Version != version) return null;
            if (verifySourceAfterRead ? Version(path) != version : !IsKnownCurrent(path, version)) return null;
            if (!entry.NoArtwork && (entry.Data is not { Length: > 0 } || entry.Width <= 0 || entry.Height <= 0)) return null;
            if (!entry.NoArtwork && (entry.ContentHash == null || entry.ContentHash != Convert.ToHexString(SHA256.HashData(entry.Data!)))) return null;
            return entry;
        }
        catch { return null; }
    }

    public PreviewPersistence Save(string path, string kind, Entry entry)
    {
        try
        {
            using var held = Lock(path);
            if (Version(path) != entry.Version) return PreviewPersistence.NotApplicable;
            // Envelope replacement is the commit point: readers cannot mix JPG and metadata generations.
            var committed = entry with { ContentHash = entry.Data == null ? null : Convert.ToHexString(SHA256.HashData(entry.Data)) };
            AtomicWrite(Path.Combine(DirectoryFor(path), kind + ".json"), JsonSerializer.SerializeToUtf8Bytes(committed));
            return Version(path) == entry.Version ? PreviewPersistence.Saved : PreviewPersistence.NotApplicable;
        }
        catch { return PreviewPersistence.MemoryOnly; }
    }

    public bool ExportFrame(string source, Entry entry, string destination)
    {
        using var held = Lock(source);
        if (Version(source) != entry.Version || entry.Data == null) return false;
        AtomicWrite(destination, entry.Data);
        if (Version(source) != entry.Version) return false;
        foreach (var old in Directory.EnumerateFiles(DirectoryFor(source), "frame-*.jpg"))
            if (!string.Equals(old, destination, StringComparison.OrdinalIgnoreCase))
                try { File.Delete(old); } catch { /* An active legacy reader pins its version. */ }
        return true;
    }

    private FileStream Lock(string path)
    {
        var directory = DirectoryFor(path);
        Directory.CreateDirectory(directory);
        var until = Environment.TickCount64 + 1500;
        while (true)
        {
            try
            {
                var held = new FileStream(Path.Combine(directory, "commit.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                CleanupAbandonedTemps(path, directory);
                return held;
            }
            catch (IOException) when (Environment.TickCount64 < until) { Thread.Sleep(15); }
        }
    }

    // Every writer creates its temporary file only while holding this same commit lock.
    // A bounded, per-path sweep never touches read-only fallback roots or another namespace.
    private void CleanupAbandonedTemps(string path, string directory)
    {
        lock (KnownGate)
        {
            if (!Known.TryGetValue(TokenPath(path), out var state)) return;
            var now = DateTime.UtcNow.Ticks;
            if (now - state.LastCleanupTicks < TimeSpan.TicksPerHour) return;
            state.LastCleanupTicks = now;
        }
        try
        {
            var deleted = 0;
            foreach (var candidate in Directory.EnumerateFiles(directory, "*.tmp").Take(64))
            {
                if (deleted >= 16) break;
                var name = Path.GetFileName(candidate);
                if (!System.Text.RegularExpressions.Regex.IsMatch(name,
                    @"^(?:epoch|cover\.json|original\.json|w\d+\.json|frame-[A-Fa-f0-9]+\.jpg)\.[A-Fa-f0-9]{32}\.tmp$")) continue;
                try
                {
                    if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) continue;
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(candidate) < TimeSpan.FromHours(24)) continue;
                    using var owned = new FileStream(candidate, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
                        4096, FileOptions.DeleteOnClose);
                    deleted++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { try { File.Delete(temp); } catch { } }
    }
}
