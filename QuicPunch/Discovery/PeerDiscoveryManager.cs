using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QuicPunch.Helpers;
using static QuicPunch.QuicPunchStructures;
using static QuicPunch.QuicPunch;

namespace QuicPunch.Discovery
{
    /// <summary>
    /// Autonomous coordinator managing Nostr decentralized signaling (WAN and Tor),
    /// local LAN multicast discovery beaconing, and the discovered peer table.
    /// </summary>
    public sealed partial class PeerDiscoveryManager : IDisposable
    {
        public const int DefaultLanDiscoveryPort = 7227;
        public const string DefaultLanDiscoveryMulticast = "239.255.72.27";

        private const int MaxNostrCandidateCount = 256;
        private const string PoolCandidate = "pool:"; // Counted apart: strangers cannot leave pools without room.
        private static readonly TimeSpan NostrCandidateCooldown = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan NostrCandidateTtl = TimeSpan.FromMinutes(3);

        private readonly IPeerDiscoveryContext _context;
        private readonly object _nostrCandidateLock = new();
        private readonly Dictionary<string, long> _nostrCandidates = new(StringComparer.Ordinal);

        private readonly SemaphoreSlim _nostrLifecycleLock = new(1, 1);
        private readonly SemaphoreSlim _torNostrLifecycleLock = new(1, 1);

        private bool _isDisposed;

        public ConcurrentDictionary<string, DiscoveredPeerInfo> DiscoveredPeers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool WanNostrDiscoveryEnabled { get; set; } = false;
        public bool TorNostrDiscoveryEnabled { get; set; } = false;

        public bool NostrDiscoveryEnabled
        {
            get => WanNostrDiscoveryEnabled;
            set => WanNostrDiscoveryEnabled = value;
        }

        public NostrDiscovery? WanNostrDiscovery { get; private set; }
        public NostrDiscovery? TorNostrDiscovery { get; private set; }
        public NostrDiscovery? NostrDiscovery => WanNostrDiscovery;

        public string[]? NostrRelays { get; set; }
        public string[]? TorNostrRelays { get; set; }
        internal TimeSpan NostrRelayKeepAliveInterval { get; set; } = TimeSpan.FromSeconds(10);

        public int LanDiscoveryPort { get; set; } = DefaultLanDiscoveryPort;

        public event EventHandler<DiscoveredPeerInfo>? PeerDiscovered;
        public event EventHandler<DiscoveredPeerInfo>? PeerUpdated;

        public PeerDiscoveryManager(IPeerDiscoveryContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _poolStore = new(context.DiscoveryPoolsPath);
        }

        #region Discovered Peer Registry

