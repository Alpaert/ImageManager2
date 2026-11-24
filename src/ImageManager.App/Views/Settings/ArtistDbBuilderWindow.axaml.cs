using Avalonia.Controls;
using Avalonia.Interactivity;
using ImageManager.App.ViewModels;

namespace ImageManager.App.Views.Settings;

public partial class ArtistDbBuilderWindow : Window
{
    private bool _allowCloseAfterCancel;
    private bool _closingWaitStarted;

    public ArtistDbBuilderWindow()
    {
        InitializeComponent();
    }

    private void BtnCancel_Click(object? sender, RoutedEventArgs e) => Close();

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _allowCloseAfterCancel)
            return;

        if (DataContext is not ArtistDbBuilderViewModel vm || !vm.IsRunning)
            return;

        e.Cancel = true;
        vm.Cancel();

        if (_closingWaitStarted)
            return;
        _closingWaitStarted = true;

        try
        {
            await vm.WaitForBuildCompletionAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch
        {
            // Timed out or errored waiting for checkpoint flush; still allow closing window.
        }
        finally
        {
            _allowCloseAfterCancel = true;
        }

        Close();
    }
}
