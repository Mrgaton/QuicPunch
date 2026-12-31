using QuicPunch.Helpers;
using QuicPunch.Security;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunch
{
    // Outgoing connections: negotiation, candidates, the shared multiplexer and protocol start.
    public partial class QuicPunch
    {
        private async Task<(HandshakeDecision decision, Guid connectionGuid)> NegotiateConnection(
            Guid protocolHandler, PeerInfo peer, ushort localPort, IReadOnlyList<CandidateEndpoint>? candidates = null, CancellationToken cancellationToken = default,
            Func<CancellationToken, Task<(ushort Port, IReadOnlyList<CandidateEndpoint> Candidates)>>? prepareCandidates = null, byte[]? encapsulation = null, Guid parent = default, long revision = 0, bool reverse = false)
        {
            EnsureStarted();
            var connectionGuid = Guid.NewGuid();
            var transport = peer.ActiveTransport;

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationSource.Token, cancellationToken, TransportLifetime(transport));
            var negotiationKey = (peer.Id, protocolHandler);
            var outbound = new OutboundNegotiation(connectionGuid, linkedCts)
            {
                WanControlEndPoint = transport == TransportType.Wan ? peer.ActiveEndPoint : null
            };

            while (true)
            {
                OutboundNegotiation? existingNegotiation;
                lock (HandshakeCoordinationLock)
                {
                    if (IncomingHandshakeSessions.Values.Any(s => s.PeerId == peer.Id && s.ProtocolId == protocolHandler &&
                        s.Transport == transport && _activeIncomingWorkers.ContainsKey(s.ConnectionGuid)))
                    {
                        WriteLine($"[Handshake] Joining incoming connection already being prepared for {peer.Name}.");
                        return (new HandshakeDecision(false, null, null), connectionGuid);
                    }
                    if (_activeOutboundNegotiations.TryAdd(negotiationKey, outbound)) break;
                    _activeOutboundNegotiations.TryGetValue(negotiationKey, out existingNegotiation);
                }
                if (existingNegotiation != null)
                {
                    QuicPunchLog.Info($"[Handshake Negotiation] Outbound negotiation for {peer.Name} ({negotiationKey}) already in flight. Awaiting existing negotiation.");
                    return await existingNegotiation.DecisionTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            try
            {
                // Reserve our role before STUN/router preparation so incoming
                // requests can arbitrate glare while the socket is being prepared.
                if (prepareCandidates != null)
                {
                    var prepared = await prepareCandidates(linkedCts.Token).ConfigureAwait(false);
                    localPort = prepared.Port;
                    candidates = prepared.Candidates;
                }
                linkedCts.Token.ThrowIfCancellationRequested();
                if (outbound.WanControlEndPoint != null && !outbound.WanControlEndPoint.Equals(peer.ActiveEndPoint))
                    throw new WanControlRouteChangedException();
                if (transport == TransportType.Wan && encapsulation != null && peer.DeviceCertificate is {} signingDevice)
                    encapsulation = CertManager.Device.AttachReunion(peer.CertHash,signingDevice,connectionGuid,encapsulation);
                var offer = transport==TransportType.Wan ? OfferRoute(localPort,candidates,parent,revision,reverse) : null;
                var payload = GenerateHandshakePayload(HandShakeType.Request, localPort, protocolHandler, connectionGuid, candidates, transport,
                    GetControlTimestamp(transport, peer, outbound.WanControlEndPoint), encapsulation,offer);
                var epForRequest = outbound.WanControlEndPoint ?? peer.ActiveEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0);
                var decisionTask = _manager.WaitForDecisionAsync(new HandshakeRequest(connectionGuid, protocolHandler, epForRequest, peer.Id, peer.CertHash, transport), TimeSpan.FromSeconds(25), false, linkedCts.Token);
                int attempts = 0;
                TorQuicConnectionManager? sentOn = null;
                ConnectionTraces.Record(peer.Id, global::QuicPunch.Diagnostics.ConnectionStep.NegotiationStarted, transport.ToString());

                while (!decisionTask.IsCompleted && !linkedCts.Token.IsCancellationRequested)
                {
                    if (transport == TransportType.Tor)
                    {
                        var lane = peer.TorChannel;
                        if (lane == null || lane.IsClosed) throw new IOException("Se cerró el canal Tor durante la negociación.");
                        // TCP already retransmits. Only resend after a simultaneous dial changes the selected lane.
                        if (!ReferenceEquals(sentOn, lane))
                        {
                            await lane.SendMessageAsync(payload, linkedCts.Token).ConfigureAwait(false);
                            sentOn = lane;
                        }
                    }
                    else if (udp != null)
                    {
                        _ = udp.BigSendAsync(_controlExchange.Publish(payload), peer, cancellationToken: linkedCts.Token,
                            translate: TranslateWanTarget, pinnedEndPoint: outbound.WanControlEndPoint);
                    }

                    int intervalMs = attempts++ < 5 ? 150 : 500;
                    await Task.WhenAny(decisionTask, Task.Delay(intervalMs, linkedCts.Token)).ConfigureAwait(false);
                }

                var decision = await decisionTask.ConfigureAwait(false);
                if (outbound.ControlRouteChanged && !outbound.IsYielded)
                    throw new WanControlRouteChangedException();

                if (!decision.Accepted)
                {
                    if (outbound.IsYielded)
                    {
                        WriteLine("[Handshake Glare] Outbound negotiation yielded cleanly to remote authoritative request.");
                        var yieldedResult = (new HandshakeDecision(false, null, null), connectionGuid);
                        outbound.DecisionTcs.TrySetResult(yieldedResult);
                        return yieldedResult;
                    }
                    if (decision.FailureReason != "cancelled")
                        ConnectionTraces.Record(peer.Id, decision.FailureReason == "timeout"
                            ? global::QuicPunch.Diagnostics.ConnectionStep.NegotiationTimeout : global::QuicPunch.Diagnostics.ConnectionStep.NegotiationDeclined);
                    Exception declinedEx = decision.FailureReason == "timeout"
                        ? new TimeoutException($"No authenticated handshake response from {peer.Name} within 25s over {transport}.")
                        : decision.FailureReason == "cancelled"
                            ? new OperationCanceledException("Handshake negotiation cancelled.", linkedCts.Token)
                            : new Exception("Handshake explicitly declined or unsupported by peer.");
                    outbound.DecisionTcs.TrySetException(declinedEx);
                    throw declinedEx;
                }

                if (offer != null)
                {
                    if (decision.Offer==null) throw new InvalidDataException("Missing route agreement.");
                    decision = decision with { Agreement=AgreeRoute(connectionGuid,offer,decision.Offer,peer) };
                }
                ConnectionTraces.Record(peer.Id, global::QuicPunch.Diagnostics.ConnectionStep.NegotiationAccepted);
                var acceptResult = (decision, connectionGuid);
                outbound.DecisionTcs.TrySetResult(acceptResult);
                return acceptResult;
            }
            catch (OperationCanceledException) when (outbound.IsYielded && !LifecycleToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                WriteLine("[Handshake Glare] Socket preparation yielded to remote authoritative request.");
                var yieldedResult = (new HandshakeDecision(false, null, null), connectionGuid);
                outbound.DecisionTcs.TrySetResult(yieldedResult);
                return yieldedResult;
            }
            catch (OperationCanceledException) when (outbound.ControlRouteChanged && !cancellationToken.IsCancellationRequested && !LifecycleToken.IsCancellationRequested)
            {
                var changed = new WanControlRouteChangedException();
                outbound.DecisionTcs.TrySetException(changed);
                throw changed;
            }
            catch (Exception ex)
            {
                outbound.DecisionTcs.TrySetException(ex);
                throw;
            }
            finally
            {
                _activeOutboundNegotiations.TryRemove(new KeyValuePair<(Guid PeerId, Guid ProtocolId), OutboundNegotiation>(negotiationKey, outbound));
            }
        }
        private static readonly TimeSpan RouterMappingMargin = TimeSpan.FromMilliseconds(300);

        internal async Task<(UdpClient Socket, ushort BoundPort, List<CandidateEndpoint> Candidates)> CreateBoundSocketAndGatherCandidatesAsync(
            ushort localPort, string? logLabel = null, CancellationToken cancellationToken = default,
            IPEndPoint? authenticatedControl = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nudp = EndpointAddressCodec.CreateUdpClient();
            try
            {
                ConfigureUdpSocket(nudp);
                nudp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                try
                {
                    nudp.Client.Bind(new IPEndPoint(EndpointAddressCodec.BindAddress(nudp), localPort));
                }
                catch
                {
                    nudp.Client.Bind(new IPEndPoint(EndpointAddressCodec.BindAddress(nudp), 0));
                }
                ushort boundPort = (ushort)((IPEndPoint)nudp.Client.LocalEndPoint!).Port;

                cancellationToken.ThrowIfCancellationRequested();
                // The signed handshake already carries the bound port and the peer
                // knows our address from the authenticated control path.
                if (authenticatedControl != null && Discovery.IsOnLocalLink(authenticatedControl.Address))
                    return (nudp, boundPort, []);

                var gatherTask = SimpleStunClient.GatherCandidatesAsync(nudp, boundPort, StunServerEndpoints, TimeSpan.FromMilliseconds(1000), cancellationToken, TranslateWanTarget);
                using var mappingBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                mappingBudget.CancelAfter(TimeSpan.FromSeconds(1));
                var mappingTask = MapTunnelAsync(boundPort, mappingBudget.Token);
                var candidates = await gatherTask.ConfigureAwait(false);
                // STUN usually answers first. A known router needs only a couple of local round trips, and an
                // open data port is what lets a peer behind a symmetric NAT reach us, so give it a short margin.
                if (!mappingTask.IsCompleted && candidates.Any(candidate => candidate.Type == CandidateType.ServerReflexive))
                    mappingBudget.CancelAfter(RouterMappingMargin);
                var mapped = await mappingTask.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (mapped is { Success: true, ExternalIp: not null, ExternalPort: > 0 and <= 65535 })
                {
                    var endpoint = new IPEndPoint(mapped.ExternalIp, mapped.ExternalPort);
                    if (!candidates.Any(c => c.EndPoint.Equals(endpoint)))
                        candidates.Add(new CandidateEndpoint(endpoint, CandidateType.ServerReflexive, 1694498800));
                }

                if (!string.IsNullOrEmpty(logLabel))
                {
                    QuicPunchLog.Info($"{logLabel} (BoundPort: {boundPort}): {candidates.Count} candidate(s) [{string.Join(", ", candidates.Select(c => $"{c.Type}:{c.EndPoint}"))}]");
                }
                return (nudp, boundPort, candidates);
            }
            catch
            {
                nudp.Dispose();
                throw;
            }
        }

        internal bool CanAccessApplicationProtocol(PeerInfo peer, Guid protocol, TransportType transport)
        {
            if (!peer.TryGetCertificateHash(out var hash) || hash == null) return false;
            if (IsTrustedPeer(peer)) return true;
            return peer.HasCertificate && !AccessController.IsExplicitlyDenied(hash) &&
                ProtocolHandlers.TryGetValue(protocol, out var handler) && handler.GrantsScopedAccess(peer, transport);
        }

        private readonly ConcurrentDictionary<Guid, Task<Multiplexer.QuicPeerMultiplexer>> _connectingMultiplexers = new();

        public async Task<Multiplexer.QuicPeerMultiplexer> EnsureMultiplexerConnectedAsync(PeerInfo peer, ushort localPort = 0, CancellationToken cancellationToken = default)
        {
            EnsureStarted();
            ArgumentNullException.ThrowIfNull(peer);
            if (IsConnectionPaused(peer.Id)) throw new InvalidOperationException("Desconectado manualmente. Pulsa Conectar en la ficha del contacto.");
            if (!peer.UsesTor && QuicPunchConnection.AndroidQuicUnavailableReason is { } unavailableReason)
                throw new PlatformNotSupportedException(unavailableReason);

            if (TryGetPeerMultiplexer(peer.Id, out var existingMux) && existingMux != null && !existingMux.IsDisposed)
            {
                return existingMux;
            }

            TaskCompletionSource<Multiplexer.QuicPeerMultiplexer>? myTcs = null;
            Task<Multiplexer.QuicPeerMultiplexer>? taskToAwait = null;

            while (true)
            {
                if (TryGetPeerMultiplexer(peer.Id, out existingMux) && existingMux != null && !existingMux.IsDisposed)
                {
                    return existingMux;
                }

                if (_connectingMultiplexers.TryGetValue(peer.Id, out var existingTask))
                {
                    taskToAwait = existingTask;
                    break;
                }

                if (myTcs == null)
                {
                    myTcs = new TaskCompletionSource<Multiplexer.QuicPeerMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _ = myTcs.Task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                }

                if (_connectingMultiplexers.TryAdd(peer.Id, myTcs.Task))
                {
                    break;
                }
            }

            if (taskToAwait != null)
            {
                return await taskToAwait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            long transportGeneration = LifecycleGeneration;
            bool transportReserved = false;
            try
            {
                transportReserved = TryReservePeerTransport(peer.Id, transportGeneration);
                if (!transportReserved) throw new InvalidOperationException("Peer transport capacity reached.");
                peer = await ResolveAuthenticatedPeerAsync(peer, cancellationToken).ConfigureAwait(false);
                peer.LastQuicConnectionAttemptUtc = DateTime.UtcNow;
                peer.LastQuicConnectionError = null;
                bool reverse = false;
                for (int routeChanges = 0; ; routeChanges++)
                {
                    var previousRoute = peer.ActiveEndPoint;
                    long previousNetwork = Volatile.Read(ref _networkGeneration);
                    try
                    {
                        var mux = await ConnectMultiplexerCoreAsync(peer, localPort, cancellationToken,reverse:reverse).ConfigureAwait(false);
                        myTcs!.TrySetResult(mux);
                        return mux;
                    }
                    catch (RouteUnreachableException) when (!reverse && peer.ActiveTransport==TransportType.Wan)
                    {
                        reverse=true;
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    catch (WanControlRouteChangedException) when (routeChanges < 3)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        LifecycleToken.ThrowIfCancellationRequested();
                    }
                    catch (Exception ex) when (routeChanges < 3 && peer.ActiveTransport == TransportType.Wan &&
                        ex is IOException or TimeoutException or OperationCanceledException or SocketException &&
                        (!Equals(previousRoute, peer.ActiveEndPoint) || previousNetwork != Volatile.Read(ref _networkGeneration)))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        LifecycleToken.ThrowIfCancellationRequested();
                    }
                }
            }
            catch (Exception ex)
            {
                peer.LastQuicConnectionError = ex.Message;
                if (!cancellationToken.IsCancellationRequested)
                    ConnectionTraces.Record(peer.Id, global::QuicPunch.Diagnostics.ConnectionStep.Failed, ex.Message);
                myTcs!.TrySetException(ex);
                throw;
            }
            finally
            {
                _connectingMultiplexers.TryRemove(new KeyValuePair<Guid, Task<Multiplexer.QuicPeerMultiplexer>>(peer.Id, myTcs!.Task));
                if (transportReserved) ReleasePeerTransport(peer.Id, transportGeneration);
            }
        }

        private async Task<PeerInfo> ResolveAuthenticatedPeerAsync(PeerInfo peer, CancellationToken cancellationToken)
        {
            var known = ResolveAvailablePeer(peer) ?? peer;
            bool tor = known.UsesTor || peer.UsesTor;
            bool Ready(PeerInfo? candidate) =>
                candidate is { HasCertificate: true, IsSessionReady: true, ActiveEndPoint: not null } &&
                (!tor || candidate is { ActiveTransport: TransportType.Tor, TorChannel.IsClosed: false });
            if (Ready(known)) return known;

            // A stored identity or a closed Tor lane needs a fresh authenticated Hello.
            TorQuicConnectionManager? pendingLane = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(LifecycleToken, cancellationToken,
                tor ? TransportLifetime(TransportType.Tor) : CancellationToken.None);
            timeout.CancelAfter(TimeSpan.FromSeconds(tor ? 60 : 15));
            try
            {
                if (tor)
                {
                    if (!IsTorStarted) throw new InvalidOperationException(TorUnavailableReason);
                    var target = !string.IsNullOrWhiteSpace(peer.OnionAddress) ? peer : known;
                    if (string.IsNullOrWhiteSpace(target.OnionAddress))
                        throw new IOException("Falta la dirección onion del contacto.");
                    pendingLane = await OpenTorControlAsync(target.OnionAddress, target.PortArray is [var port, ..] ? port : 443,
                        timeout.Token, target).ConfigureAwait(false);
                }
                else
                {
                    var interrogation = ActiveInterrogations.Values.FirstOrDefault(s => PeerTargetsMatch(s.Peer, peer));
                    if (interrogation == null)
                        await PeerInterrogation(peer, timeout.Token).ConfigureAwait(false);
                    else
                        interrogation.RequestImmediateProbe();
                }

                while (true)
                {
                    known = ResolveAvailablePeer(peer);
                    if (IsConnectionPaused(peer.Id)) throw new InvalidOperationException("Desconectado manualmente.");
                    if (Ready(known))
                    {
                        if (ReferenceEquals(pendingLane, known!.TorChannel)) pendingLane = null;
                        return known;
                    }
                    await Task.Delay(25, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!LifecycleToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                if (tor) throw new TimeoutException("El contacto no respondió por Tor.");
                throw new TimeoutException($"No authenticated Hello from {peer.Name} within 15s. Check the peer's UDP control endpoints.");
            }
            finally
            {
                if (pendingLane != null) await pendingLane.DisposeAsync().ConfigureAwait(false);
            }
        }

        internal async Task StartTorMultiplexerAsync(PeerInfo peer, Multiplexer.QuicPeerMultiplexer mux, CancellationToken token)
        {
            try
            {
                AdmitMultiplexer(peer, mux);
                await mux.StartAsync(token).ConfigureAwait(false);
                if (!await mux.ProbeLivenessAsync(token).ConfigureAwait(false))
                    throw new IOException("El canal de control Tor no respondió.");
                token.ThrowIfCancellationRequested();
                RegisterPeerMultiplexer(peer.Id, mux);
            }
            catch
            {
                await mux.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private async Task<Multiplexer.QuicPeerMultiplexer> ConnectMultiplexerCoreAsync(PeerInfo peer, ushort localPort, CancellationToken cancellationToken,
            bool reverse=false, Multiplexer.QuicPeerMultiplexer? predecessor=null)
        {
            if (predecessor==null && TryGetPeerMultiplexer(peer.Id, out var existing) && existing != null && !existing.IsDisposed)
            {
                return existing;
            }

            if (peer.ActiveTransport == TransportType.Tor)
            {
                if (peer.TorChannel is not { IsClosed: false }) throw new IOException("El canal Tor está cerrado.");
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationSource.Token, cancellationToken, TransportLifetime(peer.ActiveTransport));

                // Tor already gives us a reliable authenticated control lane, but the remote side still
                // needs an explicit signal to instantiate the one physical QuicPeerMultiplexer that will
                // own all virtual application sessions.  The previous Tor fast-path skipped this bootstrap
                // completely, so the first QUIC-like stream was queued in TorPeerTransportHub with nobody
                // calling AcceptInboundStreamAsync on the remote side.
                var (decision, torAttempt) = await NegotiateConnection(Guid.Empty, peer, 0, null, linkedCts.Token).ConfigureAwait(false);
                if (!decision.Accepted)
                {
                    // A simultaneous bootstrap may yield to the peer's authoritative request.  In that
                    // case the incoming handshake worker owns construction of this side's multiplexer.
                    long waitStarted = Stopwatch.GetTimestamp();
                    while (Stopwatch.GetElapsedTime(waitStarted) < HandshakePendingTtl)
                    {
                        if (TryGetPeerMultiplexer(peer.Id, out var glareMux) && glareMux != null && !glareMux.IsDisposed)
                            return glareMux;

                        await Task.Delay(25, linkedCts.Token).ConfigureAwait(false);
                    }

                    throw new InvalidOperationException($"Tor multiplexer negotiation yielded for peer {peer.Name}, but the incoming multiplexer was not established.");
                }

                if (TryGetPeerMultiplexer(peer.Id, out var negotiatedMux) && negotiatedMux != null && !negotiatedMux.IsDisposed)
                    return negotiatedMux;

                // Multiplexer roles are derived from the identity of the active transport.  Tor has its
                // own certificate/PeerInfo, so using CurrentPeer (WAN) here can make both endpoints choose
                // the same role and either both open or both wait for the control stream.
                bool isServer = QuicPunchConnection.AmIServer(GetCurrentPeer(TransportType.Tor), peer);
                var quicConn = await peer.TorChannel.OpenSecureAsync(this,peer,torAttempt,linkedCts.Token).ConfigureAwait(false);
                var mux = new Multiplexer.QuicPeerMultiplexer(
                    quicConn,
                    peer,
                    isServer,
                    protocolLookup: id => ProtocolHandlers.TryGetValue(id, out var h) ? h : null,
                    accessCheck: IsTrustedPeer,
                    sessionAccessCheck: (p, id, ct) => AuthorizeIncomingSessionAsync(p, id, TransportType.Tor, ct),
                    sessionRegisteredCallback: (protoId, conn, str) => RegisterProtocolSessionAsync(peer.Id, protoId, conn, str, _lifecycleGeneration),
                    sessionUnregisteredCallback: (protoId, conn) => UnregisterProtocolSessionAsync(peer.Id, protoId, conn),
                    recoveryConsent: AuthorizeRecoverableSessionAsync,
                    cancelRecoverableConsent: CancelRecoverableConsent,
                    recoveryFinished: FinishRecoverableSession,
                    sessionStateChanged: RaiseSessionState,
                    transportOptions: PeerTransport,
                    recoveryHandlerFinished: RecoveryHandlerFinished,
                    protocolAccessCheck: (p, id) => CanAccessApplicationProtocol(p, id, TransportType.Tor));

                await StartTorMultiplexerAsync(peer, mux, linkedCts.Token).ConfigureAwait(false);
                return mux;
            }

            UdpClient? nudp = null;
            try
            {
                var encapsulation = new byte[1088];
                using var probeKey = new ProbeKey(PqIdentity.Encapsulate(peer.ProbePublicKey ??
                    throw new CryptographicException("Missing authenticated probe key."), encapsulation));
                var (decision, connectionGuid) = await NegotiateConnection(Guid.Empty, peer, localPort, null, cancellationToken,
                    async preparationToken =>
                    {
                        var gathered = await CreateBoundSocketAndGatherCandidatesAsync(localPort,
                            $"[QUIC MULTIPLEXER] Candidates for connection with {peer.Name}", preparationToken, peer.ActiveEndPoint).ConfigureAwait(false);
                        nudp = gathered.Socket;
                        return (gathered.BoundPort, gathered.Candidates);
                    }, encapsulation, predecessor==null ? Guid.Empty :
                        predecessor.PhysicalConnection.Authorization?.Attempt ?? throw new IOException("Previous connection closed."),
                    predecessor==null ? 0 : checked(predecessor.Revision+1),reverse).ConfigureAwait(false);
                if (!decision.Accepted)
                {
                    nudp?.Dispose();
                    using var glareTimeout = CancellationTokenSource.CreateLinkedTokenSource(LifecycleToken, cancellationToken);
                    glareTimeout.CancelAfter(TimeSpan.FromSeconds(25));
                    while (true)
                    {
                        if (TryGetPeerMultiplexer(peer.Id, out var glareMux) && glareMux != null && !glareMux.IsDisposed)
                            return glareMux;
                        if (HasRecoveringSession(peer.Id) && !HasActiveIncomingWorker(peer.Id))
                            throw new IOException("The old remote tunnel is being checked; retry the recovery handshake.");
                        await Task.Delay(25, glareTimeout.Token).ConfigureAwait(false);
                    }
                }

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationSource.Token, cancellationToken, TransportLifetime(peer.ActiveTransport));
                var connection = await QuicPunchConnection.InitQuicConnectionCore(this, CurrentPeer, nudp!, peer, decision.Candidates, (ushort)decision.Port!, connectionGuid, CertManager.Device, linkedCts.Token, probeKey.Bytes,decision.Agreement,decision.ControlRoute).ConfigureAwait(false);

                if (connection.Connection == null || connection.Stream == null)
                {
                    throw new RouteUnreachableException();
                }

                bool isServer = decision.Agreement!.Server;
                var mux = new Multiplexer.QuicPeerMultiplexer(
                    connection.Connection,
                    peer,
                    isServer,
                    protocolLookup: id => ProtocolHandlers.TryGetValue(id, out var h) ? h : null,
                    accessCheck: IsTrustedPeer,
                    sessionAccessCheck: (p, id, ct) => AuthorizeIncomingSessionAsync(p, id, TransportType.Wan, ct),
                    initialControlStream: connection.Stream,
                    sessionRegisteredCallback: (protoId, conn, str) => RegisterProtocolSessionAsync(peer.Id, protoId, conn, str, _lifecycleGeneration),
                    sessionUnregisteredCallback: (protoId, conn) => UnregisterProtocolSessionAsync(peer.Id, protoId, conn),
                    recoveryConsent: AuthorizeRecoverableSessionAsync,
                    cancelRecoverableConsent: CancelRecoverableConsent,
                    recoveryFinished: FinishRecoverableSession,
                    sessionStateChanged: RaiseSessionState,
                    transportOptions: PeerTransport,
                    recoveryHandlerFinished: RecoveryHandlerFinished,
                    protocolAccessCheck: (p, id) => CanAccessApplicationProtocol(p, id, TransportType.Wan));

                if (predecessor!=null)
                {
                    await PromoteAsync(predecessor,mux,connection.Stream,linkedCts.Token).ConfigureAwait(false);
                    return mux;
                }
                AdmitMultiplexer(peer, mux);
                await mux.StartAsync(linkedCts.Token).ConfigureAwait(false);
                RegisterPeerMultiplexer(peer.Id, mux);
                return mux;
            }
            catch
            {
                nudp?.Dispose();
                throw;
            }
        }

        public Task InitQuicConnection(Guid protocolHandler, PeerInfo peer, ushort localPort = 0, CancellationToken cancellationToken = default) =>
            InitQuicConnection(protocolHandler, peer, localPort, cancellationToken, null);

        internal async Task InitQuicConnection(Guid protocolHandler, PeerInfo peer, ushort localPort, CancellationToken cancellationToken,
            Action<bool>? pendingChanged, Action? established = null)
        {
            EnsureStarted();
            ArgumentNullException.ThrowIfNull(peer);
            if (!CanAccessApplicationProtocol(peer, protocolHandler, peer.ActiveTransport))
                throw new InvalidOperationException("Peer must be trusted before starting application connections.");
            if (!ProtocolHandlers.TryGetValue(protocolHandler, out var handler))
            {
                throw new KeyNotFoundException("Handler not found for protocol: " + nameof(protocolHandler));
            }

            var flightKey = (peer.Id, protocolHandler);

            // 1. If an active protocol session already exists and is healthy, reuse it without renegotiating.
            if (_activeProtocolSessions.TryGetValue(flightKey, out _))
            {
                QuicPunchLog.Info($"[QUIC INIT] Protocol session with {peer.Name} ({peer.Id}) for {handler.ProtocolName} ({protocolHandler}) is already active. Reusing existing session.");
                return;
            }

            // 2. Single flight coordination: ensure exactly one initiation runs per (PeerId, ProtocolId).
            TaskCompletionSource<object?>? myTcs = null;
            ConnectionFlight? myFlight = null;
            Task? flightToAwait = null;

            while (true)
            {
                if (_activeProtocolSessions.TryGetValue(flightKey, out _))
                {
                    QuicPunchLog.Info($"[QUIC INIT] Protocol session with {peer.Name} ({peer.Id}) for {handler.ProtocolName} ({protocolHandler}) is already active. Reusing existing session.");
                    return;
                }

                if (_activeConnectionFlights.TryGetValue(flightKey, out var existingFlight))
                {
                    QuicPunchLog.Info($"[QUIC INIT] Connection with {peer.Name} ({peer.Id}) for {handler.ProtocolName} already in flight (Attempt: {existingFlight.AttemptId}). Awaiting existing flight.");
                    flightToAwait = existingFlight.Task;
                    break;
                }

                if (myTcs == null)
                {
                    myTcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _ = myTcs.Task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                    myFlight = new ConnectionFlight(myTcs.Task);
                }

                if (_activeConnectionFlights.TryAdd(flightKey, myFlight!))
                {
                    break;
                }
            }

            if (flightToAwait != null)
            {
                await flightToAwait.WaitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            // 3. We are the flight initiator
            try
            {
                await ExecuteInitQuicConnectionAsync(handler, peer, localPort, myTcs!, cancellationToken, pendingChanged, established).ConfigureAwait(false);
            }
            finally
            {
                _activeConnectionFlights.TryRemove(new KeyValuePair<(Guid PeerId, Guid ProtocolId), ConnectionFlight>(flightKey, myFlight!));
            }
        }

        private async Task ExecuteInitQuicConnectionAsync(
            IProtocolHandler handler, PeerInfo peer, ushort localPort,
            TaskCompletionSource<object?> flightTcs, CancellationToken cancellationToken, Action<bool>? pendingChanged, Action? established)
        {
            try { await RunProtocolSessionAsync(handler, peer, localPort, flightTcs, cancellationToken, pendingChanged, established).ConfigureAwait(false); }
            catch (Exception ex) { flightTcs.TrySetException(ex); throw; }
        }
    }
}
