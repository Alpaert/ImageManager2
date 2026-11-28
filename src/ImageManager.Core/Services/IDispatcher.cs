namespace ImageManager.Core.Services;

/// <summary>
/// Abstraction over UI-thread dispatcher so Infrastructure services
/// can marshal callbacks to the UI thread without depending on Avalonia.
/// </summary>
public interface IDispatcher
{
    /// <summary>Post an action to the UI thread (fire-and-forget).</summary>
    void Post(Action action);

    /// <summary>
    /// Post a lower-priority action to the UI thread so it yields to user input and rendering.
    /// Defaults to <see cref="Post"/> for lightweight test doubles.
    /// </summary>
    void PostBackground(Action action) => Post(action);

    /// <summary>Invoke an action on the UI thread asynchronously.</summary>
    Task InvokeAsync(Action action);

    /// <summary>Invoke an async operation on the UI thread.</summary>
    Task InvokeAsync(Func<Task> callback);

    /// <summary>Invoke a function on the UI thread and return its result.</summary>
    Task<T> InvokeAsync<T>(Func<T> callback);

    /// <summary>Invoke an async function on the UI thread and return its result.</summary>
    Task<T> InvokeAsync<T>(Func<Task<T>> callback);
}
