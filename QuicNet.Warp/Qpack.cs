// Lo imprescindible de QPACK (RFC 9204) para un CONNECT: enteros, y el :status de la respuesta. No se ofrece tabla
// dinámica, así que el servidor solo puede usar la estática o literales.
namespace QuicNet.Warp;

internal static class Qpack
{
    internal static int ReadStatus(ReadOnlySpan<byte> block)
    {
        int offset = 0;
        ReadInteger(block, ref offset, 8);   // Required Insert Count.
        ReadInteger(block, ref offset, 7);   // Delta Base.
        if (offset >= block.Length) return 0;

        // :status es el primer campo de una respuesta: indexado, o literal con nombre tomado de la tabla estática.
        if ((block[offset] & 0xc0) == 0xc0) return StaticStatus(ReadInteger(block, ref offset, 6));
        if ((block[offset] & 0xd0) != 0x50) return 0;
        int name = ReadInteger(block, ref offset, 4);
        if (StaticStatus(name) == 0 || offset >= block.Length) return 0;
        bool huffman = (block[offset] & 0x80) != 0;
        int length = ReadInteger(block, ref offset, 7);
        return length <= block.Length - offset ? ParseStatus(block.Slice(offset, length), huffman) : 0;
    }

    // RFC 9204, apéndice A: las entradas de :status.
    private static int StaticStatus(int index) => index switch
    {
        24 => 103, 25 => 200, 26 => 304, 27 => 404, 28 => 503, 63 => 100, 64 => 204, 65 => 206,
        66 => 302, 67 => 400, 68 => 403, 69 => 421, 70 => 425, 71 => 500, _ => 0
    };

    // Los códigos de estado son tres cifras; pueden venir en claro o con el código Huffman de RFC 7541.
    internal static int ParseStatus(ReadOnlySpan<byte> value, bool huffman)
    {
        if (!huffman) return int.TryParse(value, out int plain) ? plain : 0;

        int status = 0, bits = 0, count = 0;
        foreach (byte current in value)
            for (int bit = 7; bit >= 0; bit--)
            {
                bits = (bits << 1) | ((current >> bit) & 1);
                count++;
                // Apéndice B: 0, 1 y 2 ocupan 5 bits (00000-00010); del 3 al 9, 6 bits (011001-011111).
                int digit = count == 5 && bits <= 2 ? bits : count == 6 && bits is >= 0x19 and <= 0x1f ? bits - 0x19 + 3 : -1;
                if (digit < 0)
                {
                    if (count > 6) return 0;   // Lo que queda es el relleno final.
                    continue;
                }
                status = status * 10 + digit;
                if (status > 999) return 0;
                bits = count = 0;
            }
        return status;
    }

    // Entero con prefijo de N bits (RFC 7541, 5.1).
    internal static int ReadInteger(ReadOnlySpan<byte> block, ref int offset, int prefix)
    {
        if (offset >= block.Length) throw new InvalidDataException("Truncated header block.");
        int mask = (1 << prefix) - 1;
        int value = block[offset++] & mask;
        if (value < mask) return value;
        for (int shift = 0; shift <= 21; shift += 7)
        {
            if (offset >= block.Length) break;
            byte next = block[offset++];
            value += (next & 0x7f) << shift;
            if ((next & 0x80) == 0) return value;
        }
        throw new InvalidDataException("Invalid header integer.");
    }

    internal static void WriteInteger(List<byte> block, byte pattern, int prefix, int value)
    {
        int mask = (1 << prefix) - 1;
        if (value < mask) { block.Add((byte)(pattern | value)); return; }
        block.Add((byte)(pattern | mask));
        for (value -= mask; value >= 128; value >>= 7) block.Add((byte)(value % 128 + 128));
        block.Add((byte)value);
    }

    // Entero de longitud variable de QUIC (RFC 9000, 16).
    internal static void WriteVariableInteger(List<byte> target, int value)
    {
        if (value < 64) target.Add((byte)value);
        else if (value < 16384) target.AddRange([(byte)(0x40 | (value >> 8)), (byte)value]);
        else target.AddRange([(byte)(0x80 | (value >> 24)), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
    }
}
