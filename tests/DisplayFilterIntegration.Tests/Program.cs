using System.Diagnostics;
using System.Reflection;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Models;
using ImageManager.App.Search;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Video;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Audio;
using SkiaSharp;

// Run in its own process: shutting down the static FFmpeg manager is intentionally terminal.
if (args.Contains("--media-process-smoke", StringComparer.OrdinalIgnoreCase))
{
    await MediaPreviewProcessChecks.RunAsync();
    return;
}

var messenger = new WeakReferenceMessenger();
var repository = DispatchProxy.Create<IImageMetaRepository, MetadataProxy>();
var fake = (MetadataProxy)(object)repository;
var cache = new ThumbnailCacheService(null!, Path.Combine(Path.GetTempPath(), "ImageManager-FilterTests"));
var page = new PageManager(cache, null!, dispatcher: new ImmediateDispatcher());
var search = new TagSearchEngine(repository, messenger, ImagePaging.Default);
var immediateDispatcher = new ImmediateDispatcher();
var vm = new MainWindowViewModel(
    null!,
    repository,
    cache,
    page,
    messenger,
    immediateDispatcher,
    new SearchWorkspaceViewModel(search, messenger, immediateDispatcher),
    new FolderSidebarViewModel(null!, repository, cache, immediateDispatcher),
    new BackgroundTaskCenterViewModel(null!, messenger, immediateDispatcher));

var cacheFixtureDirectory = Path.Combine(Path.GetTempPath(), "ImageManager-CachedDimensions-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(cacheFixtureDirectory);
    var cachedVideo = Path.Combine(cacheFixtureDirectory, "video.mp4");
    await File.WriteAllTextAsync(cachedVideo, "synthetic source identity");
    var frameExtractions = 0;
    using var originalFrames = new VideoOriginalFrameCacheService(cacheFixtureDirectory, (_, _) =>
    {
        Interlocked.Increment(ref frameExtractions);
        return Task.FromResult<byte[]?>(CreateTestJpeg(1920, 1080));
    });
    using var dimensionCache = new ThumbnailCacheService(new MediaProcessorFactory(originalFrames), cacheFixtureDirectory, 200);
    var currentWidthCache = new DiskThumbnailCache(cacheFixtureDirectory, 200);
    var otherWidthCache = new DiskThumbnailCache(cacheFixtureDirectory, 320);
    var seededFrame = await originalFrames.EnsureAsync(cachedVideo);
    Require(seededFrame.Success && frameExtractions == 1,
        "fixture must commit an actual source-versioned original frame through the cache service");

    otherWidthCache.SaveMeta(cachedVideo, 3840, 2160);
    currentWidthCache.SaveMeta(cachedVideo, 1, 1);
    Require(dimensionCache.TryResolveCachedDimensions(cachedVideo, 200) == (1920, 1080),
        "verified original frame dimensions must win over unversioned wrong metadata");

    currentWidthCache.SaveMeta(cachedVideo, 1280, 720);
    Require(dimensionCache.TryResolveCachedDimensions(cachedVideo, 200) == (1920, 1080),
        "plausible but unversioned target metadata must not overwrite verified source dimensions");

    File.Delete(Path.ChangeExtension(currentWidthCache.GetCacheFilePath(cachedVideo), ".json"));
    currentWidthCache.Save(cachedVideo, CreateTestJpeg(640, 360));
    Require(dimensionCache.TryResolveCachedDimensions(cachedVideo, 200) == (1920, 1080),
        "unversioned derived pixels must not be mistaken for intrinsic source dimensions");

    var firstThumbnail = await dimensionCache.GetOrCreateThumbnailWithDiagnosticsAsync(cachedVideo, 200);
    var secondThumbnail = await dimensionCache.GetOrCreateThumbnailWithDiagnosticsAsync(cachedVideo, 200);
    Require(firstThumbnail.Data is { Length: > 0 } && secondThumbnail.Data is { Length: > 0 } && frameExtractions == 1,
        "thumbnail creation and subsequent cache hit must reuse the versioned frame without extracting again");
    var batchDimensions = await dimensionCache.GetCachedDimensionsAsync([cachedVideo]);
    Require(batchDimensions.TryGetValue(cachedVideo, out var batchSize) && batchSize == (1920, 1080) && frameExtractions == 1,
        "batched dimension resolution must read verified cache without starting another extraction");

    File.Delete(cachedVideo);
    Require(dimensionCache.TryResolveCachedDimensions(cachedVideo, 200) == (0, 0) &&
            dimensionCache.TryGetCachedThumbnail(cachedVideo, 200).Data == null &&
            !(await dimensionCache.GetCachedDimensionsAsync([cachedVideo])).ContainsKey(cachedVideo),
        "missing source identity must make both old and versioned cache entries unusable");
    Require(frameExtractions == 1, "missing-source cache checks must never start extraction");
    Console.WriteLine("PASS cached video dimensions trust versioned source evidence and avoid new extraction");
}
finally
{
    try { Directory.Delete(cacheFixtureDirectory, recursive: true); } catch { }
}

var sidecarArtworkFixtureDirectory = Path.Combine(
    Path.GetTempPath(), "ImageManager-SidecarArtwork-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(sidecarArtworkFixtureDirectory);
    var audioPath = Path.Combine(sidecarArtworkFixtureDirectory, "track.flac");
    var coverPath = Path.Combine(sidecarArtworkFixtureDirectory, "Cover.jpg");
    File.WriteAllText(audioPath, "audio without readable embedded tags");
    await File.WriteAllBytesAsync(coverPath, CreateTestJpeg());

    var processor = new MusicMediaProcessor();
    var sidecarResult = await processor.ExtractThumbnailAsync(audioPath, 200, CancellationToken.None);
    Require(sidecarResult?.Data is { Length: > 0 } && sidecarResult.Width == 8 && sidecarResult.Height == 6,
        "music without embedded artwork must fall back to a same-folder Cover image");
    File.Delete(coverPath);

    var sameStemAudioPath = Path.Combine(sidecarArtworkFixtureDirectory, "LACM-14184.flac");
    var sameStemArtworkPath = Path.Combine(sidecarArtworkFixtureDirectory, "LACM-14184.jpg");
    File.WriteAllText(sameStemAudioPath, "album track without embedded tags");
    await File.WriteAllBytesAsync(sameStemArtworkPath, CreateTestJpeg());
    var sameStemResult = await processor.ExtractThumbnailAsync(sameStemAudioPath, 200, CancellationToken.None);
    Require(sameStemResult?.Data is { Length: > 0 },
        "music must fall back to an image matching the audio file name");

    var scansAudioPath = Path.Combine(sidecarArtworkFixtureDirectory, "scans-track.flac");
    var scansDirectory = Path.Combine(sidecarArtworkFixtureDirectory, "Scans");
    Directory.CreateDirectory(scansDirectory);
    File.WriteAllText(scansAudioPath, "album track with scans only");
    await File.WriteAllBytesAsync(Path.Combine(scansDirectory, "001.webp"), CreateTestJpeg());
    var scansResult = await processor.ExtractThumbnailAsync(scansAudioPath, 200, CancellationToken.None);
    Require(scansResult?.Data is { Length: > 0 },
        "music must fall back to the first supported image in a Scans directory");

    await File.WriteAllBytesAsync(coverPath, CreateTestJpeg());
    var fingerprintFactory = new TestMusicProcessorFactory(CreateTestJpeg());
    var fingerprintCache = new ThumbnailCacheService(
        fingerprintFactory, Path.Combine(sidecarArtworkFixtureDirectory, "cache"), 200);
    var firstSidecarCached = await fingerprintCache.GetOrCreateThumbnailWithDiagnosticsAsync(audioPath, 200);
    await File.AppendAllTextAsync(coverPath, "changed");
    var changedSidecarCached = await fingerprintCache.GetOrCreateThumbnailWithDiagnosticsAsync(audioPath, 200);
    Require(firstSidecarCached.Data is { Length: > 0 } && changedSidecarCached.Data is { Length: > 0 } &&
            fingerprintFactory.CoverReads == 2,
        "changing a sidecar cover must invalidate the music master-cover cache");
    Console.WriteLine("PASS music sidecar artwork fallback and cache invalidation");
}
finally
{
    try { Directory.Delete(sidecarArtworkFixtureDirectory, recursive: true); } catch { }
}

var albumArtworkFixtureDirectory = Path.Combine(
    Path.GetTempPath(), "ImageManager-AlbumArtwork-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(albumArtworkFixtureDirectory);
    var albumAudioPath = Path.Combine(albumArtworkFixtureDirectory, "01. 序章.flac");
    var albumArtworkPath = Path.Combine(albumArtworkFixtureDirectory, "pjsk_movie_ost_cut.jpeg");
    File.WriteAllText(albumAudioPath, "album track without matching cover name");
    await File.WriteAllBytesAsync(albumArtworkPath, CreateTestJpeg());

    var processor = new MusicMediaProcessor();
    var albumArtworkResult = await processor.ExtractThumbnailAsync(albumAudioPath, 200, CancellationToken.None);
    Require(albumArtworkResult?.Data is { Length: > 0 },
        "music must use a shared arbitrary image from an album folder");
    Console.WriteLine("PASS music album-folder artwork fallback");
}
finally
{
    try { Directory.Delete(albumArtworkFixtureDirectory, recursive: true); } catch { }
}

