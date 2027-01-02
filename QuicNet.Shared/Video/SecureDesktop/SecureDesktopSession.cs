// The role of the lock screen: captures the desktop that has the input and applies there the mouse and the keyboard of the
// contact. The core has already checked who it is and what it may do, as in any other remote control.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;

namespace QuicNet.Video;

/// <summary>What the session needs from the system.</summary>
internal interface ISecureDesktop
{
    /// <summary>The ordinary desktop is in use again.</summary>
    bool Finished { get; }
    /// <summary>Moves the calling thread to the desktop that has the input now.</summary>
    void Enter();
    /// <summary>Turns the monitors on and keeps them so while the calling thread lives.</summary>
    void Wake(CancellationToken ct);
    RemoteInputArea Area(string source);
    (int Width, int Height) Size(ScreenEncoderOptions options);
    IAdjustableScreenReader Open(ScreenEncoderOptions options, string encoder);
    IRemoteInputDevice CreateInput();
    /// <summary>Tells whoever is in front of the computer, until it is disposed.</summary>
    IDisposable? ShowNotice(string contact);
}

internal sealed class SecureDesktopSession(Stream stream, ISecureDesktop desktop)
{
    private const int MaxMessage = 64 * 1024, MaxInputs = 16;
    private static readonly TimeSpan StartPatience = TimeSpan.FromSeconds(6);
    private readonly SecureDesktopChannel _channel = new(stream, MaxMessage);
    private volatile IAdjustableScreenReader? _reader;
    private SecureDesktopRate? _rate;

    internal async Task<SecureDesktopEnd> RunAsync(CancellationToken ct)
    {
        using var channel = _channel;
        var (end, message) = (SecureDesktopEnd.Failed, "No se ha podido mostrar el equipo bloqueado.");
        try { (end, message) = await ServeAsync(ct).ConfigureAwait(false); }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or FormatException)
        {
            (end, message) = (SecureDesktopEnd.Refused, "No se ha entendido cómo mostrar el equipo bloqueado.");
        }
        catch (Exception error) when (error is not OperationCanceledException) { message = error.Message; }
        catch (OperationCanceledException) { (end, message) = (SecureDesktopEnd.Closed, ""); }
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _channel.SendEndAsync(end, message, patience.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
        return end;
    }

