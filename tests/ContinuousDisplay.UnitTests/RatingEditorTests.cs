using ImageManager.App.ViewModels;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class RatingEditorTests
{
    [Fact]
    public async Task DelayedReadDoesNotReplaceCommittedRating()
    {
        var targets = Paths("file.jpg");
        using var editor = new RatingEditorViewModel(targets, false, new ImmediateDispatcher(), _ => Task.CompletedTask, _ => { });
        var read = new TaskCompletionSource<Dictionary<string, int?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = editor.LoadAsync((_, _) => read.Task);
        editor.ApplySavedRating(Paths("FILE.JPG"), 4);
        read.SetResult(new Dictionary<string, int?> { ["file.jpg"] = 1 });
        await loading;

        Assert.Equal(4, editor.Stars.Count(star => star.IsFilled));
        Assert.True(editor.CanClearRating);
    }

    [Fact]
    public async Task FailedWriteRetainsLastCommittedRating()
    {
        var targets = Paths("file.jpg");
        using var editor = new RatingEditorViewModel(targets, false, new ImmediateDispatcher(),
            _ => Task.FromException(new IOException("test write failure")), _ => { });
        editor.ApplySavedRating(targets, 3);

        await editor.Stars[4].Command.ExecuteAsync(5);

        Assert.Equal(3, editor.Stars.Count(star => star.IsFilled));
        Assert.True(editor.CanClearRating);
        Assert.Contains("test write failure", editor.ErrorText);
    }

    [Fact]
    public async Task BatchDisallowsMixedSelectionAndClear()
    {
        var targets = Paths("one.jpg", "two.jpg");
        using var editor = new RatingEditorViewModel(targets, true, new ImmediateDispatcher(), _ => Task.CompletedTask, _ => { });
        await editor.LoadAsync((_, _) => Task.FromResult(new Dictionary<string, int?> { ["two.jpg"] = 3 }));

        Assert.False(editor.CanSetRating);
        Assert.False(editor.CanClearRating);
        Assert.Contains("已评分", editor.StatusText);
    }

    [Fact]
    public async Task ClosingEditorWhileClearingDoesNotCancelSave()
    {
        var targets = Paths("file.jpg");
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int? requested = 3;
        var detached = false;
        using var editor = new RatingEditorViewModel(targets, false, new ImmediateDispatcher(),
            rating =>
            {
                requested = rating;
                return persisted.Task;
            }, _ => detached = true);
        editor.ApplySavedRating(targets, 3);

        var saving = editor.ClearRatingCommand.ExecuteAsync(null);
        Assert.True(editor.IsSaving);
        Assert.False(editor.CanClearRating);
        Assert.Equal(3, editor.Stars.Count(star => star.IsFilled));
        editor.Dispose();
        Assert.True(detached);
        Assert.Null(requested);
        persisted.SetResult();
        await saving;
    }

    [Fact]
    public async Task ConcurrentRatingDisqualifiesInitiallyUnratedBatch()
    {
        var targets = Paths("one.jpg", "two.jpg");
        using var editor = new RatingEditorViewModel(targets, true, new ImmediateDispatcher(), _ => Task.CompletedTask, _ => { });
        var read = new TaskCompletionSource<Dictionary<string, int?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = editor.LoadAsync((_, _) => read.Task);
        editor.ApplySavedRating(Paths("two.jpg"), 2);
        read.SetResult(new Dictionary<string, int?>());
        await loading;

        Assert.False(editor.CanSetRating);
        Assert.Contains("已评分", editor.StatusText);
    }

    [Fact]
    public async Task FailedReadDisallowsEditingUntilRatingIsKnown()
    {
        using var editor = new RatingEditorViewModel(Paths("file.jpg"), false, new ImmediateDispatcher(),
            _ => Task.CompletedTask, _ => { });
        await editor.LoadAsync((_, _) => Task.FromException<Dictionary<string, int?>>(new IOException("test read failure")));

        Assert.False(editor.CanSetRating);
        Assert.False(editor.CanClearRating);
        Assert.Contains("test read failure", editor.ErrorText);
    }

    [Fact]
    public void CommittedClearIsNotOverwrittenByThumbnailHydration()
    {
        var item = new ImageViewItem();
        item.ApplyLoadedPersonalRating(4);
        item.ApplySavedPersonalRating(null);
        item.ApplyLoadedPersonalRating(4);

        Assert.Null(item.PersonalRating);
        Assert.Empty(item.PersonalRatingBadge);
    }

    private static HashSet<string> Paths(params string[] paths) => new(paths, StringComparer.OrdinalIgnoreCase);
}
