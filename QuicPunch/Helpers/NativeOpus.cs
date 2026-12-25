// libopus 1.6 linked into the native bridge (QuicPunch.AndroidProbe/native/qp_opus.c): encoder and decoder with neural
// concealment and speech summaries (DRED). A summary describes the last moments of speech in a few bytes, so one packet
// that arrives can rebuild several earlier ones that did not.
using System.Runtime.InteropServices;

namespace QuicPunch.Helpers;

public sealed class OpusCodecException(string message) : Exception(message);

/// <summary>Reads and edits Opus packets without decoding them.</summary>
public static class OpusPacket
{
    /// <summary>Samples per channel at 48 kHz, or zero for an invalid packet.</summary>
    public static int Samples(ReadOnlySpan<byte> packet) =>
        packet.IsEmpty ? 0 : Math.Max(0, NativeOpus.PacketSamples(packet, packet.Length));

    /// <summary>The encoder found nothing worth sending: the decoder fills in soft background noise.</summary>
    public static bool IsPause(ReadOnlySpan<byte> packet) => packet.Length is 1 or 2;

    /// <summary>Summaries travel in the padding, which only a packet of code 3 can have. Older decoders skip it.</summary>
    public static bool HasPadding(ReadOnlySpan<byte> packet) => packet.Length > 2 && (packet[0] & 3) == 3 && (packet[1] & 0x40) != 0;

    /// <summary>Removes the speech summary in place.</summary>
    /// <returns>The new length.</returns>
    public static int Strip(Span<byte> packet)
    {
        if (!HasPadding(packet)) return packet.Length;
        int length = NativeOpus.PacketStrip(packet, packet.Length);
        return length > 0 ? length : throw new OpusCodecException($"The Opus packet could not be reduced ({length}).");
    }
}

/// <summary>Not thread safe: each instance has one caller at a time.</summary>
public sealed class OpusEncoder : IDisposable
{
    private nint _handle;
    private readonly int _channels;

    public OpusEncoder(int channels, bool voice)
    {
        _channels = channels;
        _handle = NativeOpus.EncoderCreate(channels, voice ? 1 : 0);
        if (_handle == 0) throw new OpusCodecException("The Opus encoder could not be created.");
    }

    /// <param name="bitrate">Total, with the speech summary included.</param>
    /// <param name="summaryMs">Speech that each packet describes besides its own. Zero disables it.</param>
    /// <param name="pauses">Produce one-byte packets while nobody speaks.</param>
    /// <param name="fullBand">Never fall back to the hybrid speech mode.</param>
    public void Configure(int bitrate, int lossPercent = 0, int summaryMs = 0, bool pauses = false, bool fullBand = false) =>
        Check(NativeOpus.EncoderConfigure(Handle, bitrate, lossPercent, summaryMs / 10, pauses ? 1 : 0, fullBand ? 1 : 0));

    /// <returns>The length written to <paramref name="packet"/>.</returns>
    public int Encode(ReadOnlySpan<short> pcm, int frameSize, Span<byte> packet)
    {
        if (pcm.Length < frameSize * _channels) throw new ArgumentException("The frame is incomplete.", nameof(pcm));
        return Check(NativeOpus.Encode(Handle, pcm, frameSize, packet, packet.Length));
    }

    public void Reset() => Check(NativeOpus.EncoderReset(Handle));

    private nint Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(OpusEncoder));
    private static int Check(int status) => status >= 0 ? status : throw new OpusCodecException($"Opus encoder error {status}.");

    public void Dispose()
    {
        nint handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0) NativeOpus.EncoderDestroy(handle);
        GC.SuppressFinalize(this);
    }
    ~OpusEncoder() { if (_handle != 0) NativeOpus.EncoderDestroy(_handle); }
}

/// <summary>Not thread safe: each instance has one caller at a time.</summary>
public sealed class OpusDecoder : IDisposable
{
    private nint _handle;
    private readonly int _channels;

    /// <param name="voice">Conceals losses with a speech model and reads speech summaries. Wrong for music.</param>
    public OpusDecoder(int channels, bool voice)
    {
        _channels = channels;
        _handle = NativeOpus.DecoderCreate(channels, voice ? 1 : 0);
        if (_handle == 0) throw new OpusCodecException("The Opus decoder could not be created.");
    }

