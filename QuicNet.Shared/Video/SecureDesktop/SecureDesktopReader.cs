// The side of the core: pictures of the lock screen and of the Windows confirmations, which the guard lends.
// For the transmission it is one more reader, so whoever is watching goes on with the same one.
using System.Buffers.Binary;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Serialization;

namespace QuicNet.Video;

/// <summary>A capture that changes while it runs.</summary>
internal interface IAdjustableScreenReader : IScreenVideoReader
{
    void RequestKeyFrame();
    void SetRate(int bitrate, int fps, int bufferMs);
}

internal sealed class SecureDesktopReader(ScreenEncoderOptions options, string encoder, long generation, string contact,
    Func<CancellationToken, Task<Stream>> connect, Action<SecureDesktopReader> started, Action<SecureDesktopReader, Exception?> ended) : IAdjustableScreenReader
{
    internal static bool Supports(string codec) => codec is "h264" or "hevc";
    private NativeCapturePacketizer? _packetizer;
    private SecureDesktopChannel? _channel;
    private SecureDesktopRate _rate = new(options.Bitrate, options.Fps, options.BufferMs);

    public int Width { get; private set; }
    public int Height { get; private set; }
    public string WebCodecString() => _packetizer!.Codec;
    public string? WebDescription => _packetizer?.Description;
    public byte[] BuildWirePacket(EncodedScreenFrame frame, long _) =>
        _packetizer!.Packet(frame.Data, frame.TimestampUs, frame.KeyFrame, updateConfiguration: false) ?? throw new InvalidDataException("Falta la configuración del vídeo.");

    public async Task ReadAsync(Func<EncodedScreenFrame, Task> output, CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            using var channel = new SecureDesktopChannel(await connect(ct).ConfigureAwait(false), VoiceCallHandler.MaxMediaUnitBytes);
            await channel.SendAsync(SecureDesktopMessage.Start, new SecureDesktopStart(contact, options, encoder), ct).ConfigureAwait(false);
            var ready = SecureDesktopChannel.Read<SecureDesktopReady>(await ExpectAsync(channel, SecureDesktopMessage.Ready, ct).ConfigureAwait(false));
            (Width, Height) = (ready.width, ready.height);
            _packetizer = new(options.CodecId, Width, Height, generation);
            Volatile.Write(ref _channel, channel);
            started(this);
            while (await channel.ReceiveAsync(ct).ConfigureAwait(false) is var (type, data))
            {
                if (type == SecureDesktopMessage.End) throw SecureDesktopChannel.Ended(data);
                if (type != SecureDesktopMessage.Frame || data.Length <= 9) continue;
                byte[] encoded = data[9..];
                bool key = data[0] != 0;
                if (key) key = _packetizer.Configure(encoded, key);
                if (WebDescription != null) await output(new(encoded, key, BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(1)))).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            throw new IOException("Se ha interrumpido el acceso con el equipo bloqueado.");
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            Volatile.Write(ref _channel, null);
            ended(this, failure);
        }
    }

    private static async Task<byte[]> ExpectAsync(SecureDesktopChannel channel, SecureDesktopMessage expected, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var message = await channel.ReceiveAsync(patience.Token).ConfigureAwait(false);
            if (message is var (type, data))
            {
                if (type == expected) return data;
                if (type == SecureDesktopMessage.End) throw SecureDesktopChannel.Ended(data);
            }
            throw new IOException("El guardián de QuicNet no ha respondido como se esperaba.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("El guardián de QuicNet no ha respondido."); }
    }

    internal void SendInput(RemoteDesktopInput[] inputs) => Send(SecureDesktopMessage.Input, JsonSerializer.SerializeToUtf8Bytes(inputs, SharedJson.Options));
    internal void ReleaseInput() => Send(SecureDesktopMessage.Release, []);
    public void RequestKeyFrame() => Send(SecureDesktopMessage.KeyFrame, []);
    public void SetRate(int bitrate, int fps, int bufferMs)
    {
        var rate = new SecureDesktopRate(bitrate, fps, bufferMs);
        if (Volatile.Read(ref _channel) is not { } channel || Interlocked.Exchange(ref _rate, rate) == rate) return;
        _ = SwallowAsync(channel.SendAsync(SecureDesktopMessage.Rate, rate, CancellationToken.None));
    }

    private void Send(SecureDesktopMessage type, byte[] data)
    {
        if (Volatile.Read(ref _channel) is { } channel) _ = SwallowAsync(channel.SendAsync(type, data, CancellationToken.None));
    }

    // The reading side is the one that tells how the connection ended.
    private static async Task SwallowAsync(Task sending)
    {
        try { await sending.ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    }
}
