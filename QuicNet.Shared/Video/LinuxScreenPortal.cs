using System.Diagnostics;
using System.Globalization;

namespace QuicNet.Video;

internal static class LinuxScreenPortal
{
    internal const string Source = "wayland-portal";
    internal const string HelperName = "quicnet-screencast";
    private static readonly SemaphoreSlim ProbeGate = new(1, 1);
    private static (DateTimeOffset CheckedAt, string? Error)? _cached;

    internal static bool IsWayland => OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid() &&
        (string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase) ||
         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")));

    internal static async Task<string?> CheckAsync(bool refresh, CancellationToken token)
    {
        await ProbeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!refresh && _cached is { } cached && DateTimeOffset.UtcNow - cached.CheckedAt < TimeSpan.FromMinutes(1))
                return cached.Error;
            string? message;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(7));
            try
            {
                using var process = Open("--check");
                try
                {
                    var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    message = process.ExitCode == 0 ? null : (await stderr.ConfigureAwait(false)).Trim();
                    if (message == "") message = "El portal de captura del escritorio no está disponible.";
                }
                finally { Stop(process); }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                message = "El portal de captura del escritorio no respondió.";
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
            {
                message = "No se pudo abrir el asistente de captura Wayland.";
            }
            _cached = (DateTimeOffset.UtcNow, message);
            return message;
        }
        finally { ProbeGate.Release(); }
    }

    internal static Process Start(int fps) => Open(fps.ToString(CultureInfo.InvariantCulture));

    private static Process Open(string argument)
    {
        string? native = Path.GetDirectoryName(QuicPunch.Helpers.MsQuicNativeLoader.LoadedPath);
        string path = Path.Combine(string.IsNullOrEmpty(native) || !File.Exists(Path.Combine(native, HelperName))
            ? AppContext.BaseDirectory : Path.GetFullPath(native), HelperName);
        var start = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("No se pudo abrir el portal de captura.");
    }

    internal static void Stop(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
