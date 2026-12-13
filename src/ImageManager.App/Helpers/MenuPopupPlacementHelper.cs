using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;

namespace ImageManager.App.Helpers;

/// <summary>
/// Overrides the submenu <c>PART_Popup</c> placement and offset on a <see cref="MenuItem"/>
/// so bottom-docked menus can open upward into the host window instead of overflowing outside.
/// </summary>
public sealed class MenuPopupPlacementHelper
{
    private const string PopupPartName = "PART_Popup";
    private static readonly ConditionalWeakTable<MenuItem, HookState> Hooks = new();

    public static readonly AttachedProperty<PlacementMode?> PlacementProperty =
        AvaloniaProperty.RegisterAttached<MenuPopupPlacementHelper, MenuItem, PlacementMode?>("Placement");

    public static readonly AttachedProperty<double?> VerticalOffsetProperty =
        AvaloniaProperty.RegisterAttached<MenuPopupPlacementHelper, MenuItem, double?>("VerticalOffset");

    static MenuPopupPlacementHelper()
    {
        PlacementProperty.Changed.AddClassHandler<MenuItem>(OnPlacementOptionChanged);
        VerticalOffsetProperty.Changed.AddClassHandler<MenuItem>(OnPlacementOptionChanged);
    }

    public static PlacementMode? GetPlacement(MenuItem element) => element.GetValue(PlacementProperty);
    public static void SetPlacement(MenuItem element, PlacementMode? value) => element.SetValue(PlacementProperty, value);

    public static double? GetVerticalOffset(MenuItem element) => element.GetValue(VerticalOffsetProperty);
    public static void SetVerticalOffset(MenuItem element, double? value) => element.SetValue(VerticalOffsetProperty, value);

    private static void OnPlacementOptionChanged(MenuItem menuItem, AvaloniaPropertyChangedEventArgs _)
    {
        var state = EnsureHooked(menuItem);
        var popup = ResolvePopup(menuItem, state);
        if (popup != null)
            ApplyOptions(menuItem, popup);
    }

    private static HookState EnsureHooked(MenuItem menuItem)
    {
        if (Hooks.TryGetValue(menuItem, out var existing))
            return existing;

        var state = new HookState();
        Hooks.Add(menuItem, state);
        menuItem.TemplateApplied += OnMenuItemTemplateApplied;
        menuItem.SubmenuOpened += OnMenuItemSubmenuOpened;
        return state;
    }

    private static void OnMenuItemTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (sender is not MenuItem menuItem)
            return;

        var popup = e.NameScope.Find<Popup>(PopupPartName);
        if (Hooks.TryGetValue(menuItem, out var state))
            state.Popup = popup != null ? new WeakReference<Popup>(popup) : null;

        if (popup != null)
            ApplyOptions(menuItem, popup);
    }

    private static void OnMenuItemSubmenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem || !Hooks.TryGetValue(menuItem, out var state))
            return;

        var popup = ResolvePopup(menuItem, state);
        if (popup != null)
            ApplyOptions(menuItem, popup);
    }

    private static Popup? ResolvePopup(MenuItem menuItem, HookState state)
    {
        if (state.Popup != null && state.Popup.TryGetTarget(out var cached))
            return cached;

        Popup? fallback = null;
        foreach (var child in menuItem.GetTemplateDescendants())
        {
            if (child is not Popup popup)
                continue;

            if (string.Equals(popup.Name, PopupPartName, StringComparison.Ordinal))
            {
                state.Popup = new WeakReference<Popup>(popup);
                return popup;
            }

            fallback ??= popup;
        }

        if (fallback != null)
            state.Popup = new WeakReference<Popup>(fallback);

        return fallback;
    }

    private static void ApplyOptions(MenuItem menuItem, Popup popup)
    {
        if (GetPlacement(menuItem) is { } placement)
            popup.Placement = placement;

        if (GetVerticalOffset(menuItem) is { } verticalOffset)
            popup.VerticalOffset = verticalOffset;
    }

    private sealed class HookState
    {
        public WeakReference<Popup>? Popup { get; set; }
    }
}