    /// <summary>An empty packet conceals exactly <paramref name="frameSize"/> samples.</summary>
    public int Decode(ReadOnlySpan<byte> packet, Span<short> pcm, int frameSize) =>
        Check(NativeOpus.Decode(Handle, packet, packet.Length, Room(pcm, frameSize), frameSize));

    /// <summary>Loads the summary of a later packet for <see cref="DecodeSummary"/>.</summary>
    /// <returns>The samples before that packet it can rebuild, from oldest to newest. Oldest is zero without a summary.</returns>
    public (int Oldest, int Newest) ReadSummary(ReadOnlySpan<byte> packet)
    {
        int oldest = NativeOpus.SummaryRead(Handle, packet, packet.Length, out int newest);
        return oldest > 0 ? (oldest, newest) : default;
    }

    /// <summary>Rebuilds the frame that starts <paramref name="offset"/> samples before the packet of the loaded summary.</summary>
    public int DecodeSummary(int offset, Span<short> pcm, int frameSize) =>
        Check(NativeOpus.SummaryDecode(Handle, offset, Room(pcm, frameSize), frameSize));

    public void Reset() => Check(NativeOpus.DecoderReset(Handle));

    private Span<short> Room(Span<short> pcm, int frameSize) =>
        frameSize > 0 && pcm.Length >= frameSize * _channels ? pcm : throw new ArgumentException("The output is too small.", nameof(pcm));
    private nint Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(OpusDecoder));
    private static int Check(int status) => status >= 0 ? status : throw new OpusCodecException($"Opus decoder error {status}.");

    public void Dispose()
    {
        nint handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0) NativeOpus.DecoderDestroy(handle);
        GC.SuppressFinalize(this);
    }
    ~OpusDecoder() { if (_handle != 0) NativeOpus.DecoderDestroy(_handle); }
}

internal static partial class NativeOpus
{
    private const string Library = "qp_transport";

    // The bridge is resolved from the verified bundle, so that has to be in place before the first call.
    static NativeOpus() => MsQuicNativeLoader.EnsureLoaded();

    internal static string? Version => Marshal.PtrToStringUTF8(GetVersion());

    [LibraryImport(Library, EntryPoint = "qp_opus_version")] private static partial nint GetVersion();
    [LibraryImport(Library, EntryPoint = "qp_opus_encoder_create")] internal static partial nint EncoderCreate(int channels, int voice);
    [LibraryImport(Library, EntryPoint = "qp_opus_encoder_destroy")] internal static partial void EncoderDestroy(nint encoder);
    [LibraryImport(Library, EntryPoint = "qp_opus_encoder_configure")] internal static partial int EncoderConfigure(nint encoder, int bitrate, int lossPercent, int summary10Ms, int pauses, int fullBand);
    [LibraryImport(Library, EntryPoint = "qp_opus_encoder_reset")] internal static partial int EncoderReset(nint encoder);
    [LibraryImport(Library, EntryPoint = "qp_opus_encode")] internal static partial int Encode(nint encoder, ReadOnlySpan<short> pcm, int frameSize, Span<byte> data, int capacity);
    [LibraryImport(Library, EntryPoint = "qp_opus_decoder_create")] internal static partial nint DecoderCreate(int channels, int voice);
    [LibraryImport(Library, EntryPoint = "qp_opus_decoder_destroy")] internal static partial void DecoderDestroy(nint decoder);
    [LibraryImport(Library, EntryPoint = "qp_opus_decoder_reset")] internal static partial int DecoderReset(nint decoder);
    [LibraryImport(Library, EntryPoint = "qp_opus_decode")] internal static partial int Decode(nint decoder, ReadOnlySpan<byte> data, int length, Span<short> pcm, int frameSize);
    [LibraryImport(Library, EntryPoint = "qp_opus_dred_read")] internal static partial int SummaryRead(nint decoder, ReadOnlySpan<byte> data, int length, out int newest);
    [LibraryImport(Library, EntryPoint = "qp_opus_dred_decode")] internal static partial int SummaryDecode(nint decoder, int offset, Span<short> pcm, int frameSize);
    [LibraryImport(Library, EntryPoint = "qp_opus_packet_samples")] internal static partial int PacketSamples(ReadOnlySpan<byte> data, int length);
    [LibraryImport(Library, EntryPoint = "qp_opus_packet_strip")] internal static partial int PacketStrip(Span<byte> data, int length);
}
