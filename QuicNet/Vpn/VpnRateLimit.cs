// Límites de velocidad: al enviar se espera turno, al recibir se descarta lo que sobra.
using System.Diagnostics;

namespace QuicNet.Vpn;

/// <summary>Cubo de fichas en bytes. Sin límite no toma ningún cerrojo.</summary>
/// <param name="burst">Tiempo de tráfico al máximo que puede acumularse.</param>
internal sealed class VpnRateBucket(TimeSpan burst)
{
    private const double MinimumBurst = 2 * 9000; // Siempre tiene que caber un paquete del MTU máximo.
    private readonly object _gate = new();
    private long _limit;
    private double _tokens;
    private long _updated;

    /// <summary>Bits por segundo; 0 es sin límite.</summary>
    public long Limit
    {
        get => Volatile.Read(ref _limit);
        set
        {
            if (Volatile.Read(ref _limit) == value) return;
            lock (_gate)
            {
                _limit = value;
                _tokens = Capacity;
                _updated = Stopwatch.GetTimestamp();
            }
        }
    }

    private double Capacity => Math.Max(MinimumBurst, _limit / 8.0 * burst.TotalSeconds);

    public bool TryTake(int bytes) => TryTake(bytes, Stopwatch.GetTimestamp());
    internal bool TryTake(int bytes, long now)
    {
        if (Volatile.Read(ref _limit) == 0) return true;
        lock (_gate)
        {
            if (_limit == 0) return true;
            Refill(now);
            if (_tokens < bytes) return false;
            _tokens -= bytes;
            return true;
        }
    }

    /// <summary>Gasta siempre, aunque quede en deuda, y dice cuánto hay que esperar antes de enviar.</summary>
    public TimeSpan Reserve(int bytes) => Reserve(bytes, Stopwatch.GetTimestamp());
    internal TimeSpan Reserve(int bytes, long now)
    {
        if (Volatile.Read(ref _limit) == 0) return TimeSpan.Zero;
        lock (_gate)
        {
            if (_limit == 0) return TimeSpan.Zero;
            Refill(now);
            _tokens -= bytes;
            return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens * 8 / _limit);
        }
    }

    private void Refill(long now)
    {
        _tokens = Math.Min(Capacity, _tokens + Math.Max(0, Stopwatch.GetElapsedTime(_updated, now).TotalSeconds) * _limit / 8);
        _updated = now;
    }

    /// <summary>El más estricto de los dos, donde 0 es sin límite.</summary>
    public static long Strictest(long first, long second) => first == 0 ? second : second == 0 ? first : Math.Min(first, second);
}

/// <summary>Cola corta de un equipo. Retrasar unas décimas de segundo deja que TCP se ajuste sin perder paquetes en cada ráfaga.</summary>
internal sealed class VpnShaper(VpnRateBucket zone, CancellationToken stop)
{
    private readonly Queue<(int Size, Action Send)> _queue = new();
    private int _bytes;
    private bool _pumping;
    public VpnRateBucket Peer { get; } = new(TimeSpan.FromMilliseconds(50));

    /// <summary>También cuando se acaba de quitar el límite: adelantar a lo que espera desordenaría la conexión.</summary>
    public bool IsNeeded { get { if (Peer.Limit != 0 || zone.Limit != 0) return true; lock (_queue) return _pumping; } }

    public bool Enqueue(int size, Action send)
    {
        long limit = VpnRateBucket.Strictest(Peer.Limit, zone.Limit);
        long maximum = Math.Max(4 * 9000, limit / 8 / 5); // 200 ms
        lock (_queue)
        {
            if (stop.IsCancellationRequested || _bytes + size > maximum && _queue.Count > 0) return false;
            _queue.Enqueue((size, send));
            _bytes += size;
            if (_pumping) return true;
            _pumping = true;
        }
        _ = Task.Run(PumpAsync);
        return true;
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                (int Size, Action Send) next;
                lock (_queue)
                {
                    if (!_queue.TryDequeue(out next)) { _pumping = false; return; }
                }
                var own = Peer.Reserve(next.Size);
                var shared = zone.Reserve(next.Size);
                var wait = own > shared ? own : shared;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stop).ConfigureAwait(false);
                lock (_queue) _bytes -= next.Size;
                next.Send();
            }
        }
        catch (Exception ex)
        {
            lock (_queue) { _queue.Clear(); _bytes = 0; _pumping = false; }
            if (ex is not OperationCanceledException) Console.Error.WriteLine($"[VPN] Envío con límite interrumpido: {ex.Message}");
        }
    }
}
