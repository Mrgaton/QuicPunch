// Citas: quién escucha cada etiqueta y qué llamadas están pendientes. El relé no sabe de quién es ninguna etiqueta.
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace QuicNet.Relay;

internal sealed class ControlSession(RelayChannel channel, RelaySealer sealer, IPAddress address)
{
    internal const int MaxListening = 1024, MaxPendingCalls = 16;
    private readonly SemaphoreSlim _sending = new(1, 1);
    private uint _nextRing;
    internal IPAddress Address { get; } = address;
    internal HashSet<UInt128> Listening { get; } = []; // Bajo el cierre del directorio.
    internal ConcurrentDictionary<uint, PendingCall> Rings { get; } = new();
    internal ConcurrentDictionary<uint, PendingCall> Calls { get; } = new();
    internal uint NextRing() => Interlocked.Increment(ref _nextRing);

    /// <summary>Un equipo que no lee sus avisos no puede retener a los demás: pasados cinco segundos se cierra.</summary>
    internal async Task SendAsync(RelayMessage message)
    {
        using var stop = new CancellationTokenSource(5000);
        try
        {
            await _sending.WaitAsync(stop.Token).ConfigureAwait(false);
            try { await channel.SendAsync(sealer.Seal(message.Encode()), stop.Token).ConfigureAwait(false); }
            finally { _sending.Release(); }
        }
        catch (Exception e) when (RelayCircuit.IsClosure(e)) { await channel.DisposeAsync().ConfigureAwait(false); }
    }

    internal RelayMessage Open(ReadOnlySpan<byte> box) => RelayMessage.Decode(sealer.Open(box));
}

internal sealed class PendingCall(ControlSession caller, uint id, bool shareAddress)
{
    private int _answered;
    internal ControlSession Caller { get; } = caller;
    internal uint Id { get; } = id;
    internal bool ShareAddress { get; } = shareAddress;
    internal long Until { get; } = Environment.TickCount64 + 30_000;
    internal int Waiting;
    /// <summary>Solo la primera respuesta cuenta: aceptar, rechazar, caducar o colgar.</summary>
    internal bool TryAnswer() => Interlocked.Exchange(ref _answered, 1) == 0;
    internal bool Answered => Volatile.Read(ref _answered) != 0;
}

internal sealed class Meetings(RelayLimits limits, CircuitTable circuits, RelayStatistics statistics)
{
    private const int MaxListenersPerTag = 4;
    private readonly object _gate = new();
    private readonly Dictionary<UInt128, List<ControlSession>> _listeners = [];
    private readonly Dictionary<UInt128, (long Minute, int Count)> _calls = [];
    private readonly ConcurrentDictionary<ControlSession, byte> _sessions = new();

    internal int Sessions => _sessions.Count;
    internal int Listening { get { lock (_gate) return _listeners.Count; } }

    private static UInt128 Key(byte[] tag) => System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(tag);

    internal void Add(ControlSession session) => _sessions[session] = 0;

    internal void Remove(ControlSession session)
    {
        _sessions.TryRemove(session, out _);
        lock (_gate) foreach (var key in session.Listening) Forget(key, session);
        foreach (var call in session.Calls.Values) call.TryAnswer();
        foreach (var ring in session.Rings.Values) _ = DeclineAsync(ring);
    }

    private void Forget(UInt128 key, ControlSession session)
    {
        if (!_listeners.TryGetValue(key, out var list)) return;
        list.Remove(session);
        if (list.Count == 0) _listeners.Remove(key);
    }

    internal async Task HandleAsync(ControlSession session, RelayMessage message)
    {
        switch (message)
        {
            case RelayMessage.Listen listen: Listen(session, listen.Tags); break;
            case RelayMessage.Unlisten unlisten:
                lock (_gate) foreach (byte[] tag in unlisten.Tags) if (session.Listening.Remove(Key(tag))) Forget(Key(tag), session);
                break;
            case RelayMessage.Call call: await CallAsync(session, call).ConfigureAwait(false); break;
            case RelayMessage.Accept accept: await AcceptAsync(session, accept).ConfigureAwait(false); break;
            case RelayMessage.Decline decline: if (session.Rings.TryRemove(decline.Id, out var declined)) await DeclineAsync(declined).ConfigureAwait(false); break;
            case RelayMessage.Ping: await session.SendAsync(new RelayMessage.Pong()).ConfigureAwait(false); break;
            default: throw new InvalidDataException("Unexpected client message.");
        }
    }

