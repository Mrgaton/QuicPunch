// Opus compression of the audio shared with a screen: limits, sender encoder and receiver decoder.
// Captures hand over interleaved stereo PCM16 at 48 kHz; only Opus packets travel between peers. Stereo needs no
// agreement: an older decoder mixes it down by itself, and this one plays its mono packets on both sides.
// Lost packets are covered with whole copies: Opus speech summaries describe voices, not music or effects.
using System.Buffers.Binary;
using QuicPunch.Audio;
using QuicPunch.Helpers;

namespace QuicNet.Video;

internal static class ScreenAudioFormat
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int FrameMs = 20;
    /// <summary>Per channel.</summary>
    public const int FrameSamples = SampleRate * FrameMs / 1000;
    public const int FrameBytes = FrameSamples * Channels * sizeof(short);
    public const int MinimumBitrate = 24_000;
    public const int MaximumBitrate = 256_000;
    public const int DefaultBitrate = 128_000;

    public static int ClampBitrate(int value) =>
        value is >= MinimumBitrate and <= MaximumBitrate ? value : DefaultBitrate;

    /// <summary>Repeats mono PCM16 on both sides.</summary>
    public static byte[] FromMono(ReadOnlySpan<byte> pcm16)
    {
        var stereo = new byte[(pcm16.Length & ~1) * 2];
        for (int i = 0; i + 1 < pcm16.Length; i += 2)
        {
            pcm16.Slice(i, 2).CopyTo(stereo.AsSpan(i * 2));
            pcm16.Slice(i, 2).CopyTo(stereo.AsSpan(i * 2 + 2));
        }
        return stereo;
    }
}

/// <summary>
/// Cuts captured PCM into 20 ms frames and encodes each one as
/// [0x02][sequence 2B][milliseconds 2B][Opus]. One instance serves every viewer.
/// </summary>
internal sealed class ScreenAudioEncoder
{
    // A capture that stalls and then dumps its backlog must not become delayed sound.
    private const int MaximumInputBytes = ScreenAudioFormat.SampleRate * ScreenAudioFormat.Channels * sizeof(short);
    private const int SampleBytes = ScreenAudioFormat.Channels * sizeof(short);
    private readonly object _gate = new();
    private readonly OpusEncoder _encoder = new(ScreenAudioFormat.Channels, voice: false); // Music and effects, not only speech.
    private readonly short[] _frame = new short[ScreenAudioFormat.FrameSamples * ScreenAudioFormat.Channels];
    private readonly byte[] _packet = new byte[4000];
    private int _filled, _bitrate = ScreenAudioFormat.DefaultBitrate;
    private ushort _sequence;
    private long _encodedSamples;

    public ScreenAudioEncoder() => _encoder.Configure(_bitrate);

    /// <summary>Applies from the next frame, also while sharing.</summary>
    public int Bitrate
    {
        get { lock (_gate) return _bitrate; }
        set { lock (_gate) _encoder.Configure(_bitrate = ScreenAudioFormat.ClampBitrate(value)); }
    }

    public List<byte[]> Encode(ReadOnlySpan<byte> pcm16)
    {
        var packets = new List<byte[]>(2);
        pcm16 = pcm16[..(pcm16.Length - pcm16.Length % SampleBytes)];
        if (pcm16.Length > MaximumInputBytes) pcm16 = pcm16[^MaximumInputBytes..];
        lock (_gate)
        {
            for (int i = 0; i < pcm16.Length; i += sizeof(short))
            {
                _frame[_filled++] = BinaryPrimitives.ReadInt16LittleEndian(pcm16[i..]);
                if (_filled < _frame.Length) continue;
                _filled = 0;
                int length = _encoder.Encode(_frame, ScreenAudioFormat.FrameSamples, _packet);
                byte[] packet = new byte[OpusVoiceCodec.FramedHeaderSize + length];
                packet[0] = OpusVoiceCodec.CodecOpusFramed;
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(1), _sequence++);
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(3),
                    (ushort)(_encodedSamples * 1000 / ScreenAudioFormat.SampleRate));
                _encodedSamples += ScreenAudioFormat.FrameSamples;
                _packet.AsSpan(0, length).CopyTo(packet.AsSpan(OpusVoiceCodec.FramedHeaderSize));
                packets.Add(packet);
            }
        }
        return packets;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _filled = 0; _sequence = 0; _encodedSamples = 0;
            _encoder.Reset();
        }
    }
}

/// <summary>Turns one viewer's packets back into PCM16, concealing short losses.</summary>
internal sealed class ScreenAudioDecoder
{
    private const int MaximumConcealedFrames = 5;
    internal const int MaximumPacketBytes = 4000;
    private readonly object _gate = new();
    private const int FrameValues = ScreenAudioFormat.FrameSamples * ScreenAudioFormat.Channels;
    private readonly OpusDecoder _decoder = new(ScreenAudioFormat.Channels, voice: false);
    private ushort? _sequence;
    internal long RecoveredFrames { get; private set; }
    internal long ConcealedFrames { get; private set; }

    /// <returns>Little endian interleaved stereo PCM16, or an empty array for an invalid packet.</returns>
    public byte[] Decode(ReadOnlySpan<byte> packet)
    {
        if (packet.Length <= OpusVoiceCodec.FramedHeaderSize || packet.Length > MaximumPacketBytes) return [];
        Span<Range> copies = stackalloc Range[RedundantAudioPacket.MaximumCopies];
        int copyCount = 0;
        Range current = OpusVoiceCodec.FramedHeaderSize..packet.Length;
        if (packet[0] != OpusVoiceCodec.CodecOpusFramed && !RedundantAudioPacket.TryRead(packet, copies, out copyCount, out current)) return [];
        ushort sequence = BinaryPrimitives.ReadUInt16LittleEndian(packet[1..]);
        var payload = packet[current];
        lock (_gate)
        {
            try
            {
                if (OpusPacket.Samples(payload) != ScreenAudioFormat.FrameSamples) return [];
                int missing = _sequence is ushort previous ? (ushort)(sequence - previous - 1) : 0;
                if (missing > MaximumConcealedFrames) { _decoder.Reset(); missing = 0; }
                var samples = new short[(missing + 1) * FrameValues];
                for (int i = 0; i < missing; i++)
                {
                    // The nearest copy belongs to the frame just before this one. Without it, conceal the gap.
                    int copy = missing - i - 1;
                    var lost = copy < copyCount ? packet[copies[copy]] : ReadOnlySpan<byte>.Empty;
                    if (lost.Length > 0 && OpusPacket.Samples(lost) != ScreenAudioFormat.FrameSamples) lost = default;
                    if (lost.Length > 0) RecoveredFrames++; else ConcealedFrames++;
                    _decoder.Decode(lost, samples.AsSpan(i * FrameValues, FrameValues), ScreenAudioFormat.FrameSamples);
                }
                _decoder.Decode(payload, samples.AsSpan(missing * FrameValues), ScreenAudioFormat.FrameSamples);
                _sequence = sequence;
                var pcm = new byte[samples.Length * sizeof(short)];
                for (int i = 0; i < samples.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * sizeof(short)), samples[i]);
                return pcm;
            }
            catch (Exception ex) when (ex is OpusCodecException or ArgumentException)
            {
                _decoder.Reset(); _sequence = null;
                return [];
            }
        }
    }

    public void Reset()
    {
        lock (_gate) { _sequence = null; _decoder.Reset(); }
    }
}
