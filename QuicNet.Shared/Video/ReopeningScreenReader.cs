using System.Diagnostics;

namespace QuicNet.Video;

/// <summary>
/// Windows takes the picture away from every program when it shows the administrator question, locks the computer or
/// rearranges its graphics. This opens the capture again as soon as it can. For whoever is watching it is only a pause:
/// the transmission is the same one, and so is the control of the computer.
/// </summary>
internal sealed class ReopeningScreenReader(IScreenVideoReader first, Func<IScreenVideoReader> reopen, Func<bool>? hidden = null,
    TimeSpan? patience = null) : IScreenVideoReader
{
    // Windows closes its own question after two minutes.
    private static readonly TimeSpan HiddenLimit = TimeSpan.FromSeconds(130);
    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(15);
    private readonly Func<bool> _hidden = hidden ?? (() => DisplayWake.DesktopLocked);
    // The previous one describes the pictures that are still queued until the new one has one.
    private volatile IScreenVideoReader _current = first;

    public int Width => _current.Width;
    public int Height => _current.Height;
    public string WebCodecString() => _current.WebCodecString();
    public string? WebDescription => _current.WebDescription;
    public byte[] BuildWirePacket(EncodedScreenFrame frame, long generation) => _current.BuildWirePacket(frame, generation);

    public async Task ReadAsync(Func<EncodedScreenFrame, Task> output, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan lost = default, visible = default;
        bool started = false, ours = false;
        var reader = _current;
        for (;;)
        {
            Exception reason;
            try
            {
                long offset = started ? (long)clock.Elapsed.TotalMicroseconds : 0;
                await reader.ReadAsync(async frame =>
                {
                    if (!ReferenceEquals(reader, _current))
                    {
                        if (!frame.KeyFrame) return;
                        // Viewers agreed to one size. The monitor may still be on its way back to it.
                        if (reader.Width != _current.Width || reader.Height != _current.Height)
                            throw new InvalidOperationException("La pantalla compartida ha cambiado de tamaño.");
                        _current = reader;
                        QuicPunch.QuicPunchLog.Info($"[SCREEN CAPTURE] Reopened after {(clock.Elapsed - lost).TotalSeconds:0.0} s.");
                    }
                    lost = default;
                    try { await output(offset == 0 ? frame : frame with { TimestampUs = frame.TimestampUs + offset }).ConfigureAwait(false); }
                    catch { ours = true; throw; }
                    started = true;
                }, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                reason = new IOException("La captura ha terminado.");
            }
            catch (Exception error) when (started && !ours && !ct.IsCancellationRequested) { reason = error; }
            if (!started) throw reason;
            for (;;)
            {
                if (lost == default) (lost, visible) = (clock.Elapsed, clock.Elapsed);
                if (_hidden()) visible = clock.Elapsed;
                if (clock.Elapsed - visible > _patience || clock.Elapsed - lost > HiddenLimit) throw reason;
                await Task.Delay(250, ct).ConfigureAwait(false);
                try { reader = reopen(); break; }
                catch (Exception error) when (error is not OperationCanceledException) { reason = error; }
            }
        }
    }
}
