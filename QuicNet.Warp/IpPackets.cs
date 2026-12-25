// Las cabeceras IPv4, IPv6 y UDP: el túnel IP de WARP transporta paquetes enteros.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace QuicNet.Warp;

internal static class IpPackets
{
    private const byte Udp = 17, HopLimit = 64;

    /// <summary>The largest packet the tunnel carries, the same MTU the official client uses.</summary>
    internal const int Mtu = 1280;

    internal static int MaxPayload(AddressFamily family) => Mtu - (family == AddressFamily.InterNetwork ? 20 : 40) - 8;

    internal static byte[] BuildUdp(IPEndPoint source, IPEndPoint destination, ReadOnlySpan<byte> payload)
    {
        bool v4 = source.AddressFamily == AddressFamily.InterNetwork;
        int header = v4 ? 20 : 40, length = 8 + payload.Length;
        byte[] packet = new byte[header + length];
        Span<byte> ip = packet, udp = ip[header..];
        Span<byte> from = v4 ? ip.Slice(12, 4) : ip.Slice(8, 16), to = v4 ? ip.Slice(16, 4) : ip.Slice(24, 16);
        source.Address.TryWriteBytes(from, out _);
        destination.Address.TryWriteBytes(to, out _);
        if (v4)
        {
            ip[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(ip[2..], (ushort)packet.Length);
            ip[6] = 0x40; // No fragmentar.
            ip[8] = HopLimit;
            ip[9] = Udp;
            BinaryPrimitives.WriteUInt16BigEndian(ip[10..], Checksum(ip[..20]));
        }
        else
        {
            ip[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(ip[4..], (ushort)length);
            ip[6] = Udp;
            ip[7] = HopLimit;
        }
        BinaryPrimitives.WriteUInt16BigEndian(udp, (ushort)source.Port);
        BinaryPrimitives.WriteUInt16BigEndian(udp[2..], (ushort)destination.Port);
        BinaryPrimitives.WriteUInt16BigEndian(udp[4..], (ushort)length);
        payload.CopyTo(udp[8..]);
        // La suma de UDP incluye las direcciones, el protocolo y la longitud; un cero significa «sin suma».
        ushort sum = Checksum(udp, Sum(to, Sum(from, (uint)(Udp + length))));
        BinaryPrimitives.WriteUInt16BigEndian(udp[6..], sum == 0 ? (ushort)0xffff : sum);
        return packet;
    }

    /// <summary>Reads a whole UDP datagram. Fragments, extension headers and other protocols are ignored.</summary>
    internal static bool TryReadUdp(ReadOnlySpan<byte> packet, out IPEndPoint source, out int destinationPort, out ReadOnlySpan<byte> payload)
    {
        source = null!;
        destinationPort = 0;
        payload = default;
        if (packet.Length < 28) return false;
        ReadOnlySpan<byte> udp;
        IPAddress address;
        if (packet[0] >> 4 == 4)
        {
            int header = (packet[0] & 0x0f) * 4, total = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
            bool fragment = (BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) & 0x3fff) != 0;
            if (header < 20 || packet[9] != Udp || fragment || total > packet.Length || total < header + 8) return false;
            address = new IPAddress(packet.Slice(12, 4));
            udp = packet[header..total];
        }
        else if (packet[0] >> 4 == 6)
        {
            int total = 40 + BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
            if (packet[6] != Udp || total > packet.Length || total < 48) return false;
            address = new IPAddress(packet.Slice(8, 16));
            udp = packet[40..total];
        }
        else return false;
        int length = BinaryPrimitives.ReadUInt16BigEndian(udp[4..]);
        if (length < 8 || length > udp.Length) return false;
        source = new IPEndPoint(address, BinaryPrimitives.ReadUInt16BigEndian(udp));
        destinationPort = BinaryPrimitives.ReadUInt16BigEndian(udp[2..]);
        payload = udp[8..length];
        return true;
    }

    private static uint Sum(ReadOnlySpan<byte> data, uint sum = 0)
    {
        for (int i = 0; i + 1 < data.Length; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
        if ((data.Length & 1) != 0) sum += (uint)(data[^1] << 8);
        return sum;
    }

    internal static ushort Checksum(ReadOnlySpan<byte> data, uint sum = 0)
    {
        sum = Sum(data, sum);
        while (sum >> 16 != 0) sum = (sum & 0xffff) + (sum >> 16);
        return (ushort)~sum;
    }
}
