// Contadores del relé. Nunca guardan direcciones, etiquetas ni identidades.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QuicNet.Relay;

internal sealed class RelayStatistics
{
    private readonly ConcurrentDictionary<string, long> _channels = new(), _refused = new();
    private readonly string? _file;
    private readonly object _gate = new();
    private long _bytes, _dropped, _circuits, _month, _saved;
    private string _monthName = Month(DateTime.UtcNow);

    internal RelayStatistics(string? file)
    {
        _file = file;
        if (file == null || !File.Exists(file)) return;
        try
        {
            if (JsonSerializer.Deserialize(File.ReadAllBytes(file), RelayJson.Default.RelayTraffic) is { } saved && saved.Month == _monthName) _month = _saved = Math.Max(0, saved.Bytes);
        }
        catch (JsonException) { } // Un contador ilegible empieza de cero; no impide arrancar.
    }

    private static string Month(DateTime time) => time.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    internal long BytesRelayed => Interlocked.Read(ref _bytes);
    internal long CircuitsTotal => Interlocked.Read(ref _circuits);
    internal long PacketsDropped => Interlocked.Read(ref _dropped);
    internal long MonthBytes => Interlocked.Read(ref _month);
    internal void Relayed(int bytes) { Interlocked.Add(ref _bytes, bytes); Interlocked.Add(ref _month, bytes); }
    internal void CircuitOpened() => Interlocked.Increment(ref _circuits);
    internal void CircuitClosed(long dropped) => Interlocked.Add(ref _dropped, dropped);
    internal void Channel(string transport) => _channels.AddOrUpdate(transport, 1, (_, count) => count + 1);
    internal void Refused(string reason) => _refused.AddOrUpdate(reason, 1, (_, count) => count + 1);
    internal SortedDictionary<string, long> Channels => new(_channels);
    internal SortedDictionary<string, long> Refusals => new(_refused);

    /// <summary>Guarda el tráfico del mes y empieza la cuenta cuando cambia.</summary>
    internal void Save(DateTime now)
    {
        lock (_gate)
        {
            string month = Month(now);
            if (month != _monthName) { _monthName = month; Interlocked.Exchange(ref _month, 0); _saved = -1; }
            long bytes = MonthBytes;
            if (_file == null || bytes == _saved) return;
            string temporary = _file + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new RelayTraffic(month, bytes), RelayJson.Default.RelayTraffic));
            File.Move(temporary, _file, overwrite: true);
            _saved = bytes;
        }
    }

    internal static string Prometheus(RelayStatus status)
    {
        var text = new StringBuilder();
        void Metric(string name, string type, string help, double value) => text.Append(CultureInfo.InvariantCulture,
            $"# HELP quicnet_relay_{name} {help}\n# TYPE quicnet_relay_{name} {type}\nquicnet_relay_{name} {value}\n");
        void Family(string name, string label, string help, SortedDictionary<string, long> values)
        {
            text.Append(CultureInfo.InvariantCulture, $"# HELP quicnet_relay_{name} {help}\n# TYPE quicnet_relay_{name} counter\n");
            foreach (var (key, value) in values) text.Append(CultureInfo.InvariantCulture, $"quicnet_relay_{name}{{{label}=\"{key}\"}} {value}\n");
        }
        Metric("uptime_seconds", "gauge", "Seconds since start.", status.UptimeSeconds);
        Metric("controls", "gauge", "Connected devices.", status.Controls);
        Metric("listening_tags", "gauge", "Meeting tags being listened to.", status.Listening);
        Metric("circuits", "gauge", "Open circuits.", status.Circuits);
        Metric("circuits_total", "counter", "Circuits opened.", status.CircuitsTotal);
        Metric("relayed_bytes_total", "counter", "Bytes sent on to a peer.", status.BytesRelayed);
        Metric("dropped_packets_total", "counter", "Packets dropped by full queues.", status.PacketsDropped);
        Metric("month_bytes", "gauge", "Bytes sent on this calendar month (UTC).", status.MonthGigabytes * 1e9);
        Family("channels_total", "transport", "Accepted channels by transport.", status.Channels);
        Family("refused_total", "reason", "Refusals by reason.", status.Refused);
        return text.ToString();
    }
}
