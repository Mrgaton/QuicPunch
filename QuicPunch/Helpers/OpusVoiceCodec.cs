using System;
using System.Buffers.Binary;

namespace QuicPunch.Helpers;

/// <summary>
/// Voice packets over libopus 1.6: 48 kHz voice in 10 ms frames, with optional summaries of the previous speech and
/// silent pauses. Any older Opus decoder plays these packets; it just cannot use the summaries.
/// </summary>
public sealed class OpusVoiceCodec : IDisposable
{
    public const byte CodecOpus = 0x01;
    public const byte CodecPcm = 0x00;
    public const byte CodecOpusFramed = 0x02;

    public const int FramedHeaderSize = 5; // [Codec (1B)][SeqNum (2B)][Timestamp (2B)]

    public const int DefaultSampleRate = 48000;
    public const int DefaultChannels = 1;
    public const int DefaultFrameDurationMs = 10;
    public const int DefaultFrameSize = (DefaultSampleRate * DefaultFrameDurationMs) / 1000; // 480 samples
    public const int MinimumBitrate = 8000;
    public const int MaximumBitrate = 300000;
    public const int DefaultBitrate = 96000;

    /// <summary>Speech each protected packet describes. The receiver never waits longer than this for a lost frame.</summary>
    public const int SummaryMs = 120;
    /// <summary>What a summary in every packet adds. It is paid on top, so protection does not lower the voice quality.</summary>
    public const int SummaryBitrate = 34_000;
    // Below this Opus chooses the mode itself: its speech model sounds better there.
    private const int FullBandBitrate = 64_000;

    private OpusEncoder? _encoder;
    private OpusDecoder? _decoder;
    private readonly object _encodeLock = new();
    private readonly object _decodeLock = new();
    private readonly byte[] _encodeBuffer = new byte[4000]; // Max Opus packet size
    private int _disposed, _bitrate, _lossPercent = 10;
    private bool _summaries, _pauses;

    public int SampleRate { get; }
    public int Channels { get; }
    /// <summary>The bitrate of the voice alone, without the summaries.</summary>
    public int Bitrate
    {
        get { lock (_encodeLock) return _bitrate; }
        set => Configure(ref _bitrate, Math.Clamp(value, MinimumBitrate, MaximumBitrate));
    }

    /// <summary>Measured loss, from 0 to 30 %. More makes each packet depend less on the previous ones.</summary>
    public int ExpectedLossPercent
    {
        get { lock (_encodeLock) return _lossPercent; }
        set => Configure(ref _lossPercent, Math.Clamp(value, 0, 30));
    }

    /// <summary>Adds to every packet a summary of the previous <see cref="SummaryMs"/>. <see cref="WithoutSummary"/> removes it.</summary>
    public bool Summaries
    {
        get { lock (_encodeLock) return _summaries; }
        set => Configure(ref _summaries, value);
    }

    /// <summary>Returns packets that satisfy <see cref="IsPause"/> while nobody speaks.</summary>
    public bool Pauses
    {
        get { lock (_encodeLock) return _pauses; }
        set => Configure(ref _pauses, value);
    }

