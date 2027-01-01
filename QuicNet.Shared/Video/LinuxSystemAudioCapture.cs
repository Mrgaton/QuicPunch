// The sound of the computer on Linux. The helper links every program that plays to one PipeWire stream, except this
// process and its children, so the call is not sent back. PulseAudio without PipeWire has no equivalent.
using System.Diagnostics;
using System.Threading.Channels;

namespace QuicNet.Video;

internal sealed class LinuxSystemAudioCapture : ISystemAudioCapture
{
    private static readonly SemaphoreSlim CheckGate = new(1, 1);
    private static (long CheckedAt, string? Error)? _checked;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // A slow connection loses old sound instead of delaying the new one.
    private readonly Channel<byte[]> _packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Process _process;
    private readonly Task _reader, _sender;
    private int _disposed;
    public event Action<Exception>? Failed;

    internal static bool IsSupported => _checked is { Error: null };

    /// <summary>Asks the sound server without capturing anything. The answer lasts a minute.</summary>
    internal static async Task<string?> CheckAsync(bool refresh, CancellationToken token)
    {
        await CheckGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!refresh && _checked is { } known && Environment.TickCount64 - known.CheckedAt < 60_000) return known.Error;
            var (error, _) = await LinuxScreenPortal.AskAsync("--check-audio", "El sonido de este equipo no se puede compartir.",
                "El servidor de sonido no respondió.", token).ConfigureAwait(false);
            _checked = (Environment.TickCount64, error);
            return error;
        }
        finally { CheckGate.Release(); }
    }

    internal static async Task<LinuxSystemAudioCapture> StartAsync(Func<byte[], Task> output)
    {
        if (await CheckAsync(refresh: true, CancellationToken.None).ConfigureAwait(false) is { } error) throw new PlatformNotSupportedException(error);
        LinuxSystemAudioCapture capture;
        try { capture = new(LinuxScreenPortal.Open(["--audio"]), output); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("No se pudo abrir la captura de sonido.", ex);
        }
        // The stream runs even when nothing plays, so the first samples prove that it works.
        try { await capture._started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); return capture; }
        catch { await capture.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal LinuxSystemAudioCapture(Process process, Func<byte[], Task> output)
    {
        _process = process;
        _sender = SendAsync(output);
        _reader = Task.Run(ReadAsync);
    }

    private async Task ReadAsync()
    {
        try
        {
            var errors = _process.StandardError.ReadToEndAsync(_stop.Token);
            var input = _process.StandardOutput.BaseStream;
            while (true)
            {
                byte[] packet = new byte[ScreenAudioFormat.FrameBytes];
                if (await input.ReadAtLeastAsync(packet, packet.Length, throwOnEndOfStream: false, _stop.Token).ConfigureAwait(false) < packet.Length) break;
                _started.TrySetResult();
                _packets.Writer.TryWrite(packet);
            }
            string reason = (await errors.ConfigureAwait(false)).Trim();
            throw new InvalidOperationException(reason.Length > 0 ? reason : "La captura de sonido ha terminado.");
        }
        catch (Exception) when (_stop.IsCancellationRequested) { _started.TrySetCanceled(); }
        catch (Exception error) { Fail(error); }
        finally { _packets.Writer.TryComplete(); }
    }

    private async Task SendAsync(Func<byte[], Task> output)
    {
        try
        {
            await foreach (var packet in _packets.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
                await output(packet).WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error) { LinuxScreenPortal.Stop(_process); Fail(error); }
    }

    // Whoever is starting it gets the reason from there. Afterwards it is announced.
    private void Fail(Exception error) { if (!_started.TrySetException(error)) Failed?.Invoke(error); }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        LinuxScreenPortal.Stop(_process);
        await _reader.ConfigureAwait(false);
        await _sender.ConfigureAwait(false);
        _process.Dispose();
        _stop.Dispose();
    }
}
