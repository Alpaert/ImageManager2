using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Search;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;

namespace ImageManager.App.Views;

public partial class VirtualFolderPickerWindow : Window
{
    private bool _closed;
    private VirtualFolderPickerViewModel? Model => DataContext as VirtualFolderPickerViewModel;
    internal Func<Window, Task<bool>>? CreateRootAsync { get; init; }

    public VirtualFolderPickerWindow()
    {
        InitializeComponent();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (Model is not { } model) return;
        model.MatchLocated += OnMatchLocated;
        await model.InitializeAsync();
        if (!_closed) FolderPrefix.Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        if (Model is { } model)
        {
            model.MatchLocated -= OnMatchLocated;
            model.Dispose();
        }
        base.OnClosed(e);
    }

    private async void OnMatchLocated(VirtualFolderTreeNode node, CancellationToken ct)
    {
        try
        {
            // Container generation may span several layout passes after ancestors expand.
            for (var attempt = 0; attempt < 8 && !_closed; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var done = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_closed || ct.IsCancellationRequested || !node.IsSearchHighlight) return true;
                    FolderTree.ScrollIntoView(node);
                    FolderTree.UpdateLayout();
                    if (FolderTree.ContainerFromItem(node) is not { } container) return false;
                    container.BringIntoView();
                    return true;
                }, DispatcherPriority.Loaded);
                if (done) return;
                await Task.Delay(45, ct);
            }
            if (!ct.IsCancellationRequested && !_closed && Model is { } model)
                model.ErrorText = "无法滚动到当前匹配项。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLogger.Error($"定位合集失败：{ex}");
            if (!ct.IsCancellationRequested && !_closed && Model is { } model)
                model.ErrorText = "无法滚动到当前匹配项。";
        }
    }

    private async void Previous_Click(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model) await model.MoveMatchAsync(-1);
    }

    private async void Next_Click(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model) await model.MoveMatchAsync(1);
    }

    private async void Add_Click(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model && await model.TryAddAsync() && !_closed)
            Close(true);
    }

    private async void FolderPrefix_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || SearchBarInteractionController.IsImeComposing(FolderPrefix))
            return;

        if (Model is { CanAdd: true } model)
        {
            e.Handled = true;
            if (await model.TryAddAsync() && !_closed)
                Close(true);
        }
    }

    private async void FolderTree_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ToggleButton>(includeSelf: true) != null)
            return;

        if (Model is { CanAdd: true } model && await model.TryAddAsync() && !_closed)
            Close(true);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    private async void Create_Click(object? sender, RoutedEventArgs e)
    {
        if (CreateRootAsync != null && await CreateRootAsync(this) && !_closed && Model is { } model)
        {
            await model.InitializeAsync();
            await model.SearchAsync();
        }
    }
}
