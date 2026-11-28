using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ImageManager.App.Converters;
using ImageManager.App.ViewModels;

namespace ImageManager.App.Gallery;

/// <summary>
/// Mirrors gallery-wide thumbnail appearance settings from <see cref="MainWindowViewModel"/>
/// into <see cref="Window.Resources"/> so virtualized cards consume typed DynamicResources
/// without ancestor-walking $parent[Window] bindings on every container recycle.
/// </summary>
internal sealed class ThumbnailAppearanceResourceSync : IDisposable
{
    public const string BorderThicknessKey = "ThumbBorderThickness";
    public const string CornerRadiusKey = "ThumbCornerRadius";
    public const string BorderBrushKey = "ThumbBorderBrush";
    public const string BackgroundBrushKey = "ThumbBackgroundBrush";
    public const string CardFallbackBrushKey = "ThumbCardFallbackBrush";
    public const string OpacityKey = "ThumbOpacity";
    public const string PaddingKey = "ThumbPadding";
    public const string InnerCornerRadiusKey = "ThumbInnerCornerRadius";
    public const string SelectionCornerRadiusKey = "ThumbSelectionCornerRadius";
    public const string GridHeightKey = "ThumbGridHeight";
    public const string ImageStretchKey = "ThumbImageStretch";
    public const string BaseWidthKey = "ThumbBaseWidth";
    public const string ViewportBufferKey = "ThumbViewportBuffer";
    public const string ShowRatingKey = "ThumbShowRating";
    public const string ShowAnyTextKey = "ThumbShowAnyText";
    public const string ShowFileNameKey = "ThumbShowFileName";
    public const string ShowTagsKey = "ThumbShowTags";
    public const string ShowOrientationKey = "ThumbShowOrientation";

    private readonly Window _window;
    private MainWindowViewModel? _vm;
    private bool _disposed;

    public ThumbnailAppearanceResourceSync(Window window)
    {
        _window = window;
        ApplyDefaults();
        _window.DataContextChanged += OnWindowDataContextChanged;
        AttachViewModel(_window.DataContext as MainWindowViewModel);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _window.DataContextChanged -= OnWindowDataContextChanged;
        DetachViewModel();
    }

    private void OnWindowDataContextChanged(object? sender, EventArgs e)
        => AttachViewModel(_window.DataContext as MainWindowViewModel);

