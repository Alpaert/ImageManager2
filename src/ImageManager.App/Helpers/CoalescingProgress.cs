namespace ImageManager.App.Helpers;

/// <summary>
/// Latest-value coalescing <see cref="IProgress{T}"/> adapter that posts at most one
/// pending callback onto the captured <see cref="SynchronizationContext"/> and supports
/// deterministic stop/flush so late background reports cannot overwrite terminal UI state.
/// </summary>
public sealed class CoalescingProgress<T>(Action<T> handler) : IProgress<T>
{
    private readonly Action<T> _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    private readonly SynchronizationContext? _syncContext = SynchronizationContext.Current;
    private readonly object _stateLock = new();
    private readonly object _deliveryLock = new();
    private T _latest = default!;
    private bool _hasLatest;
    private bool _scheduled;
    private bool _stopped;

    public void Report(T value)
    {
        lock (_stateLock)
        {
            if (_stopped)
                return;

            _latest = value;
            _hasLatest = true;
            if (_scheduled)
                return;

            _scheduled = true;
        }

        ScheduleDrain();
    }

    public void FlushAndStop()
    {
        lock (_deliveryLock)
        {
            T value = default!;
            bool hasValue;
            lock (_stateLock)
            {
                if (_stopped)
                    return;

                _stopped = true;
                hasValue = _hasLatest;
                if (hasValue)
                {
                    value = _latest;
                    _latest = default!;
                    _hasLatest = false;
                }
            }

            if (hasValue)
                _handler(value);
        }
    }

    public void Stop()
    {
        lock (_deliveryLock)
        {
            lock (_stateLock)
            {
                _stopped = true;
                _latest = default!;
                _hasLatest = false;
            }
        }
    }

    private void ScheduleDrain()
    {
        if (_syncContext is not null)
            _syncContext.Post(static state => ((CoalescingProgress<T>)state!).Drain(), this);
        else
            ThreadPool.QueueUserWorkItem(static state => ((CoalescingProgress<T>)state!).Drain(), this);
    }

    private void Drain()
    {
        bool reschedule = false;
        lock (_deliveryLock)
        {
            T value = default!;
            bool hasValue;
            lock (_stateLock)
            {
                if (_stopped)
                {
                    _latest = default!;
                    _hasLatest = false;
                    _scheduled = false;
                    return;
                }

                hasValue = _hasLatest;
                if (hasValue)
                {
                    value = _latest;
                    _latest = default!;
                    _hasLatest = false;
                }
            }

            if (hasValue)
                _handler(value);

            lock (_stateLock)
            {
                if (!_stopped && _hasLatest)
                    reschedule = true;
                else
                    _scheduled = false;
            }
        }

        if (reschedule)
            ScheduleDrain();
    }
}
