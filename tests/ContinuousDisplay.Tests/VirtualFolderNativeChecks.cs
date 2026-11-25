using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.AutoTag;
using ImageManager.App.Catalog;
using ImageManager.App.Controls;
using ImageManager.App.Helpers;
using ImageManager.App.Search;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.App.Views;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Caching;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using ImageManager.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using SkiaSharp;

internal static class VirtualFolderNativeChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run(bool interactive)
    {
        var root = Path.Combine(Path.GetTempPath(), "ImageManager-VirtualNative", Guid.NewGuid().ToString("N"));
        var physical = Path.Combine(root, "Pictures");
        Directory.CreateDirectory(Path.Combine(physical, "Child", "Grandchild"));
        var paths = new[] { Path.Combine(physical, "A.png"), Path.Combine(physical, "B.png"), Path.Combine(physical, "Child", "C.png") };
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
        var virtualFolders = new VirtualFolderRepository(factory);
        using var settings = new SettingsRepository(factory);
        var dispatcher = new AvaloniaDispatcher();
        var messenger = new WeakReferenceMessenger();
        using var cache = new ThumbnailCacheService(new MediaProcessorFactory(null!), Path.Combine(root, "cache"));
        using var page = new PageManager(cache, folders, metaRepo: repo, dispatcher: dispatcher);
        var tags = new TagSearchEngine(repo, messenger, ImagePaging.Default);
        var relink = new MediaRelinkService(factory, cache);
        using var services = new ServiceCollection().AddSingleton(page).AddSingleton<IImageMetaRepository>(repo)
            .AddSingleton<ITagRepository>(new TagRepository(factory)).BuildServiceProvider();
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
            new FolderSidebarViewModel(folders, repo, cache, dispatcher, virtualFolderRepository: virtualFolders, mediaRelinkService: relink),
            new BackgroundTaskCenterViewModel(null!, messenger, dispatcher),
            tagRepo: tagRepo);
        vm.AppSettings.ShowThumbnailPersonalRating = true;
        vm.AppSettings.ImageSortScope = nameof(ImageSortScope.AllFiles);
        vm.SyncUISettingsFromAppData();
        var window = new TestMainWindow { DataContext = vm, Width = 1300, Height = 850, ShowInTaskbar = interactive,
            Title = "ImageManager Virtual Folder Acceptance (disposable library)" };
        vm.PropertyChanged += (PropertyChangedEventHandler)typeof(MainWindow).GetMethod("OnViewModelPropertyChanged", Private)!
            .CreateDelegate(typeof(PropertyChangedEventHandler), window);
        vm.DetailsPane.PropertyChanged += (PropertyChangedEventHandler)typeof(MainWindow).GetMethod("OnDetailPanePropertyChanged", Private)!
            .CreateDelegate(typeof(PropertyChangedEventHandler), window);
        vm.ContinuousDisplayRefreshRequested += (Func<int, Task>)typeof(MainWindow).GetMethod("ApplyDisplayModeAsync", Private)!
            .CreateDelegate(typeof(Func<int, Task>), window);
        try
        {
            window.Show();
            Wait(folders.AddAsync(physical), "register physical root");
            var top = Value(virtualFolders.CreateAsync(null, "收藏"));
            var child = Value(virtualFolders.CreateAsync(top.Id, "风景"));
            var sea = Value(virtualFolders.CreateAsync(child.Id, "海边"));
            var outside = Value(virtualFolders.CreateAsync(null, "归档"));
            Wait(vm.RefreshFolderTreeAsync(), "physical tree");
            Wait(vm.RefreshVirtualFolderTreeAsync(), "virtual tree");
            Wait(vm.LoadFolderAsync(physical), "physical navigation");

            CheckBranchCollapse();

            vm.ReplaceSelectedFiles(paths.Take(2));
            Invoke("MenuAddToVirtualFolder_Click", new MenuItem { DataContext = vm.Images.First() }, new RoutedEventArgs());
            Until(() => window.OwnedWindows.OfType<VirtualFolderPickerWindow>().Any(), "open right-click picker");
            var picker = window.OwnedWindows.OfType<VirtualFolderPickerWindow>().Single();
            var pickerModel = (VirtualFolderPickerViewModel)picker.DataContext!;
            Until(() => pickerModel.Roots.Count == 2, "picker roots");
            picker.FindControl<TextBox>("FolderPrefix")!.Text = "海";
            Until(() => pickerModel.HasMatches && picker.GetVisualDescendants().OfType<ListBoxItem>()
                .Any(item => item.DataContext is VirtualFolderTreeNode { IsSearchHighlight: true }), "expand and locate collapsed match");
            Require(!pickerModel.CanAdd, "Search must not implicitly confirm a target.");
            var match = picker.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(item => item.DataContext is VirtualFolderTreeNode node && node.Id == sea.Id);
            Require(match.Bounds.Height > 0, "Matched node is not rendered.");
            picker.FindControl<ListBox>("FolderTree")!.SelectedItem = match.DataContext;
            Capture(picker, "picker-match");
            Click(picker, "添加");
            Until(() => !picker.IsVisible, "picker commit");
            Require(Value(virtualFolders.GetMembersAsync(sea.Id, false)).Count == 2, "Picker did not add both selected media.");
            Wait(vm.AddToVirtualFolderAsync(sea.Id, Value(vm.ResolveMediaReferencesAsync(paths.Take(2)))), "duplicate add");
            Require(Value(virtualFolders.GetMembersAsync(sea.Id, false)).Count == 2, "Duplicate membership appeared.");

            // Exercise the real drop handler and hit-test, with a valid internal payload.
            var tree = window.FindControl<ListBox>("LstVirtualFolders")!;
            tree.SelectedItem = vm.VirtualFolderTree.Single(node => node.Id == outside.Id);
            Until(() => vm.CurrentLocation?.VirtualFolderId == outside.Id, "select different drop target");
            Pump();
            var row = tree.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("virtual-folder-row")
                && border.DataContext is VirtualFolderTreeNode node && node.Id == top.Id);
            var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), tree)!.Value;
            var format = (DataFormat<string>)typeof(MainWindow).GetField("InternalMediaDragFormat", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            typeof(MainWindow).GetField("_internalMediaDragKey", Private)!.SetValue(window, "native-check");
            typeof(MainWindow).GetField("_internalMediaDragSelection", Private)!.SetValue(window, Value(vm.ResolveMediaReferencesAsync([paths[2]])));
            using var data = new DataTransfer();
            var dataItem = new DataTransferItem();
            dataItem.Set(format, "native-check");
            data.Add(dataItem);
            tree.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, data, tree, point, KeyModifiers.None));
            Require(row.Classes.Contains("virtual-drop-target"), "Drag-over did not highlight hovered row.");
            tree.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, tree, point, KeyModifiers.None));
            Until(() => vm.StatusText.Contains("新增 1"), "drop commit");
            Require(Value(virtualFolders.GetMembersAsync(top.Id, false)).Single().Media.FilePath == paths[2], "Drop used selected node instead of hovered node.");
            Require(Value(virtualFolders.GetMembersAsync(outside.Id, false)).Count == 0, "Drop modified the previously selected node.");
            typeof(MainWindow).GetField("_internalMediaDragKey", Private)!.SetValue(window, null);
            typeof(MainWindow).GetField("_internalMediaDragSelection", Private)!.SetValue(window, null);

            vm.ShowAllSubfolders = true;
            Wait(vm.NavigateToLocationAsync(BrowseLocation.ForVirtual(top.Id)), "virtual aggregate");
            Require(vm.ActiveFileList.Count == 3, "Aggregate should contain all three unique media.");
            Require(Value(vm.ResolveMediaScopeAsync(BrowseLocation.ForVirtual(top.Id), false)).Members.Count == 1, "Current scope included descendants.");
            Require(Value(vm.ResolveMediaScopeAsync(BrowseLocation.ForVirtual(top.Id), true)).Members.Count == 3, "Recursive scope missed descendants.");
            Require(Value(vm.ResolveMediaScopeAsync(BrowseLocation.ForPhysical(physical), false)).Members.Count == 2, "Physical current scope depends on full display.");
            for (var i = 0; i < paths.Length; i++) Rate(paths[i], i == 1 ? 4 : 5);
            Wait(vm.SortImagesAsync(ImageSortOrder.PersonalRatingDesc), "rating descending");
            Wait(vm.ApplyDisplayFilterAsync(new(PersonalRatingGreaterThan: 3)), "rating filter");
            Expect(paths[0], paths[2], paths[1]);
            Capture(window, "virtual-before-rating");
            if (interactive)
            {
                Console.WriteLine($"INTERACTIVE_READY root={root}");
                while (window.IsVisible) Pump();
                return;
            }
            Rate(paths[0], 2);
            Expect(paths[0], paths[2], paths[1]);
            var sort = window.GetLogicalDescendants().OfType<MenuItem>().Single(item => item.Header?.ToString() == "排序与视图 ▾");
            sort.IsSubMenuOpen = true;
            Pump();
            var asc = sort.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == "升序");
            Wait(((IAsyncRelayCommand)asc.Command!).ExecuteAsync(asc.CommandParameter), "ascending menu");
            sort.IsSubMenuOpen = false;
            Expect(paths[0], paths[1], paths[2]);
            Capture(window, "virtual-sort-frozen-filter");
            var filterBar = window.FindControl<DisplayFilterBar>("DisplayFiltersBarA")!;
            var filterButton = filterBar.FindControl<Button>("FilterButton")!;
            var flyout = (Flyout)filterButton.Flyout!;
            flyout.ShowAt(filterButton);
            Pump();
            Click((Control)flyout.Content!, "应用");
            Until(() => !vm.IsDisplayFilterBusy && vm.ActiveFileList.Count == 2, "reapply filter");
            Expect(paths[1], paths[2]);
            Capture(window, "virtual-filter-reapplied");
            Wait(vm.ResetDisplayFilterAsync(), "reset");

            Wait(vm.AddToVirtualFolderAsync(child.Id, Value(vm.ResolveMediaReferencesAsync([paths[0]]))), "second membership");
            vm.ReplaceSelectedFiles([paths[0]]);
            Invoke("MenuRemoveVirtualMemberships_Click", new MenuItem { DataContext = vm.Images.Single(item => item.FilePath == paths[0]) }, new RoutedEventArgs());
            Until(() => window.OwnedWindows.Any(dialog => dialog.Title == "选择要移出的关联"), "membership chooser");
            var removeDialog = window.OwnedWindows.Single(dialog => dialog.Title == "选择要移出的关联");
            Pump();
            var checks = removeDialog.GetVisualDescendants().OfType<CheckBox>().ToArray();
            Require(checks.Length == 2, "Membership chooser did not show both actual categories.");
            checks[0].IsChecked = true;
            Capture(removeDialog, "membership-choice");
            Click(removeDialog, "移出所选关联");
            Until(() => !removeDialog.IsVisible && vm.StatusText.Contains("已移出"), "remove selected membership");
            Require(vm.ActiveFileList.Contains(paths[0]), "Removing one membership removed media still in another descendant.");

            var moved = Path.Combine(root, "C-relocated.png");
            var id = vm.GetMediaId(paths[2])!.Value;
            File.Move(paths[2], moved);
            Wait(vm.RefreshCurrentFolderFromDiskAsync(), "detect missing");
            Until(() => vm.Images.Any(item => item.FilePath == paths[2] && item.IsMissing), "missing item visible");
            Capture(window, "missing-media");
            Wait(vm.RelinkVirtualMediaAsync(id, paths[2], moved), "relink identity");
            Require(vm.ActiveFileList.Contains(moved) && !vm.ActiveFileList.Contains(paths[2]), "Relink did not replace path in virtual scope.");
            Require(Value(repo.GetByIdAsync(id))!.PersonalRating == 5, "Relink lost rating.");
            Capture(window, "relinked-media");
            Console.WriteLine($"PASS native virtual picker/prefix/ancestor highlight, drop hit-test, source scopes, rating menu/filter, membership checkbox removal, missing/relink; artifacts={root}");
        }
        finally
        {
            vm.ShutdownBackgroundWork();
            foreach (var child in window.OwnedWindows.ToArray()) child.Close();
            window.Close();
            SqliteConnection.ClearAllPools();
        }

        void CheckBranchCollapse()
        {
            var localTree = window.FindControl<ListBox>("LstFolders")!;
            var local = vm.FolderTree.Single();
            local.IsExpanded = true;
            Wait(local.LoadTask!, "load local children");
            var localChild = local.Children.Single();
            localChild.IsExpanded = true;
            Wait(localChild.LoadTask!, "load local grandchildren");
            localTree.SelectedItem = localChild;
            Until(() => vm.ActiveFileList.SequenceEqual(new[] { paths[2] }), "select local child");
            vm.ReplaceSelectedFiles([paths[2]]);
            var location = vm.CurrentLocation;
            local.IsExpanded = false;
            Pump();
            Require(localChild.IsExpanded, "Ordinary collapse should retain child expansion.");
            typeof(MainWindow).GetField("_rightClickedFolder", Private)!.SetValue(window, local);
            localTree.ContextMenu!.Open(localTree);
            var localAction = window.FindControl<MenuItem>("FolderCollapseBranchMenu")!;
            Require(localAction.IsEnabled, "A hidden expanded descendant should enable collapse.");
            localAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            localTree.ContextMenu.Close();
            Pump();
            Require(!local.IsExpanded && !localChild.IsExpanded, "Local branch did not collapse recursively.");
            Require(Equals(vm.CurrentLocation, location) && vm.ActiveFileList.SequenceEqual(new[] { paths[2] }) &&
                vm.SelectedFilePaths.Contains(paths[2]), "Collapsing changed local browsing or media selection.");
            localTree.ContextMenu.Open(localTree);
            Require(!localAction.IsEnabled, "Fully collapsed local branch should disable action.");
            localTree.ContextMenu.Close();
            local.IsExpanded = true;
            Pump();
            Require(!localChild.IsExpanded, "Reopening local root restored cleared expansion.");
            typeof(MainWindow).GetField("_rightClickedFolder", Private)!.SetValue(window, null);

            var collection = vm.VirtualFolderTree.Single(n => n.Name == "收藏");
            Wait(collection.EnsureChildrenAsync(virtualFolders), "load collection children");
            collection.IsExpanded = true;
            var collectionChild = collection.Children.Single();
            Wait(collectionChild.EnsureChildrenAsync(virtualFolders), "load collection grandchildren");
            collectionChild.IsExpanded = true;
            Pump();
            var row = window.GetVisualDescendants().OfType<Border>().Single(b =>
                b.Classes.Contains("virtual-folder-row") && ReferenceEquals(b.DataContext, collection));
            collection.IsExpanded = false;
            Pump();
            Require(collectionChild.IsExpanded, "Ordinary collection collapse should retain child expansion.");
            row.ContextMenu!.Open(row);
            var action = row.ContextMenu.Items.OfType<MenuItem>().Single(i => i.Classes.Contains("collapse-branch"));
            Require(action.IsEnabled, "Collection menu did not resolve its clicked node.");
            action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            row.ContextMenu.Close();
            Pump();
            Require(!collection.IsExpanded && !collectionChild.IsExpanded, "Collection branch did not collapse recursively.");
            Require(Equals(vm.CurrentLocation, location) && vm.SelectedFilePaths.Contains(paths[2]),
                "Collapsing an unrelated collection changed browsing or selection.");
            row.ContextMenu.Open(row);
            Require(!action.IsEnabled, "Fully collapsed collection should disable action.");
            row.ContextMenu.Close();
            collection.IsExpanded = true;
            Pump();
            Require(!collectionChild.IsExpanded, "Reopening collection restored cleared expansion.");
            Require(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "本地文件夹"),
                "Local folder label was not renamed.");
            Wait(vm.LoadFolderAsync(physical), "restore physical navigation");
            Console.WriteLine("Branch collapse passed: local and collection menus, recursive state, disabled state, browsing preservation.");
        }

        void Invoke(string method, object? sender, RoutedEventArgs args) => typeof(MainWindow).GetMethod(method, Private)!.Invoke(window, [sender, args]);
        void Click(Control control, string text) => control.GetLogicalDescendants().OfType<Button>()
            .Single(button => button.Content?.ToString() == text).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Expect(params string[] expected) => Require(vm.ActiveFileList.SequenceEqual(expected), "Unexpected virtual order: " + string.Join(',', vm.ActiveFileList.Select(Path.GetFileName)));
        T Value<T>(Task<T> task) { Wait(task, typeof(T).Name); return task.GetAwaiter().GetResult(); }
        void Wait(Task task, string phase) { Until(() => task.IsCompleted, phase); task.GetAwaiter().GetResult(); }
        void Until(Func<bool> predicate, string phase)
        {
            var watch = Stopwatch.StartNew();
            while (!predicate() && watch.Elapsed < TimeSpan.FromSeconds(25)) Pump();
            Require(predicate(), $"Timed out: {phase}; status={vm.StatusText}");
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
        void Rate(string path, int score)
        {
            vm.ReplaceSelectedFiles([path]);
            Until(() => vm.DetailsPane.CurrentPath == path && vm.DetailsPane.RatingEditor?.CanSetRating == true, "rating editor");
            var star = window.GetVisualDescendants().OfType<DetailPreviewPane>().Single().GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is RatingStar value && value.Score == score);
            star.Command!.Execute(star.CommandParameter);
            Until(() => vm.DetailsPane.RatingEditor?.IsSaving == false, "rating commit");
            Require(Value(repo.GetByPathAsync(path))!.PersonalRating == score, "Rating did not persist.");
        }
        void Capture(Window target, string name)
        {
            Pump();
            using var capture = new RenderTargetBitmap(new PixelSize((int)target.Bounds.Width, (int)target.Bounds.Height), new Vector(96, 96));
            capture.Render(target);
            var path = Path.Combine(root, name + ".png");
            capture.Save(path);
            Console.WriteLine($"virtualScreenshot={path}");
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
