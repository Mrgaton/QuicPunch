using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QuicNet.WebUi.Modules;

/// <summary>One foreground FUSE process per share. Never put the DAV capability on the command line.</summary>
internal sealed class LinuxDiskMount(Process child, string directory) : IDisposable
{
    internal static string DirectoryFor(Guid peer, Guid share) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "QuicNet", $"{peer:N}-{share:N}");

    internal string? Location
    {
        get
        {
            try { return !child.HasExited && Mounted(directory) ? directory : null; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { return null; }
        }
    }

    internal static async Task<LinuxDiskMount?> StartAsync(Guid peer, Guid share, string url)
    {
        if (!OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()) return null;
        string? executable = new[] { "/usr/bin/rclone", "/usr/local/bin/rclone" }.FirstOrDefault(File.Exists);
        if (executable == null || !File.Exists("/dev/fuse")) return null;
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "QuicNet");
        string path = DirectoryFor(peer, share);
        LinuxDiskMount? mount = null;
        try
        {
            if (new DirectoryInfo(root).LinkTarget != null || new DirectoryInfo(path).LinkTarget != null || Mounted(path)) return null;
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (Directory.EnumerateFileSystemEntries(path).Any()) return null;
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
                ArgumentList = { "mount", ":webdav:", path, "--config", "/dev/null", "--read-only",
                    "--file-perms", "0500", "--dir-perms", "0500", "--dir-cache-time", "5s",
                    "--vfs-cache-mode", "off", "--vfs-read-chunk-size", "1M", "--log-level", "ERROR" }
            };
            foreach (string key in info.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToArray())
                info.Environment.Remove(key);
            info.Environment["RCLONE_WEBDAV_URL"] = url;
            info.Environment["NO_PROXY"] = "127.0.0.1";
            info.Environment["no_proxy"] = "127.0.0.1";
            if (Process.Start(info) is not { } process) return null;
            mount = new(process, path);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            for (int attempt = 0; attempt < 80 && !process.HasExited; attempt++)
            {
                if (mount.Location != null) return mount;
                await Task.Delay(100);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
        if (mount != null && !mount.TryStop()) return mount;
        return null;
    }

    internal static bool Mounted(string directory)
    {
        string encoded = directory.Replace("\\", "\\134").Replace(" ", "\\040").Replace("\t", "\\011").Replace("\n", "\\012");
        return File.ReadLines("/proc/self/mountinfo").Any(line => line.Split(' ', 6) is [_, _, _, _, var target, _] && target == encoded);
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Signal(int pid, int signal);

    private bool _detached;

    internal bool TryStop()
    {
        lock (child)
        {
            if (_detached) return true;
            try
            {
                if (!child.HasExited && Signal(child.Id, 2) != 0 && !child.HasExited) return false;
                if (!child.WaitForExit(2000) || Mounted(directory)) return false;
                child.Dispose();
                return _detached = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception) { return false; }
        }
    }

    public void Dispose() => TryStop();
}
