using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ImageManager.App.Helpers;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;

namespace ImageManager.App.Views.Settings;

public partial class SettingsCenterWindow : Window
{
    public Func<Window, Task>? AdjustMainSizeAsync { get; set; }
    public Func<Window, Task>? AdjustPreviewSizeAsync { get; set; }
    public Func<Window, Task>? OpenArtistLibraryAsync { get; set; }
    public Func<Window, Task>? OpenCharacterLibraryAsync { get; set; }
    public Func<Window, Task>? OpenVectorIndexAsync { get; set; }
    public Func<Window, Task>? OpenArchivedFoldersAsync { get; set; }

    private SettingsCenterViewModel? Vm => DataContext as SettingsCenterViewModel;

    public SettingsCenterWindow()
    {
        InitializeComponent();
        KeyDown += OnWindowKeyDown;
        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (Vm is { } vm)
        {
            // 必须在 UI 线程发起并回到 UI 线程延续，避免跨线程构造画刷或修改绑定集合
            _ = RunOnUiAsync(() => vm.AiAndStorage.RefreshDiskUsageHintAsync(), "SettingsRefreshDiskUsage");
            _ = RunOnUiAsync(() => vm.Wallpaper.InitializePreviewAsync(), "SettingsWallpaperInit");
            if (vm.IsStorageSection && vm.VectorStorageHealth is { HasLoaded: false } health)
                _ = RunOnUiAsync(() => health.RefreshAsync(), "SettingsVectorHealthRefresh");
        }
    }

    private static async Task RunOnUiAsync(Func<Task> taskFactory, string context)
    {
        try
        {
            await taskFactory();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error($"[{context}] {ex}");
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Vm?.Dispose();
    }

    private void NavSection_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: SettingsCenterSection section } && Vm is { } vm)
        {
            vm.SelectSection(section);
            ContentScroller.Offset = Vector.Zero;
            if (section == SettingsCenterSection.Storage && vm.VectorStorageHealth is { HasLoaded: false } health)
                _ = health.RefreshAsync();
        }
    }

    private async void BtnBrowseWallpaper_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择壁纸图片",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("图片文件") { Patterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp" } }
            }
        });
        if (files.Count > 0)
            await vm.Wallpaper.LoadWallpaperFileAsync(files[0].Path.LocalPath, isUserSelection: true);
    }

    private async void WallpaperCropPreview_ImageFileDropped(object? sender, string path)
    {
        if (Vm is { } vm && !string.IsNullOrWhiteSpace(path))
            await vm.Wallpaper.LoadWallpaperFileAsync(path, isUserSelection: true);
    }

    private void BtnSwatch_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string hex } && Vm is { } vm)
            vm.Wallpaper.SelectSwatchCommand.Execute(hex);
    }

    private async void BtnBrowseCachePath_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || !vm.AiAndStorage.CanEditCachePath)
            return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择缓存目录",
            AllowMultiple = false
        });
        if (folders.Count > 0)
        {
            vm.AiAndStorage.CachePath = folders[0].Path.LocalPath;
            _ = vm.AiAndStorage.RefreshDiskUsageHintAsync();
        }
    }

    private async void BtnAdjustMainSize_Click(object? sender, RoutedEventArgs e)
    {
        if (AdjustMainSizeAsync is not null)
            await AdjustMainSizeAsync(this);
    }

    private async void BtnAdjustPreviewSize_Click(object? sender, RoutedEventArgs e)
    {
        if (AdjustPreviewSizeAsync is not null)
            await AdjustPreviewSizeAsync(this);
    }

    private async void BtnOpenArtistLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (OpenArtistLibraryAsync is not null)
            await OpenArtistLibraryAsync(this);
    }

    private async void BtnOpenCharacterLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (OpenCharacterLibraryAsync is not null)
            await OpenCharacterLibraryAsync(this);
    }

    private async void BtnOpenVectorIndex_Click(object? sender, RoutedEventArgs e)
    {
        if (OpenVectorIndexAsync is not null)
            await OpenVectorIndexAsync(this);
    }

    private async void BtnOpenArchivedFolders_Click(object? sender, RoutedEventArgs e)
    {
        if (OpenArchivedFoldersAsync is not null)
            await OpenArchivedFoldersAsync(this);
    }

    private void GestureBox_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border { Tag: ShortcutItem item } && Vm is { } vm)
        {
            vm.Shortcuts.StartRecordingCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void BtnResetShortcut_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ShortcutItem item } && Vm is { } vm)
            vm.Shortcuts.ResetShortcutCommand.Execute(item);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { IsShortcutsSection: true } vm)
            return;

        var recording = vm.Shortcuts.Shortcuts.FirstOrDefault(s => s.IsRecording);
        if (recording == null)
            return;

        if (KeyGestureHelper.IsModifierOnly(e))
            return;

        vm.Shortcuts.RecordKey(KeyGestureHelper.KeyEventArgsToGesture(e));
        e.Handled = true;
    }

    private void BtnCancel_Click(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }

    private async void BtnSave_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
        {
            Close(false);
            return;
        }

        if (await vm.SaveAsync())
            Close(true);
    }
}
