using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace QuicNet.Video;

internal sealed record VirtualDeviceInstallResult(bool success, string message);

internal static class WindowsVirtualDeviceInstaller
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private const string CableUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip";
    // Pin the entire vendor package, including every driver and DLL the elevated setup can load.
    private const string CableHash = "BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90";
    private static readonly HttpClient Http = new(global::QuicPunch.SecureNetwork.CreateHandler())
    {
        MaxResponseContentBufferSize = 2 * 1024 * 1024,
        Timeout = TimeSpan.FromMinutes(1)
    };

    internal static async Task<VirtualDeviceInstallResult> InstallAsync(string component, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return new(false, "La instalación requiere Windows.");
        if (!await Gate.WaitAsync(0, token).ConfigureAwait(false)) return new(false, "Ya hay una instalación en curso.");
        // The requesting view may close while an independent Windows wizard is still running.
        // Only the owner releases the installation gate and its staging directory.
        var owner = InstallOwnedAsync(component, token);
        try { return await owner.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = owner.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<VirtualDeviceInstallResult> InstallOwnedAsync(string component, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var support = WindowsVirtualDevices.Support();
            if (component != support.cameraInstall && component != support.microphoneInstall)
                return new(false, "Los componentes disponibles han cambiado. Comprueba los dispositivos.");
            switch (component)
            {
                case "ffmpeg":
                    if (FfmpegInstallation.FindWinGet() == null)
                        return new(false, "WinGet no está disponible. Consulta la guía de FFmpeg en los ajustes de vídeo.");
                    var result = await FfmpegInstallation.InstallWithWinGetAsync(token).ConfigureAwait(false);
                    return new(result.success, result.message);
                case "obs": return await InstallObsAsync(token).ConfigureAwait(false);
                case "vbcable": return await InstallCableAsync(token).ConfigureAwait(false);
                default: throw new InvalidDataException("Componente no admitido.");
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        { return new(false, "Se canceló la instalación en Windows."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return new(false, "La instalación ha tardado demasiado. Comprueba los dispositivos antes de reintentar."); }
        catch (HttpRequestException)
        { return new(false, QuicPunch.SecureNetwork.EgressProblem ?? "No se pudo descargar VB-CABLE desde VB-Audio. Comprueba la conexión e inténtalo de nuevo."); }
        catch (InvalidDataException)
        { return new(false, "El paquete de VB-CABLE no coincide con la versión verificada. No se ha ejecutado."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        { return new(false, "Windows no pudo iniciar la instalación. Comprueba los permisos e inténtalo de nuevo."); }
        finally { Gate.Release(); }
    }

    internal static ProcessStartInfo ObsStartInfo(string winget)
    {
        var start = new ProcessStartInfo(winget) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "install", "--id", "OBSProject.OBSStudio", "--exact", "--source", "winget",
            "--silent", "--disable-interactivity", "--no-upgrade" }) start.ArgumentList.Add(arg);
        return start;
    }

    private static async Task<VirtualDeviceInstallResult> InstallObsAsync(CancellationToken token)
    {
        if (FfmpegInstallation.FindWinGet() is not { } winget)
            return new(false, "WinGet no está disponible. Instala OBS Studio desde obsproject.com y pulsa «Volver a detectar».");
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(ObsStartInfo(winget));
        if (process == null) return new(false, "No se pudo abrir WinGet.");
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (WindowsVirtualDevices.Support().cameraInstall == "obs")
            return new(false, "No se detecta la cámara virtual. Si ya tienes OBS Studio, repara su instalación.");
        return new(true, "Cámara virtual de OBS Studio instalada.");
    }

    internal static ProcessStartInfo PrepareCable(byte[] package, string directory)
    {
        if (Convert.ToHexString(SHA256.HashData(package)) != CableHash) throw new InvalidDataException();
        using var stream = new MemoryStream(package, writable: false);
        ZipFile.ExtractToDirectory(stream, directory);
        return new ProcessStartInfo(Path.Combine(directory, "VBCABLE_Setup_x64.exe"))
        {
            WorkingDirectory = directory, UseShellExecute = true, Verb = "runas"
        };
    }

    private static async Task<VirtualDeviceInstallResult> InstallCableAsync(CancellationToken token)
    {
        byte[] package = await Http.GetByteArrayAsync(CableUrl, token).ConfigureAwait(false);
        var directory = Directory.CreateTempSubdirectory("QuicNet-VBCable-");
        try
        {
            var start = PrepareCable(package, directory.FullName);
            token.ThrowIfCancellationRequested();
            using var defaults = WindowsAudioDefaults.Begin(install: true);
            if (defaults == null) return new(false, "No se pudo guardar tu configuración de sonido. Revisa Sonido en Windows antes de instalar.");
            QuicNet.Hosting.ForegroundPrompt.Prepare();
            using var setup = Process.Start(start);
            if (setup == null) return new(false, "No se pudo abrir el instalador de VB-CABLE.");
            // Keep the extracted drivers available until the independent wizard closes.
            await setup.WaitForExitAsync().ConfigureAwait(false);
            // The wizard may return before the audio service has enumerated both endpoints.
            for (int attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(500).ConfigureAwait(false);
                if (WindowsVirtualDevices.Support().microphoneError == null) break;
            }
            if (setup.ExitCode is 0 or 3010) defaults.CheckAfterRestart();
            defaults.Dispose();
            if (!defaults.Restored) return new(false, "Revisa el micrófono y los altavoces en Sonido de Windows. No se pudo restaurar la selección anterior.");
            if (WindowsVirtualDevices.Support().microphoneInstall == "vbcable")
                return new(false, "No se detecta VB-CABLE. Si completaste la instalación, reinicia Windows.");
            return new(true, "VB-CABLE instalado. Reinicia Windows para finalizar.");
        }
        finally
        {
            try { directory.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
