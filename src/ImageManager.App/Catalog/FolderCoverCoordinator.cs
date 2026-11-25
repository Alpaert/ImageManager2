using System.Collections.ObjectModel;
using Avalonia.Threading;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using IDispatcher = ImageManager.Core.Services.IDispatcher;

namespace ImageManager.App.Catalog;

/// <summary>
/// 文件夹封面解析缓存、弱引用字节投影、卡片索引与后台变动监测协作者。
/// </summary>
internal sealed class FolderCoverCoordinator : IDisposable
{
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IDispatcher _dispatcher;
    private readonly Func<IVirtualFolderRepository?> _getVirtualFolderRepository;
    private readonly Func<BrowseLocation?> _getCurrentLocation;
    private readonly Func<ObservableCollection<FolderViewItem>> _getFolderItems;
    private readonly Func<ImageDisplayRange> _getEffectiveViewportRange;
    private readonly Func<int> _getDecodeWidth;
    private readonly Func<bool> _getIsDisposed;
    private readonly Func<long?> _getPreferredVirtualDetailFolderId;
    private readonly Func<string?> _getPreferredDetailFolderPath;
    private readonly Func<bool> _getDetailsPaneIsFolder;
    private readonly Func<string?> _getDetailsPaneCurrentPath;
    private readonly Action _queueDetailsSelectionRefresh;
    private readonly Func<BrowseLocation?, BrowseLocation?, bool> _sameLocation;

    private FolderCoverSession? _session;
    private readonly Dictionary<string, CoverProjection> _covers = new();
    private readonly Dictionary<string, BrowseLocation> _coverLocations = new();
    private readonly Dictionary<string, (object Owner, bool Validate, Task Work)> _jobs = new();
    private readonly Dictionary<string, List<FolderViewItem>> _cardsByCacheKey = new(StringComparer.Ordinal);
    private int _epoch;
    private DispatcherTimer? _monitor;
    private bool _monitorBusy;

    private sealed class CoverProjection(FolderCoverResolution result)
    {
        public readonly string? Path = result.Path;
        public readonly string? Version = result.Preview?.Version;
        private readonly WeakReference<byte[]>? _bytes = result.Preview?.Data is { } bytes ? new(bytes) : null;

        public FolderCoverResolution Read()
        {
            byte[]? bytes = null;
            _bytes?.TryGetTarget(out bytes);
            return new(Path, Path == null ? null : new(MediaPreviewState.Ready, bytes, Version: Version));
        }
    }

    public FolderCoverCoordinator(
        IThumbnailCacheService thumbCache,
        IDispatcher dispatcher,
        Func<IVirtualFolderRepository?> getVirtualFolderRepository,
        Func<BrowseLocation?> getCurrentLocation,
        Func<ObservableCollection<FolderViewItem>> getFolderItems,
        Func<ImageDisplayRange> getEffectiveViewportRange,
        Func<int> getDecodeWidth,
        Func<bool> getIsDisposed,
        Func<long?> getPreferredVirtualDetailFolderId,
        Func<string?> getPreferredDetailFolderPath,
        Func<bool> getDetailsPaneIsFolder,
        Func<string?> getDetailsPaneCurrentPath,
        Action queueDetailsSelectionRefresh,
        Func<BrowseLocation?, BrowseLocation?, bool> sameLocation)
    {
        _thumbCache = thumbCache;
        _dispatcher = dispatcher;
        _getVirtualFolderRepository = getVirtualFolderRepository;
        _getCurrentLocation = getCurrentLocation;
        _getFolderItems = getFolderItems;
        _getEffectiveViewportRange = getEffectiveViewportRange;
        _getDecodeWidth = getDecodeWidth;
        _getIsDisposed = getIsDisposed;
        _getPreferredVirtualDetailFolderId = getPreferredVirtualDetailFolderId;
        _getPreferredDetailFolderPath = getPreferredDetailFolderPath;
        _getDetailsPaneIsFolder = getDetailsPaneIsFolder;
        _getDetailsPaneCurrentPath = getDetailsPaneCurrentPath;
        _queueDetailsSelectionRefresh = queueDetailsSelectionRefresh;
        _sameLocation = sameLocation;
    }

    public static BrowseLocation GetCardLocation(FolderViewItem card) => card.VirtualFolderId is { } id
        ? BrowseLocation.ForVirtual(id) : BrowseLocation.ForPhysical(card.FolderPath);

    public bool HasCardForLocation(BrowseLocation location) =>
        _cardsByCacheKey.ContainsKey(location.CacheKey);