        internal bool IsSelfOrLocalMachine(PeerInfo peer, bool isTor, string? nostrAuthorPubKey = null, bool identityOnly = false)
        {
            if (!string.IsNullOrEmpty(nostrAuthorPubKey))
            {
                if (!string.IsNullOrEmpty(_context.WanNostrPublicKeyHex) && string.Equals(nostrAuthorPubKey, _context.WanNostrPublicKeyHex, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrEmpty(_context.TorNostrPublicKeyHex) && string.Equals(nostrAuthorPubKey, _context.TorNostrPublicKeyHex, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            if (peer.TryGetCertificateHash(out var peerHash))
            {
                if (_context.LocalWanCertHash != null && CryptographicOperations.FixedTimeEquals(peerHash, _context.LocalWanCertHash))
                    return true;
                if (_context.LocalTorCertHash != null && CryptographicOperations.FixedTimeEquals(peerHash, _context.LocalTorCertHash))
                    return true;
            }

            if (identityOnly) return false;

            if (!isTor)
            {
                var localIps = Utilities.GetValidLocalIPAddresses();
                var localPeer = _context.LocalWanPeer;

                // 1. If peer's port matches our local bound port and shares any IP address:
                if (Utilities.HasExactAdvertisedPort(peer.ConnectionFlags, peer.PortArray, _context.LocalBoundPort))
                {
                    if (peer.Addresses != null && (localIps.Any(a => peer.Addresses.Contains(a)) || (localPeer?.Addresses != null && peer.Addresses.Intersect(localPeer.Addresses).Any())))
                        return true;
                }

                // 2. If node name matches and it shares any IP address:
                bool nameMatches = !string.IsNullOrWhiteSpace(localPeer?.Name) && !string.IsNullOrWhiteSpace(peer.Name) &&
                    string.Equals(localPeer.Name, peer.Name, StringComparison.OrdinalIgnoreCase);

                if (nameMatches)
                {
                    if (peer.Addresses != null && localIps.Any(a => peer.Addresses.Contains(a)))
                        return true;

                    if (peer.Addresses != null && localPeer?.Addresses != null && peer.Addresses.Intersect(localPeer.Addresses).Any())
                        return true;
                }

                // 3. If all peer addresses are local/loopback IPs and port matches our local bound port:
                if (peer.Addresses != null && peer.Addresses.Length > 0 && peer.Addresses.All(a => localIps.Contains(a) || IPAddress.IsLoopback(a)))
                {
                    if (Utilities.HasExactAdvertisedPort(peer.ConnectionFlags, peer.PortArray, _context.LocalBoundPort))
                        return true;
                }
            }
            else
            {
                var localTorPeer = _context.LocalTorPeer;
                if (!string.IsNullOrEmpty(localTorPeer?.OnionAddress) && !string.IsNullOrEmpty(peer.OnionAddress) &&
                    string.Equals(localTorPeer.OnionAddress, peer.OnionAddress, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public void RecordDiscoveredPeer(PeerInfo peer, string token, string source = "Nostr", DateTime? announcedAtUtc = null)
        {
            if (peer == null || !peer.TryGetCertificateHash(out var hash))
                return;

            if (IsSelfOrLocalMachine(peer, peer.NetworkType == NetworkType.Tor, peer.NostrPubKey))
                return;

            string certHashB64 = Convert.ToBase64String(hash);
            string hexKey = Convert.ToHexString(hash);

            string resolvedName = !string.IsNullOrWhiteSpace(peer.Name) ? peer.Name : "";
            if (string.IsNullOrWhiteSpace(resolvedName) && _context.PeerStore != null &&
                _context.PeerStore.TryGet(hash, out var sp) && !string.IsNullOrWhiteSpace(sp?.Name))
            {
                resolvedName = sp.Name;
            }

            if (string.IsNullOrWhiteSpace(resolvedName))
            {
                if (_context.TryGetActivePeer(hash, out var avail) && !string.IsNullOrWhiteSpace(avail?.Name))
                    resolvedName = avail.Name;
            }

            if (string.IsNullOrWhiteSpace(resolvedName))
            {
                var act = _context.GetActiveInterrogations()
                    .FirstOrDefault(s => s.Peer.TryGetCertificateHash(out var h) && CryptographicOperations.FixedTimeEquals(h, hash));
                if (act != null && !string.IsNullOrWhiteSpace(act.Peer.Name) &&
                    act.Peer.Name != "Saved Peer" && act.Peer.Name != "Peer" && act.Peer.Name != "Unknown")
                {
                    resolvedName = act.Peer.Name;
                }
            }

            if (!string.IsNullOrWhiteSpace(resolvedName))
                peer.Name = resolvedName;

            var info = new DiscoveredPeerInfo
            {
                Id = peer.Id != Guid.Empty ? peer.Id.ToString() : hexKey[..16],
                Name = !string.IsNullOrWhiteSpace(resolvedName) ? resolvedName : "Discovered Peer",
                Token = token,
                CertHash = hash,
                CertHashBase64 = certHashB64,
                Addresses = peer.Addresses?.Select(a => a.ToString()).ToArray() ?? Array.Empty<string>(),
                OnionAddress = peer.OnionAddress ?? "",
                PortArray = peer.PortArray,
                PreferredPort = peer.PreferredPort,
                NetworkType = peer.NetworkType,
                ConnectionFlags = peer.ConnectionFlags != null ? new ConnectionFlags(peer.ConnectionFlags.RawValue) : new ConnectionFlags(),
                NostrPubKey = peer.NostrPubKey,
                Source = source,
                DiscoveredAt = DateTime.UtcNow,
                LastSeen = DateTime.UtcNow,
                LastNostrAnnouncementUtc = peer.IsCertVerified ? announcedAtUtc : null,
                WanRouteRevision = peer.WanRouteRevision,
                WanCandidates = peer.WanCandidates,
                IsCertVerified = peer.IsCertVerified,
                CertPublicKey = peer.CertPublicKey,
                CertPublicKeyBase64 = peer.CertPublicKey != null ? Convert.ToBase64String(peer.CertPublicKey) : null
            };

            bool isNew = false;
            DiscoveredPeers.AddOrUpdate(hexKey,
                _ =>
                {
                    isNew = true;
                    return info;
                },
                (_, existing) =>
                {
                    existing.Token = token;
                    existing.WanRouteRevision = Math.Max(existing.WanRouteRevision, peer.WanRouteRevision);
                    if (peer.WanCandidates != null)
                        existing.WanCandidates = peer.WanCandidates;
                    existing.LastSeen = DateTime.UtcNow;
                    if (peer.IsCertVerified && announcedAtUtc is { } announced)
                        existing.ObserveNostrAnnouncement(announced);
                    if (!string.IsNullOrWhiteSpace(resolvedName) && resolvedName != "Discovered Peer")
                        existing.Name = resolvedName;
                    else if (!string.IsNullOrWhiteSpace(peer.Name) && peer.Name != "Discovered Peer")
                        existing.Name = peer.Name;

                    if (peer.Addresses != null && peer.Addresses.Length > 0)
                        existing.Addresses = peer.Addresses.Select(a => a.ToString()).ToArray();

                    if (!string.IsNullOrWhiteSpace(peer.OnionAddress))
                        existing.OnionAddress = peer.OnionAddress;

                    if (!string.IsNullOrWhiteSpace(peer.NostrPubKey))
                        existing.NostrPubKey = peer.NostrPubKey;

                    existing.PortArray = peer.PortArray;
                    existing.PreferredPort = peer.PreferredPort;
                    existing.NetworkType = peer.NetworkType;
                    if (peer.ConnectionFlags != null)
                        existing.ConnectionFlags = new ConnectionFlags(peer.ConnectionFlags.RawValue);
                    existing.Source = source;
                    existing.IsCertVerified = peer.IsCertVerified;

                    if (peer.CertPublicKey != null)
                    {
                        existing.CertPublicKey = peer.CertPublicKey;
                        existing.CertPublicKeyBase64 = Convert.ToBase64String(peer.CertPublicKey);
                    }

                    return existing;
                });

            if (isNew)
                PeerDiscovered?.Invoke(this, info);
            else
                PeerUpdated?.Invoke(this, info);

            PruneStaleDiscoveredPeers();
        }

        // The node changed room. The cooldowns go too, so that going back finds everyone at once.
        internal void ForgetDiscovered()
        {
            lock (_nostrCandidateLock) _nostrCandidates.Clear();
            DiscoveredPeers.Clear();
        }

        public void PruneStaleDiscoveredPeers(TimeSpan? maxAge = null) =>
            PruneStaleDiscoveredPeersWithLocalAddresses(Utilities.GetValidLocalIPAddresses(), maxAge);

        internal void PruneStaleDiscoveredPeersWithLocalAddresses(IReadOnlyCollection<IPAddress> localIps, TimeSpan? maxAge = null)
        {
            var age = maxAge ?? TimeSpan.FromMinutes(5);
            var cutoff = DateTime.UtcNow - age;
            var localWanHash = _context.LocalWanCertHash;
            var localTorHash = _context.LocalTorCertHash;
            var localName = _context.LocalWanPeer?.Name;
            var localPeerAddrs = _context.LocalWanPeer?.Addresses;
            var wanNostrPub = _context.WanNostrPublicKeyHex;
            var torNostrPub = _context.TorNostrPublicKeyHex;
            var boundPort = _context.LocalBoundPort;

            foreach (var kv in DiscoveredPeers)
            {
                bool isSelf = false;
                if (!string.IsNullOrEmpty(kv.Value.NostrPubKey))
                {
                    if (!string.IsNullOrEmpty(wanNostrPub) && string.Equals(kv.Value.NostrPubKey, wanNostrPub, StringComparison.OrdinalIgnoreCase)) isSelf = true;
                    if (!string.IsNullOrEmpty(torNostrPub) && string.Equals(kv.Value.NostrPubKey, torNostrPub, StringComparison.OrdinalIgnoreCase)) isSelf = true;
                }

                if (!isSelf && kv.Value.CertHash != null)
                {
                    if (localWanHash != null && CryptographicOperations.FixedTimeEquals(kv.Value.CertHash, localWanHash)) isSelf = true;
                    if (localTorHash != null && CryptographicOperations.FixedTimeEquals(kv.Value.CertHash, localTorHash)) isSelf = true;
                }

                if (!isSelf)
                {
                    if (kv.Value.NetworkType != NetworkType.Tor)
                    {
                        var parsed = kv.Value.Addresses?.Select(a => IPAddress.TryParse(a, out var ip) ? ip : null).Where(a => a != null && !IPAddress.IsLoopback(a)).Cast<IPAddress>().ToList() ?? new List<IPAddress>();

                        if (Utilities.HasExactAdvertisedPort(kv.Value.ConnectionFlags, kv.Value.PortArray, boundPort))
                        {
                            if (parsed.Any(a => localIps.Contains(a)) || (localPeerAddrs != null && parsed.Any(a => localPeerAddrs.Contains(a))))
                                isSelf = true;
                        }

                        if (!isSelf)
                        {
                            bool nameMatches = !string.IsNullOrWhiteSpace(localName) && !string.IsNullOrWhiteSpace(kv.Value.Name) &&
                                string.Equals(localName, kv.Value.Name, StringComparison.OrdinalIgnoreCase);

                            if (nameMatches && parsed.Count > 0)
                            {
                                if (parsed.Any(a => localIps.Contains(a)) || (localPeerAddrs != null && parsed.Any(a => localPeerAddrs.Contains(a))))
                                    isSelf = true;
                            }
                        }

                        if (!isSelf && parsed.Count > 0 && parsed.All(a => localIps.Contains(a)))
                        {
                            if (Utilities.HasExactAdvertisedPort(kv.Value.ConnectionFlags, kv.Value.PortArray, boundPort))
                                isSelf = true;
                        }
                    }
                    else
                    {
                        var localTorPeer = _context.LocalTorPeer;
                        if (!string.IsNullOrEmpty(localTorPeer?.OnionAddress) && !string.IsNullOrEmpty(kv.Value.OnionAddress) &&
                            string.Equals(localTorPeer.OnionAddress, kv.Value.OnionAddress, StringComparison.OrdinalIgnoreCase))
                        {
                            isSelf = true;
                        }
                    }
                }

                if (isSelf || kv.Value.LastSeen < cutoff)
                {
                    DiscoveredPeers.TryRemove(kv.Key, out _);
                }
            }
        }

        #endregion

        #region Nostr Discovery Lifecycle & Dynamic Controls

        public Task SetPeerDiscoveryEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
            SetWanPeerDiscoveryEnabledAsync(enabled, cancellationToken);

        public async Task SetWanPeerDiscoveryEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            WanNostrDiscoveryEnabled = enabled;

            if (!_context.IsStarted)
                return;

            await _nostrLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (enabled)
                {
                    await StartWanNostrDiscoveryCoreAsync(_context.LifecycleToken).ConfigureAwait(false);
                }
                else
                {
                    lock (_nostrCandidateLock)
                    {
                        foreach (var key in _nostrCandidates.Keys.Where(k => !k.EndsWith(":Tor", StringComparison.OrdinalIgnoreCase)).ToArray())
                            _nostrCandidates.Remove(key);
                    }

                    await StopWanNostrDiscoveryCoreAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _nostrLifecycleLock.Release();
            }
        }

        public async Task SetTorPeerDiscoveryEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            TorNostrDiscoveryEnabled = enabled;

            if (!_context.IsStarted || !_context.IsTorStarted)
                return;

            await _torNostrLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (enabled)
                {
                    await StartTorNostrDiscoveryCoreAsync(_context.LifecycleToken).ConfigureAwait(false);
                }
                else
                {
                    lock (_nostrCandidateLock)
                    {
                        foreach (var key in _nostrCandidates.Keys.Where(k => k.EndsWith(":Tor", StringComparison.OrdinalIgnoreCase)).ToArray())
                            _nostrCandidates.Remove(key);
                    }

                    await StopTorNostrDiscoveryCoreAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _torNostrLifecycleLock.Release();
            }
        }

        public async Task StartWanNostrDiscoveryAsync(CancellationToken token)
        {
            await _nostrLifecycleLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await StartWanNostrDiscoveryCoreAsync(token).ConfigureAwait(false);
            }
            finally
            {
                _nostrLifecycleLock.Release();
            }
        }

        private async Task StartWanNostrDiscoveryCoreAsync(CancellationToken token)
        {
            if (!WanNostrDiscoveryEnabled || token.IsCancellationRequested || !_context.IsStarted)
                return;

            if (WanNostrDiscovery is { IsRunning: true })
                return;

            await StopWanNostrDiscoveryCoreAsync().ConfigureAwait(false);

            byte[]? poolId = DiscoveryGroup.ForAnnouncement(_context.PoolId);
            _wanPresenceNonce = Guid.NewGuid().ToString("N");
            var discovery = new NostrDiscovery(
                poolId,
                GetWanNostrDiscoveryPayload,
                scope: "wan",
                nostrPrivateKey: _context.WanNostrPrivateKey)
            { RelayKeepAliveInterval = NostrRelayKeepAliveInterval };

            discovery.OnAnnouncementDiscovered += OnWanNostrAnnouncementDiscovered;
            WanNostrDiscovery = discovery;

            try
            {
                await discovery.StartAsync(NostrRelays, token).ConfigureAwait(false);
            }
            catch
            {
                if (ReferenceEquals(WanNostrDiscovery, discovery))
                    WanNostrDiscovery = null;
                discovery.Dispose();
                throw;
            }
        }

        public async Task StopWanNostrDiscoveryAsync()
        {
            await _nostrLifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopWanNostrDiscoveryCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _nostrLifecycleLock.Release();
            }
        }

        private async Task StopWanNostrDiscoveryCoreAsync()
        {
            var previous = WanNostrDiscovery;
            WanNostrDiscovery = null;
            if (previous == null)
                return;

            previous.OnAnnouncementDiscovered -= OnWanNostrAnnouncementDiscovered;
            try { await previous.StopAsync().ConfigureAwait(false); } catch { }
            previous.Dispose();
        }

        public Task RestartWanNostrDiscoveryAsync(CancellationToken token) => RestartWanNostrDiscoveryAsync(token, token);

        internal async Task RestartWanNostrDiscoveryAsync(CancellationToken token, CancellationToken discoveryLifetime)
        {
            await _nostrLifecycleLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await StopWanNostrDiscoveryCoreAsync().ConfigureAwait(false);
                if (WanNostrDiscoveryEnabled && _context.IsStarted && !token.IsCancellationRequested)
                    await StartWanNostrDiscoveryCoreAsync(discoveryLifetime).ConfigureAwait(false);
            }
            finally
            {
                _nostrLifecycleLock.Release();
            }
        }

        public async Task StartTorNostrDiscoveryAsync(CancellationToken token)
        {
            await _torNostrLifecycleLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await StartTorNostrDiscoveryCoreAsync(token).ConfigureAwait(false);
            }
            finally
            {
                _torNostrLifecycleLock.Release();
            }
        }

        private async Task StartTorNostrDiscoveryCoreAsync(CancellationToken token)
        {
            if (!TorNostrDiscoveryEnabled || token.IsCancellationRequested || !_context.IsStarted || !_context.IsTorStarted)
                return;

            if (TorNostrDiscovery is { IsRunning: true })
                return;

            await StopTorNostrDiscoveryCoreAsync().ConfigureAwait(false);

            byte[]? poolId = DiscoveryGroup.ForAnnouncement(_context.PoolId);
            _torPresenceNonce = Guid.NewGuid().ToString("N");
            var discovery = new NostrDiscovery(
                poolId,
                GetTorNostrDiscoveryPayload,
                scope: "tor",
                proxyProvider: _context.GetTorSocksProxy,
                nostrPrivateKey: _context.TorNostrPrivateKey)
            { RelayKeepAliveInterval = NostrRelayKeepAliveInterval };

            discovery.OnAnnouncementDiscovered += OnTorNostrAnnouncementDiscovered;
            TorNostrDiscovery = discovery;

            try
            {
                await discovery.StartAsync(TorNostrRelays ?? NostrRelays, token).ConfigureAwait(false);
            }
            catch
            {
                if (ReferenceEquals(TorNostrDiscovery, discovery))
                    TorNostrDiscovery = null;
                discovery.Dispose();
                throw;
            }
        }

        public async Task StopTorNostrDiscoveryAsync()
        {
            await _torNostrLifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopTorNostrDiscoveryCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _torNostrLifecycleLock.Release();
            }
        }

        private async Task StopTorNostrDiscoveryCoreAsync()
        {
            var previous = TorNostrDiscovery;
            TorNostrDiscovery = null;
            if (previous == null)
                return;

            previous.OnAnnouncementDiscovered -= OnTorNostrAnnouncementDiscovered;
            try { await previous.StopAsync().ConfigureAwait(false); } catch { }
            previous.Dispose();
        }

        public async Task RestartTorNostrDiscoveryAsync(CancellationToken token)
        {
            await _torNostrLifecycleLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await StopTorNostrDiscoveryCoreAsync().ConfigureAwait(false);
                if (TorNostrDiscoveryEnabled && _context.IsStarted && _context.IsTorStarted && !token.IsCancellationRequested)
                    await StartTorNostrDiscoveryCoreAsync(token).ConfigureAwait(false);
            }
            finally
            {
                _torNostrLifecycleLock.Release();
            }
        }

