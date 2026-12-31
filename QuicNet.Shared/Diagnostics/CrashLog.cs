using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace QuicNet.Diagnostics;

// Published builds have no console and remote reports are optional, so an unexpected exit must leave something on this device.
// The process is ending: write at once, without the log queue.
internal static partial class CrashLog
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
            file.Write(Encoding.UTF8.GetBytes(entry));
            file.Flush(flushToDisk: true);
        }
        catch (Exception) { /* The process is already terminating. */ }
    }

    /// <summary>
    /// The last crash, if it is recent. The file keeps the whole exception; this keeps its types and frames,
    /// since the messages may quote names, addresses or paths.
    /// </summary>
    internal static (DateTimeOffset At, string Text)? ReadLatest(string directory)
    {
        try
        {
            using var file = new FileStream(Path.Combine(directory, FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(-Math.Min(file.Length, 64 * 1024), SeekOrigin.End);
            using var reader = new StreamReader(file, Encoding.UTF8);
            string content = reader.ReadToEnd();
            if (Header().Matches(content).LastOrDefault() is not { } header ||
                !DateTime.TryParseExact(header.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var written) || DateTime.Now - written > OfferedFor) return null;

            var text = new StringBuilder();
            foreach (string line in content[(header.Index + header.Length)..].Split('\n'))
            {
                if (Frame().Match(line) is { Success: true } frame)
                    text.Append("\n   at ").Append(frame.Groups[1].Value)
                        .Append(frame.Groups[2].Success ? " in " + frame.Groups[2].Value : "");
                else if (ErrorType().Match(line) is { Success: true } type)
                    text.Append(text.Length == 0 ? "" : "\n ---> ").Append(type.Groups[1].Value);
            }
            return text.Length == 0 ? null : (written, $"QuicNet {header.Groups[2].Value}: {text}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static readonly TimeSpan OfferedFor = TimeSpan.FromDays(14);

    [GeneratedRegex(@"^\[(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)\] QuicNet ([^\s()]+ \(\d+\))\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    [GeneratedRegex(@"^\s*(?:-+>\s*)?(?:\(Inner Exception #\d+\)\s*)?((?:[A-Za-z_][\w`+]*\.)+[\w`+]+(?: \((?:0x)?[0-9A-Fa-f]+(?:, 0x[0-9A-Fa-f]+)?\))?)(?=:|\r?$)", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorType();

    // The source folder is dropped; the file name and the line stay.
    [GeneratedRegex(@"^\s+at (.+?)(?: in (?:.*[/\\])?([^/\\]+:line \d+))?\r?$", RegexOptions.CultureInvariant)]
    private static partial Regex Frame();
}
