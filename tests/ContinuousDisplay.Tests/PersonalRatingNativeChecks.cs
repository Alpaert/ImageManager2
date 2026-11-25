using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Controls;
using ImageManager.App.Helpers;
using ImageManager.App.Search;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.App.Views;
using ImageManager.App.Views.Settings;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

internal static class PersonalRatingNativeChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run(bool interactive)
    {
        var root = Path.Combine(Path.GetTempPath(), "ImageManager-PersonalRatingNative", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var paths = new[] { "A.png", "B.png", "C.png" }.Select(name => Path.Combine(root, name)).ToArray();
        var colors = new[] { SKColors.CadetBlue, SKColors.Coral, SKColors.OliveDrab };
        for (var i = 0; i < paths.Length; i++)
        {
            using var bitmap = new SKBitmap(480, 320);
            using (var canvas = new SKCanvas(bitmap)) canvas.Clear(colors[i]);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var file = File.Create(paths[i]);
            encoded.SaveTo(file);
        }
        var factory = new DbContextFactory(Path.Combine(root, "acceptance.db"));
        using (var connection = factory.CreateConnection()) DatabaseInitializer.Initialize(connection);
        var repo = new ImageMetaRepository(factory);
        var folders = new FolderRepository(factory);
        using var settings = new SettingsRepository(factory);
        var dispatcher = new AvaloniaDispatcher();
        var messenger = new WeakReferenceMessenger();
        using var cache = new ThumbnailCacheService(new MediaProcessorFactory(null!), Path.Combine(root, "cache"));
        using var page = new PageManager(cache, folders, metaRepo: repo, dispatcher: dispatcher);
        var tags = new TagSearchEngine(repo, messenger, ImagePaging.Default);
        using var services = new ServiceCollection().AddSingleton(page)
            .AddSingleton<IImageMetaRepository>(repo).AddSingleton<ITagRepository>(new TagRepository(factory))
            .BuildServiceProvider();
        typeof(ImageManager.App.App).GetProperty("Services")!.SetValue(null, services);
        typeof(ImageManager.App.App).GetProperty("UI")!.SetValue(null, dispatcher);
        var tagRepo = new TagRepository(factory);
        var vm = new MainWindowViewModel(
            settings,
            repo,
            cache,
            page,
            messenger,
            dispatcher,
            new SearchWorkspaceViewModel(tags, messenger, dispatcher),
            new FolderSidebarViewModel(folders, repo, cache, dispatcher),
            new BackgroundTaskCenterViewModel(null!, messenger, dispatcher),
            tagRepo: tagRepo);
        vm.AppSettings.ShowThumbnailPersonalRating = true;
        vm.SyncUISettingsFromAppData();
        typeof(MainWindowViewModel).GetField("_allFiles", PrivateInstance)!.SetValue(vm, paths.ToList());
        typeof(MainWindowViewModel).GetField("_displayFilteredFiles", PrivateInstance)!.SetValue(vm, paths.ToList());
        var window = new TestMainWindow
        {
            DataContext = vm, Width = 1250, Height = 800, ShowInTaskbar = interactive,
            Title = "ImageManager Personal Rating Acceptance (disposable library)"
        };
        vm.PropertyChanged += (PropertyChangedEventHandler)typeof(MainWindow)
            .GetMethod("OnViewModelPropertyChanged", PrivateInstance)!.CreateDelegate(typeof(PropertyChangedEventHandler), window);
        vm.DetailsPane.PropertyChanged += (PropertyChangedEventHandler)typeof(MainWindow)
            .GetMethod("OnDetailPanePropertyChanged", PrivateInstance)!.CreateDelegate(typeof(PropertyChangedEventHandler), window);
        vm.ContinuousDisplayRefreshRequested += (Func<int, Task>)typeof(MainWindow)
            .GetMethod("ApplyDisplayModeAsync", PrivateInstance)!.CreateDelegate(typeof(Func<int, Task>), window);
        try
        {
            window.Show();
            Wait(window, vm.ApplyDisplayFilterAsync(new()), "initial gallery");
            Rate(paths[0], 5);
            Rate(paths[1], 4);
            Rate(paths[2], 5);
            Wait(window, vm.SortImagesAsync(ImageSortOrder.PersonalRatingDesc), "descending rating sort");
            Wait(window, vm.ApplyDisplayFilterAsync(new(PersonalRatingGreaterThan: 3)), "rating filter");
            ExpectOrder(paths[0], paths[2], paths[1]);
            Select(paths[0]);
            Capture("initial-descending");

            if (interactive)
            {
                Console.WriteLine($"INTERACTIVE_READY root={root} database={Path.Combine(root, "acceptance.db")}");
                Console.WriteLine("A=5, B=4, C=5; filter >3; descending A,C,B. Change A to 2, sort ascending, reapply filter. Close window to exit.");
                while (window.IsVisible) Pump(window);
                return;
            }

            Rate(paths[0], 2);
            ExpectOrder(paths[0], paths[2], paths[1]);
            var sortRoot = window.GetLogicalDescendants().OfType<MenuItem>()
                .Single(item => item.Header?.ToString() == "排序与视图 ▾");
            sortRoot.IsSubMenuOpen = true;
            Pump(window);
            var ascending = sortRoot.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == "升序");
            Require(ascending.Command is IAsyncRelayCommand, "Ascending menu binding is missing.");
            Wait(window, ((IAsyncRelayCommand)ascending.Command!).ExecuteAsync(ascending.CommandParameter), "ascending menu command");
            sortRoot.IsSubMenuOpen = false;
            ExpectOrder(paths[0], paths[1], paths[2]);
            Capture("ascending-before-reapply");
            var filterBar = window.FindControl<DisplayFilterBar>("DisplayFiltersBarA")!;
            var filterButton = filterBar.FindControl<Button>("FilterButton")!;
            var filterFlyout = (Flyout)filterButton.Flyout!;
            filterFlyout.ShowAt(filterButton);
            Pump(window);
            var apply = ((Control)filterFlyout.Content!).GetLogicalDescendants().OfType<Button>()
                .Single(button => button.Content?.ToString() == "应用");
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(window, () => !vm.IsDisplayFilterBusy && vm.ActiveFileList.SequenceEqual(new[] { paths[1], paths[2] }), "filter flyout Apply click");
            ExpectOrder(paths[1], paths[2]);
            Capture("after-reapply");
            Wait(window, vm.ResetDisplayFilterAsync(), "reset before Tag dialog checks");
            Select(paths[0]);
            var tagTask = (Task)typeof(MainWindow).GetMethod("EditTagForItemAsync", PrivateInstance)!
                .Invoke(window, new object?[] { vm.Images.Single(item => item.FilePath == paths[0]), null })!;
            var tagWindow = AwaitTagWindow();
            var tagEditor = ((TagEditViewModel)tagWindow.DataContext!).RatingEditor!;
            WaitUntil(window, () => tagEditor.CanSetRating, "single Tag rating ready");
            var tagStar = tagWindow.GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is RatingStar { Score: 3 });
            Wait(window, ((IAsyncRelayCommand)tagStar.Command!).ExecuteAsync(tagStar.CommandParameter), "Tag star command");
            CancelTagWindow(tagWindow, tagTask);
            AssertPersisted(paths[0], 3);
            Require(vm.DetailsPane.RatingEditor!.Stars.Count(star => star.IsFilled) == 3, "Canceling Tag editor failed to preserve the committed preview score.");
            foreach (var path in paths)
            {
                Select(path);
                var clear = window.GetVisualDescendants().OfType<DetailPreviewPane>().Single()
                    .GetVisualDescendants().OfType<Button>().Single(button => button.Content?.ToString() == "清除评分");
                Wait(window, ((IAsyncRelayCommand)clear.Command!).ExecuteAsync(clear.CommandParameter), "preview clear command");
                AssertPersisted(path, null);
            }
            var batchTask = (Task)typeof(MainWindow).GetMethod("EditTagsForItemsAsync", PrivateInstance)!
                .Invoke(window, new object?[] { vm.Images.ToList() })!;
            var batchWindow = AwaitTagWindow();
            var batchEditor = ((TagEditViewModel)batchWindow.DataContext!).RatingEditor!;
            WaitUntil(window, () => batchEditor.CanSetRating, "batch Tag rating ready");
            var batchStar = batchWindow.GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is RatingStar { Score: 4 });
            Wait(window, ((IAsyncRelayCommand)batchStar.Command!).ExecuteAsync(batchStar.CommandParameter), "batch star command");
            Require(!batchEditor.CanSetRating && !batchEditor.CanClearRating, "Completed batch must disallow replacement and clear.");
            CancelTagWindow(batchWindow, batchTask);
            foreach (var path in paths) AssertPersisted(path, 4);
            Console.WriteLine($"PASS native preview/Tag/batch commands, Tag cancel, clear, SQLite, ascending menu, filter Apply, frozen membership; artifacts={root}");

            TagEditWindow AwaitTagWindow()
            {
                WaitUntil(window, () => window.OwnedWindows.OfType<TagEditWindow>().Any(), "Tag window opened");
                Pump(window);
                return window.OwnedWindows.OfType<TagEditWindow>().Single();
            }

            void CancelTagWindow(TagEditWindow dialog, Task task)
            {
                dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Content?.ToString() == "取消")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Wait(window, task, "Tag cancel");
            }

            void AssertPersisted(string path, int? expected)
            {
                var read = repo.GetPersonalRatingsByPathsAsync([path]);
                Wait(window, read, "read persisted rating");
                Require(read.Result[path] == expected, $"Unexpected committed rating for {Path.GetFileName(path)}.");
            }

            void Select(string path)
            {
                vm.ReplaceSelectedFiles([path]);
                WaitUntil(window, () => vm.DetailsPane.CurrentPath == path && vm.DetailsPane.RatingEditor is { CanSetRating: true }, "rating editor");
            }

            void Rate(string path, int score)
            {
                Select(path);
                var pane = window.GetVisualDescendants().OfType<DetailPreviewPane>().Single();
                var button = pane.GetVisualDescendants().OfType<Button>()
                    .Single(control => control.DataContext is RatingStar star && star.Score == score);
                Require(button.IsEnabled && button.Command?.CanExecute(button.CommandParameter) == true, "Star button is disabled.");
                // Invoke the command actually bound to the rendered star, with its bound parameter.
                button.Command!.Execute(button.CommandParameter);
                var editor = vm.DetailsPane.RatingEditor!;
                WaitUntil(window, () => !editor.IsSaving, "star save");
                Require(editor.ErrorText == null, editor.ErrorText ?? "Rating save failed.");
                var read = repo.GetPersonalRatingsByPathsAsync([path]);
                Wait(window, read, "read committed score");
                Require(read.Result[path] == score, "Rendered star command did not commit the expected SQLite value.");
            }

            void ExpectOrder(params string[] expected) => Require(vm.ActiveFileList.SequenceEqual(expected),
                $"Unexpected order: {string.Join(",", vm.ActiveFileList.Select(Path.GetFileName))}; status={vm.StatusText}");

            void Capture(string name)
            {
                Pump(window);
                using var capture = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height), new Vector(96, 96));
                capture.Render(window);
                var path = Path.Combine(root, name + ".png");
                capture.Save(path);
                Console.WriteLine($"ratingScreenshot={path}");
            }
        }
        finally
        {
            vm.ShutdownBackgroundWork();
            window.Close();
            SqliteConnection.ClearAllPools();
            // Keep the isolated fixture and captures for inspection; never touch the user's catalog.
        }
    }

    private static void Wait(Window window, Task task, string phase)
    {
        WaitUntil(window, () => task.IsCompleted, phase);
        task.GetAwaiter().GetResult();
    }

    private static void WaitUntil(Window window, Func<bool> done, string phase)
    {
        var watch = Stopwatch.StartNew();
        while (!done() && watch.Elapsed < TimeSpan.FromSeconds(20)) Pump(window);
        Require(done(), $"Timed out during {phase}.");
        Pump(window);
    }

    private static void Pump(Window window)
    {
        var dispatcher = Dispatcher.UIThread;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Background,
            dispatcher, (_, _) => frame.Continue = false);
        try { dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        if (window.IsVisible) window.UpdateLayout();
        dispatcher.RunJobs();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