        public async Task StopNostrDiscoveryAsync()
        {
            await StopWanNostrDiscoveryAsync().ConfigureAwait(false);
            await StopTorNostrDiscoveryAsync().ConfigureAwait(false);
        }

        public async Task StopAllAsync()
        {
            try { await StopNostrDiscoveryAsync().ConfigureAwait(false); } catch { }
            try { await StopPoolsAsync(tor: false).ConfigureAwait(false); await StopPoolsAsync(tor: true).ConfigureAwait(false); } catch { }
            try { await StopLanDiscoveryAsync().ConfigureAwait(false); } catch { }
        }

        // One method per network, and none for both: announcing the two within seconds of each other tells whoever
        // watches the relays that the WAN and Tor identities are the same person.
        public async Task PublishWanNostrDiscoveryAsync(CancellationToken token)
        {
            QueueWanPoolAnnouncements();
            if (WanNostrDiscovery is not { IsRunning: true } discovery || token.IsCancellationRequested) return;
            try { await discovery.PublishNowAsync(token).ConfigureAwait(false); }
            catch (Exception swallowed) { QuicPunchLog.Recovered("WAN announcement not published", swallowed); }
        }

        public async Task PublishTorNostrDiscoveryAsync(CancellationToken token)
        {
            if (TorNostrDiscovery is not { IsRunning: true } discovery || token.IsCancellationRequested) return;
            try { await discovery.PublishNowAsync(token).ConfigureAwait(false); }
            catch (Exception swallowed) { QuicPunchLog.Recovered("Tor announcement not published", swallowed); }
        }

