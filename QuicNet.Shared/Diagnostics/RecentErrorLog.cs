using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using QuicNet.WebUi;

namespace QuicNet.Diagnostics;

internal sealed record RecentError(string id, string source, string title, string text, long at, int count);

/// <summary>
/// The latest distinct errors, so that the user can review them and attach them to a comment.
/// They stay in memory and are kept whether or not automatic reports are enabled: nothing leaves the device from here.
/// </summary>
internal sealed partial class RecentErrorLog
{
    internal const int Capacity = 12, MaxAttached = 5;
    // CoreServer accepts 32 KB per publication: five traces, the comment and the metadata always fit.
    private const int MaxTraceBytes = 4096;
    internal const string App = "app", Web = "web", Crash = "crash";
    private const string BackendPrefix = "[BACKEND ERROR] ", WebPrefix = "[WEB ERROR] ";
    private readonly object _lock = new();
    private readonly List<(string Raw, RecentError Error)> _entries = []; // Newest first.
    private readonly HashSet<string> _sent = [];

    /// <summary>Where <see cref="CrashLog"/> writes, to offer the crash of a previous session.</summary>
    internal string? CrashDirectory { get; set; }

    internal void Add(string diagnostic)
    {
        string source = diagnostic.StartsWith(WebPrefix, StringComparison.Ordinal) ? Web : App;
        if (source == App && !diagnostic.StartsWith(BackendPrefix, StringComparison.Ordinal)) return; // Web warnings.
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_lock) if (RepeatLocked(entry => entry.Raw == diagnostic, now)) return;

        var error = Create(source, diagnostic[(source == Web ? WebPrefix : BackendPrefix).Length..], now);
        lock (_lock)
        {
            if (RepeatLocked(entry => entry.Error.id == error.id, now)) return;
            _entries.Insert(0, (diagnostic, error));
            if (_entries.Count > Capacity) _entries.RemoveAt(Capacity);
        }
    }

    private bool RepeatLocked(Predicate<(string Raw, RecentError Error)> match, long now)
    {
        int index = _entries.FindIndex(match);
        if (index < 0) return false;
        var (raw, error) = _entries[index];
        _entries.RemoveAt(index);
        _entries.Insert(0, (raw, error with { at = now, count = error.count + 1 }));
        return true;
    }

    internal RecentError[] Snapshot()
    {
        var crash = CrashDirectory is { } directory && CrashLog.ReadLatest(directory) is { } last
            ? Create(Crash, last.Text, last.At.ToUnixTimeMilliseconds()) : null;
        lock (_lock)
        {
            var errors = _entries.Select(entry => entry.Error);
            if (crash != null && !_sent.Contains(crash.id)) errors = errors.Append(crash);
            return errors.OrderByDescending(error => error.at).ToArray();
        }
    }

    /// <summary>The identifier is the hash of the text, so only a trace that the user has seen can be selected.</summary>
    internal RecentError[]? Find(IReadOnlyCollection<string> ids)
    {
        var found = Snapshot().Where(error => ids.Contains(error.id)).ToArray();
        return found.Length == ids.Count ? found : null;
    }

    internal void MarkSent(IReadOnlyCollection<RecentError> errors)
    {
        lock (_lock)
        {
            _entries.RemoveAll(entry => errors.Any(error => error.id == entry.Error.id));
            foreach (var error in errors) if (error.source == Crash) _sent.Add(error.id);
        }
    }

    internal static string Format(IReadOnlyCollection<RecentError> errors)
    {
        if (errors.Count == 0) return "";
        var text = new StringBuilder($"\n\nErrores adjuntos: {errors.Count}");
        int number = 0;
        foreach (var error in errors)
        {
            string source = error.source switch { Web => "Interfaz", Crash => "Cierre inesperado", _ => "Aplicación" };
            text.Append(CultureInfo.InvariantCulture,
                $"\n\n{++number}. {source} · {DateTimeOffset.FromUnixTimeMilliseconds(error.at):yyyy-MM-dd HH:mm:ss} UTC");
            if (error.count > 1) text.Append(CultureInfo.InvariantCulture, $" · {error.count} veces");
            text.Append('\n').Append(error.text);
        }
        return text.ToString();
    }

    private static RecentError Create(string source, string text, long at)
    {
        text = Truncate(Anonymize(text).Trim());
        int end = text.IndexOf('\n');
        string title = end < 0 ? text : text[..end];
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source + "\n" + text)))[..16];
        return new(id, source, title.Length > 200 ? title[..199] + "…" : title, text, at, 1);
    }

    private static string Truncate(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= MaxTraceBytes) return text;
        int bytes = 0, length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > MaxTraceBytes - 3) break;
            bytes += rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }
        return text[..length] + "…";
    }

    /// <summary>Goes further than the local log: whatever identifies a person, a contact or a network is of no use in a trace.</summary>
    internal static string Anonymize(string text)
    {
        text = Invitation().Replace(WebClientDiagnostics.Clean(text), "[invitación]");
        text = Onion().Replace(text, "[onion]");
        text = Identifier().Replace(text, "[id]");
        text = IPv4().Replace(text, HideAddress);
        return IPv6().Replace(text, match => match.Value.Count(c => c == ':') < 2 ? match.Value : HideAddress(match));
    }

    private static string HideAddress(Match match) =>
        !IPAddress.TryParse(match.Value, out var address) || IPAddress.IsLoopback(address) ||
        (address.AddressFamily == AddressFamily.InterNetworkV6 && !match.Value.Any(char.IsAsciiDigit)) ? match.Value : "[ip]";

    [GeneratedRegex("""\bqp:[^\s"'<>]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Invitation();

    [GeneratedRegex(@"\b[a-z2-7]{56}(?:\.onion)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Onion();

    // GUIDs, hexadecimal fingerprints and Base64 keys. An address such as 0x00007ff6a1b2c3d4 is not one of them.
    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}|[0-9A-Fa-f]{16,}|(?=[\w-]*\d)(?=[\w-]*[A-Z])(?=[\w-]*[a-z])[A-Za-z0-9_-]{43,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"(?<![\w.])\d{1,3}(?:\.\d{1,3}){3}(?!\w|\.\d)", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4();

    [GeneratedRegex(@"(?<![\w:])[0-9A-Fa-f:]{1,44}(?:::|[0-9A-Fa-f])(?!\w|:[0-9A-Fa-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv6();
}
