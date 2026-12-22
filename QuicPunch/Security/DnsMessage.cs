using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace QuicPunch;

internal static class DnsMessage
{
    internal static byte[] Query(string host, ushort type)
    {
        using var buffer = new MemoryStream();
        // RFC 8484 uses a zero ID. Set recursion desired and one question.
        buffer.Write([0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (var label in host.Split('.'))
        {
            if (label.Length is < 1 or > 63) throw new ArgumentException("Invalid DNS label.");
            buffer.WriteByte((byte)label.Length);
            buffer.Write(Encoding.ASCII.GetBytes(label));
        }
        buffer.Write([0, 0, (byte)type, 0, 1]);
        return buffer.ToArray();
    }

    internal static (IPAddress[] Addresses, uint Ttl) Parse(byte[] data, string host, ushort type)
    {
        int position = 0;
        ushort Read16()
        {
            if (position + 2 > data.Length) throw new InvalidDataException();
            position += 2;
            return BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position - 2));
        }

        if (Read16() != 0) throw new InvalidDataException();
        int flags = Read16();
        if ((flags & 0xfa0f) is not (0x8000 or 0x8003) || Read16() != 1)
            throw new InvalidDataException("Invalid or failed DNS response.");
        int count = Read16();
        position = 12;
        if (!ReadName(data, ref position).Equals(host, StringComparison.OrdinalIgnoreCase) ||
            Read16() != type || Read16() != 1) throw new InvalidDataException();
        if ((flags & 15) == 3) return ([], 0);

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var answers = new List<(string Owner, IPAddress Address)>();
        uint ttl = 3600;
        for (int i = 0; i < count; i++)
        {
            string owner = ReadName(data, ref position);
            int kind = Read16();
            if (Read16() != 1) throw new InvalidDataException();
            ttl = Math.Min(ttl, ((uint)Read16() << 16) | Read16());
            int length = Read16();
            int end = position + length;
            if (end > data.Length) throw new InvalidDataException();
            if (kind == 5)
            {
                string target = ReadName(data, ref position);
                if (position != end || !aliases.TryAdd(owner, target)) throw new InvalidDataException();
            }
            else if (kind == type)
            {
                if (length != (type == 1 ? 4 : 16)) throw new InvalidDataException();
                answers.Add((owner, new IPAddress(data.AsSpan(position, length))));
            }
            position = end;
        }

        for (int depth = 0; aliases.TryGetValue(host, out var target); depth++)
        {
            if (depth >= 16) throw new InvalidDataException("DNS alias loop.");
            host = target;
        }
        return (answers.Where(a => host.Equals(a.Owner, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Address).Distinct().ToArray(), ttl);
    }

    private static string ReadName(byte[] data, ref int position)
    {
        int cursor = position;
        int resume = -1;
        var name = new StringBuilder();
        for (int steps = 0; steps < 160 && cursor < data.Length; steps++)
        {
            int length = data[cursor++];
            if (length == 0)
            {
                position = resume < 0 ? cursor : resume;
                return name.ToString();
            }
            if ((length & 192) == 192 && cursor < data.Length)
            {
                int pointer = ((length & 63) << 8) | data[cursor++];
                if (pointer >= cursor - 2 || pointer < 12) throw new InvalidDataException();
                if (resume < 0) resume = cursor;
                cursor = pointer;
                continue;
            }
            if (length > 63 || cursor + length > data.Length || name.Length + length > 253 ||
                data.AsSpan(cursor, length).Contains((byte)'.')) throw new InvalidDataException();
            if (name.Length > 0) name.Append('.');
            name.Append(Encoding.ASCII.GetString(data, cursor, length));
            cursor += length;
        }
        throw new InvalidDataException();
    }
}