var musicCacheFixtureDirectory = Path.Combine(Path.GetTempPath(), "ImageManager-MusicCache-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(musicCacheFixtureDirectory);
    var musicPath = Path.Combine(musicCacheFixtureDirectory, "cover.mp3");
    var noArtworkPath = Path.Combine(musicCacheFixtureDirectory, "no-artwork.mp3");
    File.WriteAllText(musicPath, "music source");
    File.WriteAllText(noArtworkPath, "music without cover");

    var musicFactory = new TestMusicProcessorFactory(CreateTestJpeg());
    var musicThumbnailCache = new ThumbnailCacheService(musicFactory, musicCacheFixtureDirectory, 200);
    var firstMusicThumbnail = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(musicPath, 200);
    Require(firstMusicThumbnail.Data is { Length: > 0 } && musicFactory.CoverReads == 1,
        "first music thumbnail must extract embedded artwork once");

    var secondMusicThumbnail = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(musicPath, 200);
    Require(secondMusicThumbnail.Data is { Length: > 0 } && musicFactory.CoverReads == 1,
        "same-width music thumbnail must reuse disk cache without rereading tags");

    var resizedMusicThumbnail = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(musicPath, 80);
    Require(resizedMusicThumbnail.Data is { Length: > 0 } && musicFactory.CoverReads == 1,
        "different-width music thumbnail must derive from the cached master cover");

    var firstNoArtwork = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(noArtworkPath, 200);
    var secondNoArtwork = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(noArtworkPath, 80);
    Require(firstNoArtwork.IsFinalWithoutThumbnail && secondNoArtwork.IsFinalWithoutThumbnail && musicFactory.NoArtworkReads == 1,
        "no-artwork music must use a persistent negative cache across widths");

    File.AppendAllText(musicPath, " updated");
    var refreshedMusicThumbnail = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(musicPath, 200);
    Require(refreshedMusicThumbnail.Data is { Length: > 0 } && musicFactory.CoverReads == 2,
        "music source changes must invalidate the master and derived cover caches");

    var racePath = Path.Combine(musicCacheFixtureDirectory, "changed-during-read.mp3");
    File.WriteAllText(racePath, "old tag payload");
    musicFactory.MutateSourceOnce = racePath;
    var readsBeforeRace = musicFactory.CoverReads;
    var raceThumbnail = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(racePath, 200);
    Require(raceThumbnail.Data == null && musicFactory.CoverReads == readsBeforeRace + 1,
        "a source changed during tag extraction must reject the stale result rather than publish it");
    var cachedRaceThumbnail = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(racePath, 80);
    Require(cachedRaceThumbnail.Data is { Length: > 0 } && musicFactory.CoverReads == readsBeforeRace + 2,
        "a subsequent request must extract the new stable version instead of reusing stale artwork");
    var reusedRaceThumbnail = await musicThumbnailCache.GetOrCreateThumbnailWithDiagnosticsAsync(racePath, 200);
    Require(reusedRaceThumbnail.Data is { Length: > 0 } && musicFactory.CoverReads == readsBeforeRace + 2,
        "the stable new artwork must then be reusable across widths without a further tag read");

    var unwritableCacheRoot = Path.Combine(musicCacheFixtureDirectory, "cache-root-file");
    File.WriteAllText(unwritableCacheRoot, "not a directory");
    var cacheWriteFailureMusicPath = Path.Combine(musicCacheFixtureDirectory, "cache-write-failure.mp3");
    var cacheWriteFailureNoArtworkPath = Path.Combine(musicCacheFixtureDirectory, "no-artwork-cache-write-failure.mp3");
    File.WriteAllText(cacheWriteFailureMusicPath, "music source");
    File.WriteAllText(cacheWriteFailureNoArtworkPath, "music without cover");
    var cacheWriteFailureService = new ThumbnailCacheService(musicFactory, unwritableCacheRoot, 200);
    var coverReadsBeforeWriteFailure = musicFactory.CoverReads;
    var noArtworkReadsBeforeWriteFailure = musicFactory.NoArtworkReads;
    var cacheWriteFailureCover = await cacheWriteFailureService.GetOrCreateThumbnailWithDiagnosticsAsync(cacheWriteFailureMusicPath, 200);
    var cacheWriteFailureNoArtwork = await cacheWriteFailureService.GetOrCreateThumbnailWithDiagnosticsAsync(cacheWriteFailureNoArtworkPath, 200);
    Require(cacheWriteFailureCover.Data is { Length: > 0 } && musicFactory.CoverReads == coverReadsBeforeWriteFailure + 1,
        "music cover must remain displayable when its cache cannot be written");
    Require(cacheWriteFailureNoArtwork.IsFinalWithoutThumbnail && musicFactory.NoArtworkReads == noArtworkReadsBeforeWriteFailure + 1,
        "no-artwork state must remain displayable when its cache cannot be written");
    Console.WriteLine("PASS music artwork cache reuses master cover, persists no-artwork state, and invalidates changed sources");
}
finally
{
    try { Directory.Delete(musicCacheFixtureDirectory, recursive: true); } catch { }
}

var prewarmFixtureDirectory = Path.Combine(Path.GetTempPath(), "ImageManager-Prewarm-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(prewarmFixtureDirectory);
    var imagePath = Path.Combine(prewarmFixtureDirectory, "image.jpg");
    var musicPath = Path.Combine(prewarmFixtureDirectory, "music.mp3");
    var noArtworkPath = Path.Combine(prewarmFixtureDirectory, "no-artwork.mp3");
    var videoPath = Path.Combine(prewarmFixtureDirectory, "cached-frame.mp4");
    var skippedVideoPath = Path.Combine(prewarmFixtureDirectory, "missing-frame.mp4");
    foreach (var path in new[] { imagePath, musicPath, noArtworkPath, videoPath, skippedVideoPath })
        File.WriteAllText(path, "fixture");

    var prewarmFactory = new TestMusicProcessorFactory(CreateTestJpeg());
    var prewarmCache = new ThumbnailCacheService(prewarmFactory, prewarmFixtureDirectory, 120);
    var prewarmFrameExtractions = 0;
    using var prewarmFrames = new VideoOriginalFrameCacheService(prewarmFixtureDirectory, (_, _) =>
    {
        Interlocked.Increment(ref prewarmFrameExtractions);
        return Task.FromResult<byte[]?>(CreateTestJpeg());
    });
    Require((await prewarmFrames.EnsureAsync(videoPath)).Success && prewarmFrameExtractions == 1,
        "prewarm fixture must first commit a versioned original frame");
    var prewarm = new MediaThumbnailPrewarmService(prewarmCache, prewarmFrames);

    var prewarmResult = await prewarm.PrewarmAsync(
        [imagePath, musicPath, noArtworkPath, videoPath, skippedVideoPath, "not-media.txt", "missing.jpg"], 120);
    Require(prewarmResult.Total == 5 && prewarmResult.Completed == 5 && prewarmResult.Generated == 3 &&
            prewarmResult.NoPreview == 1 && prewarmResult.SkippedVideos == 1 && prewarmResult.Failed == 0,
        "prewarm must classify image/music generation, no artwork, and video frame availability");
    Require(prewarmCache.TryGetCachedThumbnail(videoPath, 120).Data is { Length: > 0 },
        "prewarm must derive a video thumbnail from an existing original frame");
    Require(prewarmFactory.VideoProcessorAttempts == 0,
        "prewarm must not route any video through a media processor");
    Require(prewarmFrameExtractions == 1,
        "prewarm must not invoke even the injected extractor for cached or missing-frame videos");
    await prewarm.PrewarmAsync([videoPath, skippedVideoPath], 120);
    Require(prewarmFrameExtractions == 1 && prewarmFactory.VideoProcessorAttempts == 0,
        "repeated prewarm must remain cache-only for videos");
    Console.WriteLine("PASS thumbnail prewarm reuses cached video frames and skips FFmpeg paths");
}
finally
{
    try { Directory.Delete(prewarmFixtureDirectory, recursive: true); } catch { }
}

var firstPage = ImageDisplayRange.ForPage(0, ImagePaging.Default, 401);
var lastPage = ImageDisplayRange.ForPage(2, ImagePaging.Default, 401);
Require(firstPage == new ImageDisplayRange(0, 200), "first page range must be bounded by page size");
Require(lastPage == new ImageDisplayRange(400, 1), "last page range must be bounded by result count");
Require(ImageDisplayRange.ForPage(3, ImagePaging.Default, 401).IsEmpty, "out-of-range page must stay empty");
Require(ImagePaging.Clamp(99) == ImagePaging.Min &&
        ImagePaging.Clamp(501) == ImagePaging.Max &&
        ImagePaging.Clamp(0) == ImagePaging.Default &&
        ImagePaging.Clamp(-1) == ImagePaging.Default,
    "paging clamp must enforce the configured bounds");
