using ImageManager.Core.Models;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    public async Task<IReadOnlyList<MediaReference>> ResolveMediaReferencesAsync(
        IEnumerable<string> paths, CancellationToken ct = default)
    {
        var selected = paths.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        ct.ThrowIfCancellationRequested();
        var result = selected.Select(path => new MediaReference(GetMediaId(path), path)).ToArray();
        var unresolved = result.Where(item => item.ImageMetaId is null).Select(item => item.FilePath).ToList();
        if (unresolved.Count > 0)
        {
            var ids = await Task.Run(() => _metaRepo.GetIdsByPathsAsync(unresolved), ct);
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < result.Length; i++)
                if (result[i].ImageMetaId is null && ids.TryGetValue(result[i].FilePath, out var id))
                    result[i] = result[i] with { ImageMetaId = id };
        }
        return result;
    }

    public async Task RelinkVirtualMediaAsync(long mediaId, string expectedOldPath, string newPath,
        CancellationToken ct = default)
    {
        var service = MediaRelinkService ?? throw new InvalidOperationException("媒体重新定位服务不可用。");
        var result = await service.RelinkAsync(new(mediaId, expectedOldPath, newPath), ct);
        // The commit may have completed even when the picker has since been closed.
        _folderDetailsService?.Invalidate(result.OldPath);
        _folderDetailsService?.Invalidate(result.NewPath);
        InvalidatePageCache();
        InvalidateFileSortSnapshot();
        if (IsVirtualLocation) await RefreshVirtualLocationAsync(preserveState: true);
        await RefreshVirtualFolderTreeAsync();
        StatusText = $"已重新定位：{Path.GetFileName(result.NewPath)}";
    }
}
