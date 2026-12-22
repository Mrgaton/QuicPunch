namespace QuicPunch.Helpers;

/// <summary>Presupuesto global: admite ráfagas de hasta capacity y repone perSecond unidades por segundo.</summary>
internal sealed class TokenBucket(int capacity, int perSecond)
{
    private readonly object _gate = new();
    private double _tokens = capacity;
    private long _updated = Environment.TickCount64;

    internal bool TryTake() => TryTake(Environment.TickCount64);

    internal bool TryTake(long now)
    {
        lock (_gate)
        {
            _tokens = Math.Min(capacity, _tokens + Math.Max(0, now - _updated) * (perSecond / 1000.0));
            _updated = now;
            if (_tokens < 1) return false;
            _tokens--;
            return true;
        }
    }
}
