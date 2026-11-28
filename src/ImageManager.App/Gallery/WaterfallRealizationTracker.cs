using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Generators;
using ImageManager.App.Services;

namespace ImageManager.App.Gallery;

internal readonly record struct RealizedWaterfallContainer(
    Control Control,
    object? Item,
    object? RecycleKey,
    bool NeedsContainer);

/// <summary>
/// Tracks realized waterfall container geometry for incremental layout skips
/// and pairs leaving/entering viewport indices for in-place container rebinding
/// without visual tree detach/attach churn.
/// </summary>
internal sealed class WaterfallRealizationTracker
{
    private readonly Dictionary<Control, Rect> _arrangedRects = new(ReferenceEqualityComparer.Instance);

    public bool NeedsMeasure(Control control, ImageDisplayItemRect rect) =>
        !control.IsMeasureValid ||
        !_arrangedRects.TryGetValue(control, out var lastRect) ||
        lastRect.Width != rect.Width ||
        lastRect.Height != rect.Height;

    public bool IsArrangedAt(Control control, Rect targetRect) =>
        control.IsArrangeValid &&
        _arrangedRects.TryGetValue(control, out var lastRect) &&
        lastRect == targetRect;

    public void RecordArranged(Control control, Rect targetRect) =>
        _arrangedRects[control] = targetRect;

    public void Invalidate(Control control) =>
        _arrangedRects.Remove(control);

    public void Clear() =>
        _arrangedRects.Clear();

    public bool Reconcile(
        Dictionary<int, RealizedWaterfallContainer> realized,
        int[] leaving,
        IReadOnlyList<int> entering,
        IReadOnlyList<object?>? items,
        ItemContainerGenerator? generator,
        Action<int> realize,
        Action<RealizedWaterfallContainer> removeContainer)
    {
        if (leaving.Length == 0 && entering.Count == 0)
            return false;

        Dictionary<object, Stack<RealizedWaterfallContainer>>? reusable = null;
        foreach (var oldIndex in leaving)
        {
            if (!realized.Remove(oldIndex, out var entry))
                continue;

            if (entering.Count > 0 && entry.NeedsContainer && entry.RecycleKey is not null)
            {
                reusable ??= new Dictionary<object, Stack<RealizedWaterfallContainer>>();
                if (!reusable.TryGetValue(entry.RecycleKey, out var stack))
                    reusable[entry.RecycleKey] = stack = new Stack<RealizedWaterfallContainer>();
                stack.Push(entry);
            }
            else
            {
                removeContainer(entry);
            }
        }

        foreach (var newIndex in entering)
        {
            if (reusable is not null && generator is not null && items is not null)
            {
                var item = items[newIndex];
                if (generator.NeedsContainer(item, newIndex, out var recycleKey) && recycleKey is not null &&
                    reusable.TryGetValue(recycleKey, out var stack) && stack.TryPop(out var reused))
                {
                    // Rebind while attached to the visual tree so ContentPresenter reuses its child template.
                    _arrangedRects.Remove(reused.Control);
                    generator.PrepareItemContainer(reused.Control, item, newIndex);
                    realized.Add(newIndex, new RealizedWaterfallContainer(reused.Control, item, recycleKey, true));
                    generator.ItemContainerPrepared(reused.Control, item, newIndex);
                    continue;
                }
            }

            realize(newIndex);
        }

        if (reusable is not null)
        {
            foreach (var stack in reusable.Values)
            {
                while (stack.TryPop(out var leftover))
                    removeContainer(leftover);
            }
        }

        return true;
    }
}
