using System.Diagnostics;
using System.Globalization;
using QuicNet.Updates;

namespace QuicNet;

internal static class WindowsAutoUpdate
{
    private const string BackupSuffix = ".previous";

    // Separate helper process runs a COPY of the current EXE, never a new/unverified executable.
    public static Task<bool> InstallAsync(string package, UpdateArtifact artifact, bool automatic)
        => InstallAsync(package, artifact, forUser: false, automatic);

    public static Task<bool> InstallForUserAsync(string package, UpdateArtifact artifact, bool automatic)
        => InstallAsync(package, artifact, forUser: true, automatic);

    internal static string? UserInstallPath
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return null;
            string? data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (data == null || !Path.IsPathFullyQualified(data))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!Path.IsPathFullyQualified(home)) return null;
                data = Path.Combine(home, ".local", "share");
            }
            return Path.Combine(data, "QuicNet", "bin", "QuicNet");
        }
    }

    // ApplyAsync keeps the replaced executable so the previous profile can still be opened.
    internal static string? PreviousVersionPath =>
        Environment.ProcessPath is { } current && File.Exists(current + BackupSuffix) ? current + BackupSuffix : null;

    internal static bool CanInstallForUser => UserInstallPath is { } destination &&
        destination != Environment.ProcessPath &&
        !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;

    private static Task<bool> InstallAsync(string package, UpdateArtifact artifact, bool forUser, bool automatic)
    {
        if (artifact.Sha3_384 is not { Length: 96 }) throw new InvalidDataException("Falta el SHA3-384 de la actualización.");
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) || QuicNet.Protocols.VoiceCallHandler.ActiveCalls.Count != 0)
            return Task.FromResult(false);
        string current = Environment.ProcessPath ?? throw new InvalidOperationException("No se encuentra el ejecutable.");
        string target = current;
        if (forUser)
        {
            if (!CanInstallForUser || automatic) throw new InvalidOperationException("La instalación para tu usuario requiere confirmación.");
            target = UserInstallPath!;
            if (File.Exists(target))
                throw new InvalidOperationException("Ya existe una copia instalada para tu usuario. Ábrela desde el menú de aplicaciones o desde " + target + ".");
        }
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported && (OperatingSystem.IsLinux() || Path.GetExtension(target) == ".exe"))
        {
            if (OperatingSystem.IsLinux()) CheckDestination(target, forUser);
            string helper = Path.Combine(Path.GetDirectoryName(package)!, "updater-" + Environment.ProcessId + (OperatingSystem.IsWindows() ? ".exe" : ""));
            File.Copy(current, helper, true);
            MakeExecutable(helper);
            var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in new[] { "--apply-update", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                target, package, artifact.Sha256 + "." + artifact.Sha3_384, artifact.Size.ToString(CultureInfo.InvariantCulture), current })
                start.ArgumentList.Add(argument);
            if (Environment.GetCommandLineArgs().Contains(EngineOptions.BrowserOption, StringComparer.Ordinal)) start.ArgumentList.Add("--browser");
            else if (automatic && EngineCore.Current?.InBackground == true) start.ArgumentList.Add("--background");
            using var installer = Process.Start(start) ?? throw new IOException("No se pudo iniciar el instalador.");
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                if (EngineCore.Current is { } engine) engine.Stop(0);
                else Environment.Exit(0);
            });
            return Task.FromResult(true);
        }
        throw new InvalidOperationException("Esta es una compilación de desarrollo y no puede actualizarse automáticamente. Descarga y abre la versión de escritorio desde https://cdn.gato.ovh/QuicNet/.");
    }

    private static void CheckDestination(string target, bool forUser)
    {
        string directory = Path.GetDirectoryName(target)!;
        string probe = Path.Combine(directory, ".quicnet-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (forUser) Directory.CreateDirectory(directory);
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(forUser ? "No se puede escribir en el directorio de instalación de tu usuario." :
                "No se puede escribir junto al ejecutable. Puedes instalar la actualización para tu usuario desde Ajustes.", ex);
        }
    }

    public static async Task<int> ApplyAsync(string[] args)
    {
        if (args.Length is < 7 or > 9) return 2;
        bool background = args.Length == 9 && args[8] == "--background";
        string target = Path.GetFullPath(args[3]), package = Path.GetFullPath(args[4]);
        string original = args.Length >= 8 ? Path.GetFullPath(args[7]) : target;
        bool migrate = target != original;
        bool browser = args.Length == 9 && args[8] == "--browser";
        string log = Path.Combine(Path.GetDirectoryName(package)!, "install.log");
        string result = Path.Combine(Path.GetDirectoryName(package)!, "install-result.txt");
        string replacement = target + "." + Guid.NewGuid().ToString("N") + ".update-new", backup = target + BackupSuffix;
        string health = Path.Combine(Path.GetDirectoryName(package)!, Guid.NewGuid().ToString("N") + ".healthy");
        bool replaced = false;
        try
        {
            if (target == Environment.ProcessPath || (OperatingSystem.IsWindows() && !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) ||
                !package.EndsWith(OperatingSystem.IsWindows() ? ".exe" : ".bin", StringComparison.OrdinalIgnoreCase) ||
                migrate && target != UserInstallPath) throw new InvalidDataException("Ruta de actualización incorrecta.");
            int pid = int.Parse(args[1], CultureInfo.InvariantCulture);
            long started = long.Parse(args[2], CultureInfo.InvariantCulture);
            await WaitForOriginalAsync(pid, started);
            string[] hashes = args[5].Split('.');
            if (hashes.Length != 2 || hashes[0].Length != 64 || hashes[1].Length != 96) return 2;
            var artifact = new UpdateArtifact("", 1, new Uri(ReleaseIdentity.FeedUrl), hashes[0], long.Parse(args[6], CultureInfo.InvariantCulture),
                Sha3_384: hashes[1]);
            await UpdateManifest.VerifyFileAsync(package, artifact);
            File.Copy(package, replacement);
            await UpdateManifest.VerifyFileAsync(replacement, artifact);
            MakeExecutable(replacement);
            if (migrate) File.Move(replacement, target);
            else await ReplaceAsync(replacement, target, backup);
            replaced = true;
            // New process must acknowledge startup before the backup is considered healthy.
            var start = new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target)! };
            start.ArgumentList.Add("--update-health");
            start.ArgumentList.Add(health);
            if (browser) start.ArgumentList.Add("--browser");
            if (background) start.ArgumentList.Add("--background");
            using var child = Process.Start(start) ?? throw new IOException("No se pudo reiniciar QuicNet.");
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (!File.Exists(health) && !child.HasExited && DateTime.UtcNow < deadline) await Task.Delay(500);
            if (!File.Exists(health) || child.HasExited)
            {
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                throw new IOException("La nueva versión no abrió su interfaz.");
            }
            string message = "Actualización instalada y arranque confirmado.";
            if (migrate)
            {
                try { DesktopAppPlatform.WriteMenuEntry(target, DesktopAppPlatform.LinuxDataHome(), browser); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    message = "QuicNet se instaló para tu usuario. Como no se pudo guardar el acceso directo, abre el ejecutable desde " + target + ".";
                    TryWrite(log, ex.ToString());
                }
            }
            TryWrite(result, message);
            TryWrite(log, DateTimeOffset.Now + " " + message);
            TryDelete(package);
            TryDelete(package + ".failed");
            // Lo ha arrancado este proceso; un reinicio lo devuelve a la tarea, que es la que puede enseñar la pantalla bloqueada.
            if (ElevatedStartup.StartsAsSystem(target))
                try { await QuicNet.Hosting.ControlChannel.SendAsync(new EngineOptions().Directory, new(["restart"])); }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException) { TryWrite(log, DateTimeOffset.Now + " " + ex.Message); }
            return 0;
        }
        catch (Exception ex)
        {
            TryWrite(package + ".failed", DateTimeOffset.UtcNow + " " + ex.Message);
            string message = "No se pudo actualizar. Se conserva la versión anterior. " + ex.Message;
            try
            {
                if (replaced)
                {
                    if (migrate) File.Delete(target);
                    else File.Move(backup, target, overwrite: true);
                }
                TryWrite(result, message);
                if (File.Exists(original))
                {
                    var restart = new ProcessStartInfo(original) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(original)! };
                    if (browser) restart.ArgumentList.Add("--browser");
                    if (background) restart.ArgumentList.Add("--background");
                    using var process = Process.Start(restart);
                }
            }
            catch (Exception rollback)
            {
                TryWrite(result, "No se pudo restaurar o abrir la versión anterior. Revisa el registro de actualización.");
                TryWrite(log, $"{DateTimeOffset.Now} {ex}\nRestauración: {rollback}");
                return 1;
            }
            TryWrite(log, DateTimeOffset.Now + " " + ex);
            return 1;
        }
        finally
        {
            TryDelete(replacement);
            TryDelete(health);
        }
    }

    // El guardián y la ventana terminan justo después del núcleo, y mientras tanto Windows no deja cambiar el archivo.
    internal static async Task ReplaceAsync(string replacement, string target, string backup)
    {
        for (int attempt = 0; ; attempt++)
            try { File.Replace(replacement, target, backup, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 40 && File.Exists(target) && File.Exists(replacement)) { await Task.Delay(250); }
    }

    // Linux da la hora de inicio respecto al arranque del equipo y cada proceso la convierte por su cuenta: el mismo
    // proceso sale con algún milisegundo de diferencia, o más si entretanto se ajusta el reloj.
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(5);

    /// <summary>Waits for the application that asked for the update to end, without mistaking another process for it.</summary>
    internal static async Task WaitForOriginalAsync(int pid, long started)
    {
        Process parent;
        try { parent = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; } // The original process has already stopped.
        using (parent)
        {
            long actual;
            try { actual = parent.StartTime.ToUniversalTime().Ticks; }
            catch (InvalidOperationException) { return; } // It stopped meanwhile.
            if (Math.Abs(actual - started) > StartTolerance.Ticks) throw new InvalidOperationException("El proceso original ha cambiado.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await parent.WaitForExitAsync(timeout.Token);
        }
    }

    internal static string EscapeDesktopExecutable(string executable)
    {
        if (executable.Any(char.IsControl)) throw new InvalidDataException("La ruta del ejecutable contiene caracteres de control.");
        return executable.Replace("\\", "\\\\\\\\").Replace("\"", "\\\\\"").Replace("`", "\\\\`").Replace("$", "\\\\$").Replace("%", "%%");
    }

    private static void TryWrite(string path, string data)
    {
        try { File.WriteAllText(path, data); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }
}