Require(ImageDisplayRange.ForPage(0, 500, 401).Count == 401 &&
        ImageDisplayRange.ForPage(1, 500, 401).IsEmpty &&
        ImageDisplayRange.ForPage(0, 100, 401).Count == 100 &&
        ImageDisplayRange.ForPage(4, 100, 401).Count == 1 &&
        ImageDisplayRange.ForPage(5, 100, 401).IsEmpty,
    "configurable page size must produce correct page boundaries");
Console.WriteLine("PASS configurable paging bounds");
Require(vm.DisplayMode == ImageDisplayMode.Paged && vm.IsPagedDisplay, "paged display must remain the default");
Require(await vm.TrySetDisplayModeAsync(ImageDisplayMode.Continuous), "continuous mode must activate after virtualization is available");
Require(vm.DisplayMode == ImageDisplayMode.Continuous && !vm.IsPagedDisplay, "continuous mode must hide paged state");
Require(await vm.TrySetDisplayModeAsync(ImageDisplayMode.Paged), "paged mode must remain restorable");
Require(vm.DisplayMode == ImageDisplayMode.Paged && vm.IsPagedDisplay, "returning to paging must restore paged state");
Console.WriteLine("PASS display mode switching preserves paged fallback");

var mixedPreview = new PreviewViewModel
{
    ImagePaths = ["first.jpg", "track.mp3", "clip.mp4", "last.png"],
    CurrentIndex = 0
};
Require(mixedPreview.NavigateIndex(1) == 3 && mixedPreview.CurrentIndex == 3,
    "preview navigation must skip music and video entries in a mixed list");
Require(mixedPreview.NavigateIndex(-1) == 0 && mixedPreview.CurrentIndex == 0,
    "preview navigation must return to the preceding image without decoding music");
Console.WriteLine("PASS preview navigation skips non-image media");

var emptyWindow = new ImageDisplayWindowManager();
var emptySnapshot = emptyWindow.UpdateVisibleRange(0, 10, 20);
Require(emptySnapshot.TotalCount == 0 && emptySnapshot.VisibleRange.IsEmpty && emptySnapshot.RetainedRange.IsEmpty,
    "empty display window must remain empty");

var window = new ImageDisplayWindowManager(100);
var frontSnapshot = window.UpdateVisibleRange(-10, 20, 15);
Require(frontSnapshot.VisibleRange == new ImageDisplayRange(0, 10),
    "front visible range must clamp to result bounds");
Require(frontSnapshot.RetainedRange == new ImageDisplayRange(0, 25),
    "front retained range must apply symmetric buffer within bounds");

var middleSnapshot = window.UpdateVisibleRange(40, 10, 15);
Require(middleSnapshot.VisibleRange == new ImageDisplayRange(40, 10) &&
        middleSnapshot.RetainedRange == new ImageDisplayRange(25, 40),
    "middle retained range must include symmetric buffer");

var tailSnapshot = window.UpdateVisibleRange(95, 20, int.MaxValue);
Require(tailSnapshot.VisibleRange == new ImageDisplayRange(95, 5) &&
        tailSnapshot.RetainedRange == new ImageDisplayRange(0, 100) &&
        tailSnapshot.RetainedRange.EndExclusive <= tailSnapshot.TotalCount,
    "tail retained range must clamp without overflow");
Require(window.IsIndexRetained(99) && !window.IsIndexRetained(100),
    "retained index check must use half-open bounds");
Console.WriteLine("PASS bounded display window clamps empty, front, middle, and tail ranges");

var geometryItems = new[]
{
    new ImageDisplayItemSize(1600, 900),
    new ImageDisplayItemSize(900, 1600),
    new ImageDisplayItemSize(800, 800),
    new ImageDisplayItemSize(0, 0), // Must use the 4:3 fallback safely.
    new ImageDisplayItemSize(double.NaN, 100)
};
var emptyGeometry = ImageDisplayGeometryIndex.Build([], ImageDisplayGeometryOptions.Default);
Require(emptyGeometry.Count == 0 && emptyGeometry.ExtentHeight == 0,
    "empty geometry index must have no extent height");
foreach (var mode in Enum.GetValues<ImageDisplayLayoutMode>())
{
    var geometry = ImageDisplayGeometryIndex.Build(geometryItems,
        new ImageDisplayGeometryOptions(mode, 640, 160, 1));
    Require(geometry.Count == geometryItems.Length && geometry.ExtentWidth > 0 && geometry.ExtentHeight > 0,
        $"{mode} geometry must expose a non-empty full extent");
    Require(geometry.TryGetItemRect(0, out var firstRect) && firstRect.IsValid,
        $"{mode} geometry must expose valid item rectangles");
    Require(geometry.TryGetItemRect(3, out var fallbackRect) && fallbackRect.IsValid,
        $"{mode} geometry must fall back from invalid dimensions");
    geometry.TryGetItemRect(geometry.Count / 2, out var middleRect);
    geometry.TryGetItemRect(geometry.Count - 1, out var tailRect);
    var top = geometry.QueryViewport(0, 10);
    var middle = geometry.QueryViewport(middleRect.Y, Math.Min(10, middleRect.Height));
    var tail = geometry.QueryViewport(tailRect.Y, Math.Min(10, tailRect.Height));
    Require(!top.IsEmpty && top.StartIndex >= 0 && top.EndExclusive <= geometry.Count,
        $"{mode} top viewport must stay in bounds");
    Require(!middle.IsEmpty && middle.StartIndex >= 0 && middle.EndExclusive <= geometry.Count,
        $"{mode} middle viewport must stay in bounds");
    Require(!tail.IsEmpty && tail.StartIndex >= 0 && tail.EndExclusive <= geometry.Count,
        $"{mode} tail viewport must stay in bounds");
    Require(middle.StartIndex <= geometry.Count / 2 && middle.EndExclusive > geometry.Count / 2 &&
            tail.StartIndex <= geometry.Count - 1 && tail.EndExclusive > geometry.Count - 1,
        $"{mode} viewport range must include the queried item index");
    Require(geometry.QueryViewport(double.NaN, 10).IsEmpty && geometry.QueryViewport(0, 0).IsEmpty,
        $"{mode} invalid viewport must be empty");
}
var narrowGrid = ImageDisplayGeometryIndex.Build(geometryItems,
    new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.None, 100, 160, 1));
Require(narrowGrid.TryGetItemRect(0, out var narrowFirst) && narrowGrid.ExtentWidth >= narrowFirst.Right,
    "logical grid extent must include an item wider than a narrow container");

var paritySizes = new[]
{
    new ImageDisplayItemSize(1600, 900),
    new ImageDisplayItemSize(900, 1600),
    new ImageDisplayItemSize(800, 800)
};
var parityGrid = ImageDisplayGeometryIndex.Build(paritySizes,
    new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.None, 900, 160, 1));
Require(parityGrid.TryGetItemRect(0, out var gridRect) && gridRect.Width == 170 && gridRect.Height == 170,
    "continuous grid cells must match paged width plus the template's 5px margins without phantom text height");
var parityVertical = ImageDisplayGeometryIndex.Build(paritySizes,
    new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.Vertical, 900, 160, 1));
Require(parityVertical.TryGetItemRect(0, out var verticalRect) && verticalRect.Width == 180 && verticalRect.Height == 143.25,
    "continuous masonry geometry must match the paged column width and image-plus-chrome height");
Require(parityVertical.TryGetItemRect(1, out var secondVerticalRect) && secondVerticalRect.X == 180 &&
        parityVertical.ExtentWidth == 900 && secondVerticalRect.Right <= parityVertical.ExtentWidth,
    "continuous masonry columns must use the paged panel's edge-to-edge column positions");
var parityHorizontal = ImageDisplayGeometryIndex.Build(paritySizes,
    new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.Horizontal, 900, 160, 1));
Require(parityHorizontal.TryGetItemRect(0, out var horizontalRect) && horizontalRect.Y == 0 && horizontalRect.Height > 0,
    "continuous justified geometry must preserve the paged horizontal row contract");
var multiRowHorizontal = ImageDisplayGeometryIndex.Build(
    Enumerable.Repeat(new ImageDisplayItemSize(1600, 900), 3).ToArray(),
    new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.Horizontal, 900, 160, 1));
Require(multiRowHorizontal.TryGetItemRect(1, out var firstRowLastItem) &&
        multiRowHorizontal.TryGetItemRect(2, out var finalRowItem) &&
        Math.Abs(finalRowItem.Y - firstRowLastItem.Height) < 0.001 &&
        Math.Abs(finalRowItem.Height - firstRowLastItem.Height) < 0.001,
    "continuous justified final rows must inherit the paged panel's preceding row height");

var hasQuarterTurnRotation = typeof(VideoMetadataExtractor)
    .GetMethod("HasQuarterTurnRotation", BindingFlags.NonPublic | BindingFlags.Static)!;
Require((bool)hasQuarterTurnRotation.Invoke(null, ["displaymatrix: rotation of -90.00 degrees"])!,
    "display matrix quarter-turn rotations must produce portrait display dimensions");
Require((bool)hasQuarterTurnRotation.Invoke(null, ["\nrotate: 270\n"])!,
    "legacy rotate tags must produce portrait display dimensions");
Require(!(bool)hasQuarterTurnRotation.Invoke(null, ["displaymatrix: rotation of 180.00 degrees"])!,
    "half-turn rotations must keep the encoded width and height order");

