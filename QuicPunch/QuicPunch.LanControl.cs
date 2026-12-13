using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using QuicPunch.Helpers;
using QuicPunch.PacketHandler;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunch;

public partial class QuicPunch
{
    private static readonly TimeSpan LanChallengeLifetime = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan LanClockLifetime = TimeSpan.FromMinutes(2);
    private readonly object _lanChallengeGate = new();
    private readonly Dictionary<(Guid Peer, IPEndPoint Route), LanChallenge> _lanChallenges = new();
    private readonly IpRateLimiter _lanReceiveLimiter = new(12, 256);

    internal sealed record LanClock(IPEndPoint Endpoint, UdpClient Socket, long Lifecycle, long Network, long RemoteTicks, long ReceivedAt);
    internal sealed record LanRoutes(IPEndPoint Active, long Seen, long Network, IPAddress? Alternate = null, long AlternateSeen = 0);

    // Only fresh, authenticated HELLOs reach this point. Alternate addresses
    // may receive a new challenge, never a handshake decision or QUIC_READY.
    internal IPEndPoint SelectControlRoute(PeerInfo peer, IPEndPoint observed, bool reset)
    {
        long network = Volatile.Read(ref _networkGeneration);
        var routes = Volatile.Read(ref peer.LocalRoutes);
        if (reset || routes?.Network != network || !Equals(routes.Active, peer.ActiveEndPoint) ||
            !Discovery.IsOnLocalLink(routes.Active.Address))
            routes = null;
        bool local = Discovery.IsOnLocalLink(observed.Address);
        bool busy = local && routes != null && observed.AddressFamily != routes.Active.AddressFamily &&
            HasActiveLanTransport(peer.Id);
        var next = SelectLanRoutes(routes, observed, local, busy, network, Stopwatch.GetTimestamp());
        Volatile.Write(ref peer.LocalRoutes, next);
        return next?.Active ?? observed;
    }

    private bool HasActiveLanTransport(Guid peerId)
    {
        // Give the initial handshake burst a chance, then let both sides converge
        // on IPv4 if they started on different families and neither answered.
        if (TryGetActiveOutboundNegotiation(peerId, Guid.Empty, out var flight) && flight != null)
            return Stopwatch.GetElapsedTime(flight.StartedAt) < TimeSpan.FromMilliseconds(1500);
        // The outbound decision is removed before the UDP checks and QUIC_READY.
        // Keep the accepted route pinned through that handoff and while connected.
        if (IsPeerMultiplexerActiveOrConnecting(peerId)) return true;
        return IncomingHandshakeSessions.Values.Any(s => s.PeerId == peerId && HasActiveIncomingWorker(s.ConnectionGuid));
    }

    internal static LanRoutes? SelectLanRoutes(LanRoutes? routes, IPEndPoint observed, bool local,
        bool busy, long network, long now)
    {
        if (routes == null || routes.Network != network || routes.Active.Port != observed.Port ||
            Stopwatch.GetElapsedTime(routes.Seen, now) >= LanChallengeLifetime)
            return local ? new(observed, now, network) : null;
        if (routes.Active.Equals(observed)) return routes with { Seen = now };
        // A public echo must not displace a live local route. A different
        // address within the same family, or a new port, can be a real rebind.
        if (!local) return IPAddress.IsLoopback(observed.Address) ? null : routes;
        if (routes.Active.AddressFamily == observed.AddressFamily) return new(observed, now, network);
        if (busy || routes.Active.AddressFamily == AddressFamily.InterNetwork)
            return routes with { Alternate = observed.Address, AlternateSeen = now };
        return new(observed, now, network, routes.Active.Address, routes.Seen);
    }

    internal IPAddress? GetAlternateLanAddress(PeerInfo peer)
    {
        var routes = Volatile.Read(ref peer.LocalRoutes);
        return routes?.Alternate != null && routes.Network == Volatile.Read(ref _networkGeneration) &&
            routes.Active.Equals(peer.ActiveEndPoint) && Stopwatch.GetElapsedTime(routes.AlternateSeen) < LanChallengeLifetime &&
            Discovery.IsOnLocalLink(routes.Active.Address) && Discovery.IsOnLocalLink(routes.Alternate) ? routes.Alternate : null;
    }

    internal sealed record LanChallenge(IPEndPoint Endpoint, UdpClient Socket, byte[] CertificateHash, byte[] Nonce, long Lifecycle, long Network, long CreatedAt);

    internal bool AllowLanControlPacket(IPEndPoint endpoint) =>
        IsWanStarted && Discovery.IsOnLocalLink(endpoint.Address) && _lanReceiveLimiter.IsAllowed(endpoint.Address);