    public bool IsJobActive(string cacheKey) =>
        _jobs.ContainsKey(cacheKey);

    public bool TryGetCachedCover(string cacheKey, out FolderCoverResolution resolution)
    {
        if (_covers.TryGetValue(cacheKey, out var projection))
        {
            resolution = projection.Read();
            return true;
        }

        resolution = default!;
        return false;
    }

    public void RebuildCardIndex(IEnumerable<FolderViewItem> cards)
    {
        _cardsByCacheKey.Clear();
        foreach (var card in cards)
        {
            var key = GetCardLocation(card).CacheKey;
            if (!_cardsByCacheKey.TryGetValue(key, out var list))
                _cardsByCacheKey[key] = list = new List<FolderViewItem>(1);
            list.Add(card);
        }
    }

    public IReadOnlyList<FolderViewItem> GetCardsForLocation(BrowseLocation location) =>
        _cardsByCacheKey.TryGetValue(location.CacheKey, out var list) ? list : Array.Empty<FolderViewItem>();

    public void Reset(BrowseLocation? target = null)
    {
        if (target == null)
        {
            _epoch++;
            _monitor?.Stop();
            _session?.Dispose();
            _session = null;
            _covers.Clear();
            _coverLocations.Clear();
            _jobs.Clear();
            foreach (var card in _getFolderItems())
            {
                card.CoverMediaPath = null;
                card.ThumbnailData = null;
                card.IsLoadingThumbnail = false;
            }

            return;
        }

        _session?.Reset(target);
        _covers.Remove(target.CacheKey);
        _jobs.Remove(target.CacheKey);
        foreach (var card in GetCardsForLocation(target))
        {
            card.CoverMediaPath = null;
            card.ThumbnailData = null;
            card.IsLoadingThumbnail = false;
        }
    }

    public void Prune(IEnumerable<FolderViewItem> cards)
    {
        var keep = cards.Select(c => GetCardLocation(c).CacheKey).ToHashSet(StringComparer.Ordinal);
        if (_getCurrentLocation() is { } current)
            keep.Add(current.CacheKey);

        foreach (var key in _coverLocations.Keys.Where(key => !keep.Contains(key)).ToArray())
        {
            Reset(_coverLocations[key]);
            _coverLocations.Remove(key);
        }
    }

    public FolderCoverResolution? GetCover(BrowseLocation location)
    {
        _covers.TryGetValue(location.CacheKey, out var result);
        if (result == null)
            _ = EnsureCoverAsync(location);
        return result?.Read();
    }

