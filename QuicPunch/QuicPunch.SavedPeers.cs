using QuicPunch.Discovery;
using QuicPunch.Helpers;
using QuicPunch.PacketHandler;
using QuicPunch.Security;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace QuicPunch
{
    // Saved contacts, trust and disconnection.
    public partial class QuicPunch
    {
        public async Task AutoConnectSavedPeersAsync(CancellationToken ct = default)
        {
            if (PeerStore == null) return;

            var saved = PeerStore.SavedPeers.Where(IsAutomaticContactEligible).ToList();
            if (saved.Count == 0) return;

            WriteLine($"[AUTO-CONNECT] Initiating background connection for {saved.Count} saved peer(s)...");

            await Parallel.ForEachAsync(saved, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (sp, token) =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(sp.OnionAddress) && IsTorStarted && !IsConnectionPaused(sp.PeerId))
                    {
                        try
                        {
                            WriteLine($"[AUTO-CONNECT] Connecting via Tor to {sp.Name ?? sp.OnionAddress}...");
                            using var target = CreatePeerInfoFromSavedPeer(sp);
                            await ConnectTorAsync(sp.OnionAddress, sp.PortArray.Length > 0 ? sp.PortArray[0] : (ushort)443, token, target).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            WriteLine($"[AUTO-CONNECT TOR] Failed for {sp.Name ?? sp.OnionAddress}: {ex.Message}");
                        }
                    }

                    // Persistent WAN probes are owned by AutomaticContactProbeLoopAsync.
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    WriteLine($"[AUTO-CONNECT] Error for saved peer: {ex.Message}");
                }
            }).ConfigureAwait(false);
        }

        public static PeerInfo CreatePeerInfoFromSavedPeer(PeerStore.SavedPeer sp)
        {
            var netType = sp.NetworkType;
            bool hasMultiplePorts = sp.PortArray.Length > 1;
            if (netType == NetworkType.Unknown || netType == NetworkType.Static)
            {
                if (sp.Addresses.Length > 1 && hasMultiplePorts)
                    netType = NetworkType.DynamicPortAndAddress;
                else if (sp.Addresses.Length > 1)
                    netType = NetworkType.DynamicAddress;
                else if (hasMultiplePorts)
                    netType = NetworkType.DynamicPort;
                else
                    netType = NetworkType.Static;
            }

            return new PeerInfo
            {
                Name = sp.Name ?? "Saved Peer",
                NetworkType = netType,
                Addresses = sp.Addresses,
                PortArray = sp.PortArray,
                PreferredPort = sp.PreferredPort,
                WanCandidates = sp.WanCandidates,
                WanRouteRevision = sp.WanRouteRevision,
                ConnectionFlags = new ConnectionFlags(sp.ConnectionFlags.RawValue),
                EcdhPublicKey = sp.EcdhPublicKey,
                OnionAddress = sp.OnionAddress
            }.SetCertificateHash(sp.CertHash);
        }

        public bool SavePeer(PeerInfo peer, bool autoConnect = true)
        {
            EnsureStarted();
            ArgumentNullException.ThrowIfNull(peer);
            if (!peer.TryGetCertificateHash(out var certHash) || !IsTrustedPeer(certHash))
                return false;

            bool saved = PeerStore != null && PeerStore.AddOrUpdate(peer, autoConnect);
            if (saved && TryGetPeerMultiplexer(peer.Id, out var mux) && mux is { IsDisposed: false })
                PeerStore?.RecordConnection(certHash, peer.ActiveTransport == TransportType.Tor ? null : peer.QuicEndPoint?.Address ?? peer.ActiveEndPoint?.Address);
            return saved;
        }

        public bool SavePeer(string token, bool autoConnect = true)
        {
            EnsureStarted();
            ArgumentException.ThrowIfNullOrWhiteSpace(token);
            using var peer = Utilities.DecodeEndpointToken(token);
            return PeerStore != null && PeerStore.AddOrUpdate(peer, autoConnect);
        }

        public bool RemoveSavedPeer(byte[] certHash)
        {
            EnsureStarted();
            ArgumentNullException.ThrowIfNull(certHash);
            return PeerStore != null && PeerStore.Remove(certHash);
        }

        public void TrustPeer(byte[] certHash) => AccessController.TrustPeer(certHash);
        public void UntrustPeer(byte[] certHash)
        {
            try { AccessController.UntrustPeer(certHash); }
            finally
            {
                if (TryGetPeerByCertHash(certHash, out var peer) && peer != null && !IsTrustedPeer(peer))
                {
                    RevokeRecovery(peer.Id);
                    if (TryGetPeerMultiplexer(peer.Id, out var mux) && mux != null) _ = mux.RevokeApplicationSessionsAsync();
                }
            }
        }
        public bool IsTrustedPeer(byte[]? certHash) => AccessController.IsTrusted(certHash);
        public bool IsTrustedPeer(PeerInfo? peer) => AccessController.IsTrusted(peer);
        public bool IsTrustedPeer(Guid peerId) => AccessController.IsTrusted(peerId);

        internal void UpdateSavedPeerIfPresent(PeerInfo peer)
        {
            if (PeerStore == null || peer == null) return;
            try
            {
                if (!peer.TryGetCertificateHash(out var hash) || hash == null)
                    return;

                if (PeerStore.TryGet(hash, out var saved) && saved != null)
                {
                    var peerAddresses = peer.Addresses ?? Array.Empty<IPAddress>();
                    bool addrsSame = saved.Addresses != null &&
                        new HashSet<IPAddress>(saved.Addresses).SetEquals(peerAddresses);
                    bool portsSame = (saved.PortArray ?? []).SequenceEqual(peer.PortArray ?? []);
                    bool nameSame = string.Equals(saved.Name, peer.Name, StringComparison.Ordinal);

                    if (!addrsSame || !portsSame || !nameSame || saved.ConnectionFlags.RawValue != peer.ConnectionFlags.RawValue)
                    {
                        string? nostrKey = !string.IsNullOrEmpty(saved.NostrPubKey) ? saved.NostrPubKey : peer.NostrPubKey;
                        PeerStore.AddOrUpdate(peer, autoConnect: saved.AutoConnect, save: true, nostrPubKey: nostrKey);
                    }
                }
            }
            catch (Exception ex)
            {
                QuicPunchLog.Info($"[PEER STORE UPDATE] Warning updating saved peer info: {ex.Message}");
            }
        }

        internal const int MaxDiscoveredPeerCount = 2048;
        internal static readonly TimeSpan DiscoveredPeerTtl = TimeSpan.FromMinutes(10);
        private readonly AvailablePeerRegistry _availablePeerRegistry = new();

        public ConcurrentDictionary<Guid, PeerInfo> AvailablePeers => _availablePeerRegistry.AvailablePeers;
        public ExpectedPeerCertSet ExpectedPeerCerts => AccessController.ExpectedPeerCerts;

        internal bool TryGetPeerByCertHash(byte[] certHash, out PeerInfo? peer) =>
            _availablePeerRegistry.TryGetPeerByCertHash(certHash, out peer);

        internal bool TryAddAvailablePeer(Guid peerId, PeerInfo peer, int maxDiscoveredPeers = MaxDiscoveredPeerCount) =>
            _availablePeerRegistry.TryAddAvailablePeer(peerId, peer, maxDiscoveredPeers, IsPeerProtectedFromDiscoveryPrune, RaisePeerDisconnected);

        internal bool TryAdmitAuthenticatedPeer(PeerInfo peer) =>
            _availablePeerRegistry.TryAdmitAuthenticatedPeer(peer, MaxDiscoveredPeerCount, IsPeerProtectedFromDiscoveryPrune, RaisePeerDisconnected);

        internal int PruneDiscoveredPeers(TimeSpan? ttl = null, int maxDiscoveredPeers = MaxDiscoveredPeerCount) =>
            _availablePeerRegistry.PruneDiscoveredPeers(ttl ?? DiscoveredPeerTtl, maxDiscoveredPeers, IsPeerProtectedFromDiscoveryPrune, RaisePeerDisconnected);

        private bool IsPeerProtectedFromDiscoveryPrune(Guid peerId, PeerInfo peer)
        {
            if (!peer.IsAvailableAndResponsive(TimeSpan.FromMinutes(1)))
                return false;

            if (IsTrustedPeer(peer))
                return true;
            if (peer.TryGetCertificateHash(out var hash) && PeerStore != null && PeerStore.TryGet(hash, out _))
                return true;
            if (_activeProtocolSessions.Keys.Any(key => key.PeerId == peerId))
                return true;
            if (_peerMultiplexers.ContainsKey(peerId))
                return true;
            if (_activeOutboundNegotiations.Keys.Any(key => key.PeerId == peerId))
                return true;
            if (_activeConnectionFlights.Keys.Any(key => key.PeerId == peerId))
                return true;
            if (ActiveInterrogations.Values.Any(session => PeerTargetsMatch(session.Peer, peer)))
                return true;
            return IncomingHandshakeSessions.Values.Any(session => session.PeerId == peerId && session.State == HandshakeSessionState.Pending);
        }

        public event Action? OnTransportChanged;
        public event Action<PeerInfo>? OnPeerDisconnected;
        internal void RaisePeerDisconnected(PeerInfo peer) => OnPeerDisconnected?.Invoke(peer);

        internal byte[] BuildDisconnectPacket(TransportType transport = TransportType.Wan) =>
            PacketBuilder.BuildDisconnectPacket(this, transport);

        public void DisconnectPeer(Guid peerId)
        {
            EnsureStarted();
            if (_availablePeerRegistry.TryRemove(peerId, out var peer))
            {

                if (peer.ActiveEndPoint != null || peer.TorChannel != null)
                {
                    var transport = peer.ActiveTransport;
                    _ = NotifyPeerDisconnectedAsync(peer, BuildDisconnectPacket(transport), transport);
                }

                CancelMatchingInterrogations(peer);

                _ = CloseAllPeerSessionsAsync(peerId);
                peer.Dispose();

                // Existing peers own independent entropy clones, so rotating the
                // seed for future sessions cannot desynchronize unrelated peers.
                GetCertManager(peer.ActiveTransport).RenewSessionEntropy();

                WriteLine($"Disconnected peer {peer.Name} ({peerId})");
                OnPeerDisconnected?.Invoke(peer);
            }
        }

        private async Task NotifyPeerDisconnectedAsync(PeerInfo peer, byte[] packet, TransportType transport)
        {
            try
            {
                await SendToPeerAsync(peer, packet, transport).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException ||
                ex is InvalidOperationException && !IsStarted)
            {
                QuicPunchLog.Info($"[DISCONNECT] Could not notify peer over {transport}: {ex.Message}");
            }
            catch (Exception ex)
            {
                QuicPunchLog.Error($"[DISCONNECT] Unexpected failure notifying peer over {transport}", ex);
            }
        }

        public bool RemovePeer(Guid peerId)
        {
            EnsureStarted();
            if (_availablePeerRegistry.TryRemove(peerId, out var peer))
            {

                CancelMatchingInterrogations(peer);

                _ = CloseAllPeerSessionsAsync(peerId);
                peer.Dispose();

                // Existing peers own independent entropy clones, so rotating the
                // seed for future sessions cannot desynchronize unrelated peers.
                GetCertManager(peer.ActiveTransport).RenewSessionEntropy();

                WriteLine($"Removed peer {peer.Name} ({peerId})");
                RaisePeerDisconnected(peer);
                return true;
            }
            return false;
        }
    }
}
