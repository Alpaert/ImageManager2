using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Common.Helpers;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    private readonly HashSet<RatingEditorViewModel> _ratingEditors = new();
    private readonly HashSet<string> _savingRatingPaths = new(StringComparer.OrdinalIgnoreCase);
    private long _savedRatingsVersion;

    [ObservableProperty] private bool _showThumbnailRating;

    internal RatingEditorViewModel CreateSingleRatingEditor(string path) =>
        CreateRatingEditor(new[] { path }, isBatch: false);

    internal RatingEditorViewModel CreateBatchRatingEditor(IEnumerable<string> paths) =>
        CreateRatingEditor(paths, isBatch: true);

    private RatingEditorViewModel CreateRatingEditor(IEnumerable<string> paths, bool isBatch)
    {
        var targets = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var editor = new RatingEditorViewModel(targets, isBatch, _dispatcher,
            rating => SavePersonalRatingAsync(targets, isBatch, rating),
            editor => _ratingEditors.Remove(editor));
        _ratingEditors.Add(editor);
        _ = editor.LoadAsync(_metaRepo.GetPersonalRatingsByPathsAsync);
        return editor;
    }

    private async Task SavePersonalRatingAsync(IReadOnlySet<string> targets, bool isBatch, int? rating)
    {
        if (_savingRatingPaths.Overlaps(targets))
            throw new InvalidOperationException("已有操作正在保存这些文件的评分。");
        _savingRatingPaths.UnionWith(targets);
        try
        {
            if (isBatch)
                await _metaRepo.SetUnratedPersonalRatingsAsync(targets, rating!.Value);
            else
                await _metaRepo.SetPersonalRatingAsync(targets.Single(), rating);

            await _dispatcher.InvokeAsync(() =>
            {
                Interlocked.Increment(ref _savedRatingsVersion);
                InvalidateFileSortSnapshot();
                foreach (var item in GetMaterializedThumbnailItems(targets))
                    item.ApplySavedPersonalRating(rating);
                foreach (var editor in _ratingEditors.ToArray())
                    editor.ApplySavedRating(targets, rating);
            });
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() => { StatusText = $"保存评分失败：{ex.Message}"; });
            throw;
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => _savingRatingPaths.ExceptWith(targets));
        }
    }

    public async Task HydratePersonalRatingsAsync(
        IReadOnlyList<ImageViewItem> items,
        CancellationToken cancellationToken = default)
    {
        var pending = items.Where(item => !item.HasLoadedPersonalRating).ToArray();
        if (pending.Length == 0) return;
        var paths = pending.Select(item => item.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var version = Interlocked.Read(ref _savedRatingsVersion);
                var ratings = await _metaRepo.GetPersonalRatingsByPathsAsync(paths, cancellationToken);
                var applied = await _dispatcher.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested) return true;
                    if (version != Interlocked.Read(ref _savedRatingsVersion)) return false;
                    foreach (var item in pending)
                        item.ApplyLoadedPersonalRating(ratings.GetValueOrDefault(item.FilePath));
                    return true;
                });
                if (applied) return;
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
