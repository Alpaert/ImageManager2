using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// 个人评分弹窗协调、并发防重与分批评分回填协作者。
/// </summary>
internal sealed class PersonalRatingCoordinator
{
    private readonly IImageMetaRepository _metaRepo;
    private readonly IDispatcher _dispatcher;
    private readonly Func<IReadOnlySet<string>, IEnumerable<ImageViewItem>> _getMaterializedThumbnailItems;
    private readonly Action _invalidateFileSortSnapshot;
    private readonly Action<string> _setStatusText;

    private readonly HashSet<RatingEditorViewModel> _editors = new();
    private readonly HashSet<string> _savingPaths = new(StringComparer.OrdinalIgnoreCase);
    private long _savedVersion;

    public PersonalRatingCoordinator(
        IImageMetaRepository metaRepo,
        IDispatcher dispatcher,
        Func<IReadOnlySet<string>, IEnumerable<ImageViewItem>> getMaterializedThumbnailItems,
        Action invalidateFileSortSnapshot,
        Action<string> setStatusText)
    {
        _metaRepo = metaRepo;
        _dispatcher = dispatcher;
        _getMaterializedThumbnailItems = getMaterializedThumbnailItems;
        _invalidateFileSortSnapshot = invalidateFileSortSnapshot;
        _setStatusText = setStatusText;
    }

    public RatingEditorViewModel CreateSingleEditor(string path) =>
        CreateEditor([path], isBatch: false);

    public RatingEditorViewModel CreateBatchEditor(IEnumerable<string> paths) =>
        CreateEditor(paths, isBatch: true);

    private RatingEditorViewModel CreateEditor(IEnumerable<string> paths, bool isBatch)
    {
        var targets = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var editor = new RatingEditorViewModel(targets, isBatch, _dispatcher,
            rating => SaveAsync(targets, isBatch, rating),
            item => _editors.Remove(item));
        _editors.Add(editor);
        _ = editor.LoadAsync(_metaRepo.GetPersonalRatingsByPathsAsync);
        return editor;
    }

    private async Task SaveAsync(IReadOnlySet<string> targets, bool isBatch, int? rating)
    {
        if (_savingPaths.Overlaps(targets))
            throw new InvalidOperationException("已有操作正在保存这些文件的评分。");

        _savingPaths.UnionWith(targets);
        try
        {
            if (isBatch)
                await _metaRepo.SetUnratedPersonalRatingsAsync(targets, rating!.Value).ConfigureAwait(false);
            else
                await _metaRepo.SetPersonalRatingAsync(targets.Single(), rating).ConfigureAwait(false);

            await _dispatcher.InvokeAsync(() =>
            {
                Interlocked.Increment(ref _savedVersion);
                _invalidateFileSortSnapshot();
                foreach (var item in _getMaterializedThumbnailItems(targets))
                    item.ApplySavedPersonalRating(rating);
                foreach (var editor in _editors.ToArray())
                    editor.ApplySavedRating(targets, rating);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() => _setStatusText($"保存评分失败：{ex.Message}")).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => _savingPaths.ExceptWith(targets)).ConfigureAwait(false);
        }
    }

    public async Task HydrateAsync(
        IReadOnlyList<ImageViewItem> items,
        CancellationToken cancellationToken = default)
    {
        var pending = items.Where(item => !item.HasLoadedPersonalRating).ToArray();
        if (pending.Length == 0)
            return;

        var paths = pending.Select(item => item.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var version = Interlocked.Read(ref _savedVersion);
                var ratings = await _metaRepo.GetPersonalRatingsByPathsAsync(paths, cancellationToken).ConfigureAwait(false);
                var applied = await _dispatcher.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested) return true;
                    if (version != Interlocked.Read(ref _savedVersion)) return false;
                    foreach (var item in pending)
                        item.ApplyLoadedPersonalRating(ratings.GetValueOrDefault(item.FilePath));
                    return true;
                });
                if (applied)
                    return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"读取缩略图评分失败：{ex.Message}");
        }
    }
}