var masonryItems = Enumerable.Range(0, 30)
    .Select(index => new ImageDisplayItemSize(index % 2 == 0 ? 1 : 100, index % 2 == 0 ? 100 : 1))
    .ToArray();
var masonryGeometry = ImageDisplayGeometryIndex.Build(masonryItems,
    new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.Vertical, 640, 160, 1));
for (var index = 0; index < masonryGeometry.Count; index++)
{
    masonryGeometry.TryGetItemRect(index, out var rect);
    var viewport = masonryGeometry.QueryViewport(rect.Y, Math.Min(1, rect.Height));
    Require(viewport.StartIndex <= index && viewport.EndExclusive > index,
        "masonry viewport lookup must not omit an item with mixed aspect ratios");
}
Console.WriteLine("PASS logical geometry index covers layouts, viewport bounds, and invalid dimensions");

var continuousPaths = Enumerable.Range(0, 400).Select(index => $"continuous-{index}.jpg").ToArray();
var continuousSizes = Enumerable.Range(0, continuousPaths.Length)
    .Select(index => new ImageDisplayItemSize(index == 0 ? 0 : 1600, 900))
    .ToArray();
var continuousSource = new ContinuousImageItemSource(continuousPaths, continuousSizes, _ => new List<string> { "cached" });
Require(continuousSource.Count == continuousPaths.Length && continuousSource.CachedItemCount == 0,
    "continuous source must retain paths without materializing view items");
var invalidSizeItem = GetImageItem(continuousSource[0], "continuous source index 0");
Require(invalidSizeItem.Width == 1 && invalidSizeItem.Height == 900 && continuousSource.CachedItemCount == 1,
    "continuous source must lazily create items and safely fall back invalid dimensions");
var cachedViewportItems = continuousSource.GetCachedItems(new ImageDisplayRange(0, 3));
Require(cachedViewportItems.Count == 1 && ReferenceEquals(cachedViewportItems[0], invalidSizeItem) &&
        continuousSource.CachedItemCount == 1,
    "continuous viewport lookup must return only panel-materialized items without filling the range");
var retainedFirst = GetImageItem(continuousSource[110], "continuous source index 110");
var retainedSecond = GetImageItem(continuousSource[120], "continuous source index 120");
var evicted = GetImageItem(continuousSource[300], "continuous source index 300");
evicted.ThumbnailData = [1, 2, 3];
continuousSource.UpdateRetainedRange(new ImageDisplayRange(100, 30));
Require(continuousSource.CachedItemCount == 2 && continuousSource.TryGetCachedItem(110, out _) &&
        continuousSource.TryGetCachedItem(120, out _) && evicted.ThumbnailData is null,
    "continuous source must discard thumbnail state outside the retained range");
continuousSource.ClearCache();
Require(continuousSource.CachedItemCount == 0, "continuous cache clear must not mutate the fixed snapshot");
RequireThrows<NotSupportedException>(() => ((System.Collections.IList)continuousSource).Clear(),
    "continuous source must reject IList mutation");
RequireThrows<NotSupportedException>(() => continuousSource.GetEnumerator(),
    "continuous source must reject whole-result enumeration");
RequireThrows<NotSupportedException>(() => continuousSource.CopyTo(new object[continuousSource.Count], 0),
    "continuous source must reject whole-result copying");
Console.WriteLine("PASS continuous source lazily materializes and bounds retained view items");

var geometryBuilder = new ContinuousDisplayGeometryBuilder();
var geometryPaths = Enumerable.Range(0, ContinuousDisplayGeometryBuilder.BatchSize * 2 + 1)
    .Select(index => $"geometry-{index}.jpg")
    .ToArray();
var geometryBatches = new List<int>();
var geometrySnapshot = await geometryBuilder.BuildAsync(
    geometryPaths,
    new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.Vertical, 800, 160, 1),
    (batch, _) =>
    {
        geometryBatches.Add(batch.Count);
        var dimensions = new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in batch.Where(path => path.EndsWith("0.jpg", StringComparison.Ordinal)))
            dimensions[path] = (1600, 900);
        return Task.FromResult(dimensions);
    },
    CancellationToken.None);
geometryPaths[0] = "mutated-after-build.jpg";
Require(geometryBatches.SequenceEqual([900, 900, 1]) &&
        geometrySnapshot.Paths.Count == 1801 && geometrySnapshot.Paths[0] == "geometry-0.jpg" &&
        geometrySnapshot.Sizes.Count == geometrySnapshot.Paths.Count &&
        geometrySnapshot.GeometryIndex.Count == geometrySnapshot.Paths.Count &&
        geometrySnapshot.DimensionHitCount == 181,
    "continuous geometry builder must batch, freeze input, and preserve aligned metadata");
using var cancelledGeometryBuild = new CancellationTokenSource();
cancelledGeometryBuild.Cancel();
try
{
    await geometryBuilder.BuildAsync(geometryPaths, ImageDisplayGeometryOptions.Default,
        (_, _) => throw new InvalidOperationException("cancelled builds must not call the loader"),
        cancelledGeometryBuild.Token);
    throw new InvalidOperationException("cancelled geometry build must throw");
}
catch (OperationCanceledException) { }
Console.WriteLine("PASS continuous geometry builder batches, snapshots, and observes cancellation");

SetDisplayFiles(vm, ["geometry-vm-1.jpg", "geometry-vm-2.jpg"]);
fake.Load = paths => Task.FromResult(paths.ToDictionary(path => path, _ => (1920, 1080)));
Require(await vm.PrepareContinuousDisplayGeometryAsync(800),
    "current continuous geometry request must publish a snapshot");
Require(vm.ContinuousDisplayGeometrySnapshot?.GeometryIndex.Count == 2 &&
        vm.ContinuousImageItemSource?.CachedItemCount == 0 && !vm.IsContinuousGeometryBuilding,
    "published continuous geometry must keep the item source lazy");
var reflowSource = vm.ContinuousImageItemSource!;
var reflowItem = GetImageItem(reflowSource[0], "continuous reflow source");
reflowItem.ThumbnailData = [1, 2, 3];
Require(await vm.ReflowContinuousDisplayGeometryAsync(1120),
    "width-only continuous reflow must publish a replacement geometry");
Require(ReferenceEquals(reflowSource, vm.ContinuousImageItemSource) &&
        vm.ContinuousDisplayGeometryIndex?.Options.ContainerWidth == 1120 &&
        reflowSource.CachedItemCount == 1 && reflowItem.ThumbnailData is { Length: 3 },
    "width-only reflow must preserve the item source and loaded thumbnail state");
var geometryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseGeometry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
fake.Load = async paths =>
{
    geometryEntered.TrySetResult();
    await releaseGeometry.Task;
    return paths.ToDictionary(path => path, _ => (1920, 1080));
};
var staleGeometryRequest = vm.PrepareContinuousDisplayGeometryAsync(800);
await geometryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
InvokePrivate(vm, "InvalidateContinuousDisplayGeometry");
releaseGeometry.TrySetResult();
Require(!await staleGeometryRequest && vm.ContinuousDisplayGeometrySnapshot is null &&
        vm.ContinuousImageItemSource is null && !vm.IsContinuousGeometryBuilding,
    "invalidated continuous geometry must not publish when stale metadata work completes");
var deleteGeometryPaths = new List<string> { "geometry-delete-1.jpg", "geometry-delete-2.jpg" };
SetFiles(vm, deleteGeometryPaths.ToList());
SetDisplayFiles(vm, deleteGeometryPaths.ToList());
vm.Images = new();
fake.Load = paths => Task.FromResult(paths.ToDictionary(path => path, _ => (1920, 1080)));
Require(await vm.PrepareContinuousDisplayGeometryAsync(800),
    "continuous geometry must build before deletion invalidation is tested");
var continuousDeleteRefreshes = 0;
var continuousSourceBeforeDelete = vm.ContinuousImageItemSource!;
var survivingContinuousItem = GetImageItem(
    continuousSourceBeforeDelete[1], "continuous item retained across deletion");
survivingContinuousItem.ThumbnailData = [4, 5, 6];
Func<int, Task> refreshContinuousAfterDelete = async _ =>
{
    continuousDeleteRefreshes++;
    await vm.PrepareContinuousDisplayGeometryAsync(800);
};
vm.DisplayMode = ImageDisplayMode.Continuous;
vm.ContinuousDisplayRefreshRequested += refreshContinuousAfterDelete;
await vm.RemoveFilesFromViewAsync(new HashSet<string>(["geometry-delete-1.jpg"], StringComparer.OrdinalIgnoreCase));
Require(continuousDeleteRefreshes == 0 && vm.ContinuousDisplayGeometrySnapshot is not null &&
        ReferenceEquals(continuousSourceBeforeDelete, vm.ContinuousImageItemSource) &&
        vm.ContinuousImageItemSource?.Count == 1 &&
        ReferenceEquals(survivingContinuousItem,
            GetImageItem(vm.ContinuousImageItemSource[0], "remaining continuous item")) &&
        survivingContinuousItem.ThumbnailData is { Length: 3 } &&
        survivingContinuousItem.FilePath == "geometry-delete-2.jpg",
    "deleting in continuous mode must retain the remaining source and thumbnail state");
