// Lo mínimo de STUN (RFC 5389) para preguntar por qué puerto público sale un socket hacia un destino.
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace QuicPunch.NatLab;

internal static class Stun
{
    private const uint Cookie = 0x2112A442;

    internal static byte[] Request(out ulong id)
    {
        byte[] packet = new byte[20];
        packet[1] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), Cookie);
        RandomNumberGenerator.Fill(packet.AsSpan(8));
        id = BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(8));
        return packet;
    }

    internal static bool TryRead(ReadOnlySpan<byte> data, out ulong id, out IPEndPoint mapped)
    {
        id = 0;
        mapped = null!;
        if (data.Length < 20 || data[0] != 1 || data[1] != 1 || BinaryPrimitives.ReadUInt32BigEndian(data[4..]) != Cookie) return false;
        id = BinaryPrimitives.ReadUInt64BigEndian(data[8..]);
        for (var rest = data[20..]; rest.Length >= 4;)
        {
            int type = BinaryPrimitives.ReadUInt16BigEndian(rest), length = BinaryPrimitives.ReadUInt16BigEndian(rest[2..]);
            if (rest.Length < 4 + length) break;
            var value = rest.Slice(4, length);
            if (type is 0x0020 or 0x0001 && length >= 8 && value[1] == 1)
            {
                ushort port = BinaryPrimitives.ReadUInt16BigEndian(value[2..]);
                uint address = BinaryPrimitives.ReadUInt32BigEndian(value[4..]);
                if (type == 0x0020) { port ^= (ushort)(Cookie >> 16); address ^= Cookie; }
                byte[] bytes = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(bytes, address);
                mapped = new IPEndPoint(new IPAddress(bytes), port);
                if (type == 0x0020) return true;
            }
            int step = 4 + (length + 3 & ~3);
            if (rest.Length < step) break;
            rest = rest[step..];
        }
        return mapped != null;
    }
}