        #endregion

        #region Nostr Token Generation & Inbound Processing

        internal string? GetWanNostrDiscoveryPayload() => WanPayload(_wanPresenceNonce, _publicAnnouncement, forPool: false);

        private string? WanPayload(string presence, WanAnnouncementCache cache, bool forPool)
        {
            try
            {
                lock (_wanAnnouncementWriter)
                {
                    var (token, candidates) = _context.GetWanAnnouncementSnapshot();
                    if (string.IsNullOrEmpty(token)) return null;
                    byte[]? certPubKey = _context.WanCertPublicKey;
                    return certPubKey is { Length: > 0 }
                        ? SerializeWanAnnouncement(token, candidates, certPubKey, presence, cache, forPool)
                        : forPool ? null : token;
                }
            }
            catch (Exception ex)
            {
                QuicPunchLog.Error("[NOSTR-WAN] Cannot create the local discovery announcement", ex);
                return null;
            }
        }

        internal string? GetTorNostrDiscoveryPayload() => TorPayload(_torPresenceNonce, forPool: false);

        private string? TorPayload(string presence, bool forPool)
        {
            try
            {
                string? token = _context.GetTorToken();
                if (string.IsNullOrEmpty(token)) return null;

                string? name = _context.TorDisplayName;
                if (name == null) return null;

                byte[]? certPubKey = _context.TorCertPublicKey;
                if (certPubKey == null || certPubKey.Length == 0)
                    return forPool ? null : token;

                long issued = DateTime.UtcNow.Ticks;
                byte[] sig = _context.SignDiscovery(true, Utilities.DiscoveryStatement(token, _context.TorNostrPublicKeyHex, presence, name, true, issued));

                return JsonSerializer.Serialize(new TorAnnouncement(token, name,
                    Convert.ToBase64String(certPubKey), Convert.ToBase64String(sig), presence, issued, forPool ? _context.TorNostrPublicKeyHex : null),
                    AnnouncementJsonContext.Default.TorAnnouncement);
            }
            catch (Exception ex)
            {
                QuicPunchLog.Error("[NOSTR-TOR] Cannot create the local discovery announcement", ex);
                return null;
            }
        }

        public void ProcessWanNostrEndpointToken(string token, string? nostrPubKeyHex = null, byte[]? certPubKey = null, byte[]? signature = null)
        {
            lock (_wanAnnouncementReader)
                ProcessNostrEndpointTokenCore(token, nostrPubKeyHex, certPubKey, signature, isTor: false);
        }

        public void ProcessTorNostrEndpointToken(string token, string? nostrPubKeyHex = null, byte[]? certPubKey = null, byte[]? signature = null) =>
            ProcessNostrEndpointTokenCore(token, nostrPubKeyHex, certPubKey, signature, isTor: true);

