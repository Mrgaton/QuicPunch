using System.Globalization;

namespace QuicNet.Diagnostics;

// Published builds have no console and remote reports are optional, so an unexpected exit must leave something on this device.
// The process is ending: write at once, without the log queue.
internal static class CrashLog
{
    internal const string FileName = "last-crash.txt";
    private const long MaxBytes = 256 * 1024;

    internal static void Write(string directory, object? error)
    {
        try
        {
            string path = Path.Combine(directory, FileName);
            if (new FileInfo(path) is { Exists: true, Length: > MaxBytes }) File.Move(path, path + ".old", overwrite: true);
            string entry = string.Create(CultureInfo.InvariantCulture,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] QuicNet {Updates.ReleaseIdentity.Version} ({Updates.ReleaseIdentity.Build}){Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
            var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read, Options = FileOptions.WriteThrough };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var file = new FileStream(path, options);
            file.Write(System.Text.Encoding.UTF8.GetBytes(entry));
            file.Flush(flushToDisk: true);
        }
        catch (Exception) { /* The process is already terminating. */ }
    }
}
