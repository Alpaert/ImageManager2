using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Search;
using ImageManager.Core.Catalog;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.App.Views;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Video;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

internal static class FolderCoverNativeChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run()
    {
        ImageManager.App.App.ApplyColors(dark: false);
        var root = Path.Combine(Path.GetTempPath(), "ImageManager-FolderCoverNative", Guid.NewGuid().ToString("N"));
        var sources = Directory.CreateDirectory(Path.Combine(root, "Pictures")).FullName;
        var album = Directory.CreateDirectory(Path.Combine(sources, "Album")).FullName;
        var descendant = Directory.CreateDirectory(Path.Combine(sources, "Descendant Only", "Subfolder")).FullName;
        var empty = Directory.CreateDirectory(Path.Combine(sources, "No Artwork")).FullName;
        var broken = Path.Combine(album, "00-broken.jpg");
        var video = Path.Combine(album, "clip.mp4");
        var music = Path.Combine(album, "track.mp3");
        var plainAudio = Path.Combine(empty, "track-without-art.mp3");
        var higherPriority = Path.Combine(album, "01-new.png");
        var nestedImage = Path.Combine(descendant, "nested.png");
        var artwork = Path.Combine(root, "embedded.jpg");
        if (Environment.GetEnvironmentVariable("IM2_FFMPEG_PATH") is { Length: > 0 } overridePath)
        {
            overridePath = Path.GetFullPath(overridePath);
            Require(File.Exists(overridePath), "IM2_FFMPEG_PATH does not point to an existing file.");
            typeof(FFmpegManager).GetField("_cachedPath", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, overridePath);
        }
        Console.WriteLine($"folderCoverFfmpeg={FFmpegManager.GetFFmpegPath()}");
        Console.WriteLine($"folderCoverArtifacts={root}");
        File.WriteAllText(broken, "invalid image");
        WriteImage(artwork, SKColors.Lime, SKEncodedImageFormat.Jpeg);
        WriteImage(nestedImage, SKColors.Blue);
        GenerateMedia("-f", "lavfi", "-i", "color=c=red:s=160x120:r=12:d=1",
            "-c:v", "mpeg4", "-pix_fmt", "yuv420p", video);
        GenerateMedia("-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-i", artwork,
            "-map", "0:a", "-map", "1:v", "-c:a", "libmp3lame", "-c:v", "copy",
            "-id3v2_version", "3", "-metadata:s:v", "title=Album cover",
            "-metadata:s:v", "comment=Cover (front)", "-disposition:v", "attached_pic", music);
        GenerateMedia("-f", "lavfi", "-i", "sine=frequency=330:duration=1", "-c:a", "libmp3lame", plainAudio);

        var factory = new DbContextFactory(Path.Combine(root, "acceptance.db"));
        using (var connection = factory.CreateConnection()) DatabaseInitializer.Initialize(connection);
        var repo = new ImageMetaRepository(factory);
        var folders = new FolderRepository(factory);
        var collections = new VirtualFolderRepository(factory);
        var tagRepo = new TagRepository(factory);
        using var settings = new SettingsRepository(factory);
        var dispatcher = new AvaloniaDispatcher();
        var messenger = new WeakReferenceMessenger();
        using var originalFrames = new VideoOriginalFrameCacheService(Path.Combine(root, "cache"));
        using var cache = new ThumbnailCacheService(new MediaProcessorFactory(originalFrames), Path.Combine(root, "cache"));
        using var page = new PageManager(cache, folders, metaRepo: repo, dispatcher: dispatcher);
        using var services = new ServiceCollection().AddSingleton(page).AddSingleton<IImageMetaRepository>(repo)
            .AddSingleton<ITagRepository>(tagRepo).BuildServiceProvider();
        typeof(ImageManager.App.App).GetProperty("Services")!.SetValue(null, services);
        typeof(ImageManager.App.App).GetProperty("UI")!.SetValue(null, dispatcher);
        var tags = new TagSearchEngine(repo, messenger, ImagePaging.Default);
        var vm = new MainWindowViewModel(
            settings,
            repo,
            cache,
            page,
            messenger,
            dispatcher,
            new SearchWorkspaceViewModel(tags, messenger, dispatcher),
            new FolderSidebarViewModel(folders, repo, cache, dispatcher, virtualFolderRepository: collections),
            new BackgroundTaskCenterViewModel(null!, messenger, dispatcher),
            tagRepo: tagRepo);
        vm.SyncUISettingsFromAppData();
        var window = new TestMainWindow
        {
            DataContext = vm, Width = 1300, Height = 850, ShowInTaskbar = false,
            Title = "ImageManager Folder Cover Acceptance"
        };
        vm.PropertyChanged += (PropertyChangedEventHandler)typeof(MainWindow).GetMethod("OnViewModelPropertyChanged", Private)!
            .CreateDelegate(typeof(PropertyChangedEventHandler), window);
        vm.DetailsPane.PropertyChanged += (PropertyChangedEventHandler)typeof(MainWindow).GetMethod("OnDetailPanePropertyChanged", Private)!
            .CreateDelegate(typeof(PropertyChangedEventHandler), window);
        vm.ContinuousDisplayRefreshRequested += (Func<int, Task>)typeof(MainWindow).GetMethod("ApplyDisplayModeAsync", Private)!
            .CreateDelegate(typeof(Func<int, Task>), window);
        try
        {
            window.Show();
            Wait(folders.AddAsync(sources), "register physical library");
            Wait(vm.RefreshFolderTreeAsync(), "physical tree");
            Wait(vm.LoadFolderAsync(sources), "open physical parent");
            Until(() => PhysicalCard(album) is { CoverMediaPath: var selected, HasThumbnail: true } && selected == video,
                "broken image falls back to an uncached video");
            var fallbackCards = new[] { Path.GetDirectoryName(descendant)!, empty };
            Until(() => fallbackCards.All(p => PhysicalCard(p) is { IsLoadingThumbnail: false }),
                "finish placeholder cards");
            Require(fallbackCards.All(p => PhysicalCard(p) is { CoverMediaPath: null, HasThumbnail: false }),
                "A nested image or an audio file without artwork became a cover.");
            Until(() => fallbackCards.All(p => window.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                .Any(icon => ReferenceEquals(icon.DataContext, PhysicalCard(p)) && icon.IsVisible && icon.Stroke != null && icon.Bounds.Width > 0)),
                "fallback folder icons are visible in the native layout");
            Select(PhysicalCard(album)!);
            Until(() => vm.DetailsPane.CurrentPath == album && HasColor(vm.DetailsPane.ThumbnailItem?.ThumbnailData, SKColors.Red),
                "physical card and detail display the same video source");
            Require(HasColor(PhysicalCard(album)!.ThumbnailData, SKColors.Red), "Expected actual red video frame.");
            Capture("local-video-and-placeholders");

            WriteImage(higherPriority, SKColors.Blue);
            Wait(vm.RefreshCurrentFolderFromDiskAsync("watcher"), "background refresh");
            Until(() => PhysicalCard(album) is { CoverMediaPath: var selected, HasThumbnail: true } && selected == video,
                "background update retains the video");
            RefreshMenu();
            Until(() => PhysicalCard(album) is { CoverMediaPath: var selected, HasThumbnail: true } && selected == higherPriority,
                "refresh menu selects the new picture");
            Select(PhysicalCard(album)!);
            Until(() => vm.DetailsPane.CurrentPath == album &&
                HasColor(vm.DetailsPane.ThumbnailItem?.ThumbnailData, SKColors.Blue),
                "detail reflects the refreshed picture source");
            File.Delete(higherPriority);
            Until(() => PhysicalCard(album) is { CoverMediaPath: null, HasThumbnail: false, IsLoadingThumbnail: false } &&
                vm.DetailsPane.CurrentPath == album && vm.DetailsPane.ThumbnailItem?.ThumbnailData is null,
                "external deletion clears both physical card and detail without selecting a fallback");
            Capture("local-source-deleted");

            // Current-folder details have no corresponding card; exercise the full-display refresh branch.
            Wait(vm.LoadFolderAsync(album), "enter album directly");
            vm.ReplaceSelectedFiles([]);
            vm.FocusDetailFolder(null);
            Until(() => vm.DetailsPane.CurrentPath == album && HasColor(vm.DetailsPane.ThumbnailItem?.ThumbnailData, SKColors.Red),
                "current directory without a card selects video");
            vm.ShowAllSubfolders = true;
            Wait(vm.RebuildFileListAsync(), "enable full display");
            WriteImage(higherPriority, SKColors.Blue);
            Wait(vm.RefreshCurrentFolderFromDiskAsync("watcher"), "full-display background update");
            Require(HasColor(vm.DetailsPane.ThumbnailItem?.ThumbnailData, SKColors.Red),
                "Full-display background update replaced frozen cover.");
            RefreshMenu();
            Until(() => vm.DetailsPane.CurrentPath == album && HasColor(vm.DetailsPane.ThumbnailItem?.ThumbnailData, SKColors.Blue),
                "full-display manual refresh reselects current folder cover");
            File.Delete(higherPriority);
            vm.ShowAllSubfolders = false;
            Wait(vm.LoadFolderAsync(sources), "restore parent before collection checks");

            var collectionRoot = Value(collections.CreateAsync(null, "Collection root"));
            var collection = Value(collections.CreateAsync(collectionRoot.Id, "Media"));
            var nestedOnly = Value(collections.CreateAsync(collectionRoot.Id, "Descendant Only"));
            var nestedCollection = Value(collections.CreateAsync(nestedOnly.Id, "Subcollection"));
            Wait(vm.AddToVirtualFolderAsync(collection.Id, Value(vm.ResolveMediaReferencesAsync([broken, video, music, plainAudio]))),
                "add mixed direct members");
            Wait(vm.AddToVirtualFolderAsync(nestedCollection.Id, Value(vm.ResolveMediaReferencesAsync([nestedImage]))),
                "add descendant collection image");
            Wait(vm.RefreshVirtualFolderTreeAsync(), "collection tree");
            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForVirtual(collectionRoot.Id)), "open collection parent");
            Until(() => CollectionCard(collection.Id) is { CoverMediaPath: var selected, HasThumbnail: true } && selected == video,
                "collection card reuses video on cache hit");
            Until(() => CollectionCard(nestedOnly.Id) is { IsLoadingThumbnail: false }, "finish descendant-only collection");
            Require(CollectionCard(nestedOnly.Id) is { CoverMediaPath: null, HasThumbnail: false },
                "Collection used a descendant-only image.");
            Select(CollectionCard(collection.Id)!);
            Until(() => vm.DetailsPane.IsVirtualFolder && HasColor(vm.DetailsPane.ThumbnailItem?.ThumbnailData, SKColors.Red),
                "collection card and detail display the same video");
            Capture("collection-video");

            var videoId = Value(repo.GetByPathAsync(video))!.Id;
            Remove(collection.Id, videoId);
            Until(() => CollectionCard(collection.Id) is { CoverMediaPath: null, HasThumbnail: false, IsLoadingThumbnail: false },
                "removing selected membership invalidates the card during the current cycle");
            Until(() => vm.DetailsPane.IsVirtualFolder && vm.DetailsPane.FileName == "Media" &&
                vm.DetailsPane.ThumbnailItem?.ThumbnailData is null, "selected collection detail clears its cover");
            Require(File.Exists(video), "Removing membership deleted the source video.");
            Capture("collection-invalidated");
            RefreshMenu();
            Until(() => CollectionCard(collection.Id) is { CoverMediaPath: var selected, HasThumbnail: true } && selected == music,
                "refresh skips the broken image and audio without artwork, selecting embedded cover");
            Require(HasColor(CollectionCard(collection.Id)!.ThumbnailData, SKColors.Lime),
                "Expected actual green embedded artwork.");
            Select(CollectionCard(collection.Id)!);
            Until(() => vm.DetailsPane.IsVirtualFolder && HasColor(vm.DetailsPane.ThumbnailItem?.ThumbnailData, SKColors.Lime),
                "collection details reuse selected embedded artwork");
            Capture("collection-audio");

            Remove(collection.Id, Value(repo.GetByPathAsync(music))!.Id);
            RefreshMenu();
            Until(() => CollectionCard(collection.Id) is { CoverMediaPath: null, HasThumbnail: false, IsLoadingThumbnail: false },
                "no usable direct source remains");
            Console.WriteLine("PASS native folder covers: actual video and embedded artwork, local and collection detail, direct scope, background refresh, explicit refresh, source deletion, and membership invalidation.");
        }
        finally
        {
            vm.ShutdownBackgroundWork();
            window.Close();
            SqliteConnection.ClearAllPools();
        }

        FolderViewItem? PhysicalCard(string path) => vm.FolderItems.FirstOrDefault(item => item.FolderPath == path);
        FolderViewItem? CollectionCard(long id) => vm.FolderItems.FirstOrDefault(item => item.VirtualFolderId == id);
        void Select(FolderViewItem item) => typeof(MainWindow).GetMethod("SelectFolderCard", Private)!.Invoke(window, [item]);
        void RefreshMenu() => typeof(MainWindow).GetMethod("MenuRefreshFolder_Click", Private)!
            .Invoke(window, [new MenuItem(), new RoutedEventArgs(MenuItem.ClickEvent)]);
        void Remove(long folderId, long mediaId)
        {
            var method = typeof(MainWindowViewModel).GetMethod("RemoveVirtualMembershipsAsync", Private)!;
            VirtualFolderMembership[] memberships = [new(folderId, mediaId)];
            Wait((Task)method.Invoke(vm, [folderId, false, memberships, CancellationToken.None])!, "remove direct membership");
        }

        T Value<T>(Task<T> task)
        {
            Wait(task, typeof(T).Name);
            return task.GetAwaiter().GetResult();
        }
        void Wait(Task task, string phase)
        {
            Until(() => task.IsCompleted, phase);
            task.GetAwaiter().GetResult();
        }
        void Until(Func<bool> predicate, string phase)
        {
            var watch = Stopwatch.StartNew();
            while (!predicate() && watch.Elapsed < TimeSpan.FromSeconds(25)) Pump();
            Require(predicate(), $"Timed out: {phase}; status={vm.StatusText}; cards=" +
                string.Join(", ", vm.FolderItems.Select(item => $"{item.DisplayName}/{item.CoverMediaPath}/{item.IsLoadingThumbnail}")));
            Pump();
        }
        void Pump()
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Background, Dispatcher.UIThread,
                (_, _) => frame.Continue = false);
            try { Dispatcher.UIThread.PushFrame(frame); }
            finally { timer.Stop(); }
            if (window.IsVisible) window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
        void Capture(string name)
        {
            Pump();
            using var capture = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height));
            capture.Render(window);
            var path = Path.Combine(root, name + ".png");
            capture.Save(path);
            Console.WriteLine($"folderCoverScreenshot={path}");
        }
    }

    private static bool HasColor(byte[]? data, SKColor expected)
    {
        if (data is not { Length: > 0 }) return false;
        using var bitmap = SKBitmap.Decode(data);
        if (bitmap == null) return false;
        var actual = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        return Math.Abs(actual.Red - expected.Red) < 25 && Math.Abs(actual.Green - expected.Green) < 25 &&
            Math.Abs(actual.Blue - expected.Blue) < 25;
    }

    private static void WriteImage(string path, SKColor color, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(160, 120);
        bitmap.Erase(color);
        using var encoded = bitmap.Encode(format, 95);
        using var file = File.Create(path);
        encoded.SaveTo(file);
    }

    private static void GenerateMedia(params string[] args)
    {
        var start = new ProcessStartInfo(FFmpegManager.GetFFmpegPath())
        {
            UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin" }.Concat(args))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("FFmpeg timed out generating the disposable media fixture.");
        }
        Require(process.ExitCode == 0, "FFmpeg fixture error: " + error.GetAwaiter().GetResult());
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
