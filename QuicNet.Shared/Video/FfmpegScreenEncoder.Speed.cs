// How fast each graphics card encoder is. Above 60 pictures per second it is not enough that the encoder works: the
// recommended rate (automaticQuality in call-screen-quality.js) needs to know that it keeps up.
using System.Diagnostics;

namespace QuicNet.Video;

internal sealed partial class FfmpegScreenEncoder
{
    private const int SpeedWidth = 1920, SpeedHeight = 1080, SpeedFrames = 240;
    private Task? _speeds;

    /// <summary>Waits a little for the measurement that follows the detection. Without it the recommendation stays at 60.</summary>
    internal async Task<ScreenEncoderCapability[]> MeasuredCapabilitiesAsync(CancellationToken ct)
    {
        var found = await CapabilitiesAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref _speeds) is { IsCompleted: false } pending)
            await Task.WhenAny(pending, Task.Delay(2500, ct)).ConfigureAwait(false);
        return _capabilities ?? found;
    }

    // It only matters on a monitor above 60 Hz, and never competes with a transmission.
    private void StartMeasuring(Dictionary<string, TimeSpan> startup)
    {
        if (Profile != null || _speeds != null || !ScreenCaptureInventory.Displays().Any(display => display.RefreshRate > 61)) return;
        var pending = startup.Where(item => ScreenEncoderOptions.IsHardware(item.Key)).ToArray();
        if (pending.Length > 0) _speeds = Task.Run(() => MeasureAsync(pending, _lifetime.Token));
    }

    private async Task MeasureAsync(KeyValuePair<string, TimeSpan>[] encoders, CancellationToken ct)
    {
        foreach (var (encoder, startup) in encoders)
        {
            if (Profile != null || PendingProfile != null) return;
            try
            {
                double rate = await MeasureEncoderAsync(encoder, startup, ct).ConfigureAwait(false);
                // Replaced as a whole: whoever is reading keeps the previous list.
                if (_capabilities is { } known)
                    _capabilities = known.Select(item => item.Id == encoder ? item with { PixelRate = rate } : item).ToArray();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { QuicPunch.QuicPunchLog.Info($"[SCREEN ENCODER] {encoder} was not measured: {ex.Message}"); }
        }
    }

    /// <param name="startup">How long the same program takes with two small pictures: opening the encoder is not encoding.</param>
    internal static async Task<double> MeasureEncoderAsync(string encoder, TimeSpan startup, CancellationToken ct)
    {
        var options = new ScreenEncoderOptions { Codec = ScreenEncoderOptions.CodecForEncoder(encoder), Encoder = encoder, Width = SpeedWidth, Height = SpeedHeight, Fps = 120, Bitrate = 20_000_000 };
        // Eight pictures that repeat, so that drawing them does not count.
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i",
            $"testsrc2=size={SpeedWidth}x{SpeedHeight}:rate=120,format=yuv420p,loop=loop=-1:size=8" };
        args.AddRange(EncodingArguments(options, encoder));
        args.AddRange(["-frames:v", SpeedFrames.ToString(), "-f", "null", "-"]);
        long began = Stopwatch.GetTimestamp();
        var (code, output) = await RunAsync(args, TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(began);
        if (code != 0) throw new InvalidOperationException(output.Trim());
        // The start never explains more than half of the time, so a slow moment before cannot make an encoder look fast.
        double seconds = Math.Max((elapsed - startup).TotalSeconds, elapsed.TotalSeconds / 2);
        return Math.Round((double)SpeedFrames * SpeedWidth * SpeedHeight / seconds);
    }
}
