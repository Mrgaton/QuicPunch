// Paquetes IPv4 de las zonas VPN: aviso de MTU (ICMP "fragmentation needed") y fragmentación.
using System.Buffers.Binary;

namespace QuicNet.Vpn;

internal static class VpnPackets
{
    internal static byte[]? CreateMtuFeedback(ReadOnlySpan<byte> packet, uint gateway, int mtu)
    {
        if (mtu < 68 || mtu > ushort.MaxValue || packet.Length <= mtu || !Ipv4Packet.TryRead(packet, out var ip)) return null;
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet[6..8]);
        if ((flags & 0x4000) == 0 || (flags & 0x1fff) != 0 || ip.Source == 0 || ip.Source >= 0xe0000000 ||
            ip.Destination >= 0xe0000000) return null;
        if (packet[9] == 1 && packet.Length > ip.HeaderLength && packet[ip.HeaderLength] is 3 or 4 or 5 or 11 or 12) return null;
        int quote = Math.Min(packet.Length, ip.HeaderLength + 8);
        byte[] reply = new byte[28 + quote];
        reply[0] = 0x45; reply[8] = 64; reply[9] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), (ushort)reply.Length);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(12), gateway);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(16), ip.Source);
        reply[20] = 3; reply[21] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(26), (ushort)mtu);
        packet[..quote].CopyTo(reply.AsSpan(28));
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(10), InternetChecksum(reply.AsSpan(0, 20)));
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(22), InternetChecksum(reply.AsSpan(20)));
        return reply;
    }

    internal static List<byte[]> FragmentForMtu(ReadOnlySpan<byte> packet, int mtu)
    {
        List<byte[]> fragments = [];
        if (!Ipv4Packet.TryRead(packet, out var ip) || ip.HeaderLength != 20 || ip.Length <= mtu) return fragments;
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet[6..8]);
        int capacity = (mtu - ip.HeaderLength) & ~7;
        if ((flags & 0xc000) != 0 || capacity < 8) return fragments;
        int payloadLength = ip.Length - ip.HeaderLength;
        int originalOffset = (flags & 0x1fff) * 8;
        if (originalOffset + payloadLength > ushort.MaxValue - ip.HeaderLength) return fragments;

        for (int offset = 0; offset < payloadLength; offset += capacity)
        {
            int length = Math.Min(capacity, payloadLength - offset);
            var fragment = new byte[ip.HeaderLength + length];
            packet[..ip.HeaderLength].CopyTo(fragment);
            packet.Slice(ip.HeaderLength + offset, length).CopyTo(fragment.AsSpan(ip.HeaderLength));
            BinaryPrimitives.WriteUInt16BigEndian(fragment.AsSpan(2), (ushort)fragment.Length);
            int more = offset + length < payloadLength ? 0x2000 : flags & 0x2000;
            BinaryPrimitives.WriteUInt16BigEndian(fragment.AsSpan(6), (ushort)(more | ((originalOffset + offset) / 8)));
            fragment[10] = fragment[11] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(fragment.AsSpan(10), InternetChecksum(fragment.AsSpan(0, ip.HeaderLength)));
            fragments.Add(fragment);
        }
        return fragments;
    }

    private static ushort InternetChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int i = 0;
        for (; i + 1 < data.Length; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2));
        if (i < data.Length) sum += (uint)data[i] << 8;
        while (sum >> 16 != 0) sum = (sum & 65535) + (sum >> 16);
        return (ushort)~sum;
    }
}
