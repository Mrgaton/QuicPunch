// Cola de paquetes acotada en tiempo y en memoria. Lo que lleva demasiado esperando se descarta, lo más antiguo primero:
// QUIC recupera lo que haga falta, y la voz vieja no sirve. El tope en tiempo vale igual para un enlace lento que para uno
// rápido; uno en bytes sería un retraso enorme en el primero o una cola ridícula en el segundo. Varios
// productores y un solo consumidor.
using System.Buffers.Binary;

namespace QuicNet.Relay;

internal sealed class PacketQueue
{
    internal const int MaxPacket = 2048;
    private const int Header = 6; // Hora de llegada y largo.
    private readonly object _gate = new();
    private readonly SemaphoreSlim _ready = new(0);
    private byte[] _ring = [];
    private readonly int _capacity;
    private readonly int _maxDelay;
    private int _head, _used, _packets;
    private long _dropped, _accepted;

    internal PacketQueue(int capacity, int maxDelayMs = 150) => (_capacity, _maxDelay) = (capacity, maxDelayMs);

    internal long Dropped => Interlocked.Read(ref _dropped);
    internal long AcceptedBytes => Interlocked.Read(ref _accepted);
    internal int Count { get { lock (_gate) return _packets; } }

    internal void Enqueue(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty || packet.Length > MaxPacket) return;
        bool wake;
        lock (_gate)
        {
            int needed = packet.Length + Header, now = Environment.TickCount;
            while (_used + needed > _capacity || Stale(now)) DropOldest();
            if (_ring.Length < _used + needed) Grow(_used + needed);
            Span<byte> header = stackalloc byte[Header];
            BinaryPrimitives.WriteInt32BigEndian(header, now);
            BinaryPrimitives.WriteUInt16BigEndian(header[4..], (ushort)packet.Length);
            Write(header);
            Write(packet);
            _packets++;
            _accepted += packet.Length;
            wake = _ready.CurrentCount == 0;
        }
        if (wake) _ready.Release();
    }

    /// <summary>Espera a que haya algo y copia cuantos paquetes quepan, cada uno con su largo delante. Nunca espera a llenar.</summary>
    internal async ValueTask<int> DequeueAsync(Memory<byte> destination, CancellationToken token)
    {
        while (true)
        {
            int written = 0;
            lock (_gate)
            {
                int now = Environment.TickCount;
                while (Stale(now)) DropOldest();
                while (_packets > 0)
                {
                    int size = PeekLength() + 2;
                    if (written + size > destination.Length) break;
                    Advance(4); // La hora se queda aquí.
                    Read(destination.Span.Slice(written, size));
                    written += size;
                    _packets--;
                }
            }
            if (written > 0) return written;
            await _ready.WaitAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>Separa los paquetes de un mensaje. Falso si está mal formado; los anteriores al error ya se habrán entregado.</summary>
    internal static bool Split(ReadOnlySpan<byte> message, PacketQueue target)
    {
        while (!message.IsEmpty)
        {
            if (message.Length < 2) return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(message);
            if (length is 0 or > MaxPacket || message.Length < length + 2) return false;
            target.Enqueue(message.Slice(2, length));
            message = message[(length + 2)..];
        }
        return true;
    }

    private void Grow(int needed)
    {
        byte[] ring = new byte[Math.Min(_capacity, Math.Max(needed, Math.Max(16 * 1024, _ring.Length * 2)))];
        int used = _used;
        Read(ring.AsSpan(0, used));
        (_ring, _head, _used) = (ring, 0, used);
    }

    private int Peek(int at) => _ring[(_head + at) % _ring.Length];
    private int PeekLength() => Peek(4) << 8 | Peek(5);
    // El último paquete nunca caduca: tras una pausa larga más vale tarde que nada.
    private bool Stale(int now) => _packets > 1 && now - (Peek(0) << 24 | Peek(1) << 16 | Peek(2) << 8 | Peek(3)) > _maxDelay;

    private void DropOldest()
    {
        Advance(PeekLength() + Header);
        _dropped++;
        _packets--;
    }

    private void Advance(int count) { _head = (_head + count) % _ring.Length; _used -= count; }

    private void Write(ReadOnlySpan<byte> data)
    {
        int tail = (_head + _used) % _ring.Length, first = Math.Min(data.Length, _ring.Length - tail);
        data[..first].CopyTo(_ring.AsSpan(tail));
        data[first..].CopyTo(_ring);
        _used += data.Length;
    }

    private void Read(Span<byte> destination)
    {
        if (destination.IsEmpty) return;
        int first = Math.Min(destination.Length, _ring.Length - _head);
        _ring.AsSpan(_head, first).CopyTo(destination);
        _ring.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
        Advance(destination.Length);
    }
}
