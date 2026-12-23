// Copies of recent Opus frames carried inside a later packet, so one lost packet can be rebuilt
// without waiting for a retransmission. Used by the microphone and by shared screen audio.
using System.Buffers.Binary;
using QuicPunch.Helpers;

namespace QuicPunch.Audio;

/// <summary>
/// [0x03][sequence 2B][milliseconds 2B][copies 1B][length 2B × copies][copies, newest first][current frame].
/// Copy i belongs to sequence - i. Only peers that announced support may receive it.
/// </summary>
public static class RedundantAudioPacket
{
    public const byte Codec = 0x03;
    public const int MaximumCopies = 2;
    private const int HeaderSize = 6;

    /// <summary>Adds up to <paramref name="copies"/> previous frames, dropping the oldest when they do not fit.</summary>
    /// <param name="previous">Framed Opus packets (0x02), newest first.</param>
    /// <returns>The unchanged packet when no copy can be added.</returns>
    public static byte[] Build(byte[] framed, ReadOnlySpan<byte[]> previous, int copies, int maximumBytes, int frameMs)
    {
        if (!OpusVoiceCodec.TryUnpackFramed(framed, out ushort sequence, out ushort timestamp, out var current) ||
            framed[0] != OpusVoiceCodec.CodecOpusFramed) return framed;
        copies = Math.Min(Math.Min(copies, MaximumCopies), previous.Length);
        int included = 0, length = HeaderSize + current.Length;
        while (included < copies)
        {
            var frame = previous[included];
            // A microphone that was muted, or a restarted capture, leaves frames that do not precede this one.
            if (!OpusVoiceCodec.IsFramedOpusPacket(frame) ||
                BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(1)) != (ushort)(sequence - included - 1) ||
                (short)(timestamp - BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(3))) != frameMs * (included + 1)) break;
            int added = 2 + frame.Length - OpusVoiceCodec.FramedHeaderSize;
            if (length + added > maximumBytes) break;
            length += added; included++;
        }
        if (included == 0) return framed;

        var packet = new byte[length];
        packet[0] = Codec;
        framed.AsSpan(1, 4).CopyTo(packet.AsSpan(1));
        packet[5] = (byte)included;
        int offset = HeaderSize + included * 2;
        for (int i = 0; i < included; i++)
        {
            var frame = previous[i].AsSpan(OpusVoiceCodec.FramedHeaderSize);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(HeaderSize + i * 2), (ushort)frame.Length);
            frame.CopyTo(packet.AsSpan(offset));
            offset += frame.Length;
        }
        current.CopyTo(packet.AsSpan(offset));
        return packet;
    }

    /// <param name="copies">Receives where each copy is, newest first. Needs room for <see cref="MaximumCopies"/>.</param>
    public static bool TryRead(ReadOnlySpan<byte> packet, Span<Range> copies, out int count, out Range current)
    {
        count = 0; current = default;
        if (packet.Length <= HeaderSize || packet[0] != Codec) return false;
        int declared = packet[5], offset = HeaderSize + declared * 2;
        if (declared is 0 or > MaximumCopies || packet.Length <= offset) return false;
        for (int i = 0; i < declared; i++)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(packet[(HeaderSize + i * 2)..]);
            if (length == 0 || length >= packet.Length - offset) return false;
            copies[i] = offset..(offset + length);
            offset += length;
        }
        count = declared; current = offset..packet.Length;
        return true;
    }
}

/// <summary>Keeps the frames most recently produced by one encoder, newest first.</summary>
internal sealed class RecentAudioFrames
{
    private readonly byte[]?[] _frames = new byte[RedundantAudioPacket.MaximumCopies][];

    public byte[][] Snapshot() => _frames.OfType<byte[]>().ToArray();

    public void Add(byte[] framed)
    {
        for (int i = _frames.Length - 1; i > 0; i--) _frames[i] = _frames[i - 1];
        _frames[0] = framed;
    }
}
