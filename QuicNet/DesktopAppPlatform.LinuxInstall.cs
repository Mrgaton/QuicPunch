// Integración de una copia instalada con el escritorio de Linux: la entrada visible del menú de aplicaciones con su
// icono, la entrada oculta que abre los enlaces qp:// y la orden «quicnet» del terminal. Las compilaciones de desarrollo y las copias temporales no escriben nada.
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace QuicNet;

internal sealed partial class DesktopAppPlatform
{
    private const string MenuEntry = "quicnet.desktop", LinkEntry = "quicpunch.desktop";
    // Distingue la entrada que escribe QuicNet de una creada por el usuario o por un paquete de la distribución.
    private const string OwnEntry = "X-QuicNet-Managed=true";

    /// <summary>Called by the running release: adds the menu entry if it is missing or broken, and the link handler.</summary>
    internal static void RegisterLinuxApplication(string executable)
    {
        if (!OperatingSystem.IsLinux() || DesktopIntegration.IsDevelopmentBuild || IsTemporaryPath(executable)) return;
        string data = LinuxDataHome();
        try { EnsureMenuEntry(executable, data, SystemDataDirectories()); }
        catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Application menu entry not written", ex); }
        try
        {
            if (EnsureLinkEntry(executable, data))
                Process.Start(new ProcessStartInfo("xdg-mime", $"default {LinkEntry} x-scheme-handler/qp") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit(1000);
        }
        catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Contact links not registered", ex); }
        try { EnsureCommand(executable, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"), ["/usr/local/bin", "/usr/bin"]); }
        catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Terminal command not linked", ex); }
    }

    /// <summary>Links «quicnet» in the user's folder. Anything else with that name is kept, also the command of a system installation.</summary>
    internal static bool EnsureCommand(string executable, string folder, IEnumerable<string> systemFolders)
    {
        string path = Path.Combine(folder, "quicnet");
        if (systemFolders.Any(directory => File.Exists(Path.Combine(directory, "quicnet")))) return false;
        if (new FileInfo(path) is { LinkTarget: { } target })
        {
            // Solo se repara un enlace roto que llevaba a un QuicNet. File.Exists da por bueno el propio enlace.
            if (File.Exists(Path.GetFullPath(target, folder)) || !Path.GetFileName(target).StartsWith("QuicNet", StringComparison.OrdinalIgnoreCase)) return false;
            File.Delete(path);
        }
        else if (Path.Exists(path)) return false;
        Directory.CreateDirectory(folder);
        File.CreateSymbolicLink(path, executable);
        return true;
    }

    /// <summary>Writes the entry only when no other one is in place. Returns whether it was written.</summary>
    internal static bool EnsureMenuEntry(string executable, string data, IEnumerable<string> systemData)
    {
        string path = Path.Combine(data, "applications", MenuEntry);
        bool browser = false;
        if (new FileInfo(path) is { LinkTarget: not null }) return false;
        if (File.Exists(path))
        {
            string content = File.ReadAllText(path);
            var earlier = EarlierMenuEntry().Match(content);
            if (!earlier.Success && !content.Split('\n').Contains(OwnEntry)) return false;
            // Mientras abra una copia que existe se respeta: puede ser otra instalación o tener cambios del usuario.
            string? target = ReadExecutable(content);
            if (target != null && target != executable && File.Exists(target)) return false;
            if (target == executable && !earlier.Success) return false;
            browser = earlier.Groups["browser"].Success;
        }
        // Una entrada del usuario taparía la que instaló el sistema con el mismo nombre.
        else if (systemData.Any(directory => File.Exists(Path.Combine(directory, "applications", MenuEntry)))) return false;
        WriteMenuEntry(executable, data, browser);
        return true;
    }

    /// <summary>Points the menu to this executable, also when another copy had the entry: the user has just installed it.</summary>
    internal static void WriteMenuEntry(string executable, string data, bool browser)
    {
        string? icon = WriteMenuIcon(data);
        WriteAtomically(Path.Combine(data, "applications", MenuEntry), "[Desktop Entry]\nType=Application\nName=QuicNet\n" +
            "Comment=Private calls, chat and files between your devices\nComment[es]=Llamadas, chat y archivos privados entre tus dispositivos\n" +
            $"Exec=\"{WindowsAutoUpdate.EscapeDesktopExecutable(executable)}\"{(browser ? " --browser" : "")}\n" +
            // Si se borra el ejecutable, el menú deja de mostrar la entrada.
            $"TryExec={EscapeDesktopText(executable)}\n" + (icon == null ? "" : $"Icon={EscapeDesktopText(icon)}\n") +
            // GTK identifica la ventana con el nombre del ejecutable, en Wayland y en X11.
            $"Terminal=false\nCategories=Network;Chat;\nStartupWMClass={EscapeDesktopText(Path.GetFileName(executable))}\n{OwnEntry}\n");
    }

    // Conserva el nombre antiguo: es el que figura en mimeapps.list de las instalaciones existentes.
    internal static bool EnsureLinkEntry(string executable, string data)
    {
        string path = Path.Combine(data, "applications", LinkEntry);
        string content = $"[Desktop Entry]\nType=Application\nName=QuicPunch\nExec=\"{WindowsAutoUpdate.EscapeDesktopExecutable(executable)}\" %u\n" +
            "MimeType=x-scheme-handler/qp;x-scheme-handler/qphp;\nNoDisplay=true\nTerminal=false\n";
        if (File.Exists(path) && File.ReadAllText(path) == content) return false;
        WriteAtomically(path, content);
        return true;
    }

    internal static string LinuxDataHome() =>
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { } data && Path.IsPathFullyQualified(data) ? data :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");

    private static string[] SystemDataDirectories() =>
        (Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } list ? list : "/usr/local/share:/usr/share")
            .Split(':', StringSplitOptions.RemoveEmptyEntries);

    internal static bool IsTemporaryPath(string executable) =>
        new[] { Path.GetTempPath(), "/tmp", "/var/tmp", "/dev/shm" }
            .Any(root => executable.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal));

    private static string? WriteMenuIcon(string data)
    {
        using var asset = typeof(WebUi.WebUiServer).Assembly.GetManifestResourceStream("QuicNet.wwwroot.quicnet-icon.png");
        if (asset == null) return null;
        using var buffer = new MemoryStream();
        asset.CopyTo(buffer);
        string path = Path.Combine(data, "QuicNet", "quicnet.png");
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(buffer.ToArray()))
            WriteAtomically(path, buffer.ToArray());
        return path;
    }

