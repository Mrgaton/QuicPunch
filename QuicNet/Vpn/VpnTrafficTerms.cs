// Lo que cada extremo declara sobre el tráfico de la pareja. Solo pasa lo que los dos han declarado.
using System.Buffers.Binary;
using System.Text;

namespace QuicNet.Vpn;

/// <param name="Offers">Redes que quien lo envía deja alcanzar a través de él.</param>
/// <param name="Uses">Redes del otro extremo que quiere alcanzar.</param>
/// <param name="ReceiveLimit">Bits por segundo que quiere recibir como mucho; 0 es sin límite.</param>
/// <param name="Access">Lo que deja abrir en su equipo. Es informativo: quien lo aplica es su cortafuegos.</param>
internal sealed record VpnTrafficTerms(Ipv4Prefix[] Offers, Ipv4Prefix[] Uses, long ReceiveLimit, string Access)
{
    // IPv4 empieza siempre por 4: una versión anterior descarta este mensaje sin confundirlo con un paquete.
    internal const byte Marker = 0x24;
    private const byte Version = 1;
    private const int Header = 12, MaximumNetworks = VpnZoneSettings.MaximumRoutes, MaximumAccess = 2048;

    internal bool Offer(uint address) => Contains(Offers, address);
    internal bool Use(uint address) => Contains(Uses, address);
    internal static bool Contains(Ipv4Prefix[] prefixes, uint address)
    {
        foreach (var prefix in prefixes) if (prefix.Contains(address)) return true;
        return false;
    }

    internal byte[] Encode(Guid zone)
    {
        byte[] access = Encoding.UTF8.GetBytes(Access);
        var frame = new byte[SignedVpnZone.ZoneIdLength + Header + (Offers.Length + Uses.Length) * 5 + access.Length];
        zone.TryWriteBytes(frame);
        var data = frame.AsSpan(SignedVpnZone.ZoneIdLength);
        data[0] = Marker;
        data[1] = Version;
        BinaryPrimitives.WriteInt64LittleEndian(data[2..], ReceiveLimit);
        data[10] = (byte)Offers.Length;
        data[11] = (byte)Uses.Length;
        int offset = Header;
        foreach (var prefix in Offers.Concat(Uses))
        {
            BinaryPrimitives.WriteUInt32BigEndian(data[offset..], prefix.Network);
            data[offset + 4] = (byte)prefix.Length;
            offset += 5;
        }
        access.CopyTo(data[offset..]);
        return frame;
    }

    /// <returns>Nulo si no es válido o es de una versión que no se conoce: entonces no hay acuerdo.</returns>
    internal static VpnTrafficTerms? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < Header || data[0] != Marker || data[1] != Version || data[10] > MaximumNetworks || data[11] > MaximumNetworks) return null;
        long limit = BinaryPrimitives.ReadInt64LittleEndian(data[2..]);
        int access = Header + (data[10] + data[11]) * 5;
        if (limit is < 0 or > VpnZoneSettings.MaximumLimit || limit is > 0 and < VpnZoneSettings.MinimumLimit || data.Length < access || data.Length - access > MaximumAccess) return null;
        var prefixes = new Ipv4Prefix[data[10] + data[11]];
        for (int index = 0; index < prefixes.Length; index++)
        {
            var entry = data.Slice(Header + index * 5, 5);
            if (entry[4] > 32) return null;
            var prefix = new Ipv4Prefix(BinaryPrimitives.ReadUInt32BigEndian(entry), entry[4]);
            if ((prefix.Network & ~prefix.Mask) != 0) return null;
            prefixes[index] = prefix;
        }
        // Lo enseña la interfaz: se acepta solo si es una lista de reglas, nunca texto libre.
        string rules;
        try { rules = VpnAccessRules.Parse(Encoding.UTF8.GetString(data[access..])).ToString(); }
        catch (InvalidDataException) { return null; }
        return new(prefixes[..data[10]], prefixes[data[10]..], limit, rules);
    }

    internal static VpnTrafficTerms From(VpnZoneSettings settings, string peer)
    {
        var own = settings.Peer(peer);
        return new([.. settings.OfferedTo(peer).Select(Ipv4Prefix.Parse)], [.. own.Routes.Select(Ipv4Prefix.Parse)],
            VpnRateBucket.Strictest(own.DownloadLimit, settings.DownloadLimit), own.Allow ?? settings.Allow);
    }
}