    private async Task<(SecureDesktopEnd, string)> ServeAsync(CancellationToken ct)
    {
        SecureDesktopStart start;
        using (var patience = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            patience.CancelAfter(StartPatience);
            if (await _channel.ReceiveAsync(patience.Token).ConfigureAwait(false) is not (SecureDesktopMessage.Start, var data)) return (SecureDesktopEnd.Closed, "");
            start = SecureDesktopChannel.Read<SecureDesktopStart>(data);
        }
        var options = start.options ?? throw new InvalidDataException("Missing options.");
        options.Validate();
        if (!SecureDesktopReader.Supports(options.Codec) || options.Source != "desktop" && options.Source?.StartsWith("display:", StringComparison.Ordinal) != true)
            return (SecureDesktopEnd.Refused, "El equipo bloqueado solo se puede ver en H.264 o HEVC, a pantalla completa.");

        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inputs = new BlockingCollection<RemoteDesktopInput[]>(256);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var awake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applying = CaptureThread.RunAsync(() => ApplyInputs(options.Source, inputs, awake, stopped, ending.Token));
        using var notice = desktop.ShowNotice(CleanName(start.contact));
        Task receiving = Task.CompletedTask, capturing = Task.CompletedTask;
        try
        {
            await Task.WhenAny(awake.Task, applying).ConfigureAwait(false);
            var (width, height) = desktop.Size(options);
            await _channel.SendAsync(SecureDesktopMessage.Ready, new SecureDesktopReady(width, height), ct).ConfigureAwait(false);
            receiving = ReceiveAsync(inputs, ending.Token);
            capturing = CaptureAsync(options, start.encoder, ending.Token);
            while (true)
            {
                var first = await Task.WhenAny(receiving, capturing, applying, stopped.Task, Task.Delay(100, ct)).ConfigureAwait(false);
                if (stopped.Task.IsCompleted) return (SecureDesktopEnd.Stopped, "Alguien ha cortado el control desde ese equipo.");
                if (desktop.Finished) return (SecureDesktopEnd.Unlocked, "El equipo se ha desbloqueado.");
                if (first == receiving) { await receiving.ConfigureAwait(false); return (SecureDesktopEnd.Closed, ""); }
                if (first == capturing || first == applying) { await first.ConfigureAwait(false); return (SecureDesktopEnd.Failed, "La captura del equipo bloqueado ha terminado."); }
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            ending.Cancel();
            // Nothing may stay pressed on the lock screen.
            foreach (var task in new[] { applying, capturing, receiving })
                try { await task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>A name goes on the screen of somebody else: on one line, without anything that turns it around.</summary>
    internal static string CleanName(string? name)
    {
        string clean = new string((name ?? "").Where(letter => !char.IsControl(letter) && char.GetUnicodeCategory(letter) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        return clean.Length == 0 ? "Un contacto" : clean.Length > 60 ? clean[..60] : clean;
    }

    private async Task ReceiveAsync(BlockingCollection<RemoteDesktopInput[]> inputs, CancellationToken ct)
    {
        while (await _channel.ReceiveAsync(ct).ConfigureAwait(false) is var (type, data))
            switch (type)
            {
                case SecureDesktopMessage.Input:
                    var batch = SecureDesktopChannel.Read<RemoteDesktopInput[]>(data);
                    if (batch.Length is > 0 and <= MaxInputs && batch.All(WindowsRemoteInput.IsValid)) inputs.TryAdd(batch);
                    break;
                case SecureDesktopMessage.Release: inputs.TryAdd([new("release")]); break;
                case SecureDesktopMessage.KeyFrame: _reader?.RequestKeyFrame(); break;
                case SecureDesktopMessage.Rate:
                    var rate = SecureDesktopChannel.Read<SecureDesktopRate>(data);
                    if (rate.bitrate is < 100_000 or > 100_000_000 || rate.fps is < 1 or > 144 || rate.bufferMs is < 1 or > 1000) break;
                    Volatile.Write(ref _rate, rate);
                    _reader?.SetRate(rate.bitrate, rate.fps, rate.bufferMs);
                    break;
            }
    }

    private async Task CaptureAsync(ScreenEncoderOptions options, string preferred, CancellationToken ct)
    {
        // The encoder of the ordinary capture may need FFmpeg, which does not work here. The same format is enough.
        string[] encoders = new[] { preferred, options.Codec + "_nvenc", options.Codec + "_mf" }
            .Where(encoder => WindowsScreenReader.Supports(encoder) && ScreenEncoderOptions.CodecForEncoder(encoder) == options.Codec).Distinct().ToArray();
        long began = Environment.TickCount64;
        for (int attempt = 0; ; attempt++)
        {
            string encoder = encoders[attempt % encoders.Length];
            bool started = false;
            IScreenVideoReader Open()
            {
                var reader = _reader = desktop.Open(options with { Encoder = encoder, EncoderPreset = null }, encoder);
                if (Volatile.Read(ref _rate) is { } rate) reader.SetRate(rate.bitrate, rate.fps, rate.bufferMs);
                return reader;
            }
            try
            {
                // From the lock screen to the question for the password, or back, Windows takes the picture away as well.
                await new ReopeningScreenReader(Open(), Open, () => true).ReadAsync(async frame =>
                {
                    started = true;
                    byte[] data = new byte[9 + frame.Data.Length];
                    data[0] = frame.KeyFrame ? (byte)1 : (byte)0;
                    BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(1), frame.TimestampUs);
                    frame.Data.CopyTo(data, 9);
                    await _channel.SendAsync(SecureDesktopMessage.Frame, data, ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception) when (!started && !ct.IsCancellationRequested && Environment.TickCount64 - began < StartPatience.TotalMilliseconds)
            {
                // The monitors may still be turning on.
                if (attempt % encoders.Length == encoders.Length - 1) await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private void ApplyInputs(string source, BlockingCollection<RemoteDesktopInput[]> inputs, TaskCompletionSource awake, TaskCompletionSource stopped, CancellationToken ct)
    {
        desktop.Enter();
        desktop.Wake(ct);
        awake.TrySetResult();
        using var device = desktop.CreateInput();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool any = inputs.TryTake(out var batch, 50, ct);
                desktop.Enter();
                if (device.StopRequested) { stopped.TrySetResult(); return; }
                if (any) foreach (var input in batch!) device.Apply(desktop.Area(source), input);
            }
        }
        catch (OperationCanceledException) { }
        finally { desktop.Enter(); }
    }
}
