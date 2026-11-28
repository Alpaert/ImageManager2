using ImageManager.Core.Services;

namespace ImageManager.App.Helpers;

/// <summary>
/// Wraps Avalonia's <see cref="Avalonia.Threading.Dispatcher.UIThread"/> behind <see cref="IDispatcher"/>.
/// </summary>
public class AvaloniaDispatcher : IDispatcher
{
    public void Post(Action action)
        => Avalonia.Threading.Dispatcher.UIThread.Post(action);

    public void PostBackground(Action action)
        => Avalonia.Threading.Dispatcher.UIThread.Post(action, Avalonia.Threading.DispatcherPriority.Background);

    public Task InvokeAsync(Action action)
        => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();

    public Task InvokeAsync(Func<Task> callback)
        => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(callback);

    public Task<T> InvokeAsync<T>(Func<T> callback)
        => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(callback).GetTask();

    public Task<T> InvokeAsync<T>(Func<Task<T>> callback)
        => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(callback);
}