    internal void ProbeLanControl(Guid peerId, byte[] certificateHash, IPEndPoint endpoint, PeerInfo? knownPeer)
    {
        if (!IsWanStarted || udp is not { } socket || !Discovery.IsOnLocalLink(endpoint.Address)) return;
        if (knownPeer != null && ReadLanClock(knownPeer, endpoint) is { } clock &&
            Stopwatch.GetElapsedTime(clock.ReceivedAt) < TimeSpan.FromSeconds(8)) return;

        LanChallenge challenge;
        lock (_lanChallengeGate)
        {
            long lifecycle = LifecycleGeneration;
            long network = Volatile.Read(ref _networkGeneration);
            foreach (var pair in _lanChallenges.ToArray())
            {
                var pending = pair.Value;
                if (!ReferenceEquals(pending.Socket, socket) || pending.Lifecycle != lifecycle || pending.Network != network ||
                    Stopwatch.GetElapsedTime(pending.CreatedAt) >= LanChallengeLifetime)
                    _lanChallenges.Remove(pair.Key);
            }
            var key = (peerId, endpoint);
            if (_lanChallenges.ContainsKey(key) || _lanChallenges.Count >= 128) return;
            challenge = new(endpoint, socket, certificateHash, RandomNumberGenerator.GetBytes(24), lifecycle, network, Stopwatch.GetTimestamp());
            _lanChallenges.Add(key, challenge);
        }

        _ = SendLanControlAsync(PacketBuilder.GenerateHelloPayload(this, MessageType.LanChallenge, true, challenge.Nonce,
            targetPeer: knownPeer, lanTargetHash: certificateHash), endpoint);
    }

    internal void AnswerLanChallenge(Guid peerId, byte[] certificateHash, byte[] nonce, IPEndPoint endpoint, PeerInfo? knownPeer)
    {
        _ = SendLanControlAsync(PacketBuilder.GenerateHelloPayload(this, MessageType.LanChallengeReply, true, nonce, targetPeer: knownPeer), endpoint);
        // A unicast invitation can arrive before either side sends a beacon.
        ProbeLanControl(peerId, certificateHash, endpoint, knownPeer);
    }

    private async Task SendLanControlAsync(byte[] payload, IPEndPoint endpoint)
    {
        try { await SendResponseAsync(payload, endpoint, TransportType.Wan).ConfigureAwait(false); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            QuicPunchLog.Info($"[LAN CONTROL] Could not send local probe: {ex.Message}");
        }
    }

    internal LanChallenge? ConsumeLanChallenge(Guid peerId, byte[] nonce, byte[] certHash, IPEndPoint endpoint)
    {
        lock (_lanChallengeGate)
        {
            var key = (peerId, endpoint);
            if (!_lanChallenges.TryGetValue(key, out var pending) ||
                !ReferenceEquals(pending.Socket, udp) || pending.Lifecycle != LifecycleGeneration || pending.Network != Volatile.Read(ref _networkGeneration) ||
                Stopwatch.GetElapsedTime(pending.CreatedAt) >= LanChallengeLifetime || !pending.Endpoint.Equals(endpoint) ||
                !CryptographicOperations.FixedTimeEquals(pending.CertificateHash, certHash) ||
                !CryptographicOperations.FixedTimeEquals(pending.Nonce, nonce))
                return null;
            foreach (var candidate in _lanChallenges.Keys.Where(entry => entry.Peer == peerId).ToArray())
                _lanChallenges.Remove(candidate);
            return pending;
        }
    }

    internal static void RecordLanClock(PeerInfo peer, LanChallenge challenge, long remoteTicks)
    {
        if (remoteTicks > DateTime.MinValue.Ticks && remoteTicks <= DateTime.MaxValue.Ticks - LanClockLifetime.Ticks)
            Volatile.Write(ref peer.LocalLinkClock, new(challenge.Endpoint, challenge.Socket, challenge.Lifecycle, challenge.Network, remoteTicks, Stopwatch.GetTimestamp()));
    }

    private LanClock? ReadLanClock(PeerInfo peer, IPEndPoint endpoint)
    {
        var clock = Volatile.Read(ref peer.LocalLinkClock);
        return clock != null && ReferenceEquals(clock.Socket, udp) && clock.Lifecycle == LifecycleGeneration &&
            clock.Network == Volatile.Read(ref _networkGeneration) &&
            clock.Endpoint.Equals(endpoint) && Stopwatch.GetElapsedTime(clock.ReceivedAt) < LanClockLifetime &&
            IsWanStarted && Discovery.IsOnLocalLink(endpoint.Address) ? clock : null;
    }

    internal long? GetLanProbeTimestamp(PeerInfo peer, IPEndPoint dataEndpoint)
    {
        if (peer.ActiveEndPoint is not { } control || !control.Address.Equals(dataEndpoint.Address) ||
            ReadLanClock(peer, control) is not { } clock) return null;
        return clock.RemoteTicks + Stopwatch.GetElapsedTime(clock.ReceivedAt).Ticks;
    }

    internal long GetControlTimestamp(TransportType transport, PeerInfo? peer, IPEndPoint? target)
    {
        // The peer still checks the original signed timestamp and replay window.
        if (transport == TransportType.Wan && peer != null && target != null && ReadLanClock(peer, target) is { } clock)
            return clock.RemoteTicks + Stopwatch.GetElapsedTime(clock.ReceivedAt).Ticks;
        return PreciseTime.GetCorrectTime().Ticks;
    }
}
