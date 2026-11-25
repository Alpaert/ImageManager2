using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Search;
using ImageManager.App.Services;
using ImageManager.Core.Catalog;
using ImageManager.App.ViewModels;
using ImageManager.App.Views;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

internal static class FolderNavigationShortcutNativeChecks
{
    public static void Run()
    {
        ImageManager.App.App.ApplyColors(dark: false);
        var fixture = Path.Combine(Path.GetTempPath(), "ImageManager-NavigationNative", Guid.NewGuid().ToString("N"));
        var root = Directory.CreateDirectory(Path.Combine(fixture, "Pictures")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(root, "Child")).FullName;
        var imagePath = Path.Combine(child, "tagged.png");
        using (var bitmap = new SKBitmap(64, 64))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.SteelBlue);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var image = File.Create(imagePath);
            encoded.SaveTo(image);
        }

        var factory = new DbContextFactory(Path.Combine(fixture, "fixture.db"));
        using (var connection = factory.CreateConnection()) DatabaseInitializer.Initialize(connection);
        var meta = new ImageMetaRepository(factory);
        var folders = new FolderRepository(factory);
        var collections = new VirtualFolderRepository(factory);
        var tags = new TagRepository(factory);
        using var settings = new SettingsRepository(factory);
        using var cache = new ThumbnailCacheService(new MediaProcessorFactory(null!), Path.Combine(fixture, "cache"));
        var dispatcher = new AvaloniaDispatcher();
        var messenger = new WeakReferenceMessenger();
        using var page = new PageManager(cache, folders, metaRepo: meta, dispatcher: dispatcher);
        var region = new FixedRegionSearch(imagePath);
        using var services = new ServiceCollection().AddSingleton(page).AddSingleton<IImageMetaRepository>(meta)
            .AddSingleton<ITagRepository>(tags).AddSingleton<IRegionSearchService>(region).BuildServiceProvider();
        typeof(ImageManager.App.App).GetProperty("Services")!.SetValue(null, services);
        typeof(ImageManager.App.App).GetProperty("UI")!.SetValue(null, dispatcher);
        var vm = new MainWindowViewModel(
            settings,
            meta,
            cache,
            page,
            messenger,
            dispatcher,
            new SearchWorkspaceViewModel(new TagSearchEngine(meta, messenger, ImagePaging.Default), messenger, dispatcher, regionSearchService: region),
            new FolderSidebarViewModel(folders, meta, cache, dispatcher, virtualFolderRepository: collections),
            new BackgroundTaskCenterViewModel(null!, messenger, dispatcher),
            tagRepo: tags);
        var window = new TestMainWindow { DataContext = vm, Width = 1200, Height = 800, ShowInTaskbar = false };
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        vm.PropertyChanged += (PropertyChangedEventHandler)typeof(MainWindow).GetMethod("OnViewModelPropertyChanged", privateInstance)!
            .CreateDelegate(typeof(PropertyChangedEventHandler), window);
        vm.ContinuousDisplayRefreshRequested += (Func<int, Task>)typeof(MainWindow).GetMethod("ApplyDisplayModeAsync", privateInstance)!
            .CreateDelegate(typeof(Func<int, Task>), window);

        try
        {
            window.Show();
            Wait(folders.AddAsync(root), "register local root");
            var top = Value(collections.CreateAsync(null, "Collection"));
            var nested = Value(collections.CreateAsync(top.Id, "Child Collection"));
            Wait(vm.RefreshFolderTreeAsync(), "load local tree");
            Wait(vm.RefreshVirtualFolderTreeAsync(), "load collection tree");
            Wait(vm.LoadFolderAsync(root), "open local root");
            var input = window.FindControl<Grid>("RootGrid")!;
            input.Focusable = true;

            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForVirtual(top.Id)), "open collection");
            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForPhysical(child)), "open local child");
            Press(input);
            Until(() => vm.CurrentLocation?.VirtualFolderId == top.Id, "Backspace from local to collection");
            Until(() => window.FindControl<ListBox>("LstVirtualFolders")!.SelectedItem is VirtualFolderTreeNode node &&
                node.Id == top.Id, "collection tree selection follows Backspace");
            Press(input);
            Until(() => vm.CurrentLocation?.PhysicalPath == root, "Backspace from collection to local");
            Until(() => window.FindControl<ListBox>("LstFolders")!.SelectedItem is FolderTreeNode node &&
                node.Path == root, "local tree selection follows Backspace");

            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForVirtual(top.Id)), "open collection for mouse history");
            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForPhysical(child)), "open local child for mouse history");
            PressSideButton(input, button: 2);
            Require(vm.CurrentLocation?.PhysicalPath == child, "The other mouse side button consumed history.");
            PressSideButton(input);
            Until(() => vm.CurrentLocation?.VirtualFolderId == top.Id, "native mouse Back from local to collection");
            Press(input, key: Key.BrowserBack);
            Until(() => vm.CurrentLocation?.PhysicalPath == root, "mapped BrowserBack from collection to local");

            Press(input, KeyModifiers.Alt);
            Require(vm.CurrentLocation?.PhysicalPath == root, "Up escaped the imported root.");

            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForPhysical(child)), "reopen local child");
            var breadcrumbs = window.FindControl<ImageManager.App.Controls.ResponsiveBreadcrumbBar>("FolderBreadcrumbBar")!;
            var crumb = breadcrumbs.GetVisualDescendants().OfType<Button>()
                .First(button => button.IsVisible && button.DataContext is FolderTreeNode node && node.Path == root);
            Press(crumb, KeyModifiers.Alt);
            Until(() => vm.CurrentLocation?.PhysicalPath == root, "Alt+Backspace goes to local parent");
            Press(input);
            Until(() => vm.CurrentLocation?.PhysicalPath == child, "Backspace undoes the parent visit");
            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForVirtual(nested.Id)), "open child collection");
            Press(input, KeyModifiers.Alt);
            Until(() => vm.CurrentLocation?.VirtualFolderId == top.Id, "Alt+Backspace goes to parent collection");
            Press(input);
            Until(() => vm.CurrentLocation?.VirtualFolderId == nested.Id, "Backspace returns to child collection");
            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForPhysical(child)), "open text-search location");

            var searchBox = window.FindControl<TextBox>("TxtTagSearchA")!;
            Require(searchBox.Focus(), "Search box could not take focus.");
            searchBox.Text = "fixturex";
            searchBox.CaretIndex = searchBox.Text.Length;
            Press(searchBox);
            Require(searchBox.Text == "fixture" && vm.CurrentLocation?.PhysicalPath == child,
                "Backspace must delete a character without navigating.");
            var folderInfo = Value(folders.GetByPathAsync(root))!;
            var imageId = Value(meta.UpsertAsync(new ImageMeta { FilePath = imagePath, FolderId = folderInfo.Id }));
            Wait(meta.SetTagsAsync(imageId, ["fixture"]), "add test tag");
            Wait(((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)vm.SearchByTagCommand).ExecuteAsync(null), "search by tag");
            Until(() => vm.IsShowingSearchResult && vm.ActiveFileList.Contains(imagePath), "show actual search results");
            Press(input);
            Press(input, KeyModifiers.Alt);
            PressSideButton(input);
            Require(vm.IsShowingSearchResult && vm.CurrentLocation?.PhysicalPath == child,
                "Shortcut intercepted search results.");
            Wait(vm.BackFromSearchCommand.ExecuteAsync(null), "exit using existing search command");
            Require(!vm.IsShowingSearchResult, "Existing search exit did not restore browsing.");

            vm.BeginRegionSearchSession(0);
            Wait(vm.QueueRegionSearchAsync(imagePath, null, RegionSearchMode.SimilarContent, immediate: true), "get region results");
            Until(() => vm.IsRegionSearchActive && vm.IsShowingSearchResult, "show region search results");
            Press(input);
            Press(input, KeyModifiers.Alt);
            PressSideButton(input);
            Require(vm.IsRegionSearchActive && vm.CurrentLocation?.PhysicalPath == child,
                "Shortcut intercepted region search.");
            Press(input, key: Key.Escape);
            Until(() => !vm.IsRegionSearchActive, "existing Escape exits region search");
            Press(input);
            Until(() => vm.CurrentLocation?.VirtualFolderId == nested.Id, "search views did not consume folder history");
            Console.WriteLine("PASS native shortcut routing: local/collection Backspace, mouse Back, mapped BrowserBack, both parents, search text deletion, Tag and region results, existing exit paths.");
        }
        finally
        {
            vm.ShutdownBackgroundWork();
            window.Close();
        }

        void Press(Control target, KeyModifiers modifiers = KeyModifiers.None, Key key = Key.Back)
        {
            Require(target.Focus(), $"Could not focus {target.Name}.");
            target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
            Pump();
        }

        void PressSideButton(Control target, int button = 1)
        {
            Require(target.Focus(), $"Could not focus {target.Name}.");
            var hwnd = window.TryGetPlatformHandle()!.Handle;
            const uint xButtonDown = 0x020B;
            const uint xButtonUp = 0x020C;
            const int clientPoint = (240 << 16) | 300;
            var buttonState = button == 1 ? 0x20 : 0x40;
            SendMessage(hwnd, xButtonDown, (button << 16) | buttonState, clientPoint);
            SendMessage(hwnd, xButtonUp, button << 16, clientPoint);
            Pump();
        }

        void Wait(Task task, string phase)
        {
            Until(() => task.IsCompleted, phase);
            task.GetAwaiter().GetResult();
        }

        T Value<T>(Task<T> task)
        {
            Wait(task, typeof(T).Name);
            return task.GetAwaiter().GetResult();
        }

        void Until(Func<bool> predicate, string phase)
        {
            var timer = Stopwatch.StartNew();
            while (!predicate() && timer.Elapsed < TimeSpan.FromSeconds(10)) Pump();
            Require(predicate(), $"Timed out: {phase}, current={vm.CurrentLocation}, status={vm.StatusText}");
            Pump();
        }

        void Pump()
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Background, Dispatcher.UIThread,
                (_, _) => frame.Continue = false);
            try { Dispatcher.UIThread.PushFrame(frame); }
            finally { timer.Stop(); }
            window.UpdateLayout();
        }
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    private sealed class FixedRegionSearch(string path) : IRegionSearchService
    {
        public Task<RegionSearchResponse> SearchAsync(string imagePath, ImageRegion? region,
            IReadOnlyCollection<string> candidates, RegionSearchMode mode, int limit, CancellationToken ct = default) =>
            Task.FromResult(new RegionSearchResponse([new SimilaritySearchResult(path, .9f)], candidates.Count, candidates.Count));
    }
}
