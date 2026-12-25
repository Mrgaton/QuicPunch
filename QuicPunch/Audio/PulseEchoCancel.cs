// Echo and noise removal in PulseAudio and PipeWire: a temporary microphone and speaker that the sound server links to
// the real ones. The call records from the first and plays into the second, which is how the server knows the echo.
using System.Diagnostics;

namespace QuicPunch.Audio;

internal sealed class PulseEchoCancel : IDisposable
{
    internal const string Prefix = "quicnet_echo_";
    private static int _instances;
    private readonly string _module;
    public string Source { get; }
    public string Sink { get; }

    private PulseEchoCancel(string module, string source, string sink) => (_module, Source, Sink) = (module, source, sink);

    /// <returns>The temporary devices, or null when this server cannot provide them.</returns>
    public static PulseEchoCancel? TryLoad(string? source, string? sink)
    {
        try
        {
            RemoveAbandoned();
            string suffix = $"{Environment.ProcessId}_{Interlocked.Increment(ref _instances)}";
            string cleanSource = $"{Prefix}mic_{suffix}", cleanSink = $"{Prefix}out_{suffix}";
            var arguments = new List<string> { "load-module", "module-echo-cancel", "aec_method=webrtc", "rate=48000", "channels=1",
                "source_name=" + cleanSource, "sink_name=" + cleanSink };
            if (source != null) arguments.Add("source_master=" + source);
            if (sink != null) arguments.Add("sink_master=" + sink);
            string? module = Run(arguments)?.Trim();
            if (!uint.TryParse(module, out _))
            {
                QuicPunchLog.Info("[AUDIO-PULSE] Echo cancellation is not available on this sound server.");
                return null;
            }
            QuicPunchLog.Info("[AUDIO-PULSE] Echo cancellation and noise suppression on.");
            return new(module, cleanSource, cleanSink);
        }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[AUDIO-PULSE] Echo cancellation could not start: {ex.Message}");
            return null;
        }
    }

    // A process that was killed leaves its module loaded in the user's sound server.
    private static void RemoveAbandoned()
    {
        foreach (string line in (Run(["list", "short", "modules"]) ?? "").Split('\n'))
        {
            int name = line.IndexOf("source_name=" + Prefix + "mic_", StringComparison.Ordinal);
            if (name < 0) continue;
            string owner = new([.. line[(name + 12 + Prefix.Length + 4)..].TakeWhile(char.IsAsciiDigit)]);
            if (!int.TryParse(owner, out int process) || Directory.Exists($"/proc/{process}")) continue;
            Run(["unload-module", line.Split('\t')[0]]);
        }
    }

    internal static string? Run(IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo("pactl") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
        if (process == null) return null;
        var output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(2000)) { process.Kill(); return null; }
        return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
    }

    public void Dispose()
    {
        try { Run(["unload-module", _module]); }
        catch (Exception ex) { QuicPunchLog.Info($"[AUDIO-PULSE] Echo cancellation did not stop: {ex.Message}"); }
    }
}
