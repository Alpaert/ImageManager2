using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace ImageManager.App.Recognition;

public partial class EntryCalibrationPanel : UserControl
{
    private EntryCalibrationAndNegativesViewModel? Vm => DataContext as EntryCalibrationAndNegativesViewModel;

    public event Action<IReadOnlyList<string>, string>? PreviewRequested;

    public EntryCalibrationPanel()
    {
        InitializeComponent();
    }

    private void SwitchBucketRevoke_Click(object? sender, RoutedEventArgs e) =>
        Vm?.SwitchDryRunBucketCommand.Execute("revoke");

    private void SwitchBucketAdd_Click(object? sender, RoutedEventArgs e) =>
        Vm?.SwitchDryRunBucketCommand.Execute("add");

    private void ToggleSingleExclude_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SuppressedSampleCardViewModel card })
            Vm?.SuppressedVm.ToggleSingleExcludeCommand.Execute(card);
    }

    private void UnsuppressSingle_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SuppressedSampleCardViewModel card })
            Vm?.SuppressedVm.UnsuppressSingleCommand.Execute(card);
    }

    private void DryRunPreview_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (SamplePreviewLauncher.IsFromInteractiveControl(e.Source))
            return;
        if (sender is not Control { DataContext: DryRunAffectedItemViewModel item } || Vm is not { } vm)
            return;

        e.Handled = true;
        PreviewRequested?.Invoke(vm.GetActiveDryRunPaths(), item.FilePath);
    }

    private void SuppressedPreview_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (SamplePreviewLauncher.IsFromInteractiveControl(e.Source))
            return;
        if (sender is not Control { DataContext: SuppressedSampleCardViewModel card } || Vm is not { } vm)
            return;

        e.Handled = true;
        PreviewRequested?.Invoke(vm.SuppressedVm.GetFilteredSuppressedPaths(), card.FilePath);
    }
}
