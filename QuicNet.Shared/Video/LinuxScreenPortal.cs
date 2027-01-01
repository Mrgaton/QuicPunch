using System.Diagnostics;
using System.Globalization;

namespace QuicNet.Video;

/// <summary>What the person chose in the picker of the desktop.</summary>
/// <param name="Kind">1 a monitor, 2 a window, 4 a region or a virtual screen.</param>
/// <param name="Devices">Granted by the RemoteDesktop portal: 1 keyboard, 2 pointer.</param>
/// <param name="Output">Name of the monitor, when the desktop says it.</param>
internal sealed record LinuxPortalStream(uint Kind, int X, int Y, int Width, int Height, uint Devices, string Output)
{
    internal static LinuxPortalStream? Parse(string line)
    {
        var parts = line.Split(' ', 8);
        return parts.Length == 8 && parts[0] == "QUICNET-STREAM" && Number(1) is >= 0 and int kind && Number(2) is int x && Number(3) is int y &&
            Number(4) is int width && Number(5) is int height && Number(6) is >= 0 and int devices
            ? new((uint)kind, x, y, width, height, (uint)devices, parts[7].Trim()) : null;
        int? Number(int index) => int.TryParse(parts[index], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : null;
    }
}

internal static class LinuxScreenPortal
{
    internal const string Source = "wayland-portal";
    internal const string HelperName = "quicnet-screencast";
    private static readonly SemaphoreSlim ProbeGate = new(1, 1);
    private static (DateTimeOffset CheckedAt, string? Error)? _cached;
    private static volatile uint _controlDevices;

    /// <summary>Devices that the RemoteDesktop portal of this desktop can offer. Known after <see cref="CheckAsync"/>.</summary>
    internal static uint ControlDevices => _controlDevices;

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
            var (message, answer) = await AskAsync("--check", "El portal de captura del escritorio no está disponible.",
                "El portal de captura del escritorio no respondió.", token).ConfigureAwait(false);
            _controlDevices = message == null && uint.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out uint devices) ? devices : 0;
            _cached = (DateTimeOffset.UtcNow, message);
            return message;
        }
        finally { ProbeGate.Release(); }
    }

    /// <summary>Runs one check of the helper: its complaint, or null and what it wrote.</summary>
    internal static async Task<(string? Error, string Answer)> AskAsync(string check, string refused, string silent, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            using var process = Open([check]);
            try
            {
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                string complaint = (await stderr.ConfigureAwait(false)).Trim(), answer = (await stdout.ConfigureAwait(false)).Trim();
                return process.ExitCode == 0 ? (null, answer) : (complaint.Length > 0 ? complaint : refused, "");
            }
            finally { Stop(process); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (silent, ""); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return ("No se pudo abrir el asistente de captura de Linux.", "");
        }
    }

    // Compositors with their own protocol need no permission from the portal; the others ask for the picture and the input together.
    internal static Process Start(int fps, bool allowControl) =>
        allowControl && ControlDevices != 0 && !WlrRemoteInput.IsSupported
            ? Open([fps.ToString(CultureInfo.InvariantCulture), "--control"], input: true)
            : Open([fps.ToString(CultureInfo.InvariantCulture)]);

    internal static Process Open(string[] arguments, bool input = false)
    {
        string path = QuicPunch.Helpers.NativeAssetBundle.Find(HelperName) ?? throw new IOException("Falta el asistente de captura Wayland.");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("No se pudo abrir el portal de captura.");
    }

    internal static void Stop(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
