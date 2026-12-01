using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace ImageManager.App.Controls;

/// <summary>
/// 附加行为：为 <see cref="PopupFlyoutBase"/>（含 <see cref="Flyout"/>）启用宿主窗口 <c>OverlayLayer</c> 渲染，
/// 并自动附加 <c>liquid-glass-flyout</c> 呈现器样式类，使其可通过 Skia 液态玻璃实时折射后方画面。
/// </summary>
public static class LiquidGlassFlyoutHelper
{
    public const string LiquidGlassPresenterClass = "liquid-glass-flyout";

    public static readonly AttachedProperty<bool> EnableLiquidGlassProperty =
        AvaloniaProperty.RegisterAttached<PopupFlyoutBase, bool>(
            "EnableLiquidGlass",
            typeof(LiquidGlassFlyoutHelper));

    static LiquidGlassFlyoutHelper()
    {
        EnableLiquidGlassProperty.Changed.AddClassHandler<PopupFlyoutBase>(OnEnableLiquidGlassChanged);
    }

    public static bool GetEnableLiquidGlass(PopupFlyoutBase element) =>
        element.GetValue(EnableLiquidGlassProperty);

    public static void SetEnableLiquidGlass(PopupFlyoutBase element, bool value) =>
        element.SetValue(EnableLiquidGlassProperty, value);

    private static void OnEnableLiquidGlassChanged(PopupFlyoutBase flyout, AvaloniaPropertyChangedEventArgs e)
    {
        var enabled = e.NewValue is true;
        flyout.Opening -= OnFlyoutOpening;
        if (!enabled)
            return;

        ApplyOverlayMode(flyout);
        flyout.Opening += OnFlyoutOpening;
    }

    private static void OnFlyoutOpening(object? sender, EventArgs e)
    {
        if (sender is PopupFlyoutBase flyout)
            ApplyOverlayMode(flyout);
    }

    private static void ApplyOverlayMode(PopupFlyoutBase flyout)
    {
        flyout.Popup.ShouldUseOverlayLayer = true;
        if (flyout is Flyout concreteFlyout &&
            !concreteFlyout.FlyoutPresenterClasses.Contains(LiquidGlassPresenterClass))
        {
            concreteFlyout.FlyoutPresenterClasses.Add(LiquidGlassPresenterClass);
        }
    }
}