vm.ContinuousDisplayRefreshRequested -= refreshContinuousAfterDelete;
vm.DisplayMode = ImageDisplayMode.Paged;
Console.WriteLine("PASS continuous geometry coordinator publishes current work and rejects stale work");

SetDisplayFiles(vm, ["selection-1.jpg", "selection-2.jpg", "selection-3.jpg"]);
vm.Images = new([new ImageViewItem { FilePath = "selection-1.jpg" }]);
vm.ReplaceSelectedFiles(["selection-2.jpg", "selection-3.jpg"]);
Require(vm.SelectedFilePaths.Count == 2 && !vm.Images[0].IsSelected,
    "path selection must not require the selected item to be materialized on the current page");
vm.Images = new([new ImageViewItem { FilePath = "selection-2.jpg" }]);
vm.ApplySelectionToRealizedItems();
Require(vm.Images[0].IsSelected && vm.GetSelectedRealizedItems().Count == 1,
    "path selection must project onto a newly realized page item");
Console.WriteLine("PASS path selection persists independently from realized page items");

SetFiles(vm, Enumerable.Range(0, 401).Select(i => $"image{i}.jpg").Append("clip.mp4").ToList());
vm.DisplayFilter = new("image");
Require(await Publish(vm), "publish type filter");
Paging(vm);
Require(vm.ActiveFileList.Count == 401 && vm.TotalPages == 3, "filtered count must drive paging");
Require(vm.DisplayFilterSourceCount == 402, "summary denominator must be unfiltered source");
Console.WriteLine("PASS type filtering drives published list and page count");

SetFiles(vm, ["second.mp4", "second.png"]);
Require(await Publish(vm), "publish folder replacement");
Require(vm.ActiveFileList.SequenceEqual(new[] { "second.png" }), "folder change must preserve criteria and replace snapshot");
vm.IsShowingSearchResult = true;
search.SearchResultFiles = ["rank2.png", "skip.mp4", "rank1.jpg"];
Require(await Publish(vm), "publish search");
Require(vm.ActiveFileList.SequenceEqual(new[] { "rank2.png", "rank1.jpg" }), "search rank order must be preserved");
vm.IsShowingSearchResult = false;
Require(await Publish(vm), "return from search");
Require(vm.ActiveFileList.SequenceEqual(new[] { "second.png" }), "back must rebuild from folder source");
Console.WriteLine("PASS source replacement and search return retain criteria and ranking");

var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
fake.Load = async paths => { entered.TrySetResult(); await release.Task; return paths.ToDictionary(p => p, _ => (1920, 1080)); };
SetFiles(vm, ["stale.jpg"]);
vm.DisplayFilter = new(null, MediaOrientation.Landscape);
var old = Publish(vm);
await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
SetFiles(vm, ["latest.mp4", "ignored.jpg"]);
vm.DisplayFilter = new("video");
Require(await Publish(vm), "new request");
release.TrySetResult();
Require(!await old, "cancelled request must not publish");
Require(vm.ActiveFileList.SequenceEqual(new[] { "latest.mp4" }), "old request must not overwrite latest source/options");
Require(!vm.IsDisplayFilterBusy, "latest request must clear busy state");
Console.WriteLine("PASS deterministic overlapping requests publish only latest result");

fake.Load = paths => Task.FromResult(new Dictionary<string, (int, int)>());
vm.DisplayFilter = new("image");
SetFiles(vm, ["only-video.mp4"]);
Require(await Publish(vm), "empty filtered result");
Paging(vm);
Require(vm.TotalPages == 0 && vm.IsDisplayFilterEmpty, "zero matches clear pages and expose reset state");
vm.DisplayFilter = new();
Require(await Publish(vm), "reset filter");
Require(vm.ActiveFileList.SequenceEqual(new[] { "only-video.mp4" }), "reset restores full supported source");
Console.WriteLine("PASS empty result and reset restore consistent state");
// Simulate a reset whose default-options publication is queued while the old snapshot is still visible.
SetFiles(vm, ["keep.jpg", "delete.mp4"]);
vm.DisplayFilter = new("video");
Require(await Publish(vm), "initial restricted snapshot");
vm.DisplayFilter = new();
vm.IsDisplayFilterBusy = true;
await vm.RemoveFilesFromViewAsync(new HashSet<string>(new[] { "delete.mp4" }, StringComparer.OrdinalIgnoreCase));
Require(vm.ActiveFileList.SequenceEqual(new[] { "keep.jpg" }) && vm.DisplayFilterSourceCount == 1 && !vm.IsDisplayFilterBusy,
    "delete during pending reset must complete publication and clear busy state");
Console.WriteLine("PASS delete reconciles a pending reset publication");

await VerifyStableFilteredPagedDeletionAsync();

var crossFolderFiles = new List<string>
{
    Path.Combine("B", "m.jpg"),
    Path.Combine("A", "z.jpg"),
    Path.Combine("B", "b.jpg"),
    Path.Combine("A", "a.jpg")
};
var allFilesSorted = crossFolderFiles.ToList();
await SortFiles(vm, allFilesSorted, ImageSortOrder.FileNameAsc, true, ImageSortScope.AllFiles);
Require(allFilesSorted.Select(Path.GetFileName).SequenceEqual(new[] { "a.jpg", "b.jpg", "m.jpg", "z.jpg" }),
    "all-files sorting must compare files across folder boundaries");
var folderGroupedSorted = crossFolderFiles.ToList();
await SortFiles(vm, folderGroupedSorted, ImageSortOrder.FileNameAsc, true, ImageSortScope.FolderGrouped);
Require(folderGroupedSorted.SequenceEqual(new[]
{
    Path.Combine("A", "a.jpg"),
    Path.Combine("A", "z.jpg"),
    Path.Combine("B", "b.jpg"),
    Path.Combine("B", "m.jpg")
}), "folder-grouped sorting must keep each directory together");
Require(new AppSettings().ImageSortScope == "FolderGrouped",
    "existing users must retain folder-grouped sorting by default");
vm.CurrentSortScope = ImageSortScope.AllFiles;
vm.CurrentSortOrder = ImageSortOrder.ModifiedDesc;
Require(vm.SortMenuHeader == "排序：修改时间 ↓" && vm.IsAllFilesSortScope &&
        vm.IsSortByModified && vm.IsSortDescending,
    "sort menu state must expose scope, field, direction, and dynamic header consistently");
