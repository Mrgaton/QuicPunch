using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using QuicPunch.Audio;

namespace QuicNet.Video;

internal static class WindowsRdpAudioTrial
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string PowerShell => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    internal static bool CanStart()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(PowerShell)) return false;
        try
        {
            using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services");
            using var listener = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
            return policy?.GetValue("fDisableCam") == null && listener?.GetValue("fDisableCam") is 0 &&
                WindowsAudioDefaults.IsRemoteOutput();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return false; }
    }

    // One fixed operation. No request values enter the elevated process. It owns the timer
    // and rollback, so closing the picker, HTTP connection or QuicNet cannot cancel cleanup.
    internal const string Command = """
        $ErrorActionPreference = 'Stop'
        $policy = 'HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
        $listener = 'HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp'
        function Read-Mapping { [Microsoft.Win32.Registry]::GetValue($listener, 'fDisableCam', -1) }
        $r = [wmi]'root\cimv2\TerminalServices:Win32_TSClientSetting.TerminalName="RDP-Tcp"'
        $r.Get()
        if ($null -ne [Microsoft.Win32.Registry]::GetValue($policy, 'fDisableCam', $null) -or
            $r.PolicySourceAudioMapping -ne 0 -or $r.AudioMapping -ne 0 -or (Read-Mapping) -ne 0) { exit 10 }
        $result = 11
        try {
            $rv = $r.SetClientProperty('AudioMapping', $true).ReturnValue
            $r.Get()
            if ($rv -eq 0 -and $r.AudioMapping -eq 1 -and (Read-Mapping) -eq 1) {
                [Threading.Thread]::Sleep(60000)
                $result = 0
            }
        } catch { $result = 11 }
        finally {
            for ($i = 0; $i -lt 3 -and (Read-Mapping) -eq 1; $i++) {
                try { $null = $r.SetClientProperty('AudioMapping', $false) }
                catch { [Threading.Thread]::Sleep(300) }
            }
            $r.Get()
            if ((Read-Mapping) -ne 0 -or $r.AudioMapping -ne 0) { $result = 12 }
        }
        exit $result
        """;

    internal static async Task<VirtualDeviceInstallResult> RunAsync()
    {
        if (!await Gate.WaitAsync(0).ConfigureAwait(false)) return new(false, "Ya hay una prueba de RDP en curso.");
        try
        {
            if (!WindowsVirtualDevices.Support().canTestRdpAudio)
                return new(false, "La prueba ya no está disponible. Vuelve a detectar los dispositivos.");
            var start = new ProcessStartInfo(PowerShell)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory,
                WindowStyle = ProcessWindowStyle.Hidden,
                ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Command }
            };
            QuicNet.Hosting.ForegroundPrompt.Prepare();
            using var process = Process.Start(start);
            if (process == null) return new(false, "No se pudo iniciar la prueba.");
            await process.WaitForExitAsync().ConfigureAwait(false);
            using var audio = new WindowsWaveAudioBackend();
            return Result(process.ExitCode, audio);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        { return new(false, "Se canceló la prueba en Windows."); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        { return new(false, "No se pudo completar la comprobación. Revisa la redirección de audio de RDP en Windows."); }
        finally { Gate.Release(); }
    }

    internal static VirtualDeviceInstallResult Result(int exitCode, INativeAudioBackend audio) => exitCode switch
    {
        10 => new(false, "Windows ya controla la redirección de audio. No se modificó el ajuste."),
        11 => new(false, "No se pudo aplicar la prueba. Se verificó el ajuste original."),
        0 when WindowsVirtualDevices.CableId(audio) != null && audio.GetInputDevices().Any(d =>
            d.IsInput && !d.IsDefault && d.Name.StartsWith("CABLE Output (VB-Audio", StringComparison.OrdinalIgnoreCase)) =>
            new(true, "Se restauró el ajuste de RDP. CABLE Input y CABLE Output están disponibles."),
        0 => new(false, "Se restauró el ajuste de RDP. Windows sigue sin mostrar ambos extremos de VB-CABLE."),
        _ => new(false, "No se pudo verificar la restauración. Revisa AudioMapping en RDP-Tcp. El valor anterior era 0.")
    };
}
