using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    private FolderCoverSession? _folderCoverSession;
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
    private readonly Dictionary<string, CoverProjection> _folderCovers = new();
    private readonly Dictionary<string, BrowseLocation> _folderCoverLocations = new();
    private readonly Dictionary<string, (object Owner, bool Validate, Task Work)> _folderCoverJobs = new();
    private readonly Dictionary<string, List<FolderViewItem>> _folderCardsByCacheKey = new(StringComparer.Ordinal);
    private int _folderCoverEpoch;
    private Avalonia.Threading.DispatcherTimer? _folderCoverMonitor;
    private bool _folderCoverMonitorBusy;

    private void RebuildFolderCardIndex(IEnumerable<FolderViewItem> cards)
    {
        _folderCardsByCacheKey.Clear();
        foreach (var card in cards)
        {
            var key = GetCardLocation(card).CacheKey;
            if (!_folderCardsByCacheKey.TryGetValue(key, out var list))
                _folderCardsByCacheKey[key] = list = new List<FolderViewItem>(1);
            list.Add(card);
        }
    }

    private IReadOnlyList<FolderViewItem> GetCardsForLocation(BrowseLocation location) =>
        _folderCardsByCacheKey.TryGetValue(location.CacheKey, out var list) ? list : Array.Empty<FolderViewItem>();

    private void ResetFolderCovers(BrowseLocation? target = null)
    {
        if (target == null)
        {
            _folderCoverEpoch++;
            _folderCoverMonitor?.Stop();
            _folderCoverSession?.Dispose();
            _folderCoverSession = null;
            _folderCovers.Clear();
            _folderCoverLocations.Clear();
            _folderCoverJobs.Clear();
            foreach (var card in FolderItems)
            {
                card.CoverMediaPath = null;
                card.ThumbnailData = null;
                card.IsLoadingThumbnail = false;
            }
            return;
        }

        _folderCoverSession?.Reset(target);
        _folderCovers.Remove(target.CacheKey);
        _folderCoverJobs.Remove(target.CacheKey);
        foreach (var card in GetCardsForLocation(target))
        {
            card.CoverMediaPath = null;
            card.ThumbnailData = null;
            card.IsLoadingThumbnail = false;
        }
    }

    private static BrowseLocation GetCardLocation(FolderViewItem card) => card.VirtualFolderId is { } id
        ? BrowseLocation.ForVirtual(id) : BrowseLocation.ForPhysical(card.FolderPath);

    private void PruneFolderCovers(IEnumerable<FolderViewItem> cards)
    {
        var keep = cards.Select(c => GetCardLocation(c).CacheKey).ToHashSet(StringComparer.Ordinal);
        if (CurrentLocation is { } current) keep.Add(current.CacheKey);
        foreach (var key in _folderCoverLocations.Keys.Where(key => !keep.Contains(key)).ToArray())
        {
            ResetFolderCovers(_folderCoverLocations[key]);
            _folderCoverLocations.Remove(key);
        }
    }

    private async Task<IReadOnlyList<string>> ReadCoverCandidatesAsync(BrowseLocation location, CancellationToken ct)
    {
        if (location.VirtualFolderId is { } id)
        {
            var members = await VirtualFolderRepository!.GetMembersAsync(id, false, ct).ConfigureAwait(false);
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

    private FolderCoverResolution? GetFolderCover(BrowseLocation location)
    {
        _folderCovers.TryGetValue(location.CacheKey, out var result);
        if (result == null) _ = EnsureFolderCoverAsync(location);
        return result?.Read();
    }

    private bool IsLocationRelevantToDetailsPane(BrowseLocation location)
    {
        if (SameLocation(location, CurrentLocation)) return true;
        if (location.VirtualFolderId is { } vid)
            return _preferredVirtualDetailFolderId == vid;
        if (location.PhysicalPath is { } path)
        {
            return (!string.IsNullOrWhiteSpace(_preferredDetailFolderPath) &&
                    StringComparer.OrdinalIgnoreCase.Equals(_preferredDetailFolderPath, path)) ||
                   (DetailsPane.IsFolder && !string.IsNullOrWhiteSpace(DetailsPane.CurrentPath) &&
                    StringComparer.OrdinalIgnoreCase.Equals(DetailsPane.CurrentPath, path));
        }
        return false;
    }

    private Task EnsureFolderCoverAsync(BrowseLocation location, bool validate = false, bool probeSource = false)
    {
        if (_detailsDisposed || CurrentLocation == null) return Task.CompletedTask;
        var key = location.CacheKey;
        _folderCoverLocations[key] = location;
        if (!validate && !probeSource && _folderCovers.ContainsKey(key)) return Task.CompletedTask;
        if (_folderCoverJobs.TryGetValue(key, out var job) && (!validate || job.Validate)) return job.Work;
        var owner = new object();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _folderCoverJobs[key] = (owner, validate, completion.Task);
        var epoch = _folderCoverEpoch;
        var source = CurrentLocation;
        var session = _folderCoverSession ??= new(_thumbCache);
        var width = GetFolderThumbnailDecodeWidth();
        foreach (var card in GetCardsForLocation(location))
            card.IsLoadingThumbnail = true;
        _ = RunAsync();
        return completion.Task;

        bool IsCurrent() => !_detailsDisposed && epoch == _folderCoverEpoch && SameLocation(CurrentLocation, source) &&
            _folderCoverJobs.TryGetValue(key, out var active) && ReferenceEquals(active.Owner, owner);

        async Task RunAsync()
        {
            var uiCompleted = false;
            try
            {
                var result = await session.GetAsync(location, ct => ReadCoverCandidatesAsync(location, ct),
                    width, CancellationToken.None, validate);
                await _dispatcher.InvokeAsync(() =>
                {
                    uiCompleted = true;
                    if (!IsCurrent()) return;
                    _folderCoverJobs.Remove(key);
                    _folderCovers[key] = new(result);
                    PublishCoverToCards(location, result);
                    if (result.Path != null) StartFolderCoverMonitor();
                    if (IsLocationRelevantToDetailsPane(location))
                        QueueDetailsSelectionRefresh();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Warn($"Folder cover selection failed {key}: {ex.Message}");
                await _dispatcher.InvokeAsync(() =>
                {
                    uiCompleted = true;
                    if (!IsCurrent()) return;
                    _folderCoverJobs.Remove(key);
                    // Remember the failed attempt for this round; user refresh retries it.
                    var result = new FolderCoverResolution(null, null);
                    _folderCovers[key] = new(result);
                    PublishCoverToCards(location, result);
                    if (IsLocationRelevantToDetailsPane(location))
                        QueueDetailsSelectionRefresh();
                });
            }
            finally
            {
                if (!uiCompleted)
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (!IsCurrent()) return;
                        _folderCoverJobs.Remove(key);
                        foreach (var card in GetCardsForLocation(location))
                            card.IsLoadingThumbnail = false;
                    });
                }
                completion.TrySetResult();
            }
        }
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

    private IReadOnlyList<BrowseLocation> GetMonitoredCoverLocations()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<BrowseLocation>();
        void Add(BrowseLocation? loc)
        {
            if (loc != null && seen.Add(loc.CacheKey))
                result.Add(loc);
        }

        Add(CurrentLocation);
        if (_preferredVirtualDetailFolderId is { } vid)
            Add(BrowseLocation.ForVirtual(vid));
        else if (!string.IsNullOrWhiteSpace(_preferredDetailFolderPath))
            Add(BrowseLocation.ForPhysical(_preferredDetailFolderPath));

        var range = GetEffectiveFolderViewportRange();
        for (var i = range.StartIndex; i < range.EndExclusive && i < FolderItems.Count; i++)
            Add(GetCardLocation(FolderItems[i]));

        return result;
    }

    private Task RefreshKnownFolderCoversAsync()
    {
        var locations = GetMonitoredCoverLocations();
        return Task.WhenAll(locations.Select(location => EnsureFolderCoverAsync(location, validate: true)));
    }

    // Watch only active/visible selected sources. This avoids O(N) background disk probing
    // across thousands of off-screen child folders every timer tick.
    private void StartFolderCoverMonitor()
    {
        _folderCoverMonitor ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(2),
            Avalonia.Threading.DispatcherPriority.Background, async (_, _) =>
            {
                if (_folderCoverMonitorBusy || _detailsDisposed) return;
                _folderCoverMonitorBusy = true;
                try
                {
                    var epoch = _folderCoverEpoch;
                    var selected = GetMonitoredCoverLocations()
                        .Where(location => _folderCovers.TryGetValue(location.CacheKey, out var value) && value.Path != null)
                        .Select(location => (Location: location, Cover: _folderCovers[location.CacheKey])).ToArray();
                    if (selected.Length == 0) return;
                    var changed = await Task.Run(() => selected.Where(item =>
                        !FolderCoverSession.IsSourceCurrent(_thumbCache, item.Cover.Path!, item.Cover.Version)).ToArray());
                    if (epoch == _folderCoverEpoch && !_detailsDisposed)
                        await Task.WhenAll(changed.Select(item => EnsureFolderCoverAsync(item.Location, probeSource: true)));
                }
                catch (Exception ex) { AppLogger.Warn($"Folder cover source check failed: {ex.Message}"); }
                finally { _folderCoverMonitorBusy = false; }
            });
        _folderCoverMonitor.Start();
    }

    public async Task RefreshLocationWithCoversAsync()
    {
        var location = CurrentLocation;
        ResetFolderCovers();
        QueueDetailsSelectionRefresh();
        if (IsVirtualLocation) await RefreshVirtualLocationAsync();
        else if (ShowAllSubfolders) await RebuildFileListAsync();
        else await SyncCurrentFolderAsync();
        if (!SameLocation(location, CurrentLocation)) return;
        await RefreshFolderItemsAsync();
        await RefreshKnownFolderCoversAsync();
    }
}