        public void OnWanNostrEventDiscovered(string nostrPubKeyHex, string token)
            => ProcessWanNostrEvent(nostrPubKeyHex, token, null);

        private void OnWanNostrAnnouncementDiscovered(string nostrPubKeyHex, string token, DateTime announcedAtUtc)
            => ProcessWanNostrEvent(nostrPubKeyHex, token, announcedAtUtc);

        private void ProcessWanNostrEvent(string nostrPubKeyHex, string token, DateTime? announcedAtUtc, PoolSession? pool = null)
        {
            lock (_wanAnnouncementReader)
                ReadWanNostrEvent(nostrPubKeyHex, token, announcedAtUtc, pool);
        }

        private void ReadWanNostrEvent(string nostrPubKeyHex, string token, DateTime? announcedAtUtc, PoolSession? pool)
        {
            if ((pool == null && !WanNostrDiscoveryEnabled) || !_context.IsStarted || string.IsNullOrWhiteSpace(token))
                return;

            string trimmed = token.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var document = JsonDocument.Parse(trimmed);
                    byte[]? certPubKeyBytes = null;
                    byte[]? sigBytes = null;
                    string? name = null;

                    if (document.RootElement.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                    {
                        name = nameEl.GetString();
                    }

                    if (document.RootElement.TryGetProperty("certPubKey", out var cpkEl) && cpkEl.ValueKind == JsonValueKind.String)
                    {
                        string? cpkStr = cpkEl.GetString();
                        if (!string.IsNullOrWhiteSpace(cpkStr))
                        {
                            try { certPubKeyBytes = Convert.FromBase64String(cpkStr); } catch (Exception swallowed) { QuicPunchLog.Recovered("Announcement ignored: malformed certificate", swallowed); }
                        }
                    }

                    if (document.RootElement.TryGetProperty("sig", out var sigEl) && sigEl.ValueKind == JsonValueKind.String)
                    {
                        string? sigStr = sigEl.GetString();
                        if (!string.IsNullOrWhiteSpace(sigStr))
                        {
                            try { sigBytes = Convert.FromBase64String(sigStr); } catch (Exception swallowed) { QuicPunchLog.Recovered("Announcement ignored: malformed signature", swallowed); }
                        }
                    }

                    if (document.RootElement.TryGetProperty("wan", out var wanEl) && wanEl.ValueKind == JsonValueKind.String)
                    {
                        string? wan = wanEl.GetString();
                        if (!string.IsNullOrWhiteSpace(wan))
                        {
                            string? presenceNonce = document.RootElement.TryGetProperty("presence", out var presence) &&
                                presence.ValueKind == JsonValueKind.String ? presence.GetString() : null;
                            WanRouteAnnouncement? route = null;
                            if (document.RootElement.TryGetProperty("route", out var routeElement))
                            {
                                if (routeElement.ValueKind != JsonValueKind.Object) return;
                                route = routeElement.Deserialize(AnnouncementJsonContext.Default.WanRouteAnnouncement);
                                if (route == null) return;
                            }
                            ProcessNostrEndpointTokenCore(wan, nostrPubKeyHex, certPubKeyBytes, sigBytes, isTor: false,
                                advertisedName: name, presenceNonce: presenceNonce, announcedAtUtc: announcedAtUtc, wanRoute: route,
                                mail: document.RootElement.TryGetProperty("mail", out var mail) && mail.ValueKind == JsonValueKind.String ? mail.GetString() : null, pool: pool);
                            return;
                        }
                    }
                }
                catch (JsonException) { return; }
            }

            ProcessNostrEndpointTokenCore(trimmed, nostrPubKeyHex, null, null, isTor: false, announcedAtUtc: announcedAtUtc, pool: pool);
        }

        public void OnTorNostrEventDiscovered(string nostrPubKeyHex, string token)
            => ProcessTorNostrEvent(nostrPubKeyHex, token, null);

        private void OnTorNostrAnnouncementDiscovered(string nostrPubKeyHex, string token, DateTime announcedAtUtc)
            => ProcessTorNostrEvent(nostrPubKeyHex, token, announcedAtUtc);

        private void ProcessTorNostrEvent(string nostrPubKeyHex, string token, DateTime? announcedAtUtc, PoolSession? pool = null)
        {
            if ((pool == null && !TorNostrDiscoveryEnabled) || !_context.IsStarted || string.IsNullOrWhiteSpace(token))
                return;

            string trimmed = token.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var document = JsonDocument.Parse(trimmed);
                    byte[]? certPubKeyBytes = null;
                    byte[]? sigBytes = null;
                    string? name = null;

                    if (document.RootElement.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                    {
                        name = nameEl.GetString();
                    }

                    if (document.RootElement.TryGetProperty("certPubKey", out var cpkEl) && cpkEl.ValueKind == JsonValueKind.String)
                    {
                        string? cpkStr = cpkEl.GetString();
                        if (!string.IsNullOrWhiteSpace(cpkStr))
                        {
                            try { certPubKeyBytes = Convert.FromBase64String(cpkStr); } catch (Exception swallowed) { QuicPunchLog.Recovered("Announcement ignored: malformed certificate", swallowed); }
                        }
                    }

                    if (document.RootElement.TryGetProperty("sig", out var sigEl) && sigEl.ValueKind == JsonValueKind.String)
                    {
                        string? sigStr = sigEl.GetString();
                        if (!string.IsNullOrWhiteSpace(sigStr))
                        {
                            try { sigBytes = Convert.FromBase64String(sigStr); } catch (Exception swallowed) { QuicPunchLog.Recovered("Announcement ignored: malformed signature", swallowed); }
                        }
                    }

                    if (document.RootElement.TryGetProperty("tor", out var torEl) && torEl.ValueKind == JsonValueKind.String)
                    {
                        string? tor = torEl.GetString();
                        if (!string.IsNullOrWhiteSpace(tor))
                        {
                            ProcessNostrEndpointTokenCore(tor, nostrPubKeyHex, certPubKeyBytes, sigBytes, isTor: true, advertisedName: name, presenceNonce: document.RootElement.TryGetProperty("presence", out var presence) && presence.ValueKind == JsonValueKind.String ? presence.GetString() : null, announcedAtUtc: announcedAtUtc,
                                issued: document.RootElement.TryGetProperty("issued",out var stamp) && stamp.ValueKind == JsonValueKind.Number && stamp.TryGetInt64(out long value) ? value : 0, pool: pool);
                            return;
                        }
                    }
                }
                catch (JsonException) { return; }
            }

