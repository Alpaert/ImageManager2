using ImageManager.Common.Helpers;
using ImageManager.App.Models;
using ImageManager.Core.Catalog;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    public DetailPaneViewModel DetailsPane { get; }

    private string? _preferredDetailFilePath;
    private string? _preferredDetailFolderPath;
    private long? _preferredVirtualDetailFolderId;
    private VirtualFolderDetails? _virtualCardDetails;
    private string? _regionDetailFilePath;
    private int _detailsSelectionRefreshQueued;
    private bool _detailsDisposed;
    private long _detailsSettingsVersion;
    private long _detailsSettingsSavedVersion;
    private Task _detailsSettingsSaveTask = Task.CompletedTask;

    /// <summary>Called after a gallery gesture commits selection, never at drag press.</summary>
    public void FocusDetailFile(string path)
    {
        if (IsRegionSearchActive)
        {
            if (DetailsPane.IsOpen && IsFileSelected(path))
                _regionDetailFilePath = path;
            QueueDetailsSelectionRefresh();
            return;
        }

        _preferredDetailFolderPath = null;
        _preferredVirtualDetailFolderId = null;
        if (IsFileSelected(path)) _preferredDetailFilePath = path;
        QueueDetailsSelectionRefresh();
    }

    public void FocusDetailFolder(string? path)
    {
        _preferredVirtualDetailFolderId = null;
        _preferredDetailFolderPath = path;
        QueueDetailsSelectionRefresh();
    }

    public void FocusVirtualFolder(long? id)
    {
        _preferredDetailFolderPath = null;
        _preferredVirtualDetailFolderId = id;
        _virtualCardDetails = null;
        if (id is { } folderId)
        {
            var source = CurrentLocation;
            var token = CurrentFolderWorkToken;
            _ = PopulateVirtualFolderDetailsAsync(folderId,
                () => !token.IsCancellationRequested && SameLocation(CurrentLocation, source) &&
                    _preferredVirtualDetailFolderId == folderId, token);
        }
        QueueDetailsSelectionRefresh();
    }

    private List<string>? _activeFileSetSource;
    private int _activeFileSetCount;
    private HashSet<string>? _activeFileSetCache;

    private HashSet<string> GetActiveFileSet(List<string> files)
    {
        if (ReferenceEquals(_activeFileSetSource, files) && _activeFileSetCount == files.Count && _activeFileSetCache is not null)
            return _activeFileSetCache;
        var set = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        _activeFileSetSource = files;
        _activeFileSetCount = files.Count;
        _activeFileSetCache = set;
        return set;
    }

    /// <summary>Only called after a complete result snapshot has been committed, never on a page change.</summary>
    internal void ReconcileSelectionWithPublishedResults()
    {
        var valid = GetActiveFileSet(ActiveFileList);
        var changed = _selectedFilePaths.RemoveWhere(path => !valid.Contains(path)) > 0;
        _pendingSelectionRestorePaths?.IntersectWith(valid);
        if (changed) ApplySelectionToRealizedItems();
        QueueDetailsSelectionRefresh();
    }

    public IReadOnlyList<string> GetValidSelectedFilePaths()
    {
        if (IsDisplayFilterBusy) return Array.Empty<string>();
        var valid = GetActiveFileSet(ActiveFileList);
        return _selectedFilePaths.Where(valid.Contains).ToArray();
    }

    public void RefreshFolderDetails(string path, bool reselectCover = true)
    {
        FolderSidebar.FolderDetailsService?.Invalidate(path);
        var target = BrowseLocation.ForPhysical(path);
        if (reselectCover) ResetFolderCovers(target);
        _ = EnsureFolderCoverAsync(target, validate: true);
        if (DetailsPane.IsFolder && StringComparer.OrdinalIgnoreCase.Equals(DetailsPane.CurrentPath, path))
            DetailsPane.Refresh(reloadThumbnail: true);
    }

    private void QueueDetailsSelectionRefresh()
    {
        if (_detailsDisposed || Interlocked.Exchange(ref _detailsSelectionRefreshQueued, 1) != 0)
            return;
        _dispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _detailsSelectionRefreshQueued, 0);
            if (!_detailsDisposed) UpdateDetailsSelection();
        });
    }

    private void UpdateDetailsSelection()
    {
        if (IsDisplayFilterBusy) return;
        var files = ActiveFileList;
        var activeSet = GetActiveFileSet(files);
        bool IsValid(string? path) => path is not null && IsFileSelected(path) && activeSet.Contains(path);

        string? path;
        if (IsRegionSearchActive)
        {
            if (!DetailsPane.IsOpen || !IsValid(_regionDetailFilePath))
                _regionDetailFilePath = null;
            path = _regionDetailFilePath;
        }
        else
        {
            path = IsValid(_preferredDetailFilePath) ? _preferredDetailFilePath :
                IsValid(DetailsPane.CurrentPath) ? DetailsPane.CurrentPath :
                files.FirstOrDefault(_selectedFilePaths.Contains);
            _preferredDetailFilePath = path;
        }

        OnPropertyChanged(nameof(SelectedFilePaths));
        if (path is null)
        {
            if (IsRegionSearchActive)
            {
                DetailsPane.Show(null, null, _pageManager.ThumbnailDecodeWidth, _selectedFilePaths.Count);
                return;
            }

            if (IsVirtualLocation && !IsShowingSearchResult)
            {
                var details = _preferredVirtualDetailFolderId.HasValue ? _virtualCardDetails : _virtualDetails;
                if (details is not null)
                {
                    var cover = GetFolderCover(BrowseLocation.ForVirtual(
                        _preferredVirtualDetailFolderId ?? CurrentLocation!.VirtualFolderId!.Value));
                    DetailsPane.ShowVirtualFolder(details.Name, details.FullPath, details.Direct,
                        details.Unique, details.Missing, cover?.Path, cover?.Preview?.Data, cover?.Preview?.Version);
                }
                else
                    DetailsPane.Show(null, null, _pageManager.ThumbnailDecodeWidth, _selectedFilePaths.Count);
                return;
            }

            FolderViewItem? card = null;
            if (!string.IsNullOrWhiteSpace(_preferredDetailFolderPath))
            {
                card = FolderSidebar.Covers.GetCardsForLocation(BrowseLocation.ForPhysical(_preferredDetailFolderPath))
                    .FirstOrDefault(item => item.IsSelected);
            }
            var folder = card?.FolderPath ?? (!IsShowingSearchResult && !string.IsNullOrWhiteSpace(CurrentFolder) ? CurrentFolder : null);
            if (folder != null)
            {
                var cover = GetFolderCover(BrowseLocation.ForPhysical(folder));
                DetailsPane.ShowFolder(folder, cover?.Preview?.Data, cover?.Path, cover?.Preview?.Version);
            }
            else DetailsPane.Show(null, null, _pageManager.ThumbnailDecodeWidth, _selectedFilePaths.Count);
            return;
        }

        // Only already materialized models; enumerating the item source creates every item.
        var pagedSource = Images.FirstOrDefault(item =>
            string.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase));
        var continuousSource = ContinuousImageItemSource?.GetAllCachedItems().FirstOrDefault(item =>
            string.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase));
        var source = IsPagedDisplay ? pagedSource ?? continuousSource : continuousSource ?? pagedSource;
        if (source is null && GetDisplayMediaMember(path) is not null)
        {
            source = new ImageViewItem { FilePath = path, FileName = Path.GetFileName(path) };
            PopulateMediaIdentity(source);
        }
        DetailsPane.Show(path, source, _pageManager.ThumbnailDecodeWidth, _selectedFilePaths.Count);
    }

    /// <summary>Invalidate only the active detail, leaving gallery selection and layout alone.</summary>
    public void RefreshDetailsForFiles(IEnumerable<string>? affectedPaths = null, bool reloadThumbnail = false)
    {
        var path = DetailsPane.CurrentPath;
        if (_detailsDisposed || path is null ||
            (affectedPaths is not null && !affectedPaths.Contains(path, StringComparer.OrdinalIgnoreCase)))
            return;
        _dispatcher.Post(() =>
        {
            if (_detailsDisposed || !string.Equals(path, DetailsPane.CurrentPath, StringComparison.OrdinalIgnoreCase))
                return;
            if (DetailsPane.IsFolder)
            {
                FolderSidebar.FolderDetailsService?.Invalidate(path);
                DetailsPane.Refresh();
                return;
            }
            if (!IsFileSelected(path) || !GetActiveFileSet(ActiveFileList).Contains(path))
                UpdateDetailsSelection();
            else
                DetailsPane.Refresh(reloadThumbnail);
        });
    }

    private void SyncDetailsPaneSettings()
    {
        DetailsPane.PreferredWidth = AppSettings.DetailsPaneWidth;
        AppSettings.DetailsPaneWidth = DetailsPane.PreferredWidth;
        if (!IsRegionSearchActive)
            DetailsPane.IsOpen = AppSettings.DetailsPaneOpen;
        QueueDetailsSelectionRefresh();
    }

    internal void SetRegionDetailsPaneOpen(bool open)
    {
        _regionDetailFilePath = null;
        DetailsPane.Show(null, null, _pageManager.ThumbnailDecodeWidth, _selectedFilePaths.Count);
        DetailsPane.IsOpen = open;
    }

    public void SetDetailsPaneOpen(bool open)
    {
        if (_detailsDisposed || (DetailsPane.IsOpen == open && AppSettings.DetailsPaneOpen == open)) return;
        if (open && !DetailsPane.IsOpen)
        {
            // Bind the current gallery source before starting a reopened request.
            // Otherwise the old hidden path can start a duplicate cold thumbnail load.
            DetailsPane.Show(null, null, _pageManager.ThumbnailDecodeWidth, _selectedFilePaths.Count);
            DetailsPane.IsOpen = true;
            UpdateDetailsSelection();
        }
        else
        {
            DetailsPane.IsOpen = open;
        }
        AppSettings.DetailsPaneOpen = open;
        QueueDetailsSettingsSave();
    }

    public void SetDetailsPaneWidth(double width)
    {
        if (_detailsDisposed) return;
        DetailsPane.PreferredWidth = width;
        if (AppSettings.DetailsPaneWidth == DetailsPane.PreferredWidth) return;
        AppSettings.DetailsPaneWidth = DetailsPane.PreferredWidth;
        QueueDetailsSettingsSave();
    }

    private void QueueDetailsSettingsSave()
    {
        _detailsSettingsVersion++;
        if (_detailsSettingsSaveTask.IsCompleted)
            _detailsSettingsSaveTask = SaveDetailsSettingsLoopAsync();
    }

    private async Task SaveDetailsSettingsLoopAsync()
    {
        try
        {
            while (_detailsSettingsSavedVersion != _detailsSettingsVersion)
            {
                var version = _detailsSettingsVersion;
                await Task.Delay(250);
                if (version != _detailsSettingsVersion) continue;
                await SaveSettingsAsync();
                _detailsSettingsSavedVersion = version;
            }
        }
        catch (Exception ex)
        {
            // No unobserved task failure; a close flush retries a failed save.
            AppLogger.Error($"保存预览栏设置失败: {ex.Message}");
            await _dispatcher.InvokeAsync(() => StatusText = "预览栏设置保存失败，关闭前将重试");
        }
    }

    public async Task FlushDetailsPaneSettingsAsync()
    {
        await _detailsSettingsSaveTask;
        if (_detailsSettingsSavedVersion == _detailsSettingsVersion) return;
        await SaveSettingsAsync();
        _detailsSettingsSavedVersion = _detailsSettingsVersion;
    }

    private void ShutdownDetailsPane()
    {
        if (_detailsDisposed) return;
        _detailsDisposed = true;
        DetailsPane.Dispose();
    }
}
