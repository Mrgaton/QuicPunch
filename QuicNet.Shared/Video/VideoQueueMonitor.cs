using System.Diagnostics;

namespace QuicNet.Video;

/// <summary>
/// Measures, from the acknowledgement of each video unit, how long the units wait in queues on the way to one viewer.
/// A lost packet delays its own unit while later ones keep arriving; a full connection delays all of them. Only the
/// second is a queue. The caller serializes the access.
/// </summary>
internal sealed class VideoQueueMonitor
{
    private const double FloorWindowMs = 15_000;
    private const double RecentMs = 250;
    // A larger unit takes a while to transmit even through an empty connection.
    private const int SmallUnitBytes = 16 * 1024;

    private readonly record struct Unit(uint Sequence, long SentAt, int Bytes, bool Alone);
    private readonly List<Unit> _pending = new(); // Ordered by sequence.
    private readonly (double DelayMs, long At)[] _recent = new (double, long)[3];
    private int _next;
    private uint _newest;
    private double _floor = double.PositiveInfinity, _previousFloor = double.PositiveInfinity;
    private long _floorSince;

    internal long AcknowledgedBytes { get; private set; }
    private double Floor => Math.Min(_floor, _previousFloor);

    /// <summary>The queue that a connection may hold before the encoder should wait for it to drain.</summary>
    internal static double BudgetMs(double frameMs) => Math.Max(30, frameMs * 1.5);

    internal void Reset()
    {
        _pending.Clear();
        Array.Clear(_recent);
        _newest = 0;
        _floor = _previousFloor = double.PositiveInfinity;
    }

    internal void Sent(uint sequence, int bytes, long now) =>
        _pending.Add(new(sequence, now, bytes, _pending.Count == 0 && bytes <= SmallUnitBytes));

    internal void Abandoned(uint sequence)
    {
        int index = _pending.FindIndex(unit => unit.Sequence == sequence);
        if (index >= 0) _pending.RemoveAt(index);
    }

    internal void Acknowledged(uint sequence, long now)
    {
        int index = _pending.FindIndex(unit => unit.Sequence == sequence);
        if (index < 0) return;
        var unit = _pending[index];
        _pending.RemoveAt(index);
        AcknowledgedBytes += unit.Bytes;
        // Overtaken by a later unit: it was lost and sent again.
        if (sequence < _newest) return;
        _newest = sequence;
        double delay = Milliseconds(unit.SentAt, now);
        if (unit.Alone)
        {
            // Nothing of ours was waiting, so this is what the route takes now, even if it used to be faster.
            (_floor, _previousFloor, _floorSince) = (delay, double.PositiveInfinity, now);
        }
        else if (Milliseconds(_floorSince, now) >= FloorWindowMs)
        {
            (_previousFloor, _floor, _floorSince) = (_floor, delay, now);
        }
        else _floor = Math.Min(_floor, delay);
        _recent[_next] = (delay, now);
        _next = (_next + 1) % _recent.Length;
    }

    /// <param name="routeMs">Lowest round trip of the connection, used until a unit has been acknowledged.</param>
    internal double QueueMs(long now, double routeMs)
    {
        // With at most one unit on its way there is nothing to wait for.
        if (_pending.Count < 2) return 0;
        double floor = Floor;
        if (double.IsPositiveInfinity(floor))
        {
            if (!double.IsFinite(routeMs)) return 0;
            floor = routeMs + 20; // The viewer may wait before it acknowledges.
        }
        double queue = 0;
        // One unit may be late because of a loss, but not also the next one.
        int unacknowledged = _pending.FindIndex(unit => unit.Sequence > _newest);
        if (unacknowledged >= 0 && unacknowledged + 1 < _pending.Count)
            queue = Milliseconds(_pending[unacknowledged + 1].SentAt, now) - floor;
        double recent = double.PositiveInfinity;
        foreach (var (delay, at) in _recent)
            recent = Math.Min(recent, at == 0 || Milliseconds(at, now) > RecentMs ? 0 : delay - floor);
        return Math.Max(0, Math.Max(queue, recent));
    }

    private static double Milliseconds(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
}