            ProcessNostrEndpointTokenCore(trimmed, nostrPubKeyHex, null, null, isTor: true, announcedAtUtc: announcedAtUtc, pool: pool);
        }

        private void ProcessNostrEndpointTokenCore(string token, string? nostrPubKeyHex, byte[]? certPubKey, byte[]? signature, bool isTor, string? advertisedName = null, string? presenceNonce = null, DateTime? announcedAtUtc = null, WanRouteAnnouncement? wanRoute = null, string? mail = null, long issued = 0, PoolSession? pool = null)
        {
            string tag = isTor ? "[NOSTR-TOR]" : "[NOSTR-WAN]";
            try
            {
                var peer = Utilities.DecodeEndpointToken(token);
                if (isTor ? peer.NetworkType != NetworkType.Tor : peer.NetworkType == NetworkType.Tor)
                {
                    peer.Dispose();
                    return;
                }

                if (!peer.TryGetCertificateHash(out var peerHash))
                {
                    peer.Dispose();
                    return;
                }

                if (!string.IsNullOrWhiteSpace(advertisedName) && string.IsNullOrWhiteSpace(peer.Name))
                {
                    peer.Name = advertisedName;
                }

                if (!string.IsNullOrEmpty(nostrPubKeyHex))
                {
                    peer.NostrPubKey = nostrPubKeyHex;
                }

                if (certPubKey != null && certPubKey.Length > 0 && signature != null && signature.Length > 0)
                {
                    if (!isTor) issued = wanRoute?.revision ?? 0;
                    bool timely = issued >= DateTime.UtcNow.AddMinutes(-5).Ticks && issued <= DateTime.UtcNow.AddMinutes(2).Ticks;
                    if ((timely || (issued==0 && announcedAtUtc==null && presenceNonce==null)) &&
                        _context.AcceptDevice(isTor,peerHash,certPubKey) &&
                        PqIdentity.Verify(certPubKey, Utilities.DiscoveryStatement(token, nostrPubKeyHex, presenceNonce, advertisedName, isTor, issued, mail), signature))
                    {
                        peer.IsCertVerified = true;
                        peer.CertPublicKey = certPubKey;
                    }
                    else
                    {
                        QuicPunchLog.Info($"{tag} REJECTED token for {peer.Name ?? Convert.ToHexString(peerHash)[..8]}: certificate public key does not match token hash or signature.");
                        peer.Dispose();
                        return;
                    }
                }

                if (IsSelfOrLocalMachine(peer, isTor, nostrPubKeyHex, identityOnly: peer.IsCertVerified) ||
                    (pool != null && !peer.IsCertVerified))
                {
                    peer.Dispose();
                    return;
                }

                if (_context.IsTrustedPeer(peerHash) && !peer.IsCertVerified)
                {
                    QuicPunchLog.Info($"{tag} Ignored unsigned token for trusted peer {peer.Name ?? Convert.ToHexString(peerHash)[..8]}.");
                    peer.Dispose();
                    return;
                }

                // If this peer is already saved in PeerStore, verify the Nostr author key before applying cooldowns
                if (_context.PeerStore != null && _context.PeerStore.TryGet(peerHash, out var savedPeer) && savedPeer != null)
                {
                    if (!string.IsNullOrEmpty(savedPeer.NostrPubKey) && !string.IsNullOrEmpty(nostrPubKeyHex))
                    {
                        if (!string.Equals(savedPeer.NostrPubKey, nostrPubKeyHex, StringComparison.OrdinalIgnoreCase))
                        {
                            QuicPunchLog.Info($"{tag} REJECTED spoofed token for saved peer {savedPeer.Name ?? Convert.ToHexString(peerHash)[..8]}: author {nostrPubKeyHex[..8]} != registered {savedPeer.NostrPubKey[..8]}");
                            peer.Dispose();
                            return;
                        }
                    }
                }

                string hexKey = Convert.ToHexString(peerHash);
                if (pool != null) ObservePoolMember(pool, hexKey, peer, peerHash);
                string source = pool != null ? "Pool" : isTor ? "Nostr (Tor)" : "Nostr (WAN)";
                DiscoveredPeers.TryGetValue(hexKey, out var existingDp);
                PeerStore.SavedPeer? savedPeerToUpdate = null;
                _context.PeerStore?.TryGet(peerHash, out savedPeerToUpdate);
                bool repeatedWanRevision = false;
                if (!isTor)
                {
                    if (wanRoute != null && (!peer.IsCertVerified || certPubKey == null ||
                        !TryApplyWanRoute(peer, token, nostrPubKeyHex, presenceNonce, certPubKey, wanRoute)))
                    {
                        peer.Dispose();
                        return;
                    }

                    long latestRevision = Math.Max(existingDp?.WanRouteRevision ?? 0, savedPeerToUpdate?.WanRouteRevision ?? 0);
                    if (peer.WanRouteRevision < latestRevision ||
                        (peer.WanRouteRevision == 0 && announcedAtUtc < existingDp?.LastNostrAnnouncementUtc))
                    {
                        peer.Dispose();
                        return;
                    }
                    if (wanRoute != null && certPubKey != null && nostrPubKeyHex is { Length: 64 } && mail is { Length: > 0 and < 12000 })
                    {
                        byte[] recipient = Convert.FromBase64String(mail);
                        if (PqNative.CheckMail(certPubKey,certPubKey.Length,recipient,recipient.Length) == 1)
                            _context.ObserveMailCredential(nostrPubKeyHex,peerHash,certPubKey,recipient,peer.WanRouteRevision);
                    }
                    repeatedWanRevision = latestRevision > 0 && latestRevision == peer.WanRouteRevision;
                }
                string candidateKey = (pool != null ? PoolCandidate : "") + (string.IsNullOrEmpty(nostrPubKeyHex) ? hexKey : nostrPubKeyHex) + ":" +
                    (isTor ? "Tor" : peer.NetworkType.ToString()) + (peer.IsCertVerified ? ":verified" : ":unsigned");

                // A signed token proves that the advertised endpoints belong to this certificate.
                // Unsigned announcements remain visible in discovery but must not change the saved address book.
                bool trustedAndVerified = peer.IsCertVerified && _context.IsTrustedPeer(peerHash);
                string? nostrKeyToSave = nostrPubKeyHex;
                if (_context.PeerStore != null && savedPeerToUpdate != null)
                {
                    if (!string.IsNullOrWhiteSpace(savedPeerToUpdate.Name))
                        peer.Name = savedPeerToUpdate.Name;
                    nostrKeyToSave = savedPeerToUpdate.NostrPubKey ?? nostrPubKeyHex;
                    if (peer.IsCertVerified)
                        _context.PeerStore.AddOrUpdate(peer, autoConnect: savedPeerToUpdate.AutoConnect, save: true, nostrPubKey: nostrKeyToSave);
                }
                else if (trustedAndVerified && _context.PeerStore != null)
                {
                    _context.PeerStore.AddOrUpdate(peer, autoConnect: true, save: true, nostrPubKey: nostrKeyToSave);
                }

                bool presenceChanged = trustedAndVerified && pool == null && _presenceGate.Observe((isTor ? "tor:" : "wan:") + hexKey, presenceNonce);
                if (presenceChanged) SchedulePresenceReply(isTor);
                if (pool?.Presence.Observe(hexKey, presenceNonce) == true)
                {
                    // Relays keep nothing, so a member that has just arrived only knows us if we answer in the pool.
                    QueuePoolAnnouncement(pool, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(1500));
                    presenceChanged = trustedAndVerified;
                }
                bool endpointsChanged = peer.IsCertVerified && savedPeerToUpdate != null && (isTor
                    ? !string.Equals(savedPeerToUpdate.OnionAddress, peer.OnionAddress, StringComparison.OrdinalIgnoreCase) ||
                      !savedPeerToUpdate.PortArray.SequenceEqual(peer.PortArray ?? [])
                    : !new HashSet<IPAddress>(savedPeerToUpdate.Addresses).SetEquals(peer.Addresses ?? []) ||
                      !savedPeerToUpdate.PortArray.SequenceEqual(peer.PortArray ?? []) || savedPeerToUpdate.PreferredPort != peer.PreferredPort ||
                      !(savedPeerToUpdate.WanCandidates ?? []).SequenceEqual(peer.WanCandidates ?? []));
                if (existingDp != null)
                {
                    if (peer.IsCertVerified) existingDp.LastSeen = DateTime.UtcNow;
                    if (!isTor)
                    {
                        var existingIps = new HashSet<string>(existingDp.Addresses ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
                        var newIps = new HashSet<string>(peer.Addresses?.Select(a => a.ToString()) ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
                        endpointsChanged |= !existingIps.SetEquals(newIps) || !(existingDp.PortArray ?? []).SequenceEqual(peer.PortArray ?? []) ||
                            existingDp.PreferredPort != peer.PreferredPort ||
                            !(existingDp.WanCandidates ?? []).SequenceEqual(peer.WanCandidates ?? []);
                    }
                    else
                    {
                        endpointsChanged |= !string.Equals(existingDp.OnionAddress, peer.OnionAddress, StringComparison.OrdinalIgnoreCase) ||
                                           !(existingDp.PortArray ?? []).SequenceEqual(peer.PortArray ?? []);
                    }
                }

                var activeInterrogations = _context.GetActiveInterrogations()
                    .Where(session =>
                        (session.Peer.TryGetCertificateHash(out var sHash) && CryptographicOperations.FixedTimeEquals(sHash, peerHash)) ||
                        (savedPeerToUpdate != null && session.Peer.TryGetCertificateHash(out var sHash2) && CryptographicOperations.FixedTimeEquals(sHash2, savedPeerToUpdate.CertHash)) ||
                        (isTor && !string.IsNullOrEmpty(session.Peer.OnionAddress) && string.Equals(session.Peer.OnionAddress, peer.OnionAddress, StringComparison.OrdinalIgnoreCase)) ||
                        Utilities.PeerTargetsMatch(session.Peer, peer))
                    .ToList();

                bool wasConnecting = activeInterrogations.Count > 0;
                bool interrogationEndpointsDiffer = false;
                if (wasConnecting)
                {
                    foreach (var s in activeInterrogations)
                    {
                        if (!isTor)
                        {
                            var sIps = new HashSet<IPAddress>(s.Peer.Addresses ?? Array.Empty<IPAddress>());
                            var newIps = new HashSet<IPAddress>(peer.Addresses ?? Array.Empty<IPAddress>());
                            if (!sIps.SetEquals(newIps) || !(s.Peer.PortArray ?? []).SequenceEqual(peer.PortArray ?? []) ||
                                s.Peer.PreferredPort != peer.PreferredPort ||
                                !(s.Peer.WanCandidates ?? []).SequenceEqual(peer.WanCandidates ?? []))
                            {
                                interrogationEndpointsDiffer = true;
                                endpointsChanged = true;
                            }
                        }
                        else
                        {
                            if (!string.Equals(s.Peer.OnionAddress, peer.OnionAddress, StringComparison.OrdinalIgnoreCase) ||
                                !(s.Peer.PortArray ?? []).SequenceEqual(peer.PortArray ?? []))
                            {
                                interrogationEndpointsDiffer = true;
                                endpointsChanged = true;
                            }
                        }
                    }
                }

                if (!_context.TryGetActivePeer(peerHash, out var activePeer) && savedPeerToUpdate?.CertHash != null)
                {
                    _context.TryGetActivePeer(savedPeerToUpdate.CertHash, out activePeer);
                }

                if (activePeer != null && peer.IsCertVerified)
                {
                    // Refresh the connection target even when an identical announcement is throttled.
                    endpointsChanged |= isTor
                        ? !string.Equals(activePeer.OnionAddress, peer.OnionAddress, StringComparison.OrdinalIgnoreCase) ||
                          !(activePeer.PortArray ?? []).SequenceEqual(peer.PortArray ?? [])
                        : !new HashSet<IPAddress>(activePeer.Addresses ?? []).SetEquals(peer.Addresses ?? []) ||
                          !(activePeer.PortArray ?? []).SequenceEqual(peer.PortArray ?? []) || activePeer.PreferredPort != peer.PreferredPort ||
                          !(activePeer.WanCandidates ?? []).SequenceEqual(peer.WanCandidates ?? []);
                    if (!isTor)
                    {
                        if (peer.Addresses != null && peer.Addresses.Length > 0)
                            activePeer.Addresses = peer.Addresses;
                        activePeer.WanCandidates = peer.WanCandidates;
                        activePeer.WanRouteRevision = peer.WanRouteRevision;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(peer.OnionAddress))
                            activePeer.OnionAddress = peer.OnionAddress;
                    }
                    if (peer.PortArray != null)
                        activePeer.PortArray = peer.PortArray;
                    activePeer.PreferredPort = peer.PreferredPort;
                    activePeer.ConnectionFlags = new ConnectionFlags(peer.ConnectionFlags.RawValue);
                    activePeer.NetworkType = peer.NetworkType;
                    if (!string.IsNullOrEmpty(nostrKeyToSave))
                        activePeer.NostrPubKey = nostrKeyToSave;
                    activePeer.IsCertVerified = peer.IsCertVerified;
                    if (peer.CertPublicKey != null)
                        activePeer.CertPublicKey = peer.CertPublicKey;
                    if (!string.IsNullOrWhiteSpace(peer.Name))
                        activePeer.Name = peer.Name;
                }

                // Verified state is authoritative independently of the reconnect rate limit.
                if (peer.IsCertVerified && existingDp != null)
                    RecordDiscoveredPeer(peer, token, source, announcedAtUtc);

                bool isConnectedAndHealthy = activePeer != null && activePeer.HasCertificate &&
                    activePeer.ActiveEndPoint != null && activePeer.IsAvailableAndResponsive();
                // The presence of a pool also changes every day: that is no reason to touch a connection that works.
                if (pool != null && isConnectedAndHealthy) presenceChanged = false;

                if (repeatedWanRevision)
                {
                    endpointsChanged = false;
                    interrogationEndpointsDiffer = false;
                }

                long now = Stopwatch.GetTimestamp();
                lock (_nostrCandidateLock)
                {
                    foreach (var stale in _nostrCandidates
                        .Where(kvp => Stopwatch.GetElapsedTime(kvp.Value, now) > NostrCandidateTtl)
                        .Select(kvp => kvp.Key)
                        .ToArray())
                    {
                        _nostrCandidates.Remove(stale);
                    }

                    if (!endpointsChanged && !presenceChanged &&
                        _nostrCandidates.TryGetValue(candidateKey, out long lastSeen) &&
                        Stopwatch.GetElapsedTime(lastSeen, now) < NostrCandidateCooldown)
                    {
                        peer.Dispose();
                        return;
                    }

                    if (!_nostrCandidates.ContainsKey(candidateKey) &&
                        _nostrCandidates.Keys.Count(key => key.StartsWith(PoolCandidate, StringComparison.Ordinal) == (pool != null)) >= MaxNostrCandidateCount)
                    {
                        peer.Dispose();
                        return;
                    }

                    _nostrCandidates[candidateKey] = now;
                }

                // If this peer is currently being interrogated and changed endpoints, cancel old sessions
                if (peer.IsCertVerified && wasConnecting && interrogationEndpointsDiffer)
                {
                    foreach (var s in activeInterrogations)
                    {
                        _context.CancelInterrogation(s.Id);
                    }
                }

                // Reconnect policy:
                // Only initiate a connection if:
                // 1) Peer was connecting and changed endpoints (interrogationEndpointsDiffer == true), OR
                // 2) Peer is disconnected and NOT already connecting (!wasConnecting), and auto-connect is enabled.
                bool shouldReconnect = (presenceChanged && !wasConnecting && (savedPeerToUpdate?.AutoConnect ?? true)) ||
                                       (peer.IsCertVerified && wasConnecting && interrogationEndpointsDiffer) ||
                                        (!isTor && endpointsChanged && peer.IsCertVerified && (trustedAndVerified || _context.AutoConnectDiscoveredPeers)) ||
                                       (!isConnectedAndHealthy && !wasConnecting && (
                                           _context.AutoConnectDiscoveredPeers ||
                                           (trustedAndVerified && (savedPeerToUpdate?.AutoConnect ?? true))
                                       ));

                bool savedContactHandled = !isTor && peer.IsCertVerified && _context.IsStarted &&
                    _context.QueueSavedPeerReconnect(peer, presenceChanged || endpointsChanged);
                if (!isTor && !repeatedWanRevision && peer.WanRouteRevision > 0)
                    QuicPunchLog.Info($"[WAN RECOVERY] Accepted announcement {peer.WanRouteRevision} ({peer.WanCandidates?.Length ?? 0} public candidates).");
                if (peer.IsCertVerified)
                    _context.RecordAnnouncement(peer.Id,
                        isTor ? "Tor" : $"{peer.WanCandidates?.Length ?? 0} candidato(s) públicos");
                if (!peer.IsCertVerified || existingDp == null)
                    RecordDiscoveredPeer(peer, token, source, announcedAtUtc);
                if (shouldReconnect && _context.IsStarted && !savedContactHandled && _context.PeerStore?.IsConnectionPaused(peer.Id) != true)
                {
                    if (!isTor)
                    {
                        string reason = wasConnecting && interrogationEndpointsDiffer
                            ? "changed endpoints while connecting. Initiating connection with verified new endpoints..."
                            : "is disconnected with auto-connect enabled. Initiating connection...";
                        QuicPunchLog.Info($"{tag} Peer {peer.Name ?? hexKey[..8]} {reason}");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                if (peer.IsCertVerified && endpointsChanged)
                                    await _context.VerifyWanRouteAsync(peer, _context.LifecycleToken).ConfigureAwait(false);
                                else
                                    await _context.InterrogatePeerAsync(peer, _context.LifecycleToken).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                QuicPunchLog.Info($"{tag} Interrogation failed for {peer.Name}: {ex.Message}");
                            }
                        });
                    }
                    else if (_context.IsTorStarted && !string.IsNullOrEmpty(peer.OnionAddress))
                    {
                        string reason = wasConnecting && interrogationEndpointsDiffer
                            ? "changed onion/port while connecting. Initiating Tor connection with verified new endpoints..."
                            : "is disconnected with auto-connect enabled. Initiating Tor connection...";
                        QuicPunchLog.Info($"{tag} Peer {peer.Name ?? hexKey[..8]} {reason}");
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await _context.ConnectTorAsync(peer.OnionAddress, peer.PortArray?.Length > 0 ? peer.PortArray[0] : (ushort)443, _context.LifecycleToken).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                QuicPunchLog.Info($"{tag} Tor connection failed for {peer.Name}: {ex.Message}");
                            }
                        });
                    }
                }

                QuicPunchLog.Info($"{tag} Discovered peer: {peer.Name} ({Convert.ToHexString(peerHash)[..8]}...){(peer.IsCertVerified ? " [VERIFIED]" : "")} via {source}");
                if (savedContactHandled) peer.Dispose();
            }
            catch (Exception ex)
            {
                QuicPunchLog.Info($"{tag} Ignored invalid discovery token: {ex.Message}");
            }
        }

        #endregion

        private void ThrowIfDisposed()
        {
            if (_isDisposed)
                throw new ObjectDisposedException(nameof(PeerDiscoveryManager));
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            try { WanNostrDiscovery?.Dispose(); WanNostrDiscovery = null; } catch { }
            try { TorNostrDiscovery?.Dispose(); TorNostrDiscovery = null; } catch { }

            Interlocked.Exchange(ref _lanSockets, null)?.Close();
            DisposePools();

            _nostrLifecycleLock.Dispose();
            _torNostrLifecycleLock.Dispose();
            _lanLifecycleLock.Dispose();
        }
    }
}
