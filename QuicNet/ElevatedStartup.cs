using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using QuicNet.WebUi.Modules;

namespace QuicNet;

internal static partial class ElevatedStartup
{
    internal const string Configure = "--configure-startup";
    internal const string Launch = "--managed-startup";
    private const string Polkit = "/usr/bin/pkexec";
    private const string Systemctl = "/usr/bin/systemctl";

    [DllImport("libc")]
    private static extern uint getuid();

    private static string Account()
    {
        if (OperatingSystem.IsLinux()) return getuid().ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var id = WindowsIdentity.GetCurrent();
        return id.User?.Value ?? throw new InvalidOperationException("No se pudo identificar la cuenta de Windows.");
    }

    internal static string? Help => DesktopIntegration.IsDevelopmentBuild ? null
        : OperatingSystem.IsWindows()
        ? "Autoriza una tarea para iniciar todo QuicNet como administrador al entrar en tu cuenta. Requiere una cuenta administradora e instala una copia en Archivos de programa."
        : OperatingSystem.IsLinux() && getuid() != 0 && File.Exists(Polkit) && File.Exists(Systemctl) && Directory.Exists("/run/systemd/system")
        ? "Autoriza a systemd a iniciar QuicNet con tu cuenta y permisos de administración de red. Los discos conservan los permisos de tu sesión."
        : null;

    // The local API may only toggle this installation for the current account.
    // No executable, account, task XML or unit definition comes from the web client.
    internal static Task RegisterAsync(bool enabled) => ConfigureAsync(enabled ? "enable" : "disable");

    private static async Task ConfigureAsync(string operation)
    {
        if (Help == null) throw new InvalidDataException("No se puede configurar el inicio con permisos adicionales en este equipo.");
        string exe = Environment.ProcessPath!;
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" }
            : new ProcessStartInfo(Polkit) { UseShellExecute = false, ArgumentList = { "--disable-internal-agent", exe } };
        start.ArgumentList.Add(Configure);
        start.ArgumentList.Add(operation);
        start.ArgumentList.Add(Account());
        try
        {
            QuicNet.Hosting.ForegroundPrompt.Prepare();
            using var child = Process.Start(start) ?? throw new IOException("No se pudo abrir la autorización del sistema.");
            await child.WaitForExitAsync();
            if (child.ExitCode == 3) throw new InvalidDataException("Autoriza el inicio con la misma cuenta administradora que usas en Windows.");
            if (child.ExitCode is 126 or 127) throw new InvalidDataException("Linux no autorizó el cambio. Comprueba el agente de polkit.");
            if (child.ExitCode != 0) throw new InvalidDataException("No se pudo actualizar el inicio. Comprueba los permisos y el servicio de inicio del sistema.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidDataException("Has cancelado la autorización. Se conserva el inicio anterior.");
        }
    }

    // Run before native extraction, profile access or any normal desktop initialization.
    internal static int ConfigureSystem(string[] args)
    {
        if (DesktopIntegration.IsDevelopmentBuild || args is not [Configure, "enable" or "disable" or "remove", var account]
            || !LanApiModule.IsRunningAsAdmin()) return 2;
        try
        {
            bool enable = args[1] == "enable";
            if (OperatingSystem.IsWindows())
            {
                if (Account() != account) return 3;
                if (args[1] == "remove") RemoveWindowsCopy(account);
                else ConfigureWindows(account, enable);
            }
            else if (args[1] != "remove" && OperatingSystem.IsLinux() && getuid() == 0 && account == Environment.GetEnvironmentVariable("PKEXEC_UID")
                && uint.TryParse(account, out uint uid) && uid != 0 && account == uid.ToString())
                ConfigureLinux(uid, enable);
            else return 2;
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    private static void Run(string program, params string[] args)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException(program);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException($"{program} devolvió {process.ExitCode}.");
    }

    internal static string TaskXml(string sid, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Triggers><LogonTrigger><UserId>{sid}</UserId></LogonTrigger></Triggers>
          <Principals><Principal id="User"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
          </Settings>
          <Actions Context="User"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>{Launch}</Arguments>
            <WorkingDirectory>{SecurityElement.Escape(Path.GetDirectoryName(exe))}</WorkingDirectory></Exec></Actions>
        </Task>
        """;

    private static string TaskDirectory(string sid) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "QuicNet-" + sid);

    internal static string NormalWindowsExecutable(string current, string folder)
    {
        if (!string.Equals(current, Path.Combine(folder, "QuicNet.exe"), StringComparison.OrdinalIgnoreCase)) return current;
        // The copy in Program Files cannot update itself once elevation is disabled.
        string record = Path.Combine(folder, "original-path.txt");
        if (!File.Exists(record)) return current;
        string original = File.ReadAllText(record);
        return Path.IsPathFullyQualified(original) && !original.Contains('"') &&
            original.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(original) ? original : current;
    }

    internal static string NormalWindowsExecutable(string current) => NormalWindowsExecutable(current, TaskDirectory(Account()));

    internal static string ManagedWindowsExecutable => Path.Combine(TaskDirectory(Account()), "QuicNet.exe");

    internal static Task RemoveWindowsCopyAsync()
    {
        if (!LanApiModule.IsRunningAsAdmin()) return ConfigureAsync("remove");
        RemoveWindowsCopy(Account());
        return Task.CompletedTask;
    }

    private static void RemoveWindowsCopy(string sid)
    {
        string directory = TaskDirectory(sid);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException(directory);
        string managed = ManagedWindowsExecutable;
        if (!string.Equals(NormalWindowsExecutable(managed), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La copia de inicio pertenece a otra instalación.");

        // Disabling elevated startup leaves the copy behind, even when the task is already gone.
        string task = Path.Combine(Environment.SystemDirectory, "Tasks", "QuicNet-" + sid);
        if (File.Exists(task)) ConfigureWindows(sid, false);
        // When the original is gone the uninstaller itself runs from this directory.
        if (!string.Equals(managed, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) File.Delete(managed);
        File.Delete(Path.Combine(directory, "original-path.txt"));
        // Bibliotecas extraídas por la copia elevada; si siguen cargadas se quedan.
        try
        {
            string native = Path.Combine(directory, "native");
            if (Directory.Exists(native)) Directory.Delete(native, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

    private static void ConfigureWindows(string sid, bool enable)
    {
        string scheduler = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        string name = "QuicNet-" + sid;
        if (!enable)
        {
            Run(scheduler, "/Delete", "/TN", name, "/F");
            return;
        }
        // Never point a highest-privilege task at an executable in Downloads or AppData.
        string directory = TaskDirectory(sid);
        var folder = Directory.CreateDirectory(directory);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException(directory);
        string target = Path.Combine(directory, "QuicNet.exe");
        string xml = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".xml");
        string staging = xml + ".new";
        try
        {
            if (!string.Equals(Environment.ProcessPath, target, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(Environment.ProcessPath!, staging);
                File.Move(staging, target, overwrite: true);
                File.WriteAllText(Path.Combine(directory, "original-path.txt"), Environment.ProcessPath);
            }
            File.WriteAllText(xml, TaskXml(sid, target), Encoding.Unicode);
            Run(scheduler, "/Create", "/TN", name, "/XML", xml, "/F");
        }
        finally { File.Delete(xml); File.Delete(staging); }
    }
}
