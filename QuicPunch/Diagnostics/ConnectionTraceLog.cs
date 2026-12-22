namespace QuicPunch.Diagnostics;

// Qué les ha pasado a los intentos de conexión con cada contacto, para poder explicar por qué no conecta.
// Solo vive en memoria: un recuento por código y los últimos sucesos de cada contacto.

/// <summary>Stable codes of the steps of a connection attempt.</summary>
public static class ConnectionStep
{
    public const string Announced = "announce";
    public const string ProbeSent = "probe.sent";
    public const string Reply = "probe.reply";
    public const string RejectedClock = "reject.clock";
    public const string RejectedIdentity = "reject.identity";
    public const string RejectedRoute = "reject.route";
    public const string NegotiationStarted = "negotiate.start";
    public const string NegotiationAccepted = "negotiate.accepted";
    public const string NegotiationTimeout = "negotiate.timeout";
    public const string NegotiationDeclined = "negotiate.declined";
    public const string IncomingRequest = "incoming.request";
    public const string IncomingDeclined = "incoming.declined";
    public const string PunchOk = "punch.ok";
    public const string PunchFailed = "punch.fail";
    public const string QuicOk = "quic.ok";
    public const string QuicFailed = "quic.fail";
    public const string Failed = "connect.fail";
}

public sealed record ConnectionEvent(DateTime Utc, string Code, string? Detail);

public sealed record ConnectionTally(int Count, DateTime FirstUtc, DateTime LastUtc, string? Detail);

public sealed record ConnectionTrace(IReadOnlyDictionary<string, ConnectionTally> Tallies, ConnectionEvent[] Events)
{
    public static ConnectionTrace Empty { get; } = new(new Dictionary<string, ConnectionTally>(), []);
    public ConnectionTally? this[string code] => Tallies.GetValueOrDefault(code);
}

public sealed class ConnectionTraceLog
{
    private const int MaximumPeers = 256, MaximumEvents = 40, MaximumDetail = 200;

    private sealed class Entry
    {
        public readonly Dictionary<string, ConnectionTally> Tallies = new(StringComparer.Ordinal);
        public readonly List<ConnectionEvent> Events = [];
        public long Touched;
    }

    private readonly Dictionary<Guid, Entry> _peers = [];
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private long _sequence;

    public ConnectionTraceLog(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    /// <param name="onlyKnown">Ignore peers without history: claims that are not authenticated must not fill the log.</param>
    public void Record(Guid peerId, string code, string? detail = null, bool onlyKnown = false)
    {
        if (peerId == Guid.Empty) return;
        if (detail is { Length: > MaximumDetail }) detail = detail[..MaximumDetail];
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            if (!_peers.TryGetValue(peerId, out var entry))
            {
                if (onlyKnown) return;
                if (_peers.Count >= MaximumPeers) _peers.Remove(_peers.MinBy(pair => pair.Value.Touched).Key);
                _peers.Add(peerId, entry = new Entry());
            }
            entry.Touched = ++_sequence;

            // A success makes the earlier failures of that stage irrelevant.
            foreach (string stale in Superseded(code)) entry.Tallies.Remove(stale);
            entry.Tallies[code] = entry.Tallies.TryGetValue(code, out var tally)
                ? tally with { Count = tally.Count + 1, LastUtc = now, Detail = detail }
                : new ConnectionTally(1, now, now, detail);

            // Retransmissions collapse into one line instead of pushing the rest out.
            if (entry.Events.Count > 0 && entry.Events[^1].Code == code) entry.Events.RemoveAt(entry.Events.Count - 1);
            else if (entry.Events.Count == MaximumEvents) entry.Events.RemoveAt(0);
            entry.Events.Add(new ConnectionEvent(now, code, detail));
        }
    }

    public ConnectionTrace Read(Guid peerId)
    {
        lock (_gate)
            return _peers.TryGetValue(peerId, out var entry)
                ? new ConnectionTrace(new Dictionary<string, ConnectionTally>(entry.Tallies, StringComparer.Ordinal), [.. entry.Events])
                : ConnectionTrace.Empty;
    }

    private static string[] Superseded(string code) => code switch
    {
        ConnectionStep.Reply => [ConnectionStep.ProbeSent, ConnectionStep.RejectedClock, ConnectionStep.RejectedIdentity],
        ConnectionStep.NegotiationAccepted => [ConnectionStep.NegotiationTimeout, ConnectionStep.NegotiationDeclined, ConnectionStep.RejectedRoute],
        ConnectionStep.PunchOk => [ConnectionStep.PunchFailed],
        ConnectionStep.QuicOk => [ConnectionStep.QuicFailed, ConnectionStep.Failed, ConnectionStep.IncomingDeclined],
        _ => []
    };
}
