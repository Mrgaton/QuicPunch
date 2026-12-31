namespace QuicNet.Video;

/// <summary>
/// Decides when each received picture is shown. The reference is the fastest recent delivery, so one late picture never
/// adds a lasting delay, and the wait covers the variation the network really has, up to the margin the viewer accepts.
/// All times are milliseconds; capture and arrival use different clocks.
/// </summary>
internal sealed class VideoPlayoutClock
{
    /// <summary>A larger margin is a deliberate choice against cuts that have not happened yet, so it is kept whole.</summary>
    internal const int AdaptiveMaximumMs = 150;
    // Long enough to keep the fastest delivery, short enough to follow a new route and the drift between both clocks.
    private const double FloorWindowMs = 10_000;
    private const double CoveredShare = 0.97;
    private const double SafetyMs = 3;
    // Giving the delay back this slowly cannot be seen: about one millisecond every two pictures at 60 FPS.
    private const double ReleasePerMs = 0.03;

    private readonly double[] _transits = new double[120], _sorted = new double[120];
    private int _next, _count;
    private double _floor = double.PositiveInfinity, _previousFloor = double.PositiveInfinity, _floorSince, _lastArrival;

    /// <summary>The wait added to the fastest delivery.</summary>
    internal double DelayMs { get; private set; }

    internal void Reset()
    {
        _next = _count = 0;
        _floor = _previousFloor = double.PositiveInfinity;
        DelayMs = 0;
    }

    /// <summary>When to show a picture that has not been scheduled yet.</summary>
    internal double Due(double captureMs) => captureMs + Math.Min(_floor, _previousFloor) + DelayMs;

    /// <returns>When to show the picture, on the arrival clock.</returns>
    internal double Schedule(double captureMs, double arrivalMs, int marginMs)
    {
        double transit = arrivalMs - captureMs;
        if (_count == 0) (_floorSince, _lastArrival) = (arrivalMs, arrivalMs);
        else if (arrivalMs - _floorSince >= FloorWindowMs)
        {
            (_previousFloor, _floor, _floorSince) = (_floor, double.PositiveInfinity, arrivalMs);
        }
        _floor = Math.Min(_floor, transit);
        _transits[_next] = transit;
        _next = (_next + 1) % _transits.Length;
        _count = Math.Min(_count + 1, _transits.Length);

        if (marginMs > AdaptiveMaximumMs || marginMs == 0) DelayMs = marginMs;
        else
        {
            _transits.AsSpan(0, _count).CopyTo(_sorted);
            Array.Sort(_sorted, 0, _count);
            double variation = _sorted[(int)Math.Ceiling(_count * CoveredShare) - 1] - Math.Min(_floor, _previousFloor);
            double wanted = Math.Min(marginMs, variation + SafetyMs);
            DelayMs = Math.Max(wanted, Math.Min(DelayMs, marginMs) - Math.Max(0, arrivalMs - _lastArrival) * ReleasePerMs);
        }
        _lastArrival = arrivalMs;
        return Due(captureMs);
    }
}