var metaCache = (Dictionary<string, ImageMeta>)typeof(MainWindowViewModel)
    .GetField("_metaCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)!;
metaCache["known.jpg"] = new ImageMeta { FilePath = "known.jpg", Width = 100, Height = 100 };
var resolutionSorted = new List<string> { "unknown.mp4", "known.jpg" };
await SortFiles(vm, resolutionSorted, ImageSortOrder.ResolutionAsc, true, ImageSortScope.AllFiles);
Require(resolutionSorted.SequenceEqual(new[] { "known.jpg", "unknown.mp4" }),
    "unknown dimensions must remain last even in ascending order");
vm.AppSettings = new AppSettings { ImageSortScope = "999", ImageSortOrder = "999" };
vm.SyncUISettingsFromAppData();
Require(vm.CurrentSortScope == ImageSortScope.FolderGrouped &&
        vm.CurrentSortOrder == ImageSortOrder.FileNameAsc,
    "invalid persisted sort enum values must fall back to compatible defaults");
Console.WriteLine("PASS all-files and folder-grouped sort scopes");

var gatedSettings = new GatedSettingsRepository();
var raceSearch = new TagSearchEngine(repository, messenger, ImagePaging.Default);
var raceDispatcher = new ImmediateDispatcher();
var raceVm = new MainWindowViewModel(
    gatedSettings,
    repository,
    cache,
    page,
    messenger,
    raceDispatcher,
    new SearchWorkspaceViewModel(raceSearch, messenger, raceDispatcher),
    new FolderSidebarViewModel(null!, repository, cache, raceDispatcher),
    new BackgroundTaskCenterViewModel(null!, messenger, raceDispatcher))
{
    CurrentSortScope = ImageSortScope.AllFiles
};
SetFiles(raceVm, ["a.jpg", "b.jpg"]);
var metadataRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
fake.NextSortMetadataGate = metadataRelease;
var olderSort = raceVm.SortImagesAsync(ImageSortOrder.FileNameAsc);
await gatedSettings.FirstSaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
var latestSort = raceVm.SortImagesAsync(ImageSortOrder.FileNameDesc);
await gatedSettings.SecondSaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
gatedSettings.ReleaseSecondSave.TrySetResult();
await fake.SortMetadataEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
gatedSettings.ReleaseFirstSave.TrySetResult();
metadataRelease.TrySetResult();
await Task.WhenAll(olderSort, latestSort).WaitAsync(TimeSpan.FromSeconds(5));
Require(raceVm.ActiveFileList.SequenceEqual(new[] { "b.jpg", "a.jpg" }),
    "overlapping sort requests must publish the last user-selected order");
Console.WriteLine("PASS overlapping sort requests publish latest selection");

var recursiveSmall = Path.Combine("sub", "a-small.jpg");
var recursiveLarge = Path.Combine("sub", "z-large.jpg");
SetFiles(raceVm, ["main.jpg"]);
raceSearch.SearchResultFiles = [recursiveSmall, recursiveLarge];
fake.SortMetadataByPath[recursiveSmall] = new ImageSortMetadata(recursiveSmall, 10, 1, 100, 100);
fake.SortMetadataByPath[recursiveLarge] = new ImageSortMetadata(recursiveLarge, 100, 1, 100, 100);
await raceVm.SortImagesAsync(ImageSortOrder.FileSizeDesc);
Require(raceSearch.SearchResultFiles.SequenceEqual(new[] { recursiveLarge, recursiveSmall }),
    "recursive Tag results outside the visible file snapshot must load their missing sort metadata");
var high = "high.jpg";
var edited = "edited.png";
var unrated = "unrated.mp4";
var equal = "equal.wav";
var low = "low.jpg";
SetFiles(raceVm, [high, edited, unrated, equal, low]);
raceSearch.SearchResultFiles = [];
fake.SortMetadataByPath[high] = new(high, 10, 1, 100, 100, 4);
fake.SortMetadataByPath[edited] = new(edited, 10, 1, 100, 100, 5);
fake.SortMetadataByPath[equal] = new(equal, 10, 1, 100, 100, 4);
fake.SortMetadataByPath[low] = new(low, 10, 1, 100, 100, 3);
var ratingFilter = new DisplayFilterOptions(PersonalRatingGreaterThan: 3);
await raceVm.ApplyDisplayFilterAsync(ratingFilter);
await raceVm.SortImagesAsync(ImageSortOrder.PersonalRatingDesc);
Require(raceVm.ActiveFileList.SequenceEqual(new[] { edited, equal, high }),
    "personal rating desc must sort high scores first and ties by file name");
fake.SortMetadataByPath[edited] = fake.SortMetadataByPath[edited] with { PersonalRating = 2 };
typeof(MainWindowViewModel).GetMethod("InvalidateFileSortSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
    .Invoke(raceVm, null);
Require(raceVm.ActiveFileList.SequenceEqual(new[] { edited, equal, high }),
    "invalidating ratings after saving must keep published membership and order");
await raceVm.SortImagesAsync(ImageSortOrder.PersonalRatingAsc);
Require(raceVm.ActiveFileList.SequenceEqual(new[] { edited, equal, high }),
    "sorting by updated scores must keep members admitted by the last filter");
await raceVm.ApplyDisplayFilterAsync(ratingFilter);
Require(raceVm.ActiveFileList.SequenceEqual(new[] { equal, high }),
    "reapplying an identical rating filter must use updated scores and preserve source order");
var publishedRatings = raceVm.ActiveFileList;
fake.PersonalRatingError = new IOException("rating read failed");
await raceVm.ApplyDisplayFilterAsync(new(PersonalRatingGreaterThan: 1));
Require(ReferenceEquals(publishedRatings, raceVm.ActiveFileList) && raceVm.DisplayFilter == ratingFilter &&
    raceVm.StatusText.Contains("rating read failed"),
    "a rating read failure must retain the previous criteria and published list and surface the error");
fake.PersonalRatingError = null;
SetFiles(raceVm, [high, edited, unrated, equal, low, "new.jpg"]);
fake.SortMetadataByPath[high] = fake.SortMetadataByPath[high] with { PersonalRating = null };
fake.SortMetadataByPath["new.jpg"] = new("new.jpg", 10, 1, 100, 100, 5);
Require(await Publish(raceVm) && raceVm.ActiveFileList.SequenceEqual(new[] { high, equal, "new.jpg" }),
    "a rescan on the same source must add a rating decision only for new paths");
await raceVm.ResetDisplayFilterAsync();
await raceVm.SortImagesAsync(ImageSortOrder.PersonalRatingAsc);
Require(raceVm.ActiveFileList.SequenceEqual(new[] { edited, low, equal, "new.jpg", high, unrated }),
    "ascending rating order must keep unrated items last and name-sort them");
await raceVm.SortImagesAsync(ImageSortOrder.PersonalRatingDesc);
Require(raceVm.ActiveFileList.SequenceEqual(new[] { "new.jpg", equal, low, edited, high, unrated }),
    "descending rating order must keep unrated items last and name-sort them");
var groupedRatingPaths = new[]
{
    Path.Combine("A", "z.jpg"), Path.Combine("A", "a.jpg"),
    Path.Combine("B", "a.jpg"), Path.Combine("B", "unknown.jpg"),
};
fake.SortMetadataByPath[groupedRatingPaths[0]] = new(groupedRatingPaths[0], 10, 1, 100, 100, 1);
fake.SortMetadataByPath[groupedRatingPaths[1]] = new(groupedRatingPaths[1], 10, 1, 100, 100, 4);
fake.SortMetadataByPath[groupedRatingPaths[2]] = new(groupedRatingPaths[2], 10, 1, 100, 100, 5);
var groupedRatingSort = groupedRatingPaths.ToList();
await SortFiles(raceVm, groupedRatingSort, ImageSortOrder.PersonalRatingDesc, true, ImageSortScope.FolderGrouped);
Require(groupedRatingSort.SequenceEqual(new[] { groupedRatingPaths[1], groupedRatingPaths[0], groupedRatingPaths[2], groupedRatingPaths[3] }),
    "folder-grouped rating sort must preserve groups and apply rating direction within them");
Console.WriteLine("PASS personal rating sorting, snapshot filtering, rescan and read failure");

raceSearch.SearchResultFiles = [high, edited];
raceVm.CurrentSortOrder = ImageSortOrder.PersonalRatingDesc;
typeof(MainWindowViewModel).GetMethod("InvalidateFileSortSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
    .Invoke(raceVm, null);
fake.SortMetadataEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
var tagRatingMetadataRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
fake.NextSortMetadataGate = tagRatingMetadataRelease;
var tagSort = (Task)typeof(MainWindowViewModel).GetMethod("ApplyTagSearchDisplayAsync",
    BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(raceVm, null)!;
await fake.SortMetadataEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
fake.SortMetadataByPath[high] = fake.SortMetadataByPath[high] with { PersonalRating = 5 };
typeof(MainWindowViewModel).GetMethod("InvalidateFileSortSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
    .Invoke(raceVm, null);
tagRatingMetadataRelease.SetResult();
await tagSort.WaitAsync(TimeSpan.FromSeconds(5));
Require(raceVm.ActiveFileList.SequenceEqual(new[] { high, edited }),
    "Tag results must retry sorting if a rating is saved while older sort metadata is loading");
Console.WriteLine("PASS Tag result sorting rejects metadata superseded by a rating save");
raceVm.ShutdownBackgroundWork();
Console.WriteLine("PASS recursive Tag result sorting fills snapshot metadata gaps");

var perfEntries = Enumerable.Range(0, 100_000)
    .Select(index => new FileSortEntry(
        $@"C:\perf\{index % 100:D3}\image-{index:D06}.jpg",
        $"image-{index:D06}.jpg",
        $@"C:\perf\{index % 100:D3}",
        index + 1,
        10_000_000L + index,
        100 + index % 17,
        100 + index % 13,
        (100 + index % 17L) * (100 + index % 13L),
        FileSortKnownFields.FileSize | FileSortKnownFields.LastWriteTicks | FileSortKnownFields.Resolution))
    .ToArray();
var perfSnapshot = new FileSortSnapshot(@"C:\perf", recursive: true, 1, perfEntries);
var unfilteredSource = perfEntries.Take(100).Select(entry => entry.Path).ToList();
SetFiles(vm, unfilteredSource);
vm.DisplayFilter = new DisplayFilterOptions();
vm.IsShowingSearchResult = false;
Require(await Publish(vm) && ReferenceEquals(vm.ActiveFileList, unfilteredSource),
    "publishing without an active display filter must reuse the source list");
var publishAllFiles = typeof(MainWindowViewModel).GetMethod(
    "PublishAllFiles",
    BindingFlags.NonPublic | BindingFlags.Instance,
    binder: null,
    types: [typeof(List<string>), typeof(FileSortSnapshot), typeof(bool)],
    modifiers: null);
Require(publishAllFiles is not null,
    "sorting publication must distinguish a reorder from a file-list content mutation");
typeof(MainWindowViewModel).GetField("_allFiles", BindingFlags.NonPublic | BindingFlags.Instance)!
    .SetValue(vm, perfEntries.Select(entry => entry.Path).ToList());
typeof(MainWindowViewModel).GetField("_fileListMutationVersion", BindingFlags.NonPublic | BindingFlags.Instance)!
    .SetValue(vm, 1);
typeof(MainWindowViewModel).GetField("_fileSortSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
    .SetValue(vm, perfSnapshot);
publishAllFiles!.Invoke(vm, [perfEntries.Reverse().Select(entry => entry.Path).ToList(), perfSnapshot, false]);
Require((int)typeof(MainWindowViewModel)
        .GetField("_fileListMutationVersion", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)! == 1 &&
        ReferenceEquals(typeof(MainWindowViewModel)
            .GetField("_fileSortSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm), perfSnapshot),
    "reordering the same file content must preserve its mutation version and sorting snapshot instance");
var shuffledPaths = perfEntries.Select(entry => entry.Path).ToArray();
var random = new Random(20261002);
random.Shuffle(shuffledPaths);
var sortOrders = Enum.GetValues<ImageSortOrder>();
var sortTimings = new List<long>();
foreach (var folderGrouped in new[] { false, true })
{
    foreach (var sortOrder in sortOrders)
    {
        var perfStopwatch = Stopwatch.StartNew();
        var perfSorted = perfSnapshot.SortPaths(shuffledPaths, sortOrder, folderGrouped);
        perfStopwatch.Stop();
        sortTimings.Add(perfStopwatch.ElapsedMilliseconds);
        Require(perfSorted.Count == 100_000,
            "100k deterministic snapshot sort must preserve every path");
        for (var index = 1; index < perfSorted.Count; index++)
        {
            Require(FileSortComparer.Compare(
                    perfSnapshot.EntriesByPath[perfSorted[index - 1]],
                    perfSnapshot.EntriesByPath[perfSorted[index]],
                    sortOrder,
                    folderGrouped) <= 0,
                $"100k {sortOrder} folderGrouped={folderGrouped} sort is not ordered at {index}");
        }
    }
}
sortTimings.Sort();
var sortP95 = sortTimings[(int)Math.Ceiling(sortTimings.Count * 0.95) - 1];
Console.WriteLine($"PASS 100k pure-memory matrix runs={sortTimings.Count} median_ms={sortTimings[sortTimings.Count / 2]} p95_ms={sortP95} max_ms={sortTimings[^1]}");

var unknownEntry = FileSortEntry.Unknown(@"C:\perf\unknown.jpg");
var knownEntry = perfEntries[0];
var unknownSnapshot = new FileSortSnapshot(@"C:\perf", true, 1, [unknownEntry, knownEntry]);
foreach (var order in new[]
         {
             ImageSortOrder.ModifiedAsc, ImageSortOrder.ModifiedDesc,
             ImageSortOrder.FileSizeAsc, ImageSortOrder.FileSizeDesc,
             ImageSortOrder.ResolutionAsc, ImageSortOrder.ResolutionDesc
         })
{
    Require(unknownSnapshot.SortPaths([unknownEntry.Path, knownEntry.Path], order, false)[0] == knownEntry.Path,
        $"{order} must keep unknown metadata last");
}

var groupedKnownA = knownEntry with { Path = @"C:\perf\A\known.jpg", Directory = @"C:\perf\A" };
var groupedUnknownA = FileSortEntry.Unknown(@"C:\perf\A\unknown.jpg");
var groupedKnownB = knownEntry with { Path = @"C:\perf\B\known.jpg", Directory = @"C:\perf\B" };
var groupedUnknownSnapshot = new FileSortSnapshot(
    @"C:\perf", true, 1, [groupedUnknownA, groupedKnownB, groupedKnownA]);
Require(groupedUnknownSnapshot.SortPaths(
        [groupedUnknownA.Path, groupedKnownB.Path, groupedKnownA.Path],
        ImageSortOrder.FileSizeAsc,
        folderGrouped: true).SequenceEqual([groupedKnownA.Path, groupedUnknownA.Path, groupedKnownB.Path]),
    "folder-grouped metric sorting must keep directories intact and place unknown values last within each group");

using var cancelSort = new CancellationTokenSource(TimeSpan.FromMilliseconds(5));
var cancelStopwatch = Stopwatch.StartNew();
try
{
    perfSnapshot.SortPaths(shuffledPaths, ImageSortOrder.FileNameAsc, true, cancelSort.Token);
    throw new InvalidOperationException("an in-flight stale sort must observe cancellation");
}
catch (OperationCanceledException) when (cancelSort.IsCancellationRequested) { }
cancelStopwatch.Stop();
Require(cancelStopwatch.Elapsed < TimeSpan.FromMilliseconds(500),
    "a superseded 100k sort must stop promptly");
Console.WriteLine($"PASS 100k sort cancellation elapsed_ms={cancelStopwatch.ElapsedMilliseconds}");

var knownGeometryDimensions = perfEntries.ToDictionary(
    entry => entry.Path,
    entry => (entry.Width, entry.Height),
    StringComparer.OrdinalIgnoreCase);
var geometryLoaderCalls = 0;
var geometryStopwatch = Stopwatch.StartNew();
var knownGeometry = await geometryBuilder.BuildAsync(
    shuffledPaths,
    ImageDisplayGeometryOptions.Default,
    (_, _) =>
    {
        geometryLoaderCalls++;
        return Task.FromResult(new Dictionary<string, (int Width, int Height)>());
    },
    CancellationToken.None,
    knownGeometryDimensions);
geometryStopwatch.Stop();
Require(knownGeometry.GeometryIndex.Count == 100_000 && geometryLoaderCalls == 0,
    "100k continuous geometry with known dimensions must not query dimensions again");
Console.WriteLine($"PASS 100k continuous geometry known-dimension reuse elapsed_ms={geometryStopwatch.ElapsedMilliseconds} loader_calls={geometryLoaderCalls}");
Console.WriteLine("All 11 display-filter integration groups passed.");

static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
static byte[] CreateTestJpeg(int width = 8, int height = 6)
{
    using var surface = SKSurface.Create(new SKImageInfo(width, height));
    surface.Canvas.Clear(SKColors.CornflowerBlue);
    using var image = surface.Snapshot();
    using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85);
    return encoded.ToArray();
}
static void RequireThrows<TException>(Action action, string message) where TException : Exception
{
    try { action(); }
    catch (TException) { return; }
    throw new InvalidOperationException(message);
}
static async Task VerifyStableFilteredPagedDeletionAsync()
{
    var directory = Path.Combine(Path.GetTempPath(), "ImageManager-FilteredDeletion-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var messenger = new WeakReferenceMessenger();
        var repository = DispatchProxy.Create<IImageMetaRepository, MetadataProxy>();
        var fake = (MetadataProxy)(object)repository;
        var thumbnail = CreateTestJpeg();
        var processorFactory = new TestMusicProcessorFactory(thumbnail);
        var cache = new ThumbnailCacheService(processorFactory, Path.Combine(directory, "cache"));
        var page = new PageManager(cache, null!, dispatcher: new ImmediateDispatcher()) { PageSize = ImagePaging.Min };
        var search = new TagSearchEngine(repository, messenger, page.PageSize);
        var d = new ImmediateDispatcher();
        var vm = new MainWindowViewModel(
            null!,
            repository,
            cache,
            page,
            messenger,
            d,
            new SearchWorkspaceViewModel(search, messenger, d),
            new FolderSidebarViewModel(null!, repository, cache, d),
            new BackgroundTaskCenterViewModel(null!, messenger, d));
        var photos = Enumerable.Range(0, page.PageSize + 1)
            .Select(index => Path.Combine(directory, $"landscape-{index:D3}.jpg"))
            .ToArray();
        var hiddenPortrait = Path.Combine(directory, "portrait.jpg");
        var hiddenUnknown = Path.Combine(directory, "unknown.mp4");
        var source = photos.Take(page.PageSize).Append(hiddenPortrait).Append(hiddenUnknown).Append(photos[^1]);
        await File.WriteAllBytesAsync(photos[^1], thumbnail);
        var dimensionReads = 0;
        fake.Load = paths =>
        {
            Interlocked.Increment(ref dimensionReads);
            return Task.FromResult(paths.Where(path => path != hiddenUnknown)
                .ToDictionary(path => path, path => path == hiddenPortrait ? (600, 800) : (800, 600)));
        };
        var filter = new DisplayFilterOptions(Orientation: MediaOrientation.Landscape, IncludeUnknownDimensions: false);
        SetFiles(vm, source.ToList());
        vm.DisplayFilter = filter;
        Require(await Publish(vm), "publish a stable landscape filter before deleting");
        Paging(vm);
        Require(vm.ActiveFileList.SequenceEqual(photos) && vm.DisplayFilterUnknownCount == 1 && vm.TotalPages == 2,
            "fixture must exclude portrait and unknown files, while counting the unknown file");

        vm.Images = new(photos.Take(page.PageSize).Select(path => new ImageViewItem
        {
            FilePath = path,
            FileName = Path.GetFileName(path),
            ThumbnailData = thumbnail,
            IsLoaded = true,
            Width = 800,
            Height = 600
        }));
        var visibleItems = vm.Images;
        var deleted = photos[1];
        var survivors = visibleItems.Where(item => item.FilePath != deleted).ToArray();
        var selectedSurvivor = survivors[1];
        vm.ReplaceSelectedFiles([deleted, selectedSurvivor.FilePath]);
        var readCountBeforeDelete = dimensionReads;
        var pageChanges = 0;
        page.PageChanged += _ => pageChanges++;

        await vm.RemoveFilesFromViewAsync(new HashSet<string>([deleted], StringComparer.OrdinalIgnoreCase));

        Require(pageChanges == 0 && ReferenceEquals(vm.Images, visibleItems),
            "stable filtered deletion must update the displayed page in place");
        var remainingPhotos = photos.Where(path => path != deleted).ToArray();
        Require(vm.Images.Select(item => item.FilePath).SequenceEqual(remainingPhotos),
            "filtered deletion must fill the page with the next matching item in order");
        Require(vm.Images.Take(survivors.Length).SequenceEqual(survivors, ReferenceEqualityComparer.Instance) &&
                survivors.All(item => ReferenceEquals(item.ThumbnailData, thumbnail) && item.IsLoaded),
            "filtered deletion must retain each surviving card and its loaded thumbnail bytes");
        Require(processorFactory.CoverReads == 1 && vm.Images[^1].ThumbnailData is { Length: > 0 },
            "only the item filling the gap should require thumbnail extraction");
        Require(vm.CurrentPage == 0 && vm.TotalPages == 1 && vm.DisplayFilter == filter &&
                vm.DisplayFilterSourceCount == remainingPhotos.Length + 2 && vm.DisplayFilterUnknownCount == 1 &&
                vm.SelectedFilePaths.SequenceEqual([selectedSurvivor.FilePath]) && selectedSurvivor.IsSelected,
            "filtered deletion must keep the page, filter, selection and counts consistent");

        await vm.RemoveFilesFromViewAsync(new HashSet<string>([hiddenUnknown], StringComparer.OrdinalIgnoreCase));
        Require(vm.DisplayFilterSourceCount == remainingPhotos.Length + 1 && vm.DisplayFilterUnknownCount == 0 &&
                vm.Images.Select(item => item.FilePath).SequenceEqual(remainingPhotos) &&
                pageChanges == 0 && dimensionReads == readCountBeforeDelete,
            "deleting an excluded unknown file must update counts without loading metadata or replacing the page");

        await vm.RemoveFilesFromViewAsync(remainingPhotos.ToHashSet(StringComparer.OrdinalIgnoreCase));
        Require(vm.ActiveFileList.Count == 0 && vm.Images.Count == 0 && vm.CurrentPage == 0 &&
                vm.TotalPages == 0 && vm.IsDisplayFilterEmpty && vm.DisplayFilter == filter,
            "deleting all filtered results must show the empty state while keeping the filter");
        Console.WriteLine("PASS stable filtered deletion retains cards, fills the page in order and updates counts");

        SetFiles(vm, photos.ToList());
        Require(await Publish(vm), "publish two pages before deleting the sole item on the last page");
        Paging(vm);
        await vm.ShowPageAsync(1);
        Require(vm.CurrentPage == 1 && vm.Images.Select(item => item.FilePath).SequenceEqual([photos[^1]]),
            "fixture must display the last page with only one match");
        page.CancelCurrentLoads();

        await vm.RemoveFilesFromViewAsync(new HashSet<string>([photos[^1]], StringComparer.OrdinalIgnoreCase));
        Require(vm.CurrentPage == 0 && vm.TotalPages == 1 &&
                vm.Images.Select(item => item.FilePath).SequenceEqual(photos.Take(page.PageSize)),
            "deleting the final item on a filtered last page must show the complete preceding page in order");
        Console.WriteLine("PASS filtered last-page deletion displays the complete preceding page");
    }
    finally
    {
        try { Directory.Delete(directory, recursive: true); } catch { }
    }
}

static ImageViewItem GetImageItem(object? value, string message) =>
    value as ImageViewItem ?? throw new InvalidOperationException($"Expected ImageViewItem for {message}.");
static void SetFiles(MainWindowViewModel vm, List<string> files) => typeof(MainWindowViewModel).GetField("_allFiles", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, files);
static void SetDisplayFiles(MainWindowViewModel vm, List<string> files) => typeof(MainWindowViewModel).GetField("_displayFilteredFiles", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, files);
static void InvokePrivate(MainWindowViewModel vm, string methodName) => typeof(MainWindowViewModel).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, null);
static Task<bool> Publish(MainWindowViewModel vm) => (Task<bool>)typeof(MainWindowViewModel).GetMethod("UpdateDisplayFilterAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, [false])!;
static void Paging(MainWindowViewModel vm) => typeof(MainWindowViewModel).GetMethod("SetDisplayPaging", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, null);
static Task SortFiles(MainWindowViewModel vm, List<string> files, ImageSortOrder order, bool showAllSubfolders, ImageSortScope scope)
{
    var method = typeof(MainWindowViewModel).GetMethod("SortFilesAsync", BindingFlags.NonPublic | BindingFlags.Instance,
        binder: null, types: [typeof(List<string>), typeof(ImageSortOrder), typeof(bool), typeof(ImageSortScope),
            typeof(CancellationToken), typeof(MediaScopeSnapshot)], modifiers: null)
        ?? throw new MissingMethodException(nameof(MainWindowViewModel), "SortFilesAsync");
    return (Task)method.Invoke(vm, [files, order, showAllSubfolders, scope, CancellationToken.None, null])!;
}

public class MetadataProxy : DispatchProxy
{
    private TaskCompletionSource? _nextSortMetadataGate;
    public Exception? PersonalRatingError { get; set; }
    public Func<List<string>, Task<Dictionary<string, (int, int)>>> Load = _ => Task.FromResult(new Dictionary<string, (int, int)>());
    public Dictionary<string, ImageSortMetadata> SortMetadataByPath { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public TaskCompletionSource? NextSortMetadataGate
    {
        set => Volatile.Write(ref _nextSortMetadataGate, value);
    }
    public TaskCompletionSource SortMetadataEntered { get; set; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
    {
        "GetSortMetadataByFolderAsync" => Task.FromResult<IReadOnlyList<ImageSortMetadata>>(Array.Empty<ImageSortMetadata>()),
        "GetSortMetadataByPathsAsync" => GetSortMetadataAsync(
            (IReadOnlyCollection<string>)args![0]!, (CancellationToken)args[1]!),
        "GetPersonalRatingsByPathsAsync" => PersonalRatingError is { } error
            ? Task.FromException<Dictionary<string, int?>>(error)
            : Task.FromResult(((IReadOnlyCollection<string>)args![0]!).ToDictionary(path => path,
                path => SortMetadataByPath.TryGetValue(path, out var metadata) ? metadata.PersonalRating : null,
                StringComparer.OrdinalIgnoreCase)),
        "GetDimensionsByPathsAsync" => Load((List<string>)args![0]!),
        "GetTagMapByPathsAsync" => Task.FromResult(new Dictionary<string, List<string>>()),
        _ => throw new NotSupportedException(method.Name)
    };

    private async Task<IReadOnlyList<ImageSortMetadata>> GetSortMetadataAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken)
    {
        var metadata = paths.Where(SortMetadataByPath.ContainsKey)
            .Select(path => SortMetadataByPath[path])
            .ToArray();
        var gate = Interlocked.Exchange(ref _nextSortMetadataGate, null);
        if (gate is not null)
        {
            SortMetadataEntered.TrySetResult();
            await gate.Task;
            cancellationToken.ThrowIfCancellationRequested();
        }
        return metadata;
    }
}

public sealed class GatedSettingsRepository : ISettingsRepository
{
    private int _saveCallCount;
    public TaskCompletionSource FirstSaveEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SecondSaveEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseFirstSave { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseSecondSave { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<AppSettings> LoadAsync() => Task.FromResult(new AppSettings());

    public Task SaveAsync(AppSettings settings)
    {
        var call = Interlocked.Increment(ref _saveCallCount);
        if (call == 1)
        {
            FirstSaveEntered.TrySetResult();
            return ReleaseFirstSave.Task;
        }

        SecondSaveEntered.TrySetResult();
        return ReleaseSecondSave.Task;
    }
}

public class ImmediateDispatcher : IDispatcher
{
    public void Post(Action action) => action();
    public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    public Task InvokeAsync(Func<Task> callback) => callback();
    public Task<T> InvokeAsync<T>(Func<T> callback) => Task.FromResult(callback());
    public Task<T> InvokeAsync<T>(Func<Task<T>> callback) => callback();
}

public sealed class TestMusicProcessorFactory(byte[] artwork) : IMediaProcessorFactory
{
    public int CoverReads { get; private set; }
    public int NoArtworkReads { get; private set; }
    public int VideoProcessorAttempts { get; private set; }
    public string? MutateSourceOnce { get; set; }

    public IMediaProcessor GetProcessor(string filePath) => new TestMusicProcessor(this, artwork, filePath);

    private sealed class TestMusicProcessor(TestMusicProcessorFactory owner, byte[] artwork, string filePath) : IMediaProcessor
    {
        public bool CanHandle(string extension) => true;

        public Task<MediaResult?> ExtractThumbnailAsync(string path, int decodeWidth, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                owner.VideoProcessorAttempts++;
            if (filePath.Contains("no-artwork", StringComparison.OrdinalIgnoreCase))
            {
                owner.NoArtworkReads++;
                return Task.FromResult<MediaResult?>(new MediaResult { IsFinalWithoutThumbnail = true });
            }

            owner.CoverReads++;
            if (string.Equals(owner.MutateSourceOnce, path, StringComparison.OrdinalIgnoreCase))
            {
                owner.MutateSourceOnce = null;
                File.AppendAllText(path, " changed during extraction");
            }
            return Task.FromResult<MediaResult?>(new MediaResult
            {
                Data = artwork,
                Width = 8,
                Height = 6
            });
        }

        public (int Width, int Height) GetDimensions(string path) => (8, 6);
    }
}
