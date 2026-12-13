using System.Text.Json;
using System.Text.RegularExpressions;
using QuicNet.Diagnostics;

namespace QuicNet.WebUi;

// One instance per authenticated socket. Client diagnostics never execute commands.
internal sealed class WebClientDiagnostics(Action<string>? forward = null)
{
    private long _window = Environment.TickCount64;
    private int _count;
    internal bool Accept(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return false;
        string? Read(string key, int limit) => data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { } text && text.Length <= limit ? text : null;
        string? level = Read("level", 8), message = Read("message", 2048);
        if (level is not ("warn" or "error") || string.IsNullOrWhiteSpace(message)) return false;
        if (Environment.TickCount64 - _window >= 1000) { _window = Environment.TickCount64; _count = 0; }
        if (++_count > 20) return false;
        string Inline(string text) => Clean(text).Replace('\n', ' ');
        string? context = Read("context", 128);
        string prefix = $"[WEB {level.ToUpperInvariant()}]";
        string entry = $"{prefix} [{Inline(Read("path", 256) ?? "/")}] {Inline(context ?? "JavaScript")}: {Inline(message)}";
        if (Read("stack", 4096) is { Length: > 0 } stack) entry += "\n  > " + Clean(stack).Replace("\n", "\n  > ");
        Console.Error.WriteLine(entry);
        WebUiServer.LogEvent(entry);
        (forward ?? CoreErrorReporter.ReportWebError)(entry);
        return true;
    }

    internal static string Clean(string text)
    {
            text = Regex.Replace(text, """[\u0000-\u0008\u000B-\u001F\u007F-\u009F\u061C\u200E\u200F\u2028-\u202E\u2066-\u2069]""", "");
            text = Regex.Replace(text, """((?:(?:https?|wss?)://|/)[^\s?#)"'<>]*)[?#][^\s)"'<>]*?(?=:\d+:\d+(?:[\s)]|$)|[\s)"'<>]|$)""",
                "$1", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\b((?:authorization|proxy-authorization|cookie|set-cookie)[ \t]*:)[^\r\n]*",
                "$1 [redacted]", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, """(\b[\w-]*(?:csrf|token|password|authorization|secret|api[-_]?key|cookie)[\w-]*["']?[ \t]*[:=][ \t]*)(?:"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*'|(?:bearer|basic)[ \t]+[^\s,;&]+|[^\s,;&]+)""",
                "$1[redacted]", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"(\b(?:https?|wss?)://)[^\s/@?#]+@", "$1[redacted]@", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bBearer[ \t]+[A-Za-z0-9._~+/=-]+", "Bearer [redacted]", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\z)", "[redacted]");
            text = Regex.Replace(text, @"\b[A-Z0-9._%+!-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", "[redacted]", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, """([/\\](?:Users|home)[/\\])[^/\\\r\n"'<>]+(?=[/\\])""", "$1[redacted]", RegexOptions.IgnoreCase);
            return text;
    }
}
