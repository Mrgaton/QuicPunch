using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using QuicPunch.Helpers;

namespace QuicNet;

internal static class TemporaryDesktopSession
{
    internal const string LaunchArgument = "--temporary";
    internal const string ChildArgument = "--temporary-session";

    internal static async Task<int> RunAsync()
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("QuicNet executable path is unavailable.");
        DirectoryInfo directory = CreateDirectory();
        try
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = directory.FullName };
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            start.ArgumentList.Add(ChildArgument);
            start.ArgumentList.Add(directory.FullName);
            string scratch = directory.CreateSubdirectory("tmp").FullName;
            start.Environment["TMP"] = scratch;
            start.Environment["TEMP"] = scratch;
            start.Environment["TMPDIR"] = scratch;
            start.Environment["WEBVIEW2_USER_DATA_FOLDER"] = directory.CreateSubdirectory("webview").FullName;
            if (OperatingSystem.IsLinux())
            {
                start.Environment["XDG_DATA_HOME"] = directory.CreateSubdirectory("data").FullName;
                start.Environment["XDG_CONFIG_HOME"] = directory.CreateSubdirectory("config").FullName;
                start.Environment["XDG_CACHE_HOME"] = directory.CreateSubdirectory("cache").FullName;
                start.Environment["XDG_STATE_HOME"] = directory.CreateSubdirectory("state").FullName;
                // Photino resolves its P/Invoke by name. The loader reads its search path at process startup.
                string native = directory.CreateSubdirectory(NativeAssetBundle.SessionNativeDirectoryName).FullName;
                start.Environment.TryGetValue("LD_LIBRARY_PATH", out string? previous);
                start.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(previous) ? native : native + Path.PathSeparator + previous;
            }

            var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancel.TrySetResult(); };
            Console.CancelKeyPress += onCancel;
            try
            {
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start QuicNet.");
                using var termination = OperatingSystem.IsLinux()
                    ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                    {
                        context.Cancel = true;
                        if (!process.HasExited) KillUnix(process.Id, 15); // Linux SIGTERM
                        cancel.TrySetResult();
                    })
                    : null;
                Task exit = process.WaitForExitAsync();
                if (await Task.WhenAny(exit, cancel.Task) == cancel.Task)
                {
                    try { await exit.WaitAsync(TimeSpan.FromSeconds(10)); }
                    catch (TimeoutException)
                    {
                        try { process.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) when (process.HasExited) { }
                    }
                }
                await exit;
                return process.ExitCode;
            }
            finally { Console.CancelKeyPress -= onCancel; }
        }
        finally
        {
            // Windows can keep WebView or a native library open briefly after the child exits.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    directory.Delete(recursive: true);
                    // The WebKit helpers may still be shutting down after the desktop process exits.
                    if (OperatingSystem.IsLinux())
                    {
                        await Task.Delay(350);
                        if (Directory.Exists(directory.FullName))
                            directory.Delete(recursive: true);
                    }
                    break;
                }
                catch (DirectoryNotFoundException) { break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 19)
                    {
                        Console.Error.WriteLine($"QuicNet could not remove the temporary session at {directory.FullName}: {ex.Message}");
                        throw;
                    }
                    await Task.Delay(250);
                }
            }
        }
    }

    // The session unpacks libraries and programs, which a /tmp mounted with noexec refuses to run.
    private static DirectoryInfo CreateDirectory()
    {
        if (!OperatingSystem.IsLinux()) return Directory.CreateTempSubdirectory("QuicNet-session-");
        string[] roots = [Path.GetTempPath(), "/dev/shm", Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "", "/var/tmp"];
        foreach (string root in roots.Where(Directory.Exists))
        {
            DirectoryInfo? directory = null;
            try
            {
                directory = Directory.CreateDirectory(Path.Combine(root, "QuicNet-session-" + Guid.NewGuid().ToString("N")),
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (CanExecute(directory.FullName)) return directory;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { directory?.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        throw new IOException("No hay una carpeta temporal que permita ejecutar programas.");
    }

    private static bool CanExecute(string directory)
    {
        string probe = Path.Combine(directory, "probe");
        File.WriteAllText(probe, "#!/bin/sh\n");
        File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var process = Process.Start(new ProcessStartInfo(probe) { UseShellExecute = false });
            process!.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
        finally { File.Delete(probe); }
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int KillUnix(int pid, int signal);

    internal static void ConfigureChild(string root)
    {
        QuicPunch.QuicPunch.AppDataPath = Path.Combine(root, "profile");
        QuicPunch.QuicPunchLog.EnableFileLogging = false;
        NativeAssetBundle.UserDataDirectory = root;
    }
}