    private static void WriteAtomically(string path, string content) => WriteAtomically(path, System.Text.Encoding.UTF8.GetBytes(content));

    private static void WriteAtomically(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Sin la extensión .desktop, el menú no llega a ver el archivo a medias.
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, content);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static string EscapeDesktopText(string value) =>
        value.Any(char.IsControl) ? throw new InvalidDataException("La ruta del ejecutable contiene caracteres de control.") : value.Replace("\\", "\\\\");

    // Deshace EscapeDesktopExecutable: primero el escape del archivo y después el de las comillas de Exec.
    private static string? ReadExecutable(string content)
    {
        var line = QuotedExecutable().Match(content);
        return line.Success ? QuotedCharacter().Replace(line.Groups[1].Value.Replace("\\\\", "\\"), "$1").Replace("%%", "%") : null;
    }

    [GeneratedRegex("^Exec=\"(.*)\"(?: --browser)?$", RegexOptions.Multiline)]
    private static partial Regex QuotedExecutable();

    [GeneratedRegex(@"\\(.)")]
    private static partial Regex QuotedCharacter();

    // La que escribían las versiones anteriores al instalar para el usuario, sin icono ni marca.
    [GeneratedRegex("^\\[Desktop Entry\\]\nType=Application\nName=QuicNet\nExec=\"[^\n]*\"(?<browser> --browser)?\nTerminal=false\nCategories=Network;\n$")]
    private static partial Regex EarlierMenuEntry();
}