    public Task EnsureCoverAsync(BrowseLocation location, bool validate = false, bool probeSource = false)
    {
        var currentLocation = _getCurrentLocation();
        if (_getIsDisposed() || currentLocation == null)
            return Task.CompletedTask;

        var key = location.CacheKey;
        _coverLocations[key] = location;
        if (!validate && !probeSource && _covers.ContainsKey(key))
            return Task.CompletedTask;
        if (_jobs.TryGetValue(key, out var job) && (!validate || job.Validate))
            return job.Work;

        var owner = new object();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs[key] = (owner, validate, completion.Task);
        var epoch = _epoch;
        var session = _session ??= new(_thumbCache);
        var width = _getDecodeWidth();
        foreach (var card in GetCardsForLocation(location))
            card.IsLoadingThumbnail = true;
        _ = RunAsync();
        return completion.Task;

        bool IsCurrent() => !_getIsDisposed() && epoch == _epoch && _sameLocation(_getCurrentLocation(), currentLocation) &&
            _jobs.TryGetValue(key, out var active) && ReferenceEquals(active.Owner, owner);

        async Task RunAsync()
        {
            var uiCompleted = false;
            try
            {
                var result = await session.GetAsync(location, ct => ReadCoverCandidatesAsync(location, ct),
                    width, CancellationToken.None, validate).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() =>
                {
                    uiCompleted = true;
                    if (!IsCurrent()) return;
                    _jobs.Remove(key);
                    _covers[key] = new(result);
                    PublishCoverToCards(location, result);
                    if (result.Path != null) StartMonitor();
                    if (IsLocationRelevantToDetailsPane(location))
                        _queueDetailsSelectionRefresh();
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Folder cover selection failed {key}: {ex.Message}");
                await _dispatcher.InvokeAsync(() =>
                {
                    uiCompleted = true;
                    if (!IsCurrent()) return;
                    _jobs.Remove(key);
                    var result = new FolderCoverResolution(null, null);
                    _covers[key] = new(result);
                    PublishCoverToCards(location, result);
                    if (IsLocationRelevantToDetailsPane(location))
                        _queueDetailsSelectionRefresh();
                });
            }
            finally
            {
                if (!uiCompleted)
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (!IsCurrent()) return;
                        _jobs.Remove(key);
                        foreach (var card in GetCardsForLocation(location))
                            card.IsLoadingThumbnail = false;
                    });
                }

                completion.TrySetResult();
            }
        }
    }

    public Task RefreshKnownCoversAsync()
    {
        var locations = GetMonitoredLocations();
        return Task.WhenAll(locations.Select(location => EnsureCoverAsync(location, validate: true)));
    }

    public void Dispose()
    {
        _epoch++;
        _monitor?.Stop();
        _session?.Dispose();
        _session = null;
    }

    private async Task<IReadOnlyList<string>> ReadCoverCandidatesAsync(BrowseLocation location, CancellationToken ct)
    {
        if (location.VirtualFolderId is { } id)
        {
            var members = await _getVirtualFolderRepository()!.GetMembersAsync(id, false, ct).ConfigureAwait(false);
            return members.Select(m => m.Media.FilePath).ToArray();
        }

        return await Task.Run<IReadOnlyList<string>>(() =>
        {
            var files = new List<string>();
            foreach (var path in Directory.EnumerateFiles(location.PhysicalPath!, "*", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                if (FileTypeConstants.IsMediaFile(path)) files.Add(path);
            }

            return files;
        }, ct).ConfigureAwait(false);
    }

    private bool IsLocationRelevantToDetailsPane(BrowseLocation location)
    {
        if (_sameLocation(location, _getCurrentLocation()))
            return true;
        if (location.VirtualFolderId is { } vid)
            return _getPreferredVirtualDetailFolderId() == vid;
        if (location.PhysicalPath is { } path)
        {
            var preferred = _getPreferredDetailFolderPath();
            var detailsPath = _getDetailsPaneCurrentPath();
            return (!string.IsNullOrWhiteSpace(preferred) &&
                    StringComparer.OrdinalIgnoreCase.Equals(preferred, path)) ||
                   (_getDetailsPaneIsFolder() && !string.IsNullOrWhiteSpace(detailsPath) &&
                    StringComparer.OrdinalIgnoreCase.Equals(detailsPath, path));
        }

        return false;
    }

    private void PublishCoverToCards(BrowseLocation location, FolderCoverResolution result)
    {
        foreach (var card in GetCardsForLocation(location))
        {
            card.CoverMediaPath = result.Path;
            card.ThumbnailData = result.Preview?.Data;
            card.IsLoadingThumbnail = false;
        }
    }

    private IReadOnlyList<BrowseLocation> GetMonitoredLocations()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<BrowseLocation>();
        void Add(BrowseLocation? loc)
        {
            if (loc != null && seen.Add(loc.CacheKey))
                result.Add(loc);
        }

        Add(_getCurrentLocation());
        if (_getPreferredVirtualDetailFolderId() is { } vid)
            Add(BrowseLocation.ForVirtual(vid));
        else if (_getPreferredDetailFolderPath() is { Length: > 0 } preferred)
            Add(BrowseLocation.ForPhysical(preferred));

        var items = _getFolderItems();
        var range = _getEffectiveViewportRange();
        for (var i = range.StartIndex; i < range.EndExclusive && i < items.Count; i++)
            Add(GetCardLocation(items[i]));

        return result;
    }

    private void StartMonitor()
    {
        _monitor ??= new DispatcherTimer(TimeSpan.FromSeconds(2),
            DispatcherPriority.Background, async (_, _) =>
            {
                if (_monitorBusy || _getIsDisposed()) return;
                _monitorBusy = true;
                try
                {
                    var epoch = _epoch;
                    var selected = GetMonitoredLocations()
                        .Where(location => _covers.TryGetValue(location.CacheKey, out var value) && value.Path != null)
                        .Select(location => (Location: location, Cover: _covers[location.CacheKey])).ToArray();
                    if (selected.Length == 0) return;

                    var changed = await Task.Run(() => selected.Where(item =>
                        !FolderCoverSession.IsSourceCurrent(_thumbCache, item.Cover.Path!, item.Cover.Version)).ToArray());
                    if (epoch == _epoch && !_getIsDisposed())
                        await Task.WhenAll(changed.Select(item => EnsureCoverAsync(item.Location, probeSource: true)));
                }
                catch (Exception ex) { AppLogger.Warn($"Folder cover source check failed: {ex.Message}"); }
                finally { _monitorBusy = false; }
            });
        _monitor.Start();
    }
}
