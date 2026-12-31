// Pools de descubrimiento: a cuáles pertenece el nodo, su canal en los relés, la rotación diaria y los anuncios
// que se publican y se leen en cada uno. Son independientes del canal público y no conceden ningún permiso.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using QuicPunch.Helpers;

namespace QuicPunch.Discovery;

/// <param name="Name">Lo que dice llamarse. La identidad es la huella.</param>
public sealed record DiscoveryPoolMember(string Name, byte[] CertHash, DateTime LastSeenUtc);
/// <param name="Running">Hay un canal abierto: la red del pool está activa y no está en pausa.</param>
public sealed record DiscoveryPoolStatus(Guid Id, string Name, bool Tor, bool Paused, bool Running, int ConnectedRelays,
    DiscoveryPoolMember[] Members);

public sealed partial class PeerDiscoveryManager
{
    // Cada pool abre su conexión con cada relé.
    public const int MaxPoolsPerNetwork = 4;
    private const int MaxPoolMembers = 256;
    private const int PoolSealBlock = 2048;
    private static readonly TimeSpan PoolMemberTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PoolReplyInterval = TimeSpan.FromSeconds(5);

    private readonly DiscoveryPoolStore _poolStore;
    private readonly SemaphoreSlim _poolGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, PoolSession> _poolSessions = new();
    private readonly CancellationToken?[] _poolLifetimes = new CancellationToken?[2];

    /// <summary>
    /// Espera al azar antes de abrir un canal mientras haya otro anuncio en marcha: publicar en los dos a la vez
    /// diría a quien mire los relés que son del mismo equipo.
    /// </summary>
    internal TimeSpan PoolStagger { get; set; } = TimeSpan.FromSeconds(15);
    internal Func<DateTime> PoolClock { get; set; } = PreciseTime.GetCorrectTime;

    private sealed class PoolSession(DiscoveryPool pool, CancellationTokenSource cancellation)
    {
        internal readonly DiscoveryPool Pool = pool;
        internal readonly CancellationTokenSource Cancellation = cancellation;
        internal readonly WanAnnouncementCache Announcement = new();
        internal readonly ConcurrentDictionary<string, DiscoveryPoolMember> Members = new(StringComparer.Ordinal);
        internal readonly DiscoveryPresenceGate Presence = new();
        internal Task Worker = Task.CompletedTask;
        internal volatile NostrDiscovery? Channel;
        internal int PublishPending;
        internal long LastPublish;
    }

    public string? PoolsFault => _poolStore.All is { } && _poolStore.Fault is { } fault ? fault : null;

    public DiscoveryPoolStatus[] Pools => _poolStore.All.Select(item =>
    {
        _poolSessions.TryGetValue(item.Pool.Id, out var session);
        return new DiscoveryPoolStatus(item.Pool.Id, item.Pool.Name, item.Pool.Tor, item.Paused, session != null,
            session?.Channel?.ConnectedRelayCount ?? 0,
            session?.Members.Values.Where(member => DateTime.UtcNow - member.LastSeenUtc < PoolMemberTtl)
                .OrderBy(member => member.Name, StringComparer.CurrentCultureIgnoreCase).ToArray() ?? []);
    }).ToArray();

    public Task<Guid> CreatePoolAsync(string name, bool tor) => AddPoolAsync(DiscoveryPool.Create(name, tor));

    public Task<Guid> JoinPoolAsync(string invitation, string? name = null) => AddPoolAsync(DiscoveryPool.FromInvitation(invitation, name));

    private Task<Guid> AddPoolAsync(DiscoveryPool pool) => ChangePoolsAsync(pools =>
    {
        if (pools.Any(item => item.Pool.Id == pool.Id)) throw new ArgumentException("Ya estás en este pool.");
        if (pools.Count(item => item.Pool.Tor == pool.Tor) >= MaxPoolsPerNetwork)
            throw new ArgumentException($"Puedes estar en {MaxPoolsPerNetwork} pools por red. Sal de uno antes de añadir otro.");
        pools.Add((pool, false));
        return pool.Id;
    });

    /// <summary>
    /// Cambia el secreto. Quien no reciba la invitación nueva deja de encontrarte, y de leer lo que publiques, desde
    /// ahora: así se expulsa a alguien. Lo que ya vio, tu identidad y tu última dirección, lo conserva.
    /// </summary>
    public Task<Guid> RenewPoolAsync(Guid id) => ChangePoolsAsync(pools =>
    {
        int index = IndexOf(pools, id);
        var renewed = DiscoveryPool.Create(pools[index].Pool.Name, pools[index].Pool.Tor);
        pools[index] = (renewed, pools[index].Paused);
        return renewed.Id;
    });

