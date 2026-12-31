using System.Diagnostics;
using Microsoft.Win32;
using QuicNet.Updates;
using QuicNet.WebUi.Modules;

namespace QuicNet;

internal static class WindowsUninstall
{
    internal const string Command = "--uninstall";
    private const string Entry = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\QuicNet";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Protocol = @"Software\Classes\qp";
    private const string SignalPrefix = @"Local\QuicNet-Exit-";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static string UninstallString(string exe) => $"\"{exe}\" {Command}";

    // Called only by the desktop instance that owns desktop.lock, never by update helpers.
    internal static EventWaitHandle? Register(CancellationTokenSource lifetime)
    {
        if (!OperatingSystem.IsWindows() || DesktopIntegration.IsDevelopmentBuild ||
            Environment.ProcessPath is not { } current) return null;
        try
        {
            string exe = ElevatedStartup.NormalWindowsExecutable(current);
            if (!Paths.Equals(Path.GetExtension(exe), ".exe")) return null;
            using var key = Registry.CurrentUser.CreateSubKey(Entry);
            key.SetValue("DisplayName", "QuicNet");
            key.SetValue("DisplayVersion", ReleaseIdentity.Version);
            key.SetValue("Publisher", "QuicNet");
            key.SetValue("DisplayIcon", $"\"{exe}\",0");
            key.SetValue("InstallLocation", Path.GetDirectoryName(exe)!);
            key.SetValue("EstimatedSize", (int)((new FileInfo(exe).Length + 1023) / 1024));
            key.SetValue("NoModify", 1);
            key.SetValue("NoRepair", 1);
            key.SetValue("UninstallString", UninstallString(exe));

            // Ask the tray application to exit through its normal shutdown path.
            string id = Guid.NewGuid().ToString("N");
            key.SetValue("ExitEvent", id);
            var signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalPrefix + id);
            ThreadPool.RegisterWaitForSingleObject(signal, (_, _) =>
            {
                try { lifetime.Cancel(); }
                catch (ObjectDisposedException) { }
            }, null, Timeout.Infinite, true);
            return signal;
        }
        catch (Exception ex)
        {
            WebUiServer.LogEvent("No se pudo registrar la desinstalación de QuicNet: " + ex.Message);
            return null;
        }
    }

    internal static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsWindows() || DesktopIntegration.IsDevelopmentBuild ||
            Environment.ProcessPath is not { } exe) return 2;
        try
        {
            using var entry = Registry.CurrentUser.OpenSubKey(Entry)
                ?? throw new InvalidOperationException("QuicNet no está registrado para esta cuenta de Windows.");
            VerifyOwner(entry, exe);
            string managed = ElevatedStartup.ManagedWindowsExecutable;
            if (Paths.Equals(exe, managed) && !LanApiModule.IsRunningAsAdmin())
            {
                // Only the protected copy remains. It cannot remove itself as a standard user.
                using var elevated = Process.Start(new ProcessStartInfo(exe, Command) { UseShellExecute = true, Verb = "runas" })
                    ?? throw new IOException("No se pudo abrir la autorización de Windows.");
                await elevated.WaitForExitAsync();
                return elevated.ExitCode;
            }
            string profile = AppProfile.Resolve(QuicPunch.QuicPunch.AppDataPath).Directory;
            var choice = WindowsUninstallDialog.Ask(exe, profile);
            if (choice == null) return 1602;

            VerifyOwner(entry, exe);
            using var instance = await LockProfileAsync(profile, entry);
            VerifyOwner(entry, exe);
            if (exe.StartsWith(profile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Mueve el ejecutable fuera del perfil, abre QuicNet y vuelve a intentarlo.");
            // The driver is only of use to QuicNet. Without permission to remove it nothing is uninstalled.
            if (Video.WindowsVirtualScreenDriver.Owned)
            {
                var removed = await Video.WindowsVirtualScreenDriver.RemoveAsync();
                if (!removed.success) throw new InvalidOperationException(removed.message);
            }
            // Move only this running image. A later installation at the original path is safe.
            string pending = Path.Combine(Path.GetDirectoryName(exe)!, $"QuicNet-{Guid.NewGuid():N}.tmp");
            using var cleanup = PrepareCleanup(pending);
            using var input = cleanup.StandardInput;
            if (await cleanup.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) != "ready")
                throw new IOException("Windows no pudo preparar la limpieza del ejecutable.");
            bool ownsManaged = File.Exists(managed) && Paths.Equals(ElevatedStartup.NormalWindowsExecutable(managed), exe);
            if (ownsManaged) await ElevatedStartup.RemoveWindowsCopyAsync();
            File.Move(exe, pending);
            try
            {
                RemoveIntegration(exe, ownsManaged ? managed : null);
                if (instance != null) CleanProfile(profile, choice);
                Registry.CurrentUser.DeleteSubKey(Entry, throwOnMissingSubKey: false);
                input.WriteLine("delete");
            }
            catch
            {
                File.Move(pending, exe);
                throw;
            }
            return 0;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return 1602; }
        catch (Exception ex)
        {
            WindowsUninstallDialog.Error("No se pudo completar la desinstalación de QuicNet.\n\n" + ex.Message);
            return 1;
        }
    }

    private static void VerifyOwner(RegistryKey key, string exe)
    {
        if (!Paths.Equals(key.GetValue("UninstallString") as string, UninstallString(exe)))
            throw new InvalidOperationException("Esta copia no es la registrada en Aplicaciones instaladas de Windows.");
    }

    private static async Task<FileStream?> LockProfileAsync(string profile, RegistryKey entry)
    {
        if (!Directory.Exists(profile)) return null;
        foreach (string directory in new[] { Path.GetDirectoryName(profile)!, profile })
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("El perfil es un enlace. Revisa su ubicación antes de continuar.");

        string path = Path.Combine(profile, "desktop.lock");
        if (new FileInfo(path).LinkTarget != null) throw new IOException("El bloqueo del perfil es un enlace.");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
            {
                if (attempt >= 100 || attempt == 0 && !RequestExit(entry))
                    throw new IOException("Cierra QuicNet desde el icono del área de notificación y vuelve a intentarlo.");
                await Task.Delay(150);
            }
        }
    }

    private static bool RequestExit(RegistryKey entry)
    {
        try
        {
            if (!Guid.TryParseExact(entry.GetValue("ExitEvent") as string, "N", out var id) ||
                !EventWaitHandle.TryOpenExisting(SignalPrefix + id.ToString("N"), out var signal)) return false;
            using (signal) return signal.Set();
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void RemoveIntegration(string exe, string? managed)
    {
        bool Owned(object? command, string args) => command is string value &&
            (Paths.Equals(value, $"\"{exe}\" {args}") || managed != null && Paths.Equals(value, $"\"{managed}\" {args}"));

        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (Owned(run?.GetValue("QuicNet"), "--startup")) run!.DeleteValue("QuicNet", false);
        using var handler = Registry.CurrentUser.OpenSubKey(Protocol + @"\shell\open\command");
        if (Owned(handler?.GetValue(""), "\"%1\"")) Registry.CurrentUser.DeleteSubKeyTree(Protocol, false);
    }

    private static void CleanProfile(string directory, WindowsUninstallDialog.Options choice)
    {
        string settings = Path.Combine(directory, AppPreferencesStore.FileName);
        if (choice.KeepProfile && File.Exists(settings))
        {
            var store = new AppPreferencesStore(settings);
            if (store.Snapshot().ElevatedStartup) store.Update(p => p.StartWithSystem = false);
        }

        foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (Paths.Equals(item.Name, "desktop.lock")) continue;
            bool files = Paths.Equals(item.Name, "Received files") || Paths.Equals(item.Name, "Sent files")
                || Paths.Equals(item.Name, "ChatOutbox");
            bool temporary = Paths.Equals(item.Name, "desktop-url.txt") || Paths.Equals(item.Name, "tor-runtime")
                || Paths.Equals(item.Name, "watch-media-cache");
            if (files ? choice.KeepFiles : choice.KeepProfile && !temporary) continue;
            if (item is DirectoryInfo folder) folder.Delete(recursive: !folder.Attributes.HasFlag(FileAttributes.ReparsePoint));
            else item.Delete();
        }
    }

    private static Process PrepareCleanup(string pending)
    {
        // Windows locks the image until the process exits. No user path is interpreted as code.
        const string cleanup = """
            [Console]::WriteLine('ready')
            if ([Console]::ReadLine() -ne 'delete') { exit 1 }
            for ($i = 0; $i -lt 100; $i++) {
                try { [IO.File]::Delete($env:QUICNET_PENDING_DELETE); exit 0 }
                catch { Start-Sleep -Milliseconds 150 }
            }
            Add-Type -AssemblyName System.Windows.Forms
            [Windows.Forms.MessageBox]::Show(('No se pudo eliminar ' + $env:QUICNET_PENDING_DELETE), 'QuicNet')
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = Environment.SystemDirectory,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", cleanup }
        };
        start.Environment["QUICNET_PENDING_DELETE"] = pending;
        return Process.Start(start) ?? throw new IOException("Windows no pudo iniciar la limpieza del ejecutable.");
    }
}
