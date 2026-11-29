using Avalonia.Controls;
using Avalonia.Interactivity;
using ImageManager.App.Search;

namespace ImageManager.App.Controls;

public partial class SearchScopePicker : UserControl
{
    private SearchScopePickerViewModel? Vm => DataContext as SearchScopePickerViewModel;

    public SearchScopePicker()
    {
        InitializeComponent();
    }

    private void TriggerButton_Click(object? sender, RoutedEventArgs e)
    {
        if (ScopePopup.IsOpen)
        {
            ScopePopup.IsOpen = false;
            return;
        }

        ScopePopup.IsOpen = true;
        if (Vm is { } vm)
            _ = vm.RefreshTreeAsync();
    }

    private void ExpandNode_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ScopePickerNodeItem node } && Vm is { } vm)
            _ = vm.ToggleExpandAsync(node);
    }

    private void NodeCheckBox_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ScopePickerNodeItem node } && Vm is { } vm)
            vm.ToggleNodeChecked(node);
    }

    private void ToggleRecursive_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: ScopePickerNodeItem node } && Vm is { } vm)
            vm.ToggleNodeRecursive(node);
    }

    private void DoneButton_Click(object? sender, RoutedEventArgs e)
    {
        ScopePopup.IsOpen = false;
    }
}