    public Task<Guid> SetPoolPausedAsync(Guid id, bool paused) => ChangePoolsAsync(pools =>
    {
        int index = IndexOf(pools, id);
        pools[index] = (pools[index].Pool, paused);
        return id;
    });

    /// <summary>Borra el secreto: para volver hace falta otra invitación.</summary>
    public Task<Guid> LeavePoolAsync(Guid id) => ChangePoolsAsync(pools =>
    {
        pools.RemoveAt(IndexOf(pools, id));
        return id;
    });

    public string PoolInvitation(Guid id)
    {
        var pools = _poolStore.All;
        return pools[IndexOf(pools, id)].Pool.Invitation();
    }

    private static int IndexOf(IReadOnlyList<(DiscoveryPool Pool, bool Paused)> pools, Guid id)
    {
        for (int i = 0; i < pools.Count; i++) if (pools[i].Pool.Id == id) return i;
        throw new KeyNotFoundException("Este pool ya no está en tu lista.");
    }

    private async Task<Guid> ChangePoolsAsync(Func<List<(DiscoveryPool Pool, bool Paused)>, Guid> change)
    {
        ThrowIfDisposed();
        await _poolGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Guid result = default;
            _poolStore.Update(pools => result = change(pools));
            await ApplyPoolsAsync().ConfigureAwait(false);
            return result;
        }
        finally { _poolGate.Release(); }
    }

    /// <summary>La red está lista. Los pools de la otra red no se tocan.</summary>
    internal async Task StartPoolsAsync(bool tor, CancellationToken lifetime)
    {
        await _poolGate.WaitAsync(lifetime).ConfigureAwait(false);
        try
        {
            _poolLifetimes[tor ? 1 : 0] = lifetime;
            await ApplyPoolsAsync().ConfigureAwait(false);
        }
        finally { _poolGate.Release(); }
    }

    internal async Task StopPoolsAsync(bool tor)
    {
        await _poolGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _poolLifetimes[tor ? 1 : 0] = null;
            await ApplyPoolsAsync().ConfigureAwait(false);
        }
        finally { _poolGate.Release(); }
    }

    /// <summary>Tras cambiar de red local, los WebSockets antiguos pueden tardar en darse por perdidos.</summary>
    internal async Task RestartWanPoolsAsync(CancellationToken token)
    {
        await _poolGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await StopSessionsAsync(_poolSessions.Values.Where(session => !session.Pool.Tor)).ConfigureAwait(false);
            await ApplyPoolsAsync().ConfigureAwait(false);
        }
        finally { _poolGate.Release(); }
    }

    // Con _poolGate tomado.
    private async Task ApplyPoolsAsync()
    {
        var wanted = _poolStore.All.Where(item => !item.Paused && _poolLifetimes[item.Pool.Tor ? 1 : 0] is { IsCancellationRequested: false })
            .ToDictionary(item => item.Pool.Id, item => item.Pool);
        await StopSessionsAsync(_poolSessions.Values.Where(session => !wanted.ContainsKey(session.Pool.Id) ||
            session.Cancellation.IsCancellationRequested)).ConfigureAwait(false);
        foreach (var pool in wanted.Values)
        {
            if (_isDisposed || _poolSessions.ContainsKey(pool.Id)) continue;
            var session = new PoolSession(pool, CancellationTokenSource.CreateLinkedTokenSource(_poolLifetimes[pool.Tor ? 1 : 0]!.Value));
            bool alone = !WanNostrDiscoveryEnabled && !TorNostrDiscoveryEnabled && _poolSessions.IsEmpty;
            _poolSessions[pool.Id] = session;
            var token = session.Cancellation.Token;
            session.Worker = Task.Run(() => RunPoolAsync(session, alone ? TimeSpan.Zero : RandomDelay(TimeSpan.Zero, PoolStagger), token), CancellationToken.None);
        }
    }

    private async Task StopSessionsAsync(IEnumerable<PoolSession> sessions)
    {
        var stopping = sessions.ToArray();
        foreach (var session in stopping) session.Cancellation.Cancel();
        foreach (var session in stopping)
        {
            await session.Worker.ConfigureAwait(false);
            _poolSessions.TryRemove(session.Pool.Id, out _);
        }
    }

    private static TimeSpan RandomDelay(TimeSpan from, TimeSpan to) => to <= from ? from
        : from + TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32((int)(to - from).TotalMilliseconds));

    private async Task RunPoolAsync(PoolSession session, TimeSpan delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                try { await RunPoolPeriodAsync(session, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    QuicPunchLog.Info($"[POOLS] Channel restarts after an error: {ex.GetType().Name}.");
                    await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // Un día del pool: canal, cifrado y clave Nostr nuevos. La clave es aleatoria y no se guarda, así que
    // tampoco se pueden relacionar entre sí dos arranques del mismo día.
    private async Task RunPoolPeriodAsync(PoolSession session, CancellationToken token)
    {
        bool tor = session.Pool.Tor;
        byte[] room = session.Pool.RoomAt(PoolClock()).Room;
        string presence = "";
        await using var channel = new NostrDiscovery(room, () => PoolPayload(session, presence), scope: tor ? "tor" : "wan",
            proxyProvider: tor ? _context.GetTorSocksProxy : null)
        {
            RelayKeepAliveInterval = NostrRelayKeepAliveInterval,
            SealBlock = PoolSealBlock,
            CircuitIsolation = tor ? "pool:" + Guid.NewGuid().ToString("N") : null
        };
        presence = DiscoveryPool.Presence(room, channel.PublicKeyHex);
        channel.OnAnnouncementDiscovered += (author, content, at) =>
        {
            if (!token.IsCancellationRequested) ReadPoolAnnouncement(session, room, author, content, at);
        };
        try
        {
            await channel.StartAsync(tor ? TorNostrRelays ?? NostrRelays : NostrRelays, token).ConfigureAwait(false);
            session.Channel = channel;
            while (true)
            {
                // Se mira a menudo: el reloj puede corregirse y el equipo, suspenderse.
                var now = PoolClock();
                var (current, ends) = session.Pool.RoomAt(now);
                if (!current.AsSpan().SequenceEqual(room)) return;
                var wait = ends - now;
                await Task.Delay(wait < TimeSpan.FromMinutes(1) ? wait : TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
            }
        }
        finally { session.Channel = null; }
    }

    private string? PoolPayload(PoolSession session, string presence) =>
        session.Pool.Tor ? TorPayload(presence, forPool: true) : WanPayload(presence, session.Announcement, forPool: true);

    private void ReadPoolAnnouncement(PoolSession session, byte[] room, string channelAuthor, string content, DateTime announcedAtUtc)
    {
        // La identidad Nostr permanente viaja cifrada y firmada por el certificado; la del evento solo vale para este canal.
        string? author, presence;
        try
        {
            using var document = JsonDocument.Parse(content);
            author = Text(document.RootElement, "author");
            presence = Text(document.RootElement, "presence");
        }
        catch (JsonException) { return; }
        if (author is not { Length: 64 } || !author.All(char.IsAsciiHexDigit) || presence != DiscoveryPool.Presence(room, channelAuthor)) return;
        if (session.Pool.Tor) ProcessTorNostrEvent(author, content, announcedAtUtc, session);
        else ProcessWanNostrEvent(author, content, announcedAtUtc, session);

        static string? Text(JsonElement root, string name) =>
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static void ObservePoolMember(PoolSession session, string key, PeerInfo peer, byte[] hash)
    {
        if (!session.Members.ContainsKey(key) && session.Members.Count >= MaxPoolMembers)
            foreach (var old in session.Members.Where(item => DateTime.UtcNow - item.Value.LastSeenUtc > PoolMemberTtl).ToArray())
                session.Members.TryRemove(old);
        if (session.Members.ContainsKey(key) || session.Members.Count < MaxPoolMembers)
            session.Members[key] = new(peer.Name ?? "", (byte[])hash.Clone(), DateTime.UtcNow);
    }

    /// <summary>Ha cambiado la dirección WAN. Los pools de Tor nunca reaccionan a la red directa: delataría que son el mismo equipo.</summary>
    private void QueueWanPoolAnnouncements()
    {
        foreach (var session in _poolSessions.Values)
            if (!session.Pool.Tor) QueuePoolAnnouncement(session, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(4));
    }

    private void QueuePoolAnnouncement(PoolSession session, TimeSpan from, TimeSpan to)
    {
        if (Interlocked.CompareExchange(ref session.PublishPending, 1, 0) != 0) return;
        var token = session.Cancellation.Token;
        _ = PublishAsync();
        async Task PublishAsync()
        {
            try
            {
                var delay = RandomDelay(from, to);
                if (session.LastPublish != 0)
                {
                    var rest = PoolReplyInterval - System.Diagnostics.Stopwatch.GetElapsedTime(session.LastPublish);
                    if (rest > delay) delay = rest;
                }
                await Task.Delay(delay, token).ConfigureAwait(false);
                // Se libera antes de leer la dirección: un cambio durante el envío pide otro anuncio.
                Volatile.Write(ref session.PublishPending, 0);
                session.LastPublish = System.Diagnostics.Stopwatch.GetTimestamp();
                if (session.Channel is { } channel) await channel.PublishNowAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { QuicPunchLog.Recovered("Pool announcement not published", ex); }
            finally { Volatile.Write(ref session.PublishPending, 0); }
        }
    }

    private void DisposePools()
    {
        foreach (var session in _poolSessions.Values) session.Cancellation.Cancel();
        _poolSessions.Clear();
    }
}