    public OpusVoiceCodec(int sampleRate = DefaultSampleRate, int channels = DefaultChannels, int bitrate = DefaultBitrate)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(sampleRate, DefaultSampleRate);
        SampleRate = sampleRate;
        Channels = channels;
        _bitrate = Math.Clamp(bitrate, MinimumBitrate, MaximumBitrate);
    }

    private void Configure<T>(ref T setting, T value)
    {
        lock (_encodeLock)
        {
            if (EqualityComparer<T>.Default.Equals(setting, value)) return;
            setting = value;
            if (_encoder != null) ApplySettings(_encoder);
        }
    }

    // Opus takes the summary out of the bitrate and skips it below a few percent of expected loss. The settings must stay
    // the same from one packet to the next: changing them per packet makes the encoder jump between modes.
    private void ApplySettings(OpusEncoder encoder) => encoder.Configure(
        _bitrate + (_summaries ? SummaryBitrate : 0), _summaries ? Math.Max(_lossPercent, 10) : _lossPercent,
        _summaries ? SummaryMs : 0, _pauses, _bitrate >= FullBandBitrate);

    // Many instances only encode or only decode.
    private OpusEncoder Encoder
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_encoder != null) return _encoder;
            var created = new OpusEncoder(Channels, voice: true);
            ApplySettings(created);
            return _encoder = created;
        }
    }
    private OpusDecoder Decoder
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return _decoder ??= new OpusDecoder(Channels, voice: true);
        }
    }

    /// <summary>Forgets the previous audio, so the next packet neither depends on it nor describes it.</summary>
    public void ResetEncoder()
    {
        lock (_encodeLock) _encoder?.Reset();
    }

    /// <summary>A framed packet that only says that the voice paused.</summary>
    public static bool IsPause(ReadOnlySpan<byte> framed) =>
        IsFramedOpusPacket(framed) && OpusPacket.IsPause(framed[FramedHeaderSize..]);

    public static bool HasSummary(ReadOnlySpan<byte> framed) =>
        IsFramedOpusPacket(framed) && OpusPacket.HasPadding(framed[FramedHeaderSize..]);

    /// <summary>The same framed packet with its own audio only.</summary>
    public static byte[] WithoutSummary(byte[] framed)
    {
        if (!HasSummary(framed)) return framed;
        var copy = framed.ToArray();
        return copy[..(FramedHeaderSize + OpusPacket.Strip(copy.AsSpan(FramedHeaderSize)))];
    }

    /// <summary>
    /// Checks if a voice payload is flagged as a sequenced, framed Opus packet (0x02).
    /// </summary>
    public static bool IsFramedOpusPacket(ReadOnlySpan<byte> data)
    {
        return data.Length >= FramedHeaderSize && data[0] == CodecOpusFramed;
    }

    /// <summary>
    /// Extracts sequence number, timestamp, and payload from a voice packet if framed.
    /// </summary>
    public static bool TryUnpackFramed(ReadOnlySpan<byte> packet, out ushort sequenceNumber, out ushort timestamp, out ReadOnlySpan<byte> opusPayload)
    {
        if (packet.Length >= FramedHeaderSize && packet[0] == CodecOpusFramed)
        {
            sequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(1, 2));
            timestamp = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(3, 2));
            opusPayload = packet.Slice(FramedHeaderSize);
            return true;
        }

        if (packet.Length > 1 && packet[0] == CodecOpus)
        {
            sequenceNumber = 0;
            timestamp = 0;
            opusPayload = packet.Slice(1);
            return true;
        }

        sequenceNumber = 0;
        timestamp = 0;
        opusPayload = default;
        return false;
    }

    /// <summary>
    /// Encodes raw 16-bit signed PCM samples into an Opus packet prefixed with 0x01 (CodecOpus).
    /// </summary>
    public byte[] Encode(short[] pcmSamples, int frameSize = DefaultFrameSize)
    {
        return Encode(pcmSamples.AsSpan(), frameSize);
    }

    /// <summary>
    /// Encodes a span of 16-bit signed PCM samples into an Opus packet prefixed with 0x01 (CodecOpus).
    /// </summary>
    public byte[] Encode(ReadOnlySpan<short> pcmSamples, int frameSize = DefaultFrameSize)
    {
        lock (_encodeLock)
        {
            Span<byte> outPayload = _encodeBuffer.AsSpan(1);
            int encodedLen = Encoder.Encode(pcmSamples, frameSize, outPayload);
            _encodeBuffer[0] = CodecOpus;

            byte[] packet = new byte[encodedLen + 1];
            Buffer.BlockCopy(_encodeBuffer, 0, packet, 0, encodedLen + 1);
            return packet;
        }
    }

    /// <summary>
    /// Encodes a span of 16-bit signed PCM samples into a sequenced, framed Opus packet prefixed with 0x02.
    /// </summary>
    public byte[] EncodeFramed(ReadOnlySpan<short> pcmSamples, ushort sequenceNumber, ushort timestamp, int frameSize = DefaultFrameSize)
    {
        lock (_encodeLock)
        {
            Span<byte> outPayload = _encodeBuffer.AsSpan(FramedHeaderSize);
            int encodedLen = Encoder.Encode(pcmSamples, frameSize, outPayload);
            _encodeBuffer[0] = CodecOpusFramed;
            BinaryPrimitives.WriteUInt16LittleEndian(_encodeBuffer.AsSpan(1, 2), sequenceNumber);
            BinaryPrimitives.WriteUInt16LittleEndian(_encodeBuffer.AsSpan(3, 2), timestamp);

            byte[] packet = new byte[encodedLen + FramedHeaderSize];
            Buffer.BlockCopy(_encodeBuffer, 0, packet, 0, encodedLen + FramedHeaderSize);
            return packet;
        }
    }

    /// <summary>
    /// Encodes a raw byte buffer of 16-bit Little Endian PCM samples.
    /// </summary>
    public byte[] Encode(ReadOnlySpan<byte> pcm16Bytes, int frameSize = DefaultFrameSize)
    {
        int sampleCount = pcm16Bytes.Length / 2;
        short[] samples = new short[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm16Bytes.Slice(i * 2, 2));
        }

        return Encode(samples.AsSpan(), frameSize);
    }

    /// <summary>
    /// Decodes an incoming audio packet. If the packet starts with CodecOpusFramed (0x02) or CodecOpus (0x01),
    /// it decompresses using Opus. If it starts with CodecPcm (0x00), it returns the raw PCM samples.
    /// </summary>
    public short[] Decode(ReadOnlySpan<byte> packet, int frameSize = DefaultFrameSize)
    {
        if (packet.Length <= 1)
            return Array.Empty<short>();

        byte codec = packet[0];
        ReadOnlySpan<byte> payload;

        if (codec == CodecOpusFramed)
        {
            if (packet.Length < FramedHeaderSize)
                return Array.Empty<short>();
            payload = packet.Slice(FramedHeaderSize);
        }
        else if (codec == CodecOpus)
        {
            payload = packet.Slice(1);
        }
        else // Fallback to raw PCM
        {
            payload = packet.Slice(1);
            int sampleCount = payload.Length / 2;
            short[] samples = new short[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(i * 2, 2));
            }
            return samples;
        }

        lock (_decodeLock)
        {
            int bufferSize = Math.Max(frameSize, 2880);
            short[] pcmOut = new short[bufferSize * Channels];
            int decodedSamples = Decoder.Decode(payload, pcmOut, bufferSize);
            Array.Resize(ref pcmOut, decodedSamples * Channels);
            return pcmOut;
        }
    }

    /// <summary>
    /// Performs Packet Loss Concealment (PLC) for a dropped or missing frame.
    /// </summary>
    public short[] DecodeLoss(int frameSize = DefaultFrameSize)
    {
        lock (_decodeLock)
        {
            short[] pcmOut = new short[frameSize * Channels];
            int decodedSamples = Decoder.Decode(ReadOnlySpan<byte>.Empty, pcmOut, frameSize);
            Array.Resize(ref pcmOut, decodedSamples * Channels);
            return pcmOut;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_encodeLock) _encoder?.Dispose();
        lock (_decodeLock) _decoder?.Dispose();
    }
}
