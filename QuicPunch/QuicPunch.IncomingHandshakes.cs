using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace QuicPunch
{
    // Bounded state for handshakes and challenges started by other peers.
    public partial class QuicPunch
    {
        internal readonly ConcurrentDictionary<Guid, IncomingHandshakeWorker> _activeIncomingWorkers = new();
        internal readonly object HandshakeCoordinationLock = new();

        internal bool TryRegisterIncomingWorker(IncomingHandshakeWorker worker)
        {
            if (LifecycleState != QuicPunchLifecycleState.Started || CancellationSource == null || CancellationSource.IsCancellationRequested)
                return false;

            return _activeIncomingWorkers.TryAdd(worker.ConnectionGuid, worker);
        }

        internal void UnregisterIncomingWorker(Guid connectionGuid)
        {
            _activeIncomingWorkers.TryRemove(connectionGuid, out _);
        }
        internal readonly ConcurrentDictionary<Guid, long> LastSeenDisconnectTicks = new();
        public int MaxIncomingHandshakeSessions { get; set; } = 1000;
        public TimeSpan HandshakePendingTtl { get; set; } = TimeSpan.FromSeconds(45);
        public TimeSpan HandshakeCompletedTtl { get; set; } = TimeSpan.FromSeconds(90);
        public TimeSpan HandshakeRejectedTtl { get; set; } = TimeSpan.FromSeconds(30);

        internal readonly ConcurrentDictionary<Guid, IncomingHandshakeSession> IncomingHandshakeSessions = new();
        private readonly object _incomingHandshakeSessionsLock = new();

        internal IncomingHandshakeSession? GetOrAddIncomingHandshakeSession(Guid guid, Guid peerId, Guid protocolId, TransportType transport = TransportType.Wan)
        {
            lock (_incomingHandshakeSessionsLock)
            {
                if (IncomingHandshakeSessions.TryGetValue(guid, out var existing))
                    return existing.PeerId == peerId && existing.ProtocolId == protocolId && existing.Transport == transport ? existing : null;

                int capacity = Math.Max(1, MaxIncomingHandshakeSessions);
                if (IncomingHandshakeSessions.Count >= capacity)
                    PruneExpiredIncomingHandshakeSessions();
                while (IncomingHandshakeSessions.Count >= capacity)
                    EvictOldestIncomingHandshakeSession();

                var newSession = new IncomingHandshakeSession(guid, peerId, protocolId) { Transport = transport };
                return IncomingHandshakeSessions.TryAdd(guid, newSession) ? newSession : IncomingHandshakeSessions[guid];
            }
        }

        private void EvictOldestIncomingHandshakeSession()
        {
            var candidate = IncomingHandshakeSessions
                .OrderBy(kvp => kvp.Value.State == HandshakeSessionState.Pending ? 1 : 0)
                .ThenBy(kvp => kvp.Value.CreatedTimestampMonotonic)
                .FirstOrDefault();

            if (candidate.Value != null)
                IncomingHandshakeSessions.TryRemove(candidate.Key, out _);
        }

        public int PruneExpiredIncomingHandshakeSessions()
        {
            return PruneExpiredIncomingHandshakeSessions(HandshakePendingTtl, HandshakeCompletedTtl, HandshakeRejectedTtl);
        }

        public int PruneExpiredIncomingHandshakeSessions(TimeSpan pendingTtl, TimeSpan completedTtl, TimeSpan rejectedTtl)
        {
            lock (_incomingHandshakeSessionsLock)
            {
                int pruned = 0;
                foreach (var kvp in IncomingHandshakeSessions)
                {
                    if (kvp.Value.IsExpired(pendingTtl, completedTtl, rejectedTtl) && IncomingHandshakeSessions.TryRemove(kvp.Key, out _))
                        pruned++;
                }
                return pruned;
            }
        }

        public void PruneExpiredIncomingHandshakeSessions(TimeSpan maxAge)
        {
            PruneExpiredIncomingHandshakeSessions(maxAge, maxAge, maxAge);
        }

        private async Task MaintenanceLoopAsync(long generation, CancellationToken token)
        {
            while (IsLifecycleWorkerCurrent(generation, token))
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                    PruneExpiredIncomingHandshakeSessions();
                    PruneExpiredChallenges(TimeSpan.FromSeconds(60));
                    PruneDiscoveredPeers();
                    PruneReceivedQuicReadyCache();
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    QuicPunchLog.Error("[QuicPunch] Error in maintenance loop", ex);
                }
            }
        }

        internal sealed class PendingChallenge : IDisposable
        {
            public byte[] Nonce { get; }
            public long CreatedTimestampMonotonic { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
            public IPEndPoint? TargetEndPoint { get; }
            public byte[]? ExpectedCertHash { get; }
            public string? RouteProbeId { get; }
            private PeerInfo? _entropySnapshot;
            private readonly byte[]? _controlNonce;

            public PendingChallenge(
                byte[] nonce,
                IPEndPoint? targetEndPoint = null,
                byte[]? localSessionNonce = null,
                ECDiffieHellman? localEphemeralEcdh = null,
                byte[]? expectedCertHash = null,
                string? routeProbeId = null)
            {
                Nonce = nonce;
                TargetEndPoint = targetEndPoint;
                ExpectedCertHash = expectedCertHash == null ? null : (byte[])expectedCertHash.Clone();
                RouteProbeId = routeProbeId;

                if (localSessionNonce is { Length: 32 } && localEphemeralEcdh == null) _controlNonce = localSessionNonce.ToArray();
                if (localSessionNonce is { Length: 32 } && localEphemeralEcdh != null)
                {
                    _entropySnapshot = new PeerInfo();
                    _entropySnapshot.SetLocalEntropy(localSessionNonce, localEphemeralEcdh);
                }
            }

            public bool IsExpired(TimeSpan timeout)
            {
                return System.Diagnostics.Stopwatch.GetElapsedTime(CreatedTimestampMonotonic) > timeout;
            }

            public void ApplyLocalEntropy(PeerInfo peer)
            {
                if (_controlNonce != null) peer.LocalSessionNonce = _controlNonce.ToArray();
                _entropySnapshot?.CopyLocalEntropyTo(peer);
            }

            public void Dispose()
            {
                try { _entropySnapshot?.Dispose(); } catch { }
                _entropySnapshot = null;
            }
        }

        internal readonly ConcurrentDictionary<string, PendingChallenge> _pendingChallenges = new();

        public byte[] CreatePendingChallenge(
            IPEndPoint? target = null,
            byte[]? localSessionNonce = null,
            ECDiffieHellman? localEphemeralEcdh = null,
            byte[]? expectedCertHash = null,
            string? routeProbeId = null)
        {
            var nonce = RandomNumberGenerator.GetBytes(24);
            var key = Convert.ToBase64String(nonce);
            _pendingChallenges[key] = new PendingChallenge(nonce, target, localSessionNonce, localEphemeralEcdh, expectedCertHash, routeProbeId);
            return nonce;
        }

        internal PendingChallenge? ConsumePendingChallenge(byte[] nonce)
        {
            if (nonce == null || nonce.Length != 24)
                return null;

            var key = Convert.ToBase64String(nonce);
            if (!_pendingChallenges.TryRemove(key, out var challenge))
                return null;

            if (challenge.IsExpired(TimeSpan.FromSeconds(30)))
            {
                challenge.Dispose();
                return null;
            }

            return challenge;
        }

        public void PruneExpiredChallenges(TimeSpan maxAge)
        {
            foreach (var kvp in _pendingChallenges)
            {
                if (kvp.Value.IsExpired(maxAge) && _pendingChallenges.TryRemove(kvp.Key, out var removed))
                {
                    removed.Dispose();
                }
            }
        }

        internal bool TryGetActiveOutboundNegotiation(Guid peerId, Guid protocolId, out OutboundNegotiation? negotiation) =>
            _activeOutboundNegotiations.TryGetValue((peerId, protocolId), out negotiation);
    }
}
