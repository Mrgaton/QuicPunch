using QuicPunch.Helpers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace QuicPunch
{
    // Active protocol sessions, their multiplexers, telemetry and congestion control.
    public partial class QuicPunch
    {
        private readonly ConcurrentDictionary<(Guid PeerId, Guid ProtocolId), (QuicConnection Connection, Stream Stream)> _activeProtocolSessions = new();
        private readonly ConcurrentDictionary<Guid, Multiplexer.QuicPeerMultiplexer> _peerMultiplexers = new();

        public void RegisterPeerMultiplexer(Guid peerId, Multiplexer.QuicPeerMultiplexer mux)
        {
            if (!IsStarted || LifecycleToken.IsCancellationRequested || IsConnectionPaused(peerId) || (AvailablePeers.TryGetValue(peerId, out var transportPeer) && !IsPeerTransportEnabled(transportPeer))) { _ = mux.DisposeAsync(); return; }
            if (_peerMultiplexers.TryGetValue(peerId, out var previous) && !ReferenceEquals(previous, mux)) _ = previous.DisposeAsync();
            WatchReplacement(mux);
            AdmitMultiplexer(mux.Peer, mux);
            _peerMultiplexers[peerId] = mux;
            if (!ReferenceEquals(previous, mux)) TrackLink(mux);
            if (!ReferenceEquals(previous, mux) && AvailablePeers.TryGetValue(peerId, out var historyPeer) && historyPeer.TryGetCertificateHash(out var historyHash))
            {
                try { PeerStore?.RecordConnection(historyHash, historyPeer.ActiveTransport == TransportType.Tor ? null : historyPeer.QuicEndPoint?.Address ?? historyPeer.ActiveEndPoint?.Address); }
                catch (Exception ex) { QuicPunchLog.Info($"[CONTACT HISTORY] Could not save connection: {ex.Message}"); }
            }
            _ = mux.Completion.ContinueWith(_ =>
            {
                if (!UnregisterPeerMultiplexer(peerId, mux)) return;
                if (mux.PhysicalConnection.IsTor && !mux.IdleCloseRequested && !IsConnectionPaused(peerId))
                    mux.Peer.LastQuicConnectionError = "Se cerró la sesión Tor.";
                OnTransportChanged?.Invoke();
            }, TaskScheduler.Default);
            OnTransportChanged?.Invoke();
            if (!IsStarted || LifecycleToken.IsCancellationRequested || IsConnectionPaused(peerId)) { UnregisterPeerMultiplexer(peerId, mux); _ = mux.DisposeAsync(); }
        }
        public bool UnregisterPeerMultiplexer(Guid peerId, Multiplexer.QuicPeerMultiplexer mux) => _peerMultiplexers.TryRemove(new KeyValuePair<Guid, Multiplexer.QuicPeerMultiplexer>(peerId, mux));
        public bool TryGetPeerMultiplexer(Guid peerId, out Multiplexer.QuicPeerMultiplexer? mux) => _peerMultiplexers.TryGetValue(peerId, out mux);
        public bool IsPeerMultiplexerActiveOrConnecting(Guid peerId)
        {
            if (TryGetPeerMultiplexer(peerId, out var mux) && mux != null && !mux.IsDisposed)
                return true;
            return _connectingMultiplexers.ContainsKey(peerId);
        }

        public async Task<bool> RegisterProtocolSessionAsync(Guid peerId, Guid protocolId, QuicConnection connection, Stream stream, long generation = 0)
        {
            if (!AvailablePeers.TryGetValue(peerId, out var applicationPeer) || !CanAccessApplicationProtocol(applicationPeer, protocolId, connection.TransportType))
            {
                QuicPunchLog.Info($"[SESSION REGISTRATION REJECTED] Peer {peerId} is not trusted for application protocols.");
                try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
                return false;
            }

            if (LifecycleState != QuicPunchLifecycleState.Started ||
                (generation != 0 && generation != _lifecycleGeneration) ||
                (CancellationSource?.IsCancellationRequested ?? true))
            {
                QuicPunchLog.Info($"[SESSION REGISTRATION REJECTED] Cannot register session for peer {peerId} protocol {protocolId}: LifecycleState={LifecycleState}, generation mismatch (worker: {generation}, current: {_lifecycleGeneration}). Disposing connection.");
                try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
                return false;
            }

            var key = (peerId, protocolId);
            (QuicConnection Connection, Stream Stream) oldSession = default;
            bool hasOld = false;

            lock (_activeProtocolSessions)
            {
                if (LifecycleState != QuicPunchLifecycleState.Started ||
                    (generation != 0 && generation != _lifecycleGeneration) ||
                    (CancellationSource?.IsCancellationRequested ?? true))
                {
                    // Rejected inside lock
                }
                else
                {
                    if (_activeProtocolSessions.TryRemove(key, out oldSession))
                    {
                        hasOld = true;
                    }
                    _activeProtocolSessions[key] = (connection, stream);
                    goto Proceed;
                }
            }

            QuicPunchLog.Info($"[SESSION REGISTRATION REJECTED] Cannot register session for peer {peerId} protocol {protocolId}: instance stopped during registration. Disposing connection.");
            try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
            try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
            return false;

        Proceed:
            if (ProtocolHandlers.TryGetValue(protocolId, out var protoHandler))
            {
                Helpers.MsQuicTuner.TrySetStreamPriority(stream, protoHandler.StreamPriority);
                _ = connection.DatagramChannel;
                connection.OnCategorizedDatagramReceived += (peer, dgram) => protoHandler.OnDatagramReceived(connection, peer, dgram);
                connection.OnFrameReceived += (peer, cat, frame, isKey) => protoHandler.OnFrameReceived(connection, peer, cat, frame, isKey);
            }

            if (hasOld)
            {
                try { await oldSession.Stream.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await oldSession.Connection.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            return true;
        }

        public async Task UnregisterProtocolSessionAsync(Guid peerId, Guid protocolId, QuicConnection? connection = null)
        {
            var key = (peerId, protocolId);
            if (_activeProtocolSessions.TryGetValue(key, out var session))
            {
                if (connection == null || ReferenceEquals(session.Connection, connection))
                {
                    var kvp = new KeyValuePair<(Guid PeerId, Guid ProtocolId), (QuicConnection Connection, Stream Stream)>(key, session);
                    if (((ICollection<KeyValuePair<(Guid PeerId, Guid ProtocolId), (QuicConnection Connection, Stream Stream)>>)_activeProtocolSessions).Remove(kvp))
                    {
                        try { await session.Connection.CloseAsync(0).ConfigureAwait(false); } catch { }
                        try { await session.Stream.DisposeAsync().ConfigureAwait(false); } catch { }
                        try { await session.Connection.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                }
            }
        }

        public async Task CloseAllPeerSessionsAsync(Guid peerId)
        {
            RevokeRecovery(peerId);
            if (_peerMultiplexers.TryRemove(peerId, out var mux))
            {
                try { await mux.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            var keys = _activeProtocolSessions.Keys.Where(k => k.PeerId == peerId).ToList();
            foreach (var key in keys)
            {
                if (_activeProtocolSessions.TryRemove(key, out var session))
                {
                    try { await session.Stream.DisposeAsync().ConfigureAwait(false); } catch { }
                    try { await session.Connection.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
        }

        public sealed class OutboundNegotiation
        {
            public Guid ConnectionGuid { get; }
            public CancellationTokenSource Cts { get; }
            public volatile bool IsYielded;
            internal IPEndPoint? WanControlEndPoint { get; init; }
            internal long StartedAt { get; } = Stopwatch.GetTimestamp();
            internal volatile bool ControlRouteChanged;
            public TaskCompletionSource<(HandshakeDecision decision, Guid connectionGuid)> DecisionTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public OutboundNegotiation(Guid connectionGuid, CancellationTokenSource cts)
            {
                ConnectionGuid = connectionGuid;
                Cts = cts;
                _ = DecisionTcs.Task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            }
        }

        internal sealed class ConnectionFlight
        {
            public Guid AttemptId { get; } = Guid.NewGuid();
            public Task Task { get; }

            public ConnectionFlight(Task task)
            {
                Task = task;
            }
        }

        private readonly ConcurrentDictionary<(Guid PeerId, Guid ProtocolId), OutboundNegotiation> _activeOutboundNegotiations = new();
        private readonly ConcurrentDictionary<(Guid PeerId, Guid ProtocolId), ConnectionFlight> _activeConnectionFlights = new();

        public bool IsConnectionInFlight(Guid peerId, Guid protocolId) =>
            _activeConnectionFlights.ContainsKey((peerId, protocolId));

        public bool HasActiveProtocolSession(Guid peerId, Guid protocolId) =>
            _activeProtocolSessions.ContainsKey((peerId, protocolId));

        public int ActiveOutboundNegotiationsCount => _activeOutboundNegotiations.Count;
        public int ActiveOutboundNegotiationCount => _activeOutboundNegotiations.Count;
        public int ActiveConnectionFlightsCount => _activeConnectionFlights.Count;
        public int ActiveProtocolSessionCount => _activeProtocolSessions.Count;
        public int PendingQuicReadyCount => _pendingQuicReady.Count;
        public int ReceivedQuicReadyCacheCount => _receivedQuicReady.Count;
        public int ActiveIncomingWorkerCount => _activeIncomingWorkers.Count;

        /// <summary>
        /// Queries and aggregates point-in-time performance telemetry and protocol metadata for all active QUIC protocol sessions and direct tunnels.
        /// Also updates each associated <see cref="PeerInfo.LastTelemetry"/> reference with fresh statistics.
        /// </summary>
        /// <returns>A read-only collection of <see cref="QuicSessionTelemetryInfo"/> representing active sessions.</returns>
        public IReadOnlyList<QuicSessionTelemetryInfo> GetActiveSessionsTelemetry()
        {
            var results = new List<QuicSessionTelemetryInfo>();
            var peersWithActiveAppSessions = new HashSet<Guid>();

            foreach (var kvp in _activeProtocolSessions)
            {
                var (peerId, protocolId) = kvp.Key;
                var (connection, _) = kvp.Value;
                if (connection == null) continue;

                if (connection.TryGetTelemetry(out var telemetry))
                {
                    AvailablePeers.TryGetValue(peerId, out var peer);
                    if (peer != null)
                    {
                        peer.LastTelemetry = telemetry;
                        peer.Ping = TimeSpan.FromMilliseconds(Math.Max(0.1, Math.Round(telemetry.RttMs, 1)));
                    }

                    string? protocolName = null;
                    if (ProtocolHandlers.TryGetValue(protocolId, out var handler))
                    {
                        protocolName = handler.ProtocolName;
                    }

                    peersWithActiveAppSessions.Add(peerId);
                    results.Add(new QuicSessionTelemetryInfo
                    {
                        PeerId = peerId,
                        PeerName = peer?.Name ?? "Peer",
                        ProtocolId = protocolId,
                        ProtocolName = protocolName ?? protocolId.ToString(),
                        TransportType = connection.TransportType,
                        Telemetry = telemetry,
                        SampleTimeUtc = DateTime.UtcNow
                    });
                }
            }

            // Include physical QUIC multiplexers (base peer-to-peer tunnels)
            foreach (var kvp in _peerMultiplexers)
            {
                var peerId = kvp.Key;
                var mux = kvp.Value;
                if (mux == null || mux.IsDisposed) continue;

                if (mux.TryGetTelemetry(out var telemetry))
                {
                    AvailablePeers.TryGetValue(peerId, out var peer);
                    if (peer != null)
                    {
                        peer.LastTelemetry = telemetry;
                        peer.Ping = TimeSpan.FromMilliseconds(Math.Max(0.1, Math.Round(telemetry.RttMs, 1)));
                    }

                    if (!peersWithActiveAppSessions.Contains(peerId))
                    {
                        results.Add(new QuicSessionTelemetryInfo
                        {
                            PeerId = peerId,
                            PeerName = peer?.Name ?? "Peer",
                            ProtocolId = Guid.Empty,
                            ProtocolName = "Direct QUIC Tunnel",
                            TransportType = mux.TransportType,
                            Telemetry = telemetry,
                            SampleTimeUtc = DateTime.UtcNow
                        });
                    }
                }
            }

            return results;
        }

        /// <summary>
        /// Queries the latest real-time telemetry from an active connection or multiplexer associated with the specified peer,
        /// or returns the last known cached telemetry if the connection has completed.
        /// </summary>
        /// <param name="peerId">The unique identifier of the peer.</param>
        /// <param name="telemetry">When this method returns, contains the queried or cached <see cref="QuicConnectionTelemetry"/>, or <c>null</c> if unavailable.</param>
        /// <returns><c>true</c> if telemetry is available; otherwise, <c>false</c>.</returns>
        public bool TryGetPeerTelemetry(Guid peerId, out QuicConnectionTelemetry? telemetry)
        {
            telemetry = null;

            // 1. Prefer physical QUIC multiplexer for authoritative transport-level metrics
            if (TryGetPeerMultiplexer(peerId, out var mux) && mux != null && !mux.IsDisposed)
            {
                if (mux.TryGetTelemetry(out var muxTelemetry))
                {
                    telemetry = muxTelemetry;
                    if (AvailablePeers.TryGetValue(peerId, out var peer))
                    {
                        peer.LastTelemetry = muxTelemetry;
                        peer.Ping = TimeSpan.FromMilliseconds(Math.Max(0.1, Math.Round(muxTelemetry.RttMs, 1)));
                    }
                    return true;
                }
            }

            // 2. Active application subprotocol session
            var sessionKvp = _activeProtocolSessions.FirstOrDefault(k => k.Key.PeerId == peerId);
            if (sessionKvp.Value.Connection != null && sessionKvp.Value.Connection.TryGetTelemetry(out var liveTelemetry))
            {
                telemetry = liveTelemetry;
                if (AvailablePeers.TryGetValue(peerId, out var peer))
                {
                    peer.LastTelemetry = liveTelemetry;
                    peer.Ping = TimeSpan.FromMilliseconds(Math.Max(0.1, Math.Round(liveTelemetry.RttMs, 1)));
                }
                return true;
            }

            // 3. Fall back to cached telemetry if available
            if (AvailablePeers.TryGetValue(peerId, out var cachedPeer) && cachedPeer.LastTelemetry != null)
            {
                telemetry = cachedPeer.LastTelemetry;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Dynamically modifies the congestion control algorithm (such as CUBIC or BBR) on an active protocol session.
        /// </summary>
        /// <param name="peerId">The unique identifier of the remote peer.</param>
        /// <param name="protocolId">The protocol identifier of the session.</param>
        /// <param name="algorithm">The target <see cref="QuicCongestionAlgorithm"/>.</param>
        /// <returns><c>true</c> if the congestion control algorithm was successfully updated; otherwise, <c>false</c>.</returns>
        public bool TrySetSessionCongestionControl(Guid peerId, Guid protocolId, QuicCongestionAlgorithm algorithm)
        {
            if (_activeProtocolSessions.TryGetValue((peerId, protocolId), out var session) && session.Connection != null)
            {
                return session.Connection.TrySetCongestionControl(algorithm);
            }
            return false;
        }

        /// <summary>
        /// Dynamically modifies the congestion control algorithm across all active protocol sessions with a remote peer.
        /// </summary>
        /// <param name="peerId">The unique identifier of the remote peer.</param>
        /// <param name="algorithm">The target <see cref="QuicCongestionAlgorithm"/>.</param>
        /// <returns><c>true</c> if at least one active connection was updated; otherwise, <c>false</c>.</returns>
        public bool TrySetPeerCongestionControl(Guid peerId, QuicCongestionAlgorithm algorithm)
        {
            bool anySuccess = false;
            foreach (var kvp in _activeProtocolSessions.Where(k => k.Key.PeerId == peerId))
            {
                if (kvp.Value.Connection != null && kvp.Value.Connection.TrySetCongestionControl(algorithm))
                {
                    anySuccess = true;
                }
            }
            return anySuccess;
        }
    }
}
