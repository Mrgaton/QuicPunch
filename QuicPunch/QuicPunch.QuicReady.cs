using QuicPunch.Helpers;
using QuicPunch.PacketHandler;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace QuicPunch
{
    // QUIC_READY: tells the client which port the accepted listener uses.
    public partial class QuicPunch
    {
        private readonly ConcurrentDictionary<Guid, (Guid PeerId, TaskCompletionSource<ushort> Tcs)> _pendingQuicReady = new();
        private readonly ConcurrentDictionary<Guid, (ushort Port, long Generation, long ReceivedAt, Guid PeerId)> _receivedQuicReady = new();
        private readonly object _quicReadyCacheLock = new();
        private const int MaxReceivedQuicReadyCache = 128;
        private static readonly TimeSpan ReceivedQuicReadyTtl = TimeSpan.FromSeconds(15);

        private bool TryTakeCachedQuicReady(Guid connectionGuid, Guid expectedPeerId, out ushort port)
        {
            port = 0;
            lock (_quicReadyCacheLock)
            {
                if (!_receivedQuicReady.TryRemove(connectionGuid, out var cached))
                    return false;

                if (cached.Generation != _lifecycleGeneration || cached.PeerId != expectedPeerId ||
                    Stopwatch.GetElapsedTime(cached.ReceivedAt) > ReceivedQuicReadyTtl)
                    return false;

                port = cached.Port;
                return true;
            }
        }

        private void CacheQuicReady(Guid connectionGuid, Guid peerId, ushort port, long generation)
        {
            lock (_quicReadyCacheLock)
            {
                foreach (var item in _receivedQuicReady.ToArray())
                {
                    if (item.Value.Generation != _lifecycleGeneration ||
                        Stopwatch.GetElapsedTime(item.Value.ReceivedAt) > ReceivedQuicReadyTtl)
                        _receivedQuicReady.TryRemove(item.Key, out _);
                }

                while (_receivedQuicReady.Count >= MaxReceivedQuicReadyCache)
                {
                    var oldest = _receivedQuicReady.OrderBy(kvp => kvp.Value.ReceivedAt).FirstOrDefault();
                    if (oldest.Key == Guid.Empty || !_receivedQuicReady.TryRemove(oldest.Key, out _))
                        break;
                }

                _receivedQuicReady[connectionGuid] = (port, generation, Stopwatch.GetTimestamp(), peerId);
            }
        }

        private void PruneReceivedQuicReadyCache()
        {
            lock (_quicReadyCacheLock)
            {
                foreach (var item in _receivedQuicReady.ToArray())
                {
                    if (item.Value.Generation != _lifecycleGeneration ||
                        Stopwatch.GetElapsedTime(item.Value.ReceivedAt) > ReceivedQuicReadyTtl)
                        _receivedQuicReady.TryRemove(item.Key, out _);
                }
            }
        }

        public async Task<ushort> WaitForQuicReadyAsync(Guid connectionGuid, Guid expectedPeerId, TimeSpan timeout, CancellationToken ct)
        {
            if (TryTakeCachedQuicReady(connectionGuid, expectedPeerId, out var cachedPort))
                return cachedPort;

            var pending = _pendingQuicReady.GetOrAdd(connectionGuid, _ =>
                (expectedPeerId, new TaskCompletionSource<ushort>(TaskCreationOptions.RunContinuationsAsynchronously)));

            if (pending.PeerId != expectedPeerId)
                throw new InvalidOperationException("QUIC_READY connection GUID is already bound to a different peer.");

            if (TryTakeCachedQuicReady(connectionGuid, expectedPeerId, out cachedPort))
            {
                _pendingQuicReady.TryRemove(connectionGuid, out _);
                return cachedPort;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            using (timeoutCts.Token.Register(() => pending.Tcs.TrySetCanceled(timeoutCts.Token)))
            {
                try
                {
                    return await pending.Tcs.Task.ConfigureAwait(false);
                }
                finally
                {
                    _pendingQuicReady.TryRemove(connectionGuid, out _);
                }
            }
        }

        public void UnregisterPendingQuicReady(Guid connectionGuid)
        {
            _pendingQuicReady.TryRemove(connectionGuid, out _);
            _receivedQuicReady.TryRemove(connectionGuid, out _);
        }

        public Task SendQuicReadyAsync(PeerInfo peer, Guid connectionGuid, ushort listeningPort, TransportType transport = TransportType.Wan) =>
            SendQuicReadyAsync(peer, connectionGuid, listeningPort, transport, LifecycleToken);

        internal async Task SendQuicReadyAsync(PeerInfo peer, Guid connectionGuid, ushort listeningPort, TransportType transport, CancellationToken token)
        {
            if (!peer.HasCertificate || !peer.IsSessionReady) throw new InvalidOperationException("Peer identity must be authenticated before preparing QUIC.");
            token.ThrowIfCancellationRequested();
            IPEndPoint? proofRoute = peer.ActiveEndPoint;
            LanClock? clock = transport == TransportType.Wan && proofRoute != null ? ReadLanClock(peer, proofRoute) : null;
            long? timestamp = clock == null ? null : clock.RemoteTicks + Stopwatch.GetElapsedTime(clock.ReceivedAt).Ticks;
            byte[] packet = PacketBuilder.BuildQuicReadyPacket(this, connectionGuid, listeningPort, transport, timestamp);
            IReadOnlyList<IPEndPoint> targets = clock != null ? [proofRoute!] : QuicPunchConnection.BuildProbeTargets(peer, null, 0);

            if (transport == TransportType.Tor)
            {
                foreach (IPEndPoint target in targets)
                    await SendResponseAsync(packet, target, transport, peer.TorChannel).ConfigureAwait(false);
                return;
            }

            // The client can connect on the punched data path even if no control datagram arrives.
            bool loggedSocketFailure = false;
            foreach (IPEndPoint target in targets)
                await TrySendReadyAsync(target).ConfigureAwait(false);

            for (int i = 0; i < 3 && IsWanStarted; i++)
            {
                await Task.Delay(25, token).ConfigureAwait(false);
                if (peer.ActiveEndPoint is { } current && (clock == null || current.Equals(proofRoute)))
                    await TrySendReadyAsync(current).ConfigureAwait(false);
            }

            async Task TrySendReadyAsync(IPEndPoint target)
            {
                token.ThrowIfCancellationRequested();
                if (udp is not { } socket || !IsStarted) return;

                var destination = TranslateWanTarget(target);
                try
                {
                    await socket.SendAsync(_controlExchange.Publish(packet).AsMemory(), destination, token).ConfigureAwait(false);
                }
                catch (SocketException ex)
                {
                    if (!loggedSocketFailure)
                    {
                        loggedSocketFailure = true;
                        QuicPunchLog.Info($"[QUIC READY] UDP control send ({destination.AddressFamily}) failed with {ex.SocketErrorCode} ({ex.NativeErrorCode}).");
                    }
                }
                catch (ObjectDisposedException) when (!ReferenceEquals(socket, udp)) { /* Control socket was replaced or stopped. */ }
            }
        }

        private void HandleQuicReady(BinaryReader r, EndPoint remoteEndPoint, byte[] buffer, TransportType transport, TorQuicConnectionManager? torChannel)
        {
            const int FixedPayloadBytes = 16 + 16 + 2 + 8;
            if (r.BaseStream.Length - r.BaseStream.Position != FixedPayloadBytes + CertManager.SignatureLength)
                return;

            byte[] peerIdBytes = r.ReadBytes(16);
            byte[] connectionGuidBytes = r.ReadBytes(16);
            if (peerIdBytes.Length != 16 || connectionGuidBytes.Length != 16)
                return;

            var peerId = new Guid(peerIdBytes);
            var connectionGuid = new Guid(connectionGuidBytes);
            if (connectionGuid == Guid.Empty)
                return;

            var listeningPort = r.ReadUInt16();
            if (listeningPort == 0)
                return;
            var timestamp = r.ReadInt64();

            var signature = r.ReadBytes(CertManager.SignatureLength);
            if (signature.Length != CertManager.SignatureLength)
                return;

            if (!AvailablePeers.TryGetValue(peerId, out var peer) || peer == null)
                return;

            if (peer.DeviceScope != (transport == TransportType.Tor ? 2 : 1) || !peer.VerifySignature(buffer.AsSpan(0, (int)r.BaseStream.Position - signature.Length), signature))
            {
                QuicPunchLog.Info($"[QUIC READY] Received invalid signature from {remoteEndPoint}");
                return;
            }

            if (LifecycleState != QuicPunchLifecycleState.Started ||
                (transport == TransportType.Wan && !Equals(peer.ActiveEndPoint, remoteEndPoint)))
                return;

            long nowTicks = PreciseTime.GetCorrectTime().Ticks;
            long freshnessWindow = TimeSpan.FromMinutes(1).Ticks;
            if (timestamp < nowTicks - freshnessWindow || timestamp > nowTicks + freshnessWindow)
            {
                QuicPunchLog.Info($"[QUIC READY] Ignored stale/future QUIC_READY from peer {peer.Id}");
                return;
            }

            long currentGen = _lifecycleGeneration;
            QuicPunchLog.Info($"[QUIC READY] Received QUIC_READY from peer {peer.Name} (Guid: {connectionGuid}, Port: {listeningPort})");

            if (_pendingQuicReady.TryGetValue(connectionGuid, out var pending))
            {
                if (pending.PeerId != peerId)
                    return;

                if (_pendingQuicReady.TryRemove(connectionGuid, out pending))
                    pending.Tcs.TrySetResult(listeningPort);
                return;
            }

            // A QUIC_READY can legitimately arrive just before the client creates
            // its waiter. Keep only a tiny, short-lived, peer-bound early cache.
            CacheQuicReady(connectionGuid, peerId, listeningPort, currentGen);
        }
    }
}
