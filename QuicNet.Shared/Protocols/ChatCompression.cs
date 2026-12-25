using System.Buffers.Binary;
using System.IO.Compression;

namespace QuicNet.Protocols;

/// <summary>Zstandard for chat messages and file blocks, always bounded by the size the caller accepts.</summary>
internal static class ChatCompression
{
    internal const byte MessageMarker = 0x02;
    private const int MinimumMessageBytes = 512;

    /// <summary>Returns the payload with its marker and original length, or null when compressing does not help.</summary>
    internal static byte[]? TryPackMessage(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < MinimumMessageBytes) return null;
        byte[] packed = new byte[payload.Length];
        if (!ZstandardEncoder.TryCompress(payload, packed.AsSpan(5), out int written, 3, 0) || written + 5 >= payload.Length) return null;
        packed[0] = MessageMarker;
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(1), payload.Length);
        return packed.AsSpan(0, written + 5).ToArray();
    }

    internal static byte[] UnpackMessage(ReadOnlySpan<byte> packed, int maximumBytes)
    {
        if (packed.Length < 6 || packed[0] != MessageMarker) throw new InvalidDataException("Invalid compressed chat frame.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(packed[1..]);
        if (length <= 0 || length > maximumBytes) throw new InvalidDataException("Compressed chat frame is too large.");
        byte[] payload = new byte[length];
        Unpack(packed[5..], payload);
        return payload;
    }

    internal static bool TryPackBlock(ReadOnlySpan<byte> block, Span<byte> destination, out int written) =>
        ZstandardEncoder.TryCompress(block, destination, out written, 1, 0) && written < block.Length - block.Length / 16;

    internal static void Unpack(ReadOnlySpan<byte> packed, Span<byte> destination)
    {
        if (!ZstandardDecoder.TryDecompress(packed, destination, out int written) || written != destination.Length)
            throw new InvalidDataException("Compressed chat data does not match its declared length.");
    }
}
