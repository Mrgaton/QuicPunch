// What the core and the role that captures the lock screen say to each other, on a pipe of this computer. The format is in
// doc/architecture/unattended-access.md.
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using QuicNet.Serialization;

namespace QuicNet.Video;

internal enum SecureDesktopMessage : byte
{
    // From the capture to the core.
    Ready = 1, Frame = 2, End = 3,
    // From the core to the capture. Start goes first.
    Start = 16, Input = 17, Release = 18, Rate = 19, KeyFrame = 20
}

/// <summary>Why the capture ends. Also the exit code of its process.</summary>
internal enum SecureDesktopEnd : byte
{
    /// <summary>The core has closed the connection.</summary>
    Closed = 0,
    /// <summary>The ordinary desktop is back, and QuicNet can capture it on its own.</summary>
    Unlocked = 1,
    Refused = 2,
    /// <summary>Somebody in front of the computer has pressed Ctrl + Alt + F12.</summary>
    Stopped = 3,
    Failed = 4
}

/// <param name="contact">Who is going to use the computer, for the notice on its screen.</param>
internal sealed record SecureDesktopStart(string contact, ScreenEncoderOptions options, string encoder);
internal sealed record SecureDesktopReady(int width, int height);
internal sealed record SecureDesktopRate(int bitrate, int fps, int bufferMs);

internal sealed class SecureDesktopEndedException(SecureDesktopEnd end, string message) : IOException(message)
{
    internal SecureDesktopEnd End { get; } = end;
}

internal sealed class SecureDesktopChannel(Stream stream, int limit) : IDisposable
{
    private readonly SemaphoreSlim _writing = new(1, 1);

    internal Task SendAsync<T>(SecureDesktopMessage type, T value, CancellationToken ct) =>
        SendAsync(type, JsonSerializer.SerializeToUtf8Bytes(value, SharedJson.Options), ct);

    internal Task SendEndAsync(SecureDesktopEnd end, string message, CancellationToken ct) =>
        SendAsync(SecureDesktopMessage.End, [(byte)end, .. Encoding.UTF8.GetBytes(message)], ct);

    internal async Task SendAsync(SecureDesktopMessage type, byte[] payload, CancellationToken ct)
    {
        byte[] data = new byte[5 + payload.Length];
        data[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1), payload.Length);
        payload.CopyTo(data, 5);
        await _writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Half a message would spoil everything after it. Closing the channel is what ends a write that nobody reads.
            await stream.WriteAsync(data, CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally { _writing.Release(); }
    }

    /// <summary>Null at the end of the connection.</summary>
    internal async Task<(SecureDesktopMessage Type, byte[] Data)?> ReceiveAsync(CancellationToken ct)
    {
        byte[] header = new byte[5];
        try
        {
            if (await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false) < header.Length) return null;
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
            if (length < 0 || length > limit) throw new InvalidDataException("Invalid secure desktop message.");
            byte[] data = new byte[length];
            await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
            return ((SecureDesktopMessage)header[0], data);
        }
        catch (EndOfStreamException) { return null; }
        catch (IOException) when (!ct.IsCancellationRequested) { return null; }
    }

    internal static T Read<T>(byte[] data) where T : class =>
        JsonSerializer.Deserialize<T>(data, SharedJson.Options) ?? throw new InvalidDataException("Empty secure desktop message.");

    internal static SecureDesktopEndedException Ended(byte[] data) =>
        new(data.Length > 0 ? (SecureDesktopEnd)data[0] : SecureDesktopEnd.Failed, data.Length > 1 ? Encoding.UTF8.GetString(data, 1, data.Length - 1) : "El acceso con el equipo bloqueado ha terminado.");

    public void Dispose() => stream.Dispose();
}
