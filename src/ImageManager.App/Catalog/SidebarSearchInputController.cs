using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;

namespace ImageManager.App.Catalog;

/// <summary>
/// Wires focus, keyboard shortcuts (Esc / Enter), auto-focus on toggle expand,
/// and outside-click popup dismissal for sidebar physical folder and virtual collection search boxes.
/// </summary>
internal sealed class SidebarSearchInputController
{
    private readonly Window _window;
    private readonly TextBox _txtFolderSearch;
    private readonly Control _folderPopupContent;
    private readonly ToggleButton _btnVirtualSearchToggle;
    private readonly TextBox _txtVirtualSearch;
    private readonly Control _virtualPopupContent;
    private readonly Func<SidebarSearchViewModel?> _getSearchVm;

    public SidebarSearchInputController(
        Window window,
        TextBox txtFolderSearch,
        Control folderPopupContent,
        ToggleButton btnVirtualSearchToggle,
        TextBox txtVirtualSearch,
        Control virtualPopupContent,
        Func<SidebarSearchViewModel?> getSearchVm)
    {
        _window = window;
        _txtFolderSearch = txtFolderSearch;
        _folderPopupContent = folderPopupContent;
        _btnVirtualSearchToggle = btnVirtualSearchToggle;
        _txtVirtualSearch = txtVirtualSearch;
        _virtualPopupContent = virtualPopupContent;
        _getSearchVm = getSearchVm;
    }

    public void Attach()
    {
        _txtFolderSearch.GotFocus += OnFolderSearchGotFocus;
        _txtFolderSearch.KeyDown += OnFolderSearchKeyDown;
        _folderPopupContent.AddHandler(Button.ClickEvent, OnFolderSuggestionButtonClick);

        _txtVirtualSearch.GotFocus += OnVirtualSearchGotFocus;
        _txtVirtualSearch.KeyDown += OnVirtualSearchKeyDown;
        _virtualPopupContent.AddHandler(Button.ClickEvent, OnVirtualSuggestionButtonClick);
        _btnVirtualSearchToggle.IsCheckedChanged += OnVirtualSearchToggleCheckedChanged;

        _window.AddHandler(
            InputElement.PointerPressedEvent,
            OnWindowPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _window.Deactivated += OnWindowDeactivated;
    }

    private void OnFolderSearchGotFocus(object? sender, RoutedEventArgs e) =>
        _getSearchVm()?.OpenFolderSearchPopupIfHasResults();

    private void OnFolderSuggestionButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Control { DataContext: PhysicalFolderSearchResult result })
            _getSearchVm()?.SelectFolderSuggestionCommand.Execute(result);
    }

    private void OnVirtualSuggestionButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Control { DataContext: VirtualFolderMatch match })
            _getSearchVm()?.SelectVirtualSuggestionCommand.Execute(match);
    }

    private void OnFolderSearchKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = _getSearchVm();
        if (vm == null)
            return;

        if (e.Key == Key.Escape && vm.IsFolderSearchPopupOpen)
        {
            vm.CloseFolderSearchPopup();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && vm.IsFolderSearchPopupOpen && vm.FolderSearchSuggestions.Count > 0)
        {
            vm.SelectFolderSuggestionCommand.Execute(vm.FolderSearchSuggestions[0]);
            e.Handled = true;
        }
    }

    private void OnVirtualSearchGotFocus(object? sender, RoutedEventArgs e) =>
        _getSearchVm()?.OpenVirtualSearchPopupIfHasResults();

    private void OnVirtualSearchKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = _getSearchVm();
        if (vm == null)
            return;

        if (e.Key == Key.Escape)
        {
            vm.DismissVirtualSearch();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && vm.IsVirtualSearchPopupOpen && vm.VirtualSearchSuggestions.Count > 0)
        {
            vm.SelectVirtualSuggestionCommand.Execute(vm.VirtualSearchSuggestions[0]);
            e.Handled = true;
        }
    }

    private void OnVirtualSearchToggleCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_btnVirtualSearchToggle.IsChecked == true)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_txtVirtualSearch.IsVisible)
                    _txtVirtualSearch.Focus();
            }, DispatcherPriority.Input);
        }
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var vm = _getSearchVm();
        if (vm == null)
            return;

        var source = e.Source as Visual;
        if (vm.IsFolderSearchPopupOpen &&
            !IsInside(source, _txtFolderSearch) &&
            !IsInside(source, _folderPopupContent))
        {
            vm.CloseFolderSearchPopup();
        }

        if (vm.IsVirtualSearchPopupOpen &&
            !IsInside(source, _txtVirtualSearch) &&
            !IsInside(source, _virtualPopupContent) &&
            !IsInside(source, _btnVirtualSearchToggle))
        {
            vm.CloseVirtualSearchPopup();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        var vm = _getSearchVm();
        if (vm == null)
            return;

        vm.CloseFolderSearchPopup();
        vm.CloseVirtualSearchPopup();
    }

    private static bool IsInside(Visual? source, Visual container)
    {
        if (source == null)
            return false;

        return ReferenceEquals(source, container) || container.IsVisualAncestorOf(source);
    }
}
