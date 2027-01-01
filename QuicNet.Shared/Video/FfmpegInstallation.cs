using System.ComponentModel;
using System.Diagnostics;

namespace QuicNet.Video;

internal sealed record FfmpegInstallOption(string title, string command, string url, string note);
internal sealed record FfmpegInstallationStatus(string platform, string system, bool installed,
    bool nativeCaptureSupported, string? executable, string? version, string message,
    FfmpegInstallOption[] options, bool canInstallWithWinGet = false, bool canInstallForUser = false,
    bool canChooseExecutable = false, string? captureBackend = null, string? captureError = null,
    bool incompatibleExecutable = false);
internal sealed record FfmpegInstallResult(bool success, string message);

/// <summary>Finds FFmpeg: chosen by the user, installed in the system or, on Linux, embedded in the release. Installs it on Windows through WinGet.</summary>
internal static class FfmpegInstallation
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private const string WindowsPackage = "yt-dlp.FFmpeg";
    private static FfmpegInstallationStatus? _cached;
    private static DateTimeOffset _checkedAt;

    internal static async Task<FfmpegInstallationStatus> GetStatusAsync(bool refresh, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && _cached != null && DateTimeOffset.UtcNow - _checkedAt < TimeSpan.FromMinutes(1)) return _cached;
            string platform = OperatingSystem.IsAndroid() ? "android" : OperatingSystem.IsWindows() ? "windows" :
                OperatingSystem.IsLinux() ? "linux" : "other";
            string release = "";
            if (platform == "linux")
            {
                foreach (string file in new[] { "/etc/os-release", "/usr/lib/os-release" })
                    try { if (File.Exists(file)) { release = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false); break; } }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            _cached = await DetectAsync(platform, release, platform == "android" ? [] : Candidates(), ProbeCandidateAsync, ct,
                linuxX11: X11RemoteInput.IsSession).ConfigureAwait(false);
            if (!_cached.installed && FindWinGet() != null) _cached = _cached with { canInstallWithWinGet = true };
            _checkedAt = DateTimeOffset.UtcNow;
            return _cached;
        }
        finally { Gate.Release(); }
    }

    internal static string? FindWinGet()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(appData)) return null;
        string executable = Path.Combine(appData, "Microsoft", "WindowsApps", "winget.exe");
        return File.Exists(executable) ? executable : null;
    }

    internal static async Task<FfmpegInstallResult> InstallWithWinGetAsync(CancellationToken ct)
    {
        if (FindWinGet() is not { } executable) return new(false, "WinGet no está disponible. Usa la guía de instalación manual.");
        if (!await InstallGate.WaitAsync(0, ct).ConfigureAwait(false)) return new(false, "Ya hay una instalación de FFmpeg en curso.");
        try
        {
            if ((await GetStatusAsync(true, ct).ConfigureAwait(false)).installed)
                return new(true, "FFmpeg ya está disponible.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            using var process = new Process { StartInfo = WinGetStartInfo(executable) };
            try
            {
                if (!process.Start()) return new(false, "No se pudo abrir WinGet. Usa la guía de instalación manual.");
                await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                    process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                    process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);

                if ((await GetStatusAsync(true, ct).ConfigureAwait(false)).installed)
                    return new(true, "FFmpeg está instalado y QuicNet lo detectó.");
                return new(false, process.ExitCode == 0
                    ? "WinGet terminó, pero QuicNet aún no encuentra FFmpeg. Pulsa Volver a detectar."
                    : "WinGet no completó la instalación. Prueba el comando en Terminal para ver si solicita alguna confirmación.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return new(false, "WinGet tardó demasiado. Comprueba si FFmpeg está disponible o sigue la guía manual."); }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
            { return new(false, "No se pudo ejecutar WinGet. Usa la guía de instalación manual."); }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        finally { InstallGate.Release(); }
    }

    internal static ProcessStartInfo WinGetStartInfo(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "install", "--id", WindowsPackage, "--exact", "--source", "winget",
            "--scope", QuicPunch.Helpers.ElevatedProcess.Restricted ? "machine" : "user", "--disable-interactivity", "--no-upgrade" }) start.ArgumentList.Add(arg);
        return start;
    }

    internal static string ResolveExecutable()
    {
        if (_cached is { installed: true, executable: { } executable } && File.Exists(executable)) return executable;
        return ChosenCandidates().FirstOrDefault(File.Exists) ?? LinuxFfmpegPackage.Bundled ?? Candidates().FirstOrDefault() ??
            // Por nombre, Windows lo buscaría en PATH, que incluye carpetas del usuario.
            (QuicPunch.Helpers.ElevatedProcess.Restricted ? Path.Combine(QuicPunch.Helpers.ElevatedProcess.ExtractionDirectory, "ffmpeg.exe") : "ffmpeg");
    }

    /// <summary>Programs the user chose or installed from QuicNet. They are never second-guessed.</summary>
    private static List<string> ChosenCandidates()
    {
        var candidates = new List<string>();
        if (!QuicPunch.Helpers.ElevatedProcess.Restricted &&
            Environment.GetEnvironmentVariable("QUICNET_FFMPEG_PATH") is { Length: > 0 } configured) candidates.Add(configured);
        if (LinuxFfmpegPackage.IsSupported)
        {
            if (LinuxFfmpegPackage.ReadSelection() is { } selection && Path.IsPathFullyQualified(selection)) candidates.Add(selection);
            candidates.Add(LinuxFfmpegPackage.Executable);
        }
        return candidates;
    }

    // A system FFmpeg can add GPU encoders, but many distributions omit H.264 or X11 capture.
    // With a bundled copy available, only a complete one is worth preferring.
    private static async Task<string?> ProbeCandidateAsync(string executable, CancellationToken ct)
    {
        string? version = await ProbeAsync(executable, ct).ConfigureAwait(false);
        if (version == null || LinuxFfmpegPackage.Bundled is not { } bundled || executable == bundled ||
            ChosenCandidates().Contains(executable)) return version;
        string? devices = await QueryAsync(executable, "-devices", ct).ConfigureAwait(false);
        string? encoders = await QueryAsync(executable, "-encoders", ct).ConfigureAwait(false);
        return SupportsLinuxCapture(devices, encoders) ? version : null;
    }

    internal static bool SupportsLinuxCapture(string? devices, string? encoders)
    {
        static bool Lists(string? listing, string name) => listing != null &&
            listing.Split('\n').Any(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) == name);
        return Lists(devices, "x11grab") && Lists(encoders, "libx264") && Lists(encoders, "mjpeg");
    }

    private static string[] Candidates()
    {
        var candidates = ChosenCandidates();
        string name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        candidates.Add(Path.Combine(AppContext.BaseDirectory, name));
        if (OperatingSystem.IsWindows())
        {
            // Explorer may retain an old PATH after winget installs a portable package.
            foreach (string root in new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinGet") })
            {
                try
                {
                    string packages = Path.Combine(root, "Packages");
                    if (Directory.Exists(packages))
                        foreach (string package in Directory.EnumerateDirectories(packages, "*FFmpeg*", SearchOption.TopDirectoryOnly)
                            .OrderBy(p => Path.GetFileName(p).StartsWith("yt-dlp.FFmpeg_", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
                            foreach (string build in Directory.EnumerateDirectories(package, "ffmpeg*", SearchOption.TopDirectoryOnly).OrderDescending())
                                candidates.Add(Path.Combine(build, "bin", "ffmpeg.exe"));
                    candidates.Add(Path.Combine(root, "Links", "ffmpeg.exe"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        var paths = new List<string?> { Environment.GetEnvironmentVariable("PATH") };
        if (OperatingSystem.IsWindows())
        {
            paths.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
            paths.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        }
        foreach (string path in paths.Where(p => p != null).SelectMany(p => p!.Split(Path.PathSeparator)))
        {
            string directory = path.Trim().Trim('"');
            if (Path.IsPathRooted(directory)) candidates.Add(Path.Combine(directory, name));
        }
        if (LinuxFfmpegPackage.IsSupported && Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home)
            candidates.Add(Path.Combine(home, ".local", "bin", name));
        // Un servicio de systemd o un acceso del escritorio pueden arrancar con un PATH recortado.
        if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            foreach (string directory in new[] { "/usr/local/bin", "/usr/bin", "/snap/bin" }) candidates.Add(Path.Combine(directory, name));
        if (LinuxFfmpegPackage.Bundled is { } bundled) candidates.Add(bundled);
        if (QuicPunch.Helpers.ElevatedProcess.Restricted)
            candidates.RemoveAll(candidate => !QuicPunch.Helpers.ElevatedProcess.IsProtected(candidate));
        return candidates.Where(File.Exists).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
    }

    internal static async Task<FfmpegInstallationStatus> DetectAsync(string platform, string osRelease,
        IEnumerable<string> candidates, Func<string, CancellationToken, Task<string?>> probe, CancellationToken ct, bool linuxX11 = false)
    {
        if (platform == "android") return new(platform, "Android", true, true, null, "FFmpeg n8.1.3",
            "FFmpeg está integrado. Utiliza los componentes MediaCodec disponibles en este dispositivo.", []);
        var values = ParseOsRelease(osRelease);
        string system = platform == "windows" ? "Windows" : values.GetValueOrDefault("PRETTY_NAME", platform == "linux" ? "Linux" : "Este sistema");
        bool native = platform == "windows" || platform == "linux" && linuxX11;
        bool triedExecutable = false;
        foreach (string candidate in candidates)
        {
            triedExecutable = true;
            string? version = await probe(candidate, ct).ConfigureAwait(false);
            if (version != null) return new(platform, system, true, native, candidate, version,
                native ? "FFmpeg instalado. Los codificadores se comprueban por separado." :
                "FFmpeg instalado. En Wayland la pantalla se elige en el selector del escritorio.", []);
        }
        return new(platform, system, false, native, null, null,
            native ? "Instala FFmpeg para habilitar la captura nativa y las vistas previas." :
            "FFmpeg no está instalado. Puedes utilizar la captura del navegador si está disponible.",
            InstallOptions(platform, values), incompatibleExecutable: triedExecutable);
    }

    internal static Dictionary<string, string> ParseOsRelease(string content)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in content.Split('\n'))
        {
            string text = line.Trim();
            if (text.StartsWith('#')) continue;
            int equal = text.IndexOf('=');
            if (equal <= 0) continue;
            string value = text[(equal + 1)..].Trim();
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                value = value[1..^1];
            result[text[..equal].Trim()] = value;
        }
        return result;
    }

    internal static FfmpegInstallOption[] InstallOptions(string platform, Dictionary<string, string> release)
    {
        if (platform == "android") return [];
        if (platform == "windows") return [
            new("WinGet · yt-dlp.FFmpeg (recomendado)", $"winget install --id {WindowsPackage} --exact --source winget",
                "https://github.com/yt-dlp/FFmpeg-Builds/releases", "Ejecuta el comando en Terminal de Windows. Si prefieres el ZIP, descomprímelo y añade su carpeta bin al PATH."),
            new("WinGet · Gyan.FFmpeg", "winget install --id Gyan.FFmpeg --exact --source winget",
                "https://www.gyan.dev/ffmpeg/builds/", "Alternativa de FFmpeg. Si no tienes WinGet, puedes descargar una compilación y añadir su carpeta bin al PATH.")];
        if (platform == "linux")
        {
            string id = release.GetValueOrDefault("ID", "").ToLowerInvariant();
            var family = release.GetValueOrDefault("ID_LIKE", "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool Is(string name) => id == name || family.Contains(name);
            // Match the actual distribution before falling back to its declared family.
            if (id is "arch" or "manjaro" or "endeavouros" || (id != "fedora" && Is("arch")))
                return [new("Arch Linux y derivados", "sudo pacman -Syu ffmpeg", "https://archlinux.org/packages/extra/x86_64/ffmpeg/", "El comando también actualiza el sistema para evitar una actualización parcial.")];
            if (id == "fedora" || Is("fedora"))
            {
                if (release.GetValueOrDefault("VARIANT_ID", "") is "silverblue" or "kinoite" or "sericea" or "onyx" or "coreos")
                    return [new("Fedora Atomic", "", "https://docs.fedoraproject.org/en-US/fedora-silverblue/getting-started/", "Utiliza el método de instalación de tu variante inmutable; no el comando dnf del sistema tradicional.")];
                return [new("Fedora", "sudo dnf install ffmpeg-free", "https://packages.fedoraproject.org/pkgs/ffmpeg/ffmpeg-free/", "Paquete oficial con un conjunto limitado de códecs."),
                    new("Fedora · más códecs (RPM Fusion)", "", "https://rpmfusion.org/Howto/Multimedia", "Si necesitas códecs que el paquete oficial no incluye, sigue la guía de RPM Fusion.")];
            }
            if (id is "debian" or "ubuntu" || Is("debian") || Is("ubuntu"))
                return [new("Debian / Ubuntu y derivados", "sudo apt update && sudo apt install ffmpeg", "https://packages.debian.org/stable/ffmpeg", "Pega el comando en una terminal. Se instalará la versión disponible en los repositorios de tu distribución.")];
        }
        return [new("Instalación de FFmpeg", "", "https://ffmpeg.org/download.html", "Consulta las instrucciones para tu sistema y añade ffmpeg al PATH.")];
    }

    internal static async Task<string?> ProbeAsync(string executable, CancellationToken ct) =>
        (await QueryAsync(executable, "-version", ct).ConfigureAwait(false))?.Split('\n')
            .Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("ffmpeg version ", StringComparison.Ordinal));

    private static async Task<string?> QueryAsync(string executable, string argument, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var process = new Process { StartInfo = new ProcessStartInfo(executable) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        process.StartInfo.ArgumentList.Add(argument);
        try
        {
            if (!process.Start()) return null;
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return process.ExitCode == 0 ? stdout.Result + "\n" + stderr.Result : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
        }
    }
}
