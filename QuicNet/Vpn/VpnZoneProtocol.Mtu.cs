// El MTU de cada pareja de equipos: cada extremo calcula el suyo, lo anuncia al otro y se usa el menor.
using System.Buffers.Binary;
using QuicPunch.Datagrams;

namespace QuicNet.Vpn;

/// <summary>Cuánto cabe en un datagrama de la conexión con un equipo, sin perseguir cada paso de su búsqueda de MTU.</summary>
internal sealed class VpnPathMtu
{
    // Por debajo del mínimo de IPv6 no compensa reducir: se parte el paquete en el transporte.
    internal const int Smallest = 1280;
    private const long Settled = 10_000;
    private int _value, _candidate;
    private long _since;

    /// <summary>0 mientras no se sabe. TCP recuerda diez minutos un tamaño pequeño, así que solo se baja a uno que ya es estable.</summary>
    public int Value => Volatile.Read(ref _value);

    public void Sample(int capacity, long now)
    {
        int current = Value;
        if (capacity == current) { _candidate = 0; return; }
        if (capacity > current) { Volatile.Write(ref _value, capacity); _candidate = 0; return; }
        if (_candidate != capacity) { _candidate = capacity; _since = now; }
        else if (now - _since >= Settled) { Volatile.Write(ref _value, capacity); _candidate = 0; }
    }

    /// <param name="ceiling">MTU de la interfaz, o el que el usuario ha fijado para ese equipo.</param>
    public int Fit(int ceiling) => Value >= Smallest ? Math.Min(ceiling, Value) : ceiling;
}

internal sealed partial class VpnZoneProtocol
{
    // Versiones anteriores miden a mano mandando paquetes de prueba. IPv4 empieza siempre por 4: no se confunden.
    private const byte MtuMarker = 0x21;
    private const int ProbeHeader = 20;
    private const byte ProbeRequest = 1, ProbeAccepted = 2, ProbeTooLarge = 3;

    private Link[] ConnectedLinks(VpnZoneTunnel tunnel) => _links.Values.Where(link => link.Contains(tunnel.Id) &&
        !ExplicitlyDenied(link.Peer) && Authorizes(tunnel, link)).OrderBy(link => link.Peer.Id).ToArray();

    /// <summary>Por un flujo no hay tamaño que respetar. Por datagramas, lo que entra en uno junto a las cabeceras.</summary>
    private static int PathCapacity(Link link) => !CanUseDatagrams(link) ? 0 :
        Math.Max(0, link.Connection.DatagramChannel!.MaxSendDatagramLength - QuicDatagramEnvelope.FragmentedHeaderSize - ZoneIdLength);

    /// <summary>Lo que este equipo admite con el otro.</summary>
    private static int LocalMtu(VpnZoneTunnel tunnel, Link link)
    {
        int ceiling = tunnel.Settings.Mtu;
        return tunnel.Gate(link.Identity).Settings.Mtu is { } chosen ? Math.Min(ceiling, chosen) : link.PathMtu.Fit(ceiling);
    }

    private static void ReceiveMtuProbe(VpnZoneTunnel tunnel, Link link, ReadOnlySpan<byte> packet, bool datagram)
    {
        if (packet.Length < ProbeHeader || packet[1] != ProbeRequest) return;
        int size = BinaryPrimitives.ReadUInt16LittleEndian(packet[18..]);
        if (size is < 1200 or > 9000 || packet.Length != size || datagram && !CanUseDatagrams(link) || !link.ProbeBudget.TryTake()) return;
        bool accepted = size <= tunnel.Settings.Mtu;
        var frame = new byte[ZoneIdLength + (accepted ? size : ProbeHeader)];
        tunnel.Id.TryWriteBytes(frame);
        var header = frame.AsSpan(ZoneIdLength);
        packet[..ProbeHeader].CopyTo(header);
        header[1] = accepted ? ProbeAccepted : ProbeTooLarge;
        SendFrame(link, frame, datagram);
    }

    private sealed class PeerProbeBudget
    {
        private long _window;
        private int _used;
        private readonly object _gate = new();

        public bool TryTake()
        {
            lock (_gate)
            {
                long now = Environment.TickCount64;
                if (now - _window >= 1000) { _window = now; _used = 0; }
                if (_used >= 96) return false;
                _used++;
                return true;
            }
        }
    }
}
