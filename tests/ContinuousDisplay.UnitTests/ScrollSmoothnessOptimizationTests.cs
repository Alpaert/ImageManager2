using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Immutable;
using ImageManager.App.Converters;
using ImageManager.App.Gallery;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class ScrollSmoothnessOptimizationTests
{
    [Fact]
    public async Task ThumbnailUiPublishBatcher_CoalescesAndBoundsWorkPerUiSlice()
    {
        var dispatcher = new SteppingDispatcher();
        using var batcher = new ThumbnailUiPublishBatcher(
            dispatcher,
            maxItemsPerSlice: 10,
            sliceTimeBudget: TimeSpan.FromSeconds(10));

        var executed = 0;
        var tasks = new List<Task<bool>>(25);
        for (int i = 0; i < 25; i++)
        {
            tasks.Add(batcher.EnqueueAsync(() =>
            {
                executed++;
                return true;
            }));
        }

        // All 25 publications coalesce into a single scheduled background drain.
        Assert.Equal(1, dispatcher.QueuedCallbacks);
        Assert.Equal(25, batcher.PendingCount);

        // Slice 1 executes at most 10 and reschedules one next slice.
        Assert.True(dispatcher.RunOne());
        Assert.Equal(10, executed);
        Assert.Equal(1, dispatcher.QueuedCallbacks);

        // Slice 2 executes the next 10.
        Assert.True(dispatcher.RunOne());
        Assert.Equal(20, executed);
        Assert.Equal(1, dispatcher.QueuedCallbacks);

        // Slice 3 finishes the remaining 5 with no extra reschedule.
        Assert.True(dispatcher.RunOne());
        Assert.Equal(25, executed);
        Assert.Equal(0, dispatcher.QueuedCallbacks);
        Assert.Equal(0, batcher.PendingCount);

        var results = await Task.WhenAll(tasks);
        Assert.All(results, Assert.True);
    }

    [Fact]
    public async Task ThumbnailUiPublishBatcher_SkipsCanceledItemsWithoutConsumingSliceBudget()
    {
        var dispatcher = new SteppingDispatcher();
        using var batcher = new ThumbnailUiPublishBatcher(
            dispatcher,
            maxItemsPerSlice: 10,
            sliceTimeBudget: TimeSpan.FromSeconds(10));

        var executed = 0;
        var canceledTasks = new List<Task<bool>>();
        for (int i = 0; i < 5; i++)
            canceledTasks.Add(batcher.EnqueueAsync(() => { executed++; return true; }, isCurrent: () => false));

        var liveTasks = new List<Task<bool>>();
        for (int i = 0; i < 10; i++)
            liveTasks.Add(batcher.EnqueueAsync(() => { executed++; return true; }, isCurrent: () => true));

        Assert.True(dispatcher.RunOne());
        Assert.Equal(10, executed);
        Assert.Equal(0, batcher.PendingCount);
        Assert.All(await Task.WhenAll(canceledTasks), Assert.False);
        Assert.All(await Task.WhenAll(liveTasks), Assert.True);
    }

    [Fact]
    public void HexToBrushConverter_CachesFrozenImmutableBrushInstances()
    {
        var first = HexToBrushConverter.Instance.Convert("#FF3D7FFF", typeof(object), null, System.Globalization.CultureInfo.InvariantCulture);
        var second = HexToBrushConverter.Instance.Convert("#ff3d7fff", typeof(object), null, System.Globalization.CultureInfo.InvariantCulture);

        Assert.NotNull(first);
        Assert.IsType<ImmutableSolidColorBrush>(first);
        Assert.Same(first, second);
    }

    [Fact]
    public void ImageViewItem_NotifyThumbnailStateChanged_AvoidsInvariantPropertyStormAndCachesPlaceholderColor()
    {
        var item = new ImageViewItem
        {
            FilePath = @"C:\gallery\sample.png",
            FileName = "sample.png",
            Width = 800,
            Height = 1200
        };

        var color1 = item.PlaceholderColor;
        var color2 = item.PlaceholderColor;
        Assert.Same(color1, color2);

        var changed = new List<string>();
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                changed.Add(e.PropertyName);
        };

        item.NotifyThumbnailStateChanged(dimensionsChanged: false, loadingChanged: true);

        Assert.Contains(nameof(ImageViewItem.IsNotLoaded), changed);
        Assert.Contains(nameof(ImageViewItem.StatusText), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.IsVideo), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.IsMusic), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.ShowStandardContextMenuItems), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.TagSummary), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.IsLandscape), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.OrientationText), changed);
    }

    [Fact]
    public void GalleryScrollController_ClampWheelElapsed_PreventsPostHitchTeleport()
    {
        Assert.Equal(TimeSpan.Zero, GalleryScrollController.ClampWheelElapsed(TimeSpan.FromMilliseconds(-5)));
        Assert.Equal(TimeSpan.FromMilliseconds(16), GalleryScrollController.ClampWheelElapsed(TimeSpan.FromMilliseconds(16)));
        Assert.Equal(TimeSpan.FromMilliseconds(33), GalleryScrollController.ClampWheelElapsed(TimeSpan.FromMilliseconds(33)));
        Assert.Equal(TimeSpan.FromMilliseconds(33), GalleryScrollController.ClampWheelElapsed(TimeSpan.FromMilliseconds(140)));
    }

    [Fact]
    public void ThumbnailAppearanceResourceSync_ComputeAdaptiveViewportBuffer_ScalesWithDensity()
    {
        Assert.Equal(220d, ThumbnailAppearanceResourceSync.ComputeAdaptiveViewportBuffer(100));
        Assert.Equal(240d, ThumbnailAppearanceResourceSync.ComputeAdaptiveViewportBuffer(160));
        Assert.Equal(300d, ThumbnailAppearanceResourceSync.ComputeAdaptiveViewportBuffer(200));
        Assert.Equal(450d, ThumbnailAppearanceResourceSync.ComputeAdaptiveViewportBuffer(360));
        Assert.Equal(240d, ThumbnailAppearanceResourceSync.ComputeAdaptiveViewportBuffer(double.NaN));
    }

    [Fact]
    public void ImageViewItem_OverlayProperties_NotifyWithoutMultiBindings()
    {
        var video = new ImageViewItem { FilePath = @"C:\gallery\clip.mp4", FileName = "clip.mp4" };
        var music = new ImageViewItem { FilePath = @"C:\gallery\song.mp3", FileName = "song.mp3" };

        var videoChanged = new List<string>();
        video.PropertyChanged += (_, e) => { if (e.PropertyName is not null) videoChanged.Add(e.PropertyName); };
        var musicChanged = new List<string>();
        music.PropertyChanged += (_, e) => { if (e.PropertyName is not null) musicChanged.Add(e.PropertyName); };

        Assert.True(video.ShowVideoPlayOverlay);
        video.Availability = MediaAvailability.Missing;
        Assert.False(video.ShowVideoPlayOverlay);
        Assert.Contains(nameof(ImageViewItem.ShowVideoPlayOverlay), videoChanged);

        Assert.False(music.ShowMusicOverlay);
        music.HasNoPreview = true;
        Assert.True(music.ShowMusicOverlay);
        Assert.Contains(nameof(ImageViewItem.ShowMusicOverlay), musicChanged);

        music.Availability = MediaAvailability.Unreadable;
        Assert.False(music.ShowMusicOverlay);
    }

    [Fact]
    public void ThumbnailScheduler_ReservesMajorityOfSlotsForViewportItems()
    {
        Assert.Equal(2, ThumbnailScheduler.MaxNonViewportThumbnailLoads);
        Assert.True(ThumbnailScheduler.MaxConcurrentThumbnailLoads - ThumbnailScheduler.MaxNonViewportThumbnailLoads >= 4);
    }

    [Fact]
    public void WaterfallRealizationTracker_LayoutChecks_TrackAndInvalidateArrangedRects()
    {
        var tracker = new WaterfallRealizationTracker();
        var control = new Border();
        var itemRect = new ImageDisplayItemRect(10, 20, 160, 200);
        var avaloniaRect = new Rect(10, 20, 160, 200);

        Assert.True(tracker.NeedsMeasure(control, itemRect));
        Assert.False(tracker.IsArrangedAt(control, avaloniaRect));

        control.Measure(new Size(160, 200));
        control.Arrange(avaloniaRect);
        tracker.RecordArranged(control, avaloniaRect);

        Assert.False(tracker.NeedsMeasure(control, itemRect));
        Assert.True(tracker.IsArrangedAt(control, avaloniaRect));
        Assert.False(tracker.IsArrangedAt(control, new Rect(10, 24, 160, 200)));
        Assert.True(tracker.NeedsMeasure(control, new ImageDisplayItemRect(10, 20, 180, 200)));

        tracker.Invalidate(control);
        Assert.True(tracker.NeedsMeasure(control, itemRect));
        Assert.False(tracker.IsArrangedAt(control, avaloniaRect));
    }

    [Fact]
    public void Program_SkiaGpuResourceCacheBytes_ExceedsDefault28MbLimitForDenseGalleries()
    {
        Assert.True(ImageManager.App.Program.SkiaGpuResourceCacheBytes >= 256L * 1024 * 1024);
    }

    [Fact]
    public void ImageViewItem_TagSummary_CachesJoinedStringAndRefreshesOnMutationOrNotifyAll()
    {
        var item = new ImageViewItem
        {
            FilePath = @"C:\gallery\art.png",
            FileName = "art.png",
            Tags = ["1girl", "solo", "blue_archive"]
        };

        var first = item.TagSummary;
        var second = item.TagSummary;
        Assert.Equal("1girl, solo, blue_archive", first);
        Assert.Same(first, second);

        item.Tags.Add("smile");
        Assert.Equal("1girl, solo, blue_archive, smile", item.TagSummary);

        item.Tags[0] = "2girls";
        item.NotifyAll();
        Assert.Equal("2girls, solo, blue_archive, smile", item.TagSummary);
    }

    [Fact]
    public void ImageViewItem_CardTagSummary_CapsTagsAndLengthWithoutAffectingFullTagSummary()
    {
        var sixtyChineseTags = Enumerable.Range(1, 60).Select(i => $"中文标签{i}").ToList();
        var item = new ImageViewItem
        {
            FilePath = @"C:\gallery\illust.png",
            FileName = "illust.png",
            Tags = sixtyChineseTags
        };

        var cardPreview1 = item.CardTagSummary;
        var cardPreview2 = item.CardTagSummary;
        Assert.Same(cardPreview1, cardPreview2);
        Assert.EndsWith("…", cardPreview1);
        Assert.True(cardPreview1.Length <= ImageViewItem.CardTagPreviewMaxLength + 1);
        Assert.StartsWith("中文标签1, 中文标签2", cardPreview1);

        // Full TagSummary remains intact for detail views and search consumers.
        Assert.Contains("中文标签60", item.TagSummary);

        // Single tag exceeding max length truncates cleanly instead of returning empty.
        var giantSingle = ImageViewItem.FormatCardTagPreview([new string('a', 80)]);
        Assert.Equal(ImageViewItem.CardTagPreviewMaxLength + 1, giantSingle.Length);
        Assert.EndsWith("…", giantSingle);

        // Small tag list fits without ellipsis.
        Assert.Equal("1girl, solo", ImageViewItem.FormatCardTagPreview(["1girl", "solo"]));
        Assert.Equal("(无 Tag)", ImageViewItem.FormatCardTagPreview([]));
    }

    [Fact]
    public void ImageViewItem_CardStatusText_DoesNotFlipOnLoadingTransitionAndReactsToAvailability()
    {
        var item = new ImageViewItem
        {
            FilePath = @"C:\gallery\sample.png",
            FileName = "sample.png",
            Tags = ["多名女孩", "微笑"],
            IsLoading = true
        };

        // Loading state does not override card status text with "加载中...", avoiding a second reshape.
        Assert.Equal("加载中...", item.StatusText);
        Assert.Equal("多名女孩, 微笑", item.CardStatusText);

        var changed = new List<string>();
        item.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changed.Add(e.PropertyName); };

        item.IsLoading = false;
        item.NotifyThumbnailStateChanged(dimensionsChanged: false, loadingChanged: true);
        Assert.DoesNotContain(nameof(ImageViewItem.CardStatusText), changed);

        item.AvailabilityMessage = "文件不存在";
        item.Availability = MediaAvailability.Missing;
        Assert.Equal("文件不存在", item.CardStatusText);
        Assert.Contains(nameof(ImageViewItem.CardStatusText), changed);
    }

    [Fact]
    public void ImageViewItem_CardFileName_TruncatesVeryLongNamesWhileKeepingOriginalFileName()
    {
        var shortItem = new ImageViewItem { FileName = "12345_p0.jpg" };
        Assert.Same(shortItem.FileName, shortItem.CardFileName);

        var longName = new string('x', 120) + ".png";
        var longItem = new ImageViewItem { FileName = longName };
        var card1 = longItem.CardFileName;
        var card2 = longItem.CardFileName;
        Assert.Same(card1, card2);
        Assert.Equal(ImageViewItem.CardFileNameMaxLength + 1, card1.Length);
        Assert.EndsWith("…", card1);
        Assert.Equal(longName, longItem.FileName);
    }

    [Fact]
    public void ImageViewItem_NotifyTagsChanged_OnlyNotifiesTagProperties()
    {
        var item = new ImageViewItem
        {
            FilePath = @"C:\gallery\sample.png",
            FileName = "sample.png",
            Tags = ["旧标签"]
        };

        _ = item.TagSummary;
        _ = item.CardTagSummary;

        var changed = new List<string>();
        item.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changed.Add(e.PropertyName); };

        item.Tags = ["新标签1", "新标签2"];
        item.NotifyTagsChanged();

        Assert.Equal("新标签1, 新标签2", item.CardTagSummary);
        Assert.Contains(nameof(ImageViewItem.TagSummary), changed);
        Assert.Contains(nameof(ImageViewItem.StatusText), changed);
        Assert.Contains(nameof(ImageViewItem.CardTagSummary), changed);
        Assert.Contains(nameof(ImageViewItem.CardStatusText), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.IsVideo), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.IsMusic), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.OrientationText), changed);
        Assert.DoesNotContain(nameof(ImageViewItem.IsNotLoaded), changed);
    }

    private sealed class SteppingDispatcher : IDispatcher
    {
        private readonly ConcurrentQueue<Action> _callbacks = new();
        public int QueuedCallbacks => _callbacks.Count;

        public bool RunOne()
        {
            if (!_callbacks.TryDequeue(out var action))
                return false;
            action();
            return true;
        }

        public void Post(Action action) => _callbacks.Enqueue(action);
        public void PostBackground(Action action) => _callbacks.Enqueue(action);
        public Task InvokeAsync(Action action) { Post(action); return Task.CompletedTask; }
        public Task InvokeAsync(Func<Task> callback) => callback();
        public Task<T> InvokeAsync<T>(Func<T> callback) => Task.FromResult(callback());
        public Task<T> InvokeAsync<T>(Func<Task<T>> callback) => callback();
    }
}
