// Lo que evita la pausa cuando un camino se corta.
// El tráfico ligero (voz, control remoto) sale siempre también por el camino de reserva: QUIC descarta la copia que llega
// segunda, así que un corte no se nota. Es la idea de engarde y del modo redundante de Speedify, limitada para no gastar datos.
// Del resto se guarda lo último enviado y, si el camino calla, se reenvía por el otro lo que quedó sin respuesta, como XLINK.
namespace QuicPunch.Multipath;

internal sealed partial class MultipathLink
{
    private const int KeptPackets = 1024, SmallPacket = 300;
    private const int MirrorBytes = BulkBytes, MirrorBytesOnMobileData = 50_000; // Per second and direction.
    private readonly object _sentGate = new();
    private Sent[]? _sent;
    private int _sentNext;
    // Only the outgoing loop uses these: traffic of this second and of the one before.
    private long _secondStart;
    private int _secondBytes, _secondPackets, _secondSmall, _secondSmallCount, _previousBytes, _previousPackets, _previousSmallCount;

    private struct Sent
    {
        internal byte[] Data;
        internal int Length;
        internal long At;
        internal bool Copied;
        internal uint Sequence;
        internal NetworkPath Path;
    }

    private void Protect(ReadOnlySpan<byte> packet, NetworkPath active, uint sequence, long now)
    {
        var standby = Volatile.Read(ref _standby);
        if (standby.Length == 0 || standby[0] == active) return;
        bool copied = ShouldMirror(packet.Length, standby[0].Backup);
        if (copied) Send(standby[0], packet, sequence, now);
        Keep(packet, active, sequence, copied, now);
    }

    private void Keep(ReadOnlySpan<byte> packet, NetworkPath path, uint sequence, bool copied, long now)
    {
        lock (_sentGate)
        {
            _sent ??= new Sent[KeptPackets];
            ref var slot = ref _sent[_sentNext];
            _sentNext = (_sentNext + 1) % KeptPackets;
            if (slot.Data == null || slot.Data.Length < packet.Length) slot.Data = new byte[Math.Max(1500, packet.Length)];
            packet.CopyTo(slot.Data);
            (slot.Length, slot.At, slot.Copied, slot.Sequence, slot.Path) = (packet.Length, now, copied, sequence, path);
        }
    }

    private void Measure(int length, long now)
    {
        if (now - _secondStart >= 1000)
        {
            (_previousBytes, _previousPackets, _previousSmallCount) = now - _secondStart < 2000 ? (_secondBytes, _secondPackets, _secondSmallCount) : (0, 0, 0);
            (_secondStart, _secondBytes, _secondPackets, _secondSmall, _secondSmallCount) = (now, 0, 0, 0, 0);
        }
        _secondBytes += length;
        _secondPackets++;
        if (length > SmallPacket) return;
        _secondSmall += length;
        _secondSmallCount++;
    }

    // Whether a large transfer goes on in either direction, and whether there is a call as well.
    private void MeasureLoad(long now)
    {
        if (now < _nextLoad) return;
        _nextLoad = now + 500;
        long received = Interlocked.Read(ref _receivedBytes);
        _loaded = received - _receivedBefore > BulkBytes / 2 || Math.Max(_previousBytes, _secondBytes) > BulkBytes;
        _receivedBefore = received;
        _realtime = Math.Max(_previousSmallCount, _secondSmallCount) >= 15 && _host.Realtime?.Invoke() == true;
    }

    private bool ShouldMirror(int length, bool mobileData)
    {
        if (!_host.Mirror) return false;
        // The acknowledgements of a file are not worth the data: the next one repeats what the previous one said.
        if (mobileData && _loaded && !_realtime) return false;
        // A loose heartbeat or message is not worth waking the mobile radio for.
        if (mobileData && Math.Max(_previousPackets, _secondPackets) < 10) return false;
        int limit = mobileData ? MirrorBytesOnMobileData : MirrorBytes;
        // Next to a video or a file, only the small packets: a copy of part of a large flow protects nothing.
        return Math.Max(_previousBytes, _secondBytes) <= limit || length <= SmallPacket && _secondSmall <= limit / 2;
    }

    /// <summary>Sends again what the silent path left without an answer, oldest first.</summary>
    private void Reinject(NetworkPath silent, NetworkPath target, long now)
    {
        long since = silent.LastReceived - (long)Math.Max(silent.Rtt, silent.Out?.Rtt ?? 0) - 5;
        int count = 0;
        lock (_sentGate)
        {
            if (_sent == null) return;
            for (int i = 0; i < KeptPackets; i++)
            {
                ref var slot = ref _sent[(_sentNext + i) % KeptPackets];
                if (slot.Data == null || slot.Copied || slot.Path != silent || slot.At < since || now - slot.At > 2000) continue;
                slot.Copied = true;
                Send(target, slot.Data.AsSpan(0, slot.Length), slot.Sequence, now);
                count++;
            }
        }
        if (count > 0) MobilityLog.Record("path-resent", count, now - silent.LastReceived);
    }
}
