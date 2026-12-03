using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;

namespace ImageManager.App.Views.Settings;

public partial class CustomLibraryManagerWindow : Window
{
    private bool _allowCloseAfterCancel;
    private bool _closingWaitStarted;
    private CustomLibraryManagerViewModel? Vm => DataContext as CustomLibraryManagerViewModel;

    public CustomLibraryManagerWindow()
    {
        InitializeComponent();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (Vm is not { } vm)
            return;

        vm.OnPickFolderAsync = PickFolderAsync;
        vm.OnPickSingleFolderWithSubdirsAsync = PickSingleFolderWithSubdirsAsync;
        vm.OnConfirmDeleteEntryAsync = ConfirmDeleteEntryAsync;
        vm.OnConfirmRenameTagsAsync = ConfirmRenameTagsAsync;
        vm.OnShowErrorAsync = msg => ShowMessageDialogAsync("提示", msg);

        await vm.InitializeAsync();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _allowCloseAfterCancel)
            return;

        if (Vm is not { IsBusy: true } vm)
            return;

        e.Cancel = true;
        vm.CancelWorkCommand.Execute(null);

        if (_closingWaitStarted)
            return;
        _closingWaitStarted = true;

        try
        {
            await vm.WaitForActiveWorkAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch
        {
            // Allow closing even if waiting times out
        }
        finally
        {
            _allowCloseAfterCancel = true;
        }

        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        Vm?.Dispose();
        base.OnClosed(e);
    }

    private void TabArtist_Click(object? sender, RoutedEventArgs e) =>
        Vm?.SwitchTabCommand.Execute(LibraryBuildTarget.Artist);

    private void TabCharacter_Click(object? sender, RoutedEventArgs e) =>
        Vm?.SwitchTabCommand.Execute(LibraryBuildTarget.Character);

    private void BtnClose_Click(object? sender, RoutedEventArgs e) => Close();

    private void TxtNewEntryName_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Vm?.ConfirmCreateEntryCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Vm?.CancelCreateEntryCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void BeginRename_Click(object? sender, RoutedEventArgs e)
    {
        Vm?.BeginRenameSelectedCommand.Execute(null);
        TxtRenameSelected.Focus();
    }

    private void TxtRenameSelected_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Vm?.ConfirmRenameSelectedCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Vm?.CancelRenameSelectedCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ToggleFolderSubdirs_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecognitionFolderBinding binding })
            Vm?.ToggleFolderIncludeSubdirsCommand.Execute(binding);
    }

    private void UnbindFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecognitionFolderBinding binding })
            Vm?.UnbindFolderCommand.Execute(binding);
    }

    private void ConvertCollection_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecognitionCollectionBinding binding })
            Vm?.ConvertCollectionToLinksCommand.Execute(binding);
    }

    private void UnbindCollection_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecognitionCollectionBinding binding })
            Vm?.UnbindCollectionCommand.Execute(binding);
    }

    private void UnlinkDirectSample_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SamplePreviewItemViewModel item })
            Vm?.UnlinkDirectSampleCommand.Execute(item);
    }

    private async Task<string?> PickFolderAsync(bool isRootImport)
    {
        var result = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = isRootImport
                ? "选择参考图根目录（每个子文件夹将作为一个条目）"
                : "选择参考图片文件夹",
            AllowMultiple = false
        });
        return result.Count > 0 ? result[0].Path.LocalPath : null;
    }

    private async Task<(string FolderPath, bool IncludeSubdirs)?> PickSingleFolderWithSubdirsAsync()
    {
        var path = await PickFolderAsync(isRootImport: false);
        if (string.IsNullOrWhiteSpace(path))
            return null;

        bool hasSubdirs = false;
        try
        {
            hasSubdirs = await Task.Run(() => Directory.EnumerateDirectories(path).Any());
        }
        catch
        {
        }

        if (!hasSubdirs)
            return (path, false);

        var tcs = new TaskCompletionSource<bool>();
        var dialog = new Window
        {
            Title = "扫描方式确认",
            Width = 430,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var topOnlyBtn = new Button { Content = "仅扫描顶层图片" };
        var recursiveBtn = new Button { Content = "包含子文件夹", Classes = { "accent" } };
        topOnlyBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        recursiveBtn.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = $"目录「{Path.GetFileName(path)}」内含子文件夹，是否递归扫描其内部所有子文件夹？",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { topOnlyBtn, recursiveBtn }
                }
            }
        };

        await dialog.ShowDialog(this);
        bool includeSubdirs = tcs.Task.IsCompleted ? await tcs.Task : false;
        return (path, includeSubdirs);
    }

    private async Task<DeleteEntryConfirmDecision?> ConfirmDeleteEntryAsync(DeleteEntryConfirmRequest req)
    {
        var tcs = new TaskCompletionSource<DeleteEntryConfirmDecision?>();
        var chkClearTags = new CheckBox
        {
            Content = $"同时清除图库中由系统自动写入的「{req.EntryName}」标签",
            IsChecked = false,
            IsVisible = req.IsBuilt || req.MatchedTagCount > 0,
            FontSize = 12
        };

        var cancelBtn = new Button { Content = "取消", Width = 80, IsCancel = true };
        var okBtn = new Button { Content = "确认删除", Width = 96, Classes = { "accent" } };

        var dialog = new Window
        {
            Title = "删除识别库条目",
            Width = 450,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        cancelBtn.Click += (_, _) => { tcs.TrySetResult(null); dialog.Close(); };
        okBtn.Click += (_, _) =>
        {
            tcs.TrySetResult(new DeleteEntryConfirmDecision(true, chkClearTags.IsChecked == true));
            dialog.Close();
        };

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = $"确定移除条目「{req.EntryName}」？",
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                },
                new TextBlock
                {
                    Text = "只移除特征库向量与样本引用关系，绝不会删除硬盘上的任何原图或文件夹。",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                },
                chkClearTags,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelBtn, okBtn }
                }
            }
        };

        await dialog.ShowDialog(this);
        return tcs.Task.IsCompleted ? await tcs.Task : null;
    }

    private async Task<bool> ConfirmRenameTagsAsync(string oldName, string newName)
    {
        var tcs = new TaskCompletionSource<bool>();
        var skipBtn = new Button { Content = "仅改条目名" };
        var syncBtn = new Button { Content = "同步重命名标签", Classes = { "accent" } };

        var dialog = new Window
        {
            Title = "同步重命名标签",
            Width = 450,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        skipBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        syncBtn.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = $"已将特征库条目从「{oldName}」重命名为「{newName}」。\n是否同时将图库中已有的「{oldName}」标签重命名为「{newName}」？",
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { skipBtn, syncBtn }
                }
            }
        };

        await dialog.ShowDialog(this);
        return tcs.Task.IsCompleted && await tcs.Task;
    }

    private async Task ShowMessageDialogAsync(string title, string message)
    {
        var okBtn = new Button { Content = "确定", Width = 80, Classes = { "accent" } };
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        okBtn.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { okBtn }
                }
            }
        };
        await dialog.ShowDialog(this);
    }
}