    private void AttachViewModel(MainWindowViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm))
            return;
        DetachViewModel();
        _vm = vm;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            SyncAll(_vm);
        }
    }

    private void DetachViewModel()
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm = null;
        }
    }

    /// <summary>
    /// Scales the virtualized viewport retention buffer with thumbnail width so
    /// high-density small-zoom views retain ~1.5 rows above/below instead of 60+ offscreen cards.
    /// </summary>
    internal static double ComputeAdaptiveViewportBuffer(double thumbnailBaseWidth)
    {
        if (!double.IsFinite(thumbnailBaseWidth) || thumbnailBaseWidth <= 0)
            return 240d;
        return Math.Clamp(Math.Round(thumbnailBaseWidth * 1.5), 220d, 450d);
    }

    private void ApplyDefaults()
    {
        var r = _window.Resources;
        var defaultBg = HexToBrushConverter.GetBrush("#CCFFFFFF") ?? Brushes.Transparent;
        r[BorderThicknessKey] = new Thickness(0);
        r[CornerRadiusKey] = new CornerRadius(0);
        r[BorderBrushKey] = HexToBrushConverter.GetBrush("#FF808080") ?? Brushes.Gray;
        r[CardFallbackBrushKey] = defaultBg;
        r[BackgroundBrushKey] = defaultBg;
        r[OpacityKey] = 1.0;
        r[PaddingKey] = new Thickness(0);
        r[InnerCornerRadiusKey] = new CornerRadius(0);
        r[SelectionCornerRadiusKey] = new CornerRadius(0);
        r[GridHeightKey] = double.NaN;
        r[ImageStretchKey] = Stretch.UniformToFill;
        r[BaseWidthKey] = 160.0;
        r[ViewportBufferKey] = ComputeAdaptiveViewportBuffer(160.0);
        r[ShowRatingKey] = false;
        r[ShowAnyTextKey] = true;
        r[ShowFileNameKey] = true;
        r[ShowTagsKey] = true;
        r[ShowOrientationKey] = true;
    }

    private void SyncAll(MainWindowViewModel vm)
    {
        var r = _window.Resources;
        var cardBg = HexToBrushConverter.GetBrush(vm.ThumbnailBackgroundColor) ?? Brushes.Transparent;
        r[BorderThicknessKey] = new Thickness(vm.ThumbnailBorderThickness);
        r[CornerRadiusKey] = vm.ThumbnailCornerRadius;
        r[BorderBrushKey] = HexToBrushConverter.GetBrush(vm.ThumbnailBorderColor) ?? Brushes.Transparent;
        r[CardFallbackBrushKey] = cardBg;
        r[BackgroundBrushKey] = vm.KeepPadding ? cardBg : Brushes.Transparent;
        r[OpacityKey] = vm.ThumbnailOpacity;
        r[PaddingKey] = vm.ThumbnailPadding;
        r[InnerCornerRadiusKey] = vm.ThumbnailInnerCornerRadius;
        r[SelectionCornerRadiusKey] = vm.ThumbnailSelectionCornerRadius;
        r[GridHeightKey] = vm.GridThumbnailHeight;
        r[ImageStretchKey] = vm.ThumbnailImageStretch;
        r[BaseWidthKey] = vm.ThumbnailBaseWidth;
        r[ViewportBufferKey] = ComputeAdaptiveViewportBuffer(vm.ThumbnailBaseWidth);
        r[ShowRatingKey] = vm.ShowThumbnailRating;
        r[ShowAnyTextKey] = vm.ShowAnyThumbnailText;
        r[ShowFileNameKey] = vm.ShowFileName;
        r[ShowTagsKey] = vm.ShowTags;
        r[ShowOrientationKey] = vm.ShowOrientation;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is not { } vm)
            return;

        var r = _window.Resources;
        switch (e.PropertyName)
        {
            case null or "":
                SyncAll(vm);
                break;
            case nameof(MainWindowViewModel.ThumbnailBorderThickness):
                r[BorderThicknessKey] = new Thickness(vm.ThumbnailBorderThickness);
                break;
            case nameof(MainWindowViewModel.ThumbnailCornerRadius):
                r[CornerRadiusKey] = vm.ThumbnailCornerRadius;
                break;
            case nameof(MainWindowViewModel.ThumbnailBorderColor):
                r[BorderBrushKey] = HexToBrushConverter.GetBrush(vm.ThumbnailBorderColor) ?? Brushes.Transparent;
                break;
            case nameof(MainWindowViewModel.ThumbnailBackgroundColor):
            {
                var cardBg = HexToBrushConverter.GetBrush(vm.ThumbnailBackgroundColor) ?? Brushes.Transparent;
                r[CardFallbackBrushKey] = cardBg;
                r[BackgroundBrushKey] = vm.KeepPadding ? cardBg : Brushes.Transparent;
                break;
            }
            case nameof(MainWindowViewModel.KeepPadding):
            {
                var cardBg = HexToBrushConverter.GetBrush(vm.ThumbnailBackgroundColor) ?? Brushes.Transparent;
                r[BackgroundBrushKey] = vm.KeepPadding ? cardBg : Brushes.Transparent;
                break;
            }
            case nameof(MainWindowViewModel.ThumbnailOpacity):
                r[OpacityKey] = vm.ThumbnailOpacity;
                break;
            case nameof(MainWindowViewModel.ThumbnailPadding):
                r[PaddingKey] = vm.ThumbnailPadding;
                break;
            case nameof(MainWindowViewModel.ThumbnailInnerCornerRadius):
                r[InnerCornerRadiusKey] = vm.ThumbnailInnerCornerRadius;
                break;
            case nameof(MainWindowViewModel.ThumbnailSelectionCornerRadius):
                r[SelectionCornerRadiusKey] = vm.ThumbnailSelectionCornerRadius;
                break;
            case nameof(MainWindowViewModel.GridThumbnailHeight):
                r[GridHeightKey] = vm.GridThumbnailHeight;
                break;
            case nameof(MainWindowViewModel.ThumbnailImageStretch):
                r[ImageStretchKey] = vm.ThumbnailImageStretch;
                break;
            case nameof(MainWindowViewModel.ThumbnailBaseWidth):
                r[BaseWidthKey] = vm.ThumbnailBaseWidth;
                r[ViewportBufferKey] = ComputeAdaptiveViewportBuffer(vm.ThumbnailBaseWidth);
                break;
            case nameof(MainWindowViewModel.ShowThumbnailRating):
                r[ShowRatingKey] = vm.ShowThumbnailRating;
                break;
            case nameof(MainWindowViewModel.ShowAnyThumbnailText):
                r[ShowAnyTextKey] = vm.ShowAnyThumbnailText;
                break;
            case nameof(MainWindowViewModel.ShowFileName):
                r[ShowFileNameKey] = vm.ShowFileName;
                break;
            case nameof(MainWindowViewModel.ShowTags):
                r[ShowTagsKey] = vm.ShowTags;
                break;
            case nameof(MainWindowViewModel.ShowOrientation):
                r[ShowOrientationKey] = vm.ShowOrientation;
                break;
        }
    }
}
