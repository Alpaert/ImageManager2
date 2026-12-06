namespace ImageManager.App.Gallery;

/// <summary>
/// Breaks rapid two-width ping-pong reflow loops (for example if an external layout
/// boundary oscillates viewport width between W and W-delta) while allowing normal
/// window resizes, detail-pane drags, and zoom/layout-mode changes unimpeded.
/// </summary>
internal sealed class ContinuousReflowOscillationGuard
{
    internal const double WidthMatchTolerance = 1.5;
    internal const int TripTransitionThreshold = 4;
    internal static readonly TimeSpan PingPongWindow = TimeSpan.FromMilliseconds(800);
    internal static readonly TimeSpan LockReleaseCooldown = TimeSpan.FromMilliseconds(1500);

    private double _pairNarrower;
    private double _pairWider;
    private int _transitionCount;
    private TimeSpan _lastTransitionTime;
    private bool _locked;

    public bool IsLocked => _locked;

    public void Reset()
    {
        _pairNarrower = 0;
        _pairWider = 0;
        _transitionCount = 0;
        _lastTransitionTime = TimeSpan.Zero;
        _locked = false;
    }

    /// <summary>
    /// Evaluates whether a width-only continuous geometry reflow from
    /// <paramref name="currentWidth"/> to <paramref name="requestedWidth"/> should run.
    /// Returns false when a rapid two-width ping-pong loop has tripped the circuit breaker.
    /// </summary>
    public bool TryAllowWidthOnlyReflow(double currentWidth, double requestedWidth, TimeSpan now, out bool justTripped)
    {
        justTripped = false;
        if (!double.IsFinite(currentWidth) || !double.IsFinite(requestedWidth) ||
            currentWidth <= 0 || requestedWidth <= 0)
            return true;

        var narrower = Math.Min(currentWidth, requestedWidth);
        var wider = Math.Max(currentWidth, requestedWidth);

        if (_locked)
        {
            if (MatchesLockedPair(currentWidth, requestedWidth))
            {
                if (now - _lastTransitionTime <= LockReleaseCooldown)
                {
                    _lastTransitionTime = now;
                    return false;
                }
                Reset();
            }
            else
            {
                // A genuinely different viewport width ended the two-width oscillation.
                Reset();
            }
        }

        if (_transitionCount > 0 &&
            now - _lastTransitionTime <= PingPongWindow &&
            MatchesTrackedPair(narrower, wider))
        {
            _transitionCount++;
            _lastTransitionTime = now;

            if (_transitionCount >= TripTransitionThreshold)
            {
                _locked = true;
                justTripped = true;
                // Prefer settling on the narrower width so right-edge cards are never clipped.
                return requestedWidth < currentWidth;
            }

            return true;
        }

        _pairNarrower = narrower;
        _pairWider = wider;
        _transitionCount = 1;
        _lastTransitionTime = now;
        return true;
    }

    private bool MatchesTrackedPair(double narrower, double wider) =>
        Math.Abs(narrower - _pairNarrower) <= WidthMatchTolerance &&
        Math.Abs(wider - _pairWider) <= WidthMatchTolerance;

    private bool MatchesLockedPair(double currentWidth, double requestedWidth)
    {
        var currentMatches = Math.Abs(currentWidth - _pairNarrower) <= WidthMatchTolerance ||
                             Math.Abs(currentWidth - _pairWider) <= WidthMatchTolerance;
        var requestedMatches = Math.Abs(requestedWidth - _pairNarrower) <= WidthMatchTolerance ||
                               Math.Abs(requestedWidth - _pairWider) <= WidthMatchTolerance;
        return currentMatches && requestedMatches;
    }
}
