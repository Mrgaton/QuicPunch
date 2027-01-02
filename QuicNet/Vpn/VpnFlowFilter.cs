// Cortafuegos propio de cada equipo de una red. Sigue los flujos para que las respuestas vuelvan sin abrir puertos.
using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace QuicNet.Vpn;

/// <summary>
/// Uno por red y equipo, así que nadie puede llenar la tabla de otro. Un flujo que abrió el otro equipo se vuelve a comparar con las
/// reglas en cada paquete: retirar un permiso corta lo que ya estaba abierto.
/// </summary>
internal sealed class VpnFlowFilter(VpnAccessRules rules)
{
    private const int MaximumFlows = 8192, MaximumFragments = 256;
    private const byte IcmpReply = 0, IcmpRequest = 8;
    // Un valor negativo es el instante de un flujo que abrió el otro equipo; uno positivo, de uno que abrió este.
    private readonly ConcurrentDictionary<Flow, long> _flows = new();
    private readonly ConcurrentDictionary<(ushort Id, byte Protocol, uint Source), long> _fragments = new();
    private int _count;
    private long _nextSweep;
    private VpnAccessRules _rules = rules;

    private readonly record struct Flow(byte Protocol, ushort Local, ushort Remote, uint Address);

    public VpnAccessRules Rules { get => Volatile.Read(ref _rules); set => Volatile.Write(ref _rules, value); }

    public void Outbound(ReadOnlySpan<byte> data, in Ipv4Packet packet, bool discovery, long now)
    {
        if (IsLaterFragment(data) || Ports(data, packet) is not { } ports) return;
        if (packet.Protocol == VpnAccessRules.Icmp && data[packet.HeaderLength] != IcmpRequest) return;
        // Quien responde a una búsqueda de partidas lo hace desde su dirección y a veces desde otro puerto.
        var flow = discovery ? new Flow(packet.Protocol, ports.Source, 0, 0) : new Flow(packet.Protocol, ports.Source, ports.Destination, packet.Destination);
        bool incoming = _flows.TryGetValue(flow, out long seen) && seen < 0 && now + seen < Lifetime(packet.Protocol);
        Remember(flow, incoming ? -now : now, now);
    }

    public bool Inbound(ReadOnlySpan<byte> data, in Ipv4Packet packet, long now)
    {
        var rules = Rules;
        if (IsLaterFragment(data))
            return rules.IsAll || _fragments.TryGetValue(FragmentOf(data, packet), out long until) && now < until;
        if (!Allows(data, packet, rules, now)) return false;
        if (!rules.IsAll && (data[6] & 0x20) != 0)
        {
            if (_fragments.Count >= MaximumFragments)
                foreach (var (key, until) in _fragments) if (now >= until || _fragments.Count >= MaximumFragments) _fragments.TryRemove(key, out _);
            _fragments[FragmentOf(data, packet)] = now + 30_000;
        }
        return true;
    }

    private bool Allows(ReadOnlySpan<byte> data, in Ipv4Packet packet, VpnAccessRules rules, long now)
    {
        if (packet.Protocol == VpnAccessRules.Icmp && data.Length > packet.HeaderLength && data[packet.HeaderLength] is not (IcmpReply or IcmpRequest))
            return rules.Allows(VpnAccessRules.Icmp, 0) || ConcernsKnownFlow(data[packet.HeaderLength..], now);
        if (Ports(data, packet) is not { } ports) return rules.IsAll;
        var flow = new Flow(packet.Protocol, ports.Destination, ports.Source, packet.Source);
        if (_flows.TryGetValue(flow, out long seen) && seen > 0 && now - seen < Lifetime(packet.Protocol))
        {
            _flows[flow] = now;
            return true;
        }
        if (packet.Protocol == VpnAccessRules.Udp && _flows.TryGetValue(new(packet.Protocol, ports.Destination, 0, 0), out seen) &&
            seen > 0 && now - seen < Lifetime(packet.Protocol)) return true;
        if (!rules.Allows(packet.Protocol, packet.Protocol == VpnAccessRules.Icmp ? (ushort)0 : ports.Destination)) return false;
        Remember(flow, -now, now);
        return true;
    }

    /// <summary>Un error ICMP cita el paquete que lo causó. Solo interesa si salió de aquí.</summary>
    private bool ConcernsKnownFlow(ReadOnlySpan<byte> icmp, long now)
    {
        if (icmp.Length < 8 + 20 + 4 || icmp[0] is not (3 or 11 or 12) || icmp[8] >> 4 != 4) return false;
        var inner = icmp[8..];
        int header = (inner[0] & 15) * 4;
        if (header < 20 || inner.Length < header + 4) return false;
        byte protocol = inner[9];
        if (protocol is not (VpnAccessRules.Tcp or VpnAccessRules.Udp)) return false;
        var flow = new Flow(protocol, BinaryPrimitives.ReadUInt16BigEndian(inner[header..]), BinaryPrimitives.ReadUInt16BigEndian(inner[(header + 2)..]),
            BinaryPrimitives.ReadUInt32BigEndian(inner[16..]));
        return _flows.TryGetValue(flow, out long seen) && now - Math.Abs(seen) < Lifetime(protocol);
    }

    private void Remember(Flow flow, long value, long now)
    {
        if (now >= Interlocked.Read(ref _nextSweep)) Sweep(now);
        if (_flows.ContainsKey(flow)) { _flows[flow] = value; return; }
        // Lo que abre el otro equipo no puede dejar sin sitio a lo que se abre desde aquí.
        if (Volatile.Read(ref _count) >= (value < 0 ? MaximumFlows / 2 : MaximumFlows)) return;
        if (_flows.TryAdd(flow, value)) Interlocked.Increment(ref _count);
    }

    private void Sweep(long now)
    {
        Interlocked.Exchange(ref _nextSweep, now + 10_000);
        foreach (var (flow, seen) in _flows)
            if (now - Math.Abs(seen) >= Lifetime(flow.Protocol) && _flows.TryRemove(flow, out _)) Interlocked.Decrement(ref _count);
        foreach (var (key, until) in _fragments) if (now >= until) _fragments.TryRemove(key, out _);
    }

    private static long Lifetime(byte protocol) => protocol switch { VpnAccessRules.Tcp => 12 * 60_000, VpnAccessRules.Udp => 3 * 60_000, _ => 30_000 };
    private static bool IsLaterFragment(ReadOnlySpan<byte> data) => (BinaryPrimitives.ReadUInt16BigEndian(data[6..]) & 0x1fff) != 0;
    private static (ushort, byte, uint) FragmentOf(ReadOnlySpan<byte> data, in Ipv4Packet packet) =>
        (BinaryPrimitives.ReadUInt16BigEndian(data[4..]), packet.Protocol, packet.Source);

    /// <summary>En un eco ICMP el identificador hace de puerto de los dos lados.</summary>
    private static (ushort Source, ushort Destination)? Ports(ReadOnlySpan<byte> data, in Ipv4Packet packet)
    {
        var payload = data[packet.HeaderLength..];
        if (packet.Protocol == VpnAccessRules.Icmp)
            return payload.Length < 8 ? null : (BinaryPrimitives.ReadUInt16BigEndian(payload[4..]), BinaryPrimitives.ReadUInt16BigEndian(payload[4..]));
        return packet.Protocol is VpnAccessRules.Tcp or VpnAccessRules.Udp && payload.Length >= 4
            ? (BinaryPrimitives.ReadUInt16BigEndian(payload), BinaryPrimitives.ReadUInt16BigEndian(payload[2..])) : null;
    }
}