    private void Listen(ControlSession session, byte[][] tags)
    {
        lock (_gate)
            foreach (byte[] tag in tags)
            {
                var key = Key(tag);
                if (session.Listening.Contains(key)) continue;
                if (session.Listening.Count >= ControlSession.MaxListening) throw new InvalidDataException("Too many tags.");
                if (!_listeners.TryGetValue(key, out var list)) _listeners.Add(key, list = []);
                // Varios equipos de la misma persona pueden escuchar lo mismo; el más antiguo cede su sitio.
                if (list.Count >= MaxListenersPerTag) { list[0].Listening.Remove(key); list.RemoveAt(0); }
                list.Add(session);
                session.Listening.Add(key);
            }
    }

    private async Task CallAsync(ControlSession caller, RelayMessage.Call call)
    {
        ControlSession[] targets;
        RelayReason? refused = null;
        lock (_gate)
        {
            targets = _listeners.TryGetValue(Key(call.Tag), out var list) ? [.. list.Where(session => session != caller)] : [];
            // Solo cuentan las llamadas que molestan a alguien, y así la tabla no crece con etiquetas inventadas.
            if (targets.Length > 0 && !TakeCall(Key(call.Tag))) refused = RelayReason.Quota;
        }
        var pending = new PendingCall(caller, call.Id, call.ShareAddress) { Waiting = targets.Length };
        if (caller.Calls.Count >= ControlSession.MaxPendingCalls) refused = RelayReason.TooMany;
        else if (targets.Length == 0) refused = RelayReason.NotFound;
        if (refused == null && !caller.Calls.TryAdd(call.Id, pending)) throw new InvalidDataException("Repeated call.");
        if (refused is { } reason) { await RefuseAsync(caller, call.Id, false, reason).ConfigureAwait(false); return; }
        foreach (var target in targets)
        {
            uint ring = target.NextRing();
            target.Rings[ring] = pending;
            _ = target.SendAsync(new RelayMessage.Ring(ring, call.Tag));
        }
    }

    private bool TakeCall(UInt128 key)
    {
        long minute = Environment.TickCount64 / 60_000;
        if (_calls.Count > 4096) foreach (var (old, value) in _calls) if (value.Minute != minute) _calls.Remove(old);
        var (last, count) = _calls.GetValueOrDefault(key);
        if (last != minute) count = 0;
        if (count >= limits.CallsPerTagPerMinute) return false;
        _calls[key] = (minute, count + 1);
        return true;
    }

    private async Task AcceptAsync(ControlSession callee, RelayMessage.Accept accept)
    {
        if (!callee.Rings.TryRemove(accept.Id, out var call) || !call.TryAnswer())
        {
            await RefuseAsync(callee, accept.Id, true, RelayReason.TimedOut).ConfigureAwait(false);
            return;
        }
        call.Caller.Calls.TryRemove(call.Id, out _);
        if (circuits.TryCreate(call.Caller.Address, callee.Address) is not { } circuit)
        {
            await Task.WhenAll(RefuseAsync(callee, accept.Id, true, RelayReason.Full), RefuseAsync(call.Caller, call.Id, false, RelayReason.Full)).ConfigureAwait(false);
            return;
        }
        // La dirección del otro solo se entrega si los dos quieren.
        bool share = call.ShareAddress && accept.ShareAddress;
        await Task.WhenAll(
            call.Caller.SendAsync(new RelayMessage.Circuit(call.Id, false, circuit.Caller.Ticket, share ? callee.Address : null)),
            callee.SendAsync(new RelayMessage.Circuit(accept.Id, true, circuit.Callee.Ticket, share ? call.Caller.Address : null))).ConfigureAwait(false);
    }

    // Con varios equipos sonando, solo se da por rechazada cuando rechazan todos.
    private async Task DeclineAsync(PendingCall call)
    {
        if (Interlocked.Decrement(ref call.Waiting) > 0 || !call.TryAnswer()) return;
        call.Caller.Calls.TryRemove(call.Id, out _);
        await RefuseAsync(call.Caller, call.Id, false, RelayReason.Declined).ConfigureAwait(false);
    }

    private Task RefuseAsync(ControlSession session, uint id, bool incoming, RelayReason reason)
    {
        statistics.Refused(reason.ToString());
        return session.SendAsync(new RelayMessage.Refused(id, incoming, reason));
    }

    internal void Maintain()
    {
        long now = Environment.TickCount64;
        foreach (var session in _sessions.Keys)
        {
            foreach (var (id, ring) in session.Rings) if (ring.Answered || ring.Until < now) session.Rings.TryRemove(id, out _);
            foreach (var (id, call) in session.Calls)
                if (call.Until < now && call.TryAnswer() && session.Calls.TryRemove(id, out _)) _ = RefuseAsync(session, id, false, RelayReason.TimedOut);
        }
    }

    internal Task AnnounceAsync(RelayMessage message) => Task.WhenAll(_sessions.Keys.Select(session => session.SendAsync(message)));
}
