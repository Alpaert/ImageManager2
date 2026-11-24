using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ImageManager.App.ViewModels;

namespace ImageManager.App.Views.Settings;

public partial class RecognitionSamplePickerWindow : Window
{
    private RecognitionSamplePickerViewModel? Vm => DataContext as RecognitionSamplePickerViewModel;

    public RecognitionSamplePickerWindow()
    {
        InitializeComponent();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (Vm is { } model)
        {
            await model.InitializeAsync();
            TxtSearchOrCreate.Focus();
        }
    }

    private async void CreateAndLink_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } model && await model.CreateAndLinkAsync())
            Close(true);
    }

    private async void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } model && await model.ConfirmLinkToSelectedAsync())
            Close(true);
    }

    private async void Entries_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is { CanConfirmSelected: true } model && await model.ConfirmLinkToSelectedAsync())
            Close(true);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
