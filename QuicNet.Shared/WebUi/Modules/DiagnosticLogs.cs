using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicNet.WebUi.Modules;

internal sealed record LogHistoryPage(string[] files, string[] entries, int before, string? notice = null);

internal static partial class DiagnosticLogs
{
    internal static readonly LogHistoryPage Unavailable = new([], [], 0, "El historial local está desactivado en esta sesión.");
    private static readonly SemaphoreSlim Readers = new(2);
    private const int PageSize = 100;
    private const int MaxEntry = 8192;

    [GeneratedRegex(@"^\[(\d\d:\d\d:\d\d(?:\.\d{3})?)\] (?:\[#([a-f0-9]{8}-\d+)\] )?")]
    private static partial Regex Header();

    [GeneratedRegex(@"^\d{4}-\d\d-\d\d(?:_\d{3,})?\.log(?:\.zst|\.br)?\z")]
    private static partial Regex ArchiveName();

    [GeneratedRegex(@"^(?:\[ERROR\]|\[WEB ERROR\]|Error:|\[[^\]\r\n]{1,48} ERROR\])|\b(?:failed|failure|exception|could not|cannot|no se pudo|error al)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Failure();

    [GeneratedRegex(@"^(?:\[WARN(?:ING)?\]|\[WEB WARN\])|\b(?:warning|rejected|timeout|timed out|invalid|deferred|ignored|unavailable)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Warning();

    // Keep the search syntax in sync with diagnostic-events.js. Terms are always literal.
    [GeneratedRegex(@"-?(?:""([^""]*)""|[^\s""]+)")]
    private static partial Regex SearchTerm();

    // Keep the string[] status contract. The same compact header is used for live and archived entries.
    internal static string LiveEntry(string line)
    {
        var header = Header().Match(line);
        if (!header.Groups[2].Success)
        {
            line = QuicPunchLog.FormatEntry(line);
            header = Header().Match(line);
        }
        return WebClientDiagnostics.Clean(Project(line, header, "", out _, out _));
    }

    private static string Project(string line, Match header, string legacyId, out string level, out string category)
    {
        string id = header.Groups[2].Success ? header.Groups[2].Value : legacyId;
        string message = line[header.Length..];
        var first = message.AsSpan(0, Math.Min(message.Length, 200));
        int end = first.IndexOfAny('\r', '\n');
        if (end >= 0) first = first[..end];
        bool warning = first.StartsWith("[WARN]") || first.StartsWith("[WARNING]") || first.StartsWith("[WEB WARN]");
        level = warning ? "warn" : first.StartsWith("[INFO]") ? "info" :
            Failure().IsMatch(first) ? "error" : Warning().IsMatch(first) ? "warn" : "info";
        var source = first.StartsWith("[ERROR] ") ? first[8..] : first.StartsWith("[WARNING] ") ? first[10..] :
            first.StartsWith("[WARN] ") || first.StartsWith("[INFO] ") ? first[7..] : first;
        string tag = source[..Math.Min(source.Length, 48)].ToString().ToUpperInvariant();
        category = tag switch
        {
            _ when tag.StartsWith("[SPEEDTEST]") => "speedtest",
            _ when tag.StartsWith("[HELLO") || tag.StartsWith("HELLO:") || tag.StartsWith("SEND HELLO") ||
                   tag.StartsWith("[DISCOVERY") || tag.StartsWith("[LAN DISCOVERY") ||
                   tag.StartsWith("[NOSTR") || tag.StartsWith("[MDNS") => "discovery",
            _ when tag.Contains("STUN") || tag.StartsWith("[NAT") || tag.StartsWith("[UPNP") || tag.StartsWith("[PORT-MAP") => "stun",
            _ when tag.StartsWith("[TOR") => "tor",
            _ when tag.StartsWith("[QUIC") || tag.StartsWith("[WAN") || tag.StartsWith("[NETWORK]") || tag.StartsWith("[HANDSHAKE") ||
                   tag.StartsWith("[MUX") || tag.StartsWith("[P2P") || tag.StartsWith("[ACK") ||
                   tag.StartsWith("[DISCONNECT") => "network",
            _ when tag.StartsWith("[WEB") || tag.StartsWith("[HTTP") || tag.StartsWith("[WS]") => "web",
            _ when tag.StartsWith("[CHAT") || tag.StartsWith("[VOICE") || tag.StartsWith("[MEDIA") ||
                   tag.StartsWith("[SCREEN") || tag.StartsWith("[DISK") => "apps",
            _ => "system"
        };
        return $"[{header.Groups[1].Value}] [#{id}] [{level}/{category}] {message}";
    }

    internal static async Task<LogHistoryPage> QueryAsync(RotatingFileLogger logger, JsonElement query, CancellationToken ct)
    {
        if (query.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Consulta no válida.");
        string Read(string name) => query.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString()! : "";
        string file = Read("file"), level = Read("level"), category = Read("category"), search = Read("search");
        if (search.Length > 160) throw new InvalidDataException("Búsqueda demasiado larga.");
        if (level.Length > 16 || level.Split(',').Any(value => value is not ("" or "error" or "warn" or "info")))
            throw new InvalidDataException("Nivel no válido.");
        int before = query.TryGetProperty("before", out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int n) && n > 0 ? n : int.MaxValue;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        if (!await Readers.WaitAsync(0, ct)) return new([], [], 0, "Hay otra consulta en curso. Vuelve a intentarlo.");
        try
        {
            // Resolve only files discovered in the configured log folder. No client-supplied paths.
            var directory = new DirectoryInfo(logger.LogDirectory);
            string prefix = logger.FilePrefix + "_";
            var files = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
            if (directory.Exists && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var item in directory.EnumerateFiles())
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (!item.Name.StartsWith(prefix, StringComparison.Ordinal) || item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    string suffix = item.Name[prefix.Length..];
                    if (!ArchiveName().IsMatch(suffix)) continue;
                    string key = suffix[..suffix.IndexOf('.')];
                    if (!files.ContainsKey(key) || suffix.EndsWith(".log", StringComparison.Ordinal)) files[key] = item;
                }
            }
            if (file == "") return new(files.Keys.OrderDescending(StringComparer.Ordinal).ToArray(), [], 0);
            if (!files.TryGetValue(file, out var archive)) return new([], [], 0, "El archivo ya no está disponible.");
            await using var input = archive.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using Stream stream = archive.Extension switch
            {
                ".zst" => new ZstandardStream(input, CompressionMode.Decompress, leaveOpen: true),
                ".br" => new BrotliStream(input, CompressionMode.Decompress, leaveOpen: true),
                _ => input
            };
            return await ScanAsync(stream, file, before, level, category, search, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new([], [], 0, "La lectura ha tardado demasiado. Vuelve a intentarlo.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new([], [], 0, "No se pudo leer el archivo de registro.");
        }
        finally { Readers.Release(); }
    }

    private static async Task<LogHistoryPage> ScanAsync(Stream stream, string file, int before, string level,
        string category, string search, CancellationToken ct)
    {
        var levels = level.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var terms = SearchTerm().Matches(search).Select(match =>
        {
            bool exclude = match.Value.StartsWith('-') && match.Length > 1;
            string value = match.Groups[1].Success ? match.Groups[1].Value : exclude ? match.Value[1..] : match.Value;
            return (Value: value, Exclude: exclude);
        }).Where(term => term.Value.Length > 0).ToArray();
        var results = new Queue<(int Index, string Text)>();
        int index = 0;
        var entry = new StringBuilder();
        void Finish()
        {
            if (entry.Length == 0) return;
            index++;
            var line = entry.ToString();
            entry.Clear();
            if (index >= before) return;
            var text = Project(line, Header().Match(line), $"{file}-{index}", out var severity, out var group);
            if ((levels.Length > 0 && !levels.Contains(severity)) || (category.Length > 0 && category != group)) return;
            if (terms.Length > 0)
            {
                // Negative terms must only test the redacted projection.
                if (terms.Any(t => !t.Exclude && !text.Contains(t.Value, StringComparison.OrdinalIgnoreCase))) return;
                text = WebClientDiagnostics.Clean(text);
                if (terms.Any(t => text.Contains(t.Value, StringComparison.OrdinalIgnoreCase) == t.Exclude)) return;
            }
            results.Enqueue((index, text));
            if (results.Count > PageSize + 1) results.Dequeue();
        }

        // Bound both individual records and decoded data, including compressed input.
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 65536, true);
        var buffer = new char[16384];
        var line = new StringBuilder();
        void AcceptLine()
        {
            string part = line.ToString().TrimEnd('\r');
            line.Clear();
            if (Header().IsMatch(part)) Finish();
            else if (entry.Length == 0) return;
            if (entry.Length >= MaxEntry) return;
            if (entry.Length != 0) entry.Append('\n');
            entry.Append(part.AsSpan(0, Math.Min(part.Length, MaxEntry - entry.Length)));
            if (entry.Length >= MaxEntry) entry.Append('…');
        }
        int total = 0, read;
        while (index < before && (read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > 64 * 1024 * 1024) throw new InvalidDataException();
            for (int i = 0; i < read && index < before; i++)
            {
                if (buffer[i] == '\n') AcceptLine();
                else if (line.Length < MaxEntry) line.Append(buffer[i]);
            }
        }
        if (line.Length > 0) AcceptLine();
        Finish();
        bool more = results.Count > PageSize;
        if (more) results.Dequeue();
        return new([], results.Select(row => terms.Length == 0 ? WebClientDiagnostics.Clean(row.Text) : row.Text).ToArray(),
            more ? results.Peek().Index : 0);
    }
}
