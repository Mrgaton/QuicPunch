using QuicPunch.Helpers;
using QuicPunch.Security;
using System;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Intrinsics.Arm;
using System.Security.Cryptography;
using System.Text;
using TransportType = QuicPunch.QuicPunch.TransportType;
using static QuicPunch.QuicPunch;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunch.PacketHandler
{
    internal class HandshakeHandler
    {
        internal static void HandleHandshake(QuicPunch qc, BinaryReader r, UdpClient? udp, EndPoint remoteEndPoint, byte[] buffer, TransportType transport = TransportType.Wan, TorQuicConnectionManager? torChannel = null, bool returnVerified = false)
        {
            if (qc.LifecycleState != QuicPunchLifecycleState.Started || qc.CancellationSource == null || qc.CancellationSource.IsCancellationRequested)
                return;

            var peerId = new Guid(r.ReadBytes(16));
            if (peerId == Guid.Empty) return;

            var handShakeType = (HandShakeType)r.ReadByte();
            var remotePort = r.ReadUInt16();

            var connectionTypeBytes = r.ReadBytes(16);
            var guidBytes = r.ReadBytes(16);

            if (connectionTypeBytes.Length != 16 || guidBytes.Length != 16)
                return;

            var connectionType = new Guid(connectionTypeBytes);
            var guid = new Guid(guidBytes);

            if (r.BaseStream.Length - r.BaseStream.Position < 8 + 1 + CertManager.SignatureLength)
                return;
            long timestamp = r.ReadInt64();
            long now = PreciseTime.GetCorrectTime().Ticks;
            if (timestamp < now - TimeSpan.FromSeconds(25).Ticks || timestamp > now + TimeSpan.FromSeconds(5).Ticks)
                return;

            int kemSize = r.ReadUInt16();
            if (guid == Guid.Empty || connectionType != Guid.Empty || !Enum.IsDefined(handShakeType)) return;
            if (transport == TransportType.Wan && handShakeType == HandShakeType.Request
                ? kemSize is not (1088 or 1136) : kemSize != 0) return;
            byte[] encapsulation = r.ReadBytes(kemSize);
            if (encapsulation.Length != kemSize) return;
            var remoteOffer=RouteOffer.Read(r,remotePort);
            if ((remoteOffer!=null) != (transport==TransportType.Wan && handShakeType is HandShakeType.Request or HandShakeType.Accept)) return;
            var remoteCandidates = new List<CandidateEndpoint>();
            int remainingBytes = (int)(r.BaseStream.Length - r.BaseStream.Position);
            if (remainingBytes > CertManager.SignatureLength)
            {
                if (remainingBytes < 1 + CertManager.SignatureLength)
                    return;

                byte header = r.ReadByte();
                int cCount = header & 127;
                bool extended = (header & 128) != 0;
                if (cCount > 32) return;

                for (int i = 0; i < cCount; i++)
                {
                    var cType = (CandidateType)r.ReadByte();
                    if (!Enum.IsDefined(cType)) return;
                    var ip = EndpointAddressCodec.Read(r, extended);
                    var port = r.ReadUInt16();
                    var prio = r.ReadUInt32();
                    if (port > 0 && Utilities.IsValidPeerAddress(ip))
                    {
                        remoteCandidates.Add(new CandidateEndpoint(new IPEndPoint(ip, port), cType, prio));
                    }
                }
            }

            if (r.BaseStream.Length - r.BaseStream.Position != CertManager.SignatureLength) return;
            var signatureHandshake = r.ReadBytes(CertManager.SignatureLength);
            if (signatureHandshake.Length != CertManager.SignatureLength)
                return;

            if (!qc.AvailablePeers.TryGetValue(peerId, out PeerInfo? handshakePeer) || handshakePeer == null)
            {
                QuicPunchLog.Info($"Received handshake from unknown peer {remoteEndPoint}");
                return;
            }

            if (handshakePeer.DeviceScope != (transport == TransportType.Tor ? 2 : 1) ||
                handshakePeer.DeviceCertificate is not { } signedDevice ||
                !qc.GetCertManager(transport).Device.Accepts(handshakePeer.CertHash,signedDevice) ||
                (kemSize == 1136 && !qc.CertManager.Device.CheckReunion(handshakePeer.CertHash,signedDevice,guid,encapsulation)) ||
                !handshakePeer.VerifySignature(buffer.AsSpan(0, (int)r.BaseStream.Position - signatureHandshake.Length), signatureHandshake))
            {
                QuicPunchLog.Info("Received invalid signature from " + remoteEndPoint);
                qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.RejectedIdentity, remoteEndPoint.ToString(), onlyKnown: true);
                return;
            }

            // Discovery owns control routing. A signed datagram does not prove that
            // its source address belongs to the signer, even during negotiation.
            // Two devices often see each other through different addresses (IPv6, LAN, public). Such a route may
            // carry this attempt, without becoming the control route, if the source proved that it receives there
            // and the message was written for us: a response by its attempt id, a request by the pairwise tag.
            bool alternateRoute = transport == TransportType.Wan && !Equals(handshakePeer.ActiveEndPoint, remoteEndPoint);
            if (alternateRoute && (!returnVerified || (handShakeType == HandShakeType.Request &&
                !qc.CertManager.Device.ProvesReunion(handshakePeer.CertHash,signedDevice,guid,encapsulation))))
            {
                QuicPunchLog.Info($"[HANDSHAKE ROUTING] Ignored authenticated {handShakeType} from {handshakePeer.Name} at {remoteEndPoint}: discovery control endpoint is {handshakePeer.ActiveEndPoint} (session {guid}).");
                qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.RejectedRoute, remoteEndPoint.ToString());
                return;
            }

            if (transport == TransportType.Tor && (torChannel == null || !ReferenceEquals(handshakePeer.TorChannel, torChannel)))
                return;
            handshakePeer.MarkSeen();
            IPEndPoint? alternateControl = alternateRoute ? (IPEndPoint)remoteEndPoint : null;
            if (alternateControl != null)
            {
                QuicPunchLog.Info($"[HANDSHAKE ROUTING] {handShakeType} from {handshakePeer.Name} accepted through {remoteEndPoint}; its control endpoint is still {handshakePeer.ActiveEndPoint}.");
                var data = remotePort > 0 ? new IPEndPoint(alternateControl.Address, remotePort) : null;
                if (data != null && !remoteCandidates.Any(candidate => candidate.EndPoint.Equals(data)))
                    remoteCandidates.Insert(0, new CandidateEndpoint(data, CandidateType.PeerReflexive, 1862270975));
            }

            switch (handShakeType)
            {
                case HandShakeType.Request:
                    if (qc.IsConnectionPaused(peerId))
                    {
                        qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.IncomingDeclined, "paused");
                        return;
                    }
                    qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.IncomingRequest, remoteEndPoint.ToString());
                    lock (qc.HandshakeCoordinationLock)
                    {
                        var session = qc.GetOrAddIncomingHandshakeSession(guid, peerId, connectionType, transport);
                        if (session == null) return;

                        if (session.ConnectionTaskStarted)
                        {
                            ResendCachedResponse(qc, session, remoteEndPoint, transport, torChannel);
                            return;
                        }

                        lock (session)
                        {
                            if (session.ConnectionTaskStarted)
                            {
                                ResendCachedResponse(qc, session, remoteEndPoint, transport, torChannel);
                                return;
                            }
                            session.ConnectionTaskStarted = true;
                        }

                        long transportGeneration = qc.LifecycleGeneration;
                        bool transportReserved = connectionType == Guid.Empty;
                        bool alreadyPreparing = transportReserved && qc.IncomingHandshakeSessions.Values.Any(other =>
                            other.ConnectionGuid != guid && other.PeerId == peerId && other.ProtocolId == Guid.Empty &&
                            qc.HasActiveIncomingWorker(other.ConnectionGuid));
                        if (transportReserved && (alreadyPreparing || !qc.TryReservePeerTransport(peerId, transportGeneration, handshakePeer,
                            transport == TransportType.Wan ? (remoteEndPoint as IPEndPoint)?.Address : null)))
                        {
                            QuicPunchLog.Info(alreadyPreparing
                                ? "[Handshake] Declined duplicate tunnel while an incoming negotiation is active."
                                : "[Handshake] Declined tunnel because transport capacity is unavailable.");
                            session.MarkRejected();
                            if (!alreadyPreparing) qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.IncomingDeclined, "capacity");
                            var decline = qc.GenerateHandshakePayload(HandShakeType.Decline, 0, connectionType, guid, null, transport, qc.GetControlTimestamp(transport, handshakePeer, remoteEndPoint as IPEndPoint));
                            session.ResponsePayloadTcs.TrySetResult(decline);
                            _ = qc.SendResponseAsync(decline, remoteEndPoint, transport, torChannel);
                            return;
                        }

                        QuicPunchLog.Info($"[HANDSHAKE SESSION] Starting new incoming handshake session for Guid: {guid} from {remoteEndPoint} (Candidates: {remoteCandidates.Count})");

                        bool wasYielded = false;
                        if (qc.TryGetActiveOutboundNegotiation(peerId, connectionType, out var outboundNegotiation) && outboundNegotiation != null)
                        {
                            var currentPeer = qc.GetCurrentPeer(transport);
                            bool localWins = currentPeer != null && currentPeer.Id.CompareTo(peerId) > 0;

                            if (localWins)
                            {
                                QuicPunchLog.Info($"[Handshake Glare] Simultaneous connection detected. Local peer wins ({currentPeer?.Id} > {peerId}). Authoritative local request takes precedence.");
                                session.MarkRejected();
                                session.ResponsePayloadTcs.TrySetResult(Array.Empty<byte>());
                                if (transportReserved) qc.ReleasePeerTransport(peerId, transportGeneration);
                                return;
                            }
                            else
                            {
                                QuicPunchLog.Info($"[Handshake Glare] Simultaneous connection detected. Remote peer wins ({peerId} > {currentPeer?.Id}). Yielding local request to process incoming.");
                                outboundNegotiation.IsYielded = true;
                                wasYielded = true;
                                try { outboundNegotiation.Cts.Cancel(); } catch { }
                            }
                        }

                        long workerGen = qc.LifecycleGeneration;
                        var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(qc.LifecycleToken, qc.TransportLifetime(transport));
                        handshakeCts.CancelAfter(qc.HandshakePendingTtl);

                        var worker = new IncomingHandshakeWorker(guid, workerGen, handshakeCts);
                        if (!qc.TryRegisterIncomingWorker(worker))
                        {
                            session.MarkRejected();
                            session.ResponsePayloadTcs.TrySetResult(Array.Empty<byte>());
                            handshakeCts.Dispose();
                            if (transportReserved) qc.ReleasePeerTransport(peerId, transportGeneration);
                            return;
                        }

                        worker.Task = Task.Run(async () =>
                        {
                            UdpClient? nudp = null;
                            CancellationTokenSource? decisionLinkedCts = null;
                            bool sessionHandedOff = false;
                            Multiplexer.QuicPeerMultiplexer? predecessor=null;
                            try
                            {
                                var token = handshakeCts.Token;
                                token.ThrowIfCancellationRequested();

                                if (remoteOffer!=null && remoteOffer.Parent!=Guid.Empty)
                                {
                                    predecessor=qc.ReserveOverlap(peerId,remoteOffer.Parent,remoteOffer.Revision,false);
                                    if (predecessor==null)
                                    {
                                        session.MarkRejected();
                                        var decline=qc.GenerateHandshakePayload(HandShakeType.Decline,0,connectionType,guid,null,transport);
                                        session.ResponsePayloadTcs.TrySetResult(decline);
                                        await qc.SendResponseAsync(decline,remoteEndPoint,transport,torChannel).ConfigureAwait(false);
                                        return;
                                    }
                                    handshakeCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(20000,qc.PeerTransport.SessionRecoveryWindow.TotalMilliseconds)));
                                }
                                if (predecessor==null && connectionType == Guid.Empty && qc.TryGetPeerMultiplexer(peerId, out var existingMux) &&
                                    existingMux != null && !existingMux.IsDisposed)
                                {
                                    // The remote app may have restarted while our old QUIC
                                    // connection still looks open. Only a correlated reply
                                    // justifies declining its replacement request.
                                    // Do not spend a full heartbeat window blocking a restart.
                                    // Idle tunnels have no application state to preserve.
                                    TimeSpan? probeTimeout = transport == TransportType.Tor ? null : existingMux.HasApplicationSessions
                                        ? Multiplexer.QuicPeerMultiplexer.ReplacementProbeTimeout(existingMux.SmoothedRttMs) : TimeSpan.FromSeconds(1);
                                    if (await existingMux.ProbeLivenessAsync(token, probeTimeout).ConfigureAwait(false))
                                    {
                                        QuicPunchLog.Info($"[Handshake] Existing tunnel with {peerId} answered its liveness probe; preserving active sessions.");
                                        session.MarkRejected();
                                        var decline = qc.GenerateHandshakePayload(HandShakeType.Decline, 0, connectionType, guid, null, transport, qc.GetControlTimestamp(transport, handshakePeer, remoteEndPoint as IPEndPoint));
                                        session.ResponsePayloadTcs.TrySetResult(decline);
                                        await qc.SendResponseAsync(decline, remoteEndPoint, transport, torChannel).ConfigureAwait(false);
                                        return;
                                    }
                                    QuicPunchLog.Info($"[Handshake] Previous tunnel with {peerId} did not answer; accepting its replacement without a decline/backoff cycle.");
                                }

                                HandShakeType decidedResponse = HandShakeType.Unsupported;
                                ushort decidedPort = 0;

                                IProtocolHandler? handler = null;
                                bool isMultiplexerTunnel = connectionType == Guid.Empty;
                                if (isMultiplexerTunnel || qc.ProtocolHandlers.TryGetValue(connectionType, out handler))
                                {
                                    HandshakeDecision decision;

                                    bool isTrusted = qc.IsTrustedPeer(handshakePeer);
                                    bool policyDenied = handler?.IncomingSessionPolicy(handshakePeer) == false;
                                    bool acceptAutomatically = !policyDenied && (isMultiplexerTunnel ||
                                        (isTrusted && (wasYielded || qc.HasAutomaticProtocolPermission(handshakePeer, connectionType))));

                                    if (acceptAutomatically)
                                    {
                                        decision = new HandshakeDecision(true, (ushort)0, CancellationToken.None);
                                    }
                                    else if (!isTrusted || policyDenied)
                                    {
                                        // A UI/callback is not allowed to turn discovery into trust.
                                        // Untrusted identities are rejected by the core before any
                                        // application-level decision handler is invoked.
                                        qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.IncomingDeclined, isTrusted ? "policy" : "untrusted");
                                        decision = new HandshakeDecision(false, null, CancellationToken.None);
                                    }
                                    else
                                    {
                                        var epForHandshake = remoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0);
                                        decision = await qc._manager.WaitForDecisionAsync(new HandshakeRequest(guid, connectionType, epForHandshake, peerId, handshakePeer.CertHash, transport), TimeSpan.FromSeconds(30), true, token).ConfigureAwait(false);
                                    }

                                    if (decision.Accepted)
                                    {
                                        decidedResponse = HandShakeType.Accept;
                                        decidedPort = (ushort)(decision.Port ?? 0);
                                        if (decision.Ct.HasValue && decision.Ct.Value.CanBeCanceled)
                                        {
                                            decisionLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, decision.Ct.Value);
                                            token = decisionLinkedCts.Token;
                                        }
                                    }
                                    else
                                    {
                                        decidedResponse = HandShakeType.Decline;
                                        decidedPort = 0;
                                    }
                                }

                                token.ThrowIfCancellationRequested();

                                List<CandidateEndpoint>? localCandidates = null;
                                if (decidedResponse == HandShakeType.Accept && transport == TransportType.Wan)
                                {
                                    (nudp, decidedPort, localCandidates) = await qc.CreateBoundSocketAndGatherCandidatesAsync(
                                        decidedPort, $"[HANDSHAKE ACCEPT] remote: {remoteEndPoint}", token, remoteEndPoint as IPEndPoint).ConfigureAwait(false);
                                }

                                token.ThrowIfCancellationRequested();

                                RouteOffer? offer = decidedResponse==HandShakeType.Accept && remoteOffer!=null
                                    ? qc.OfferRoute(decidedPort,localCandidates,remoteOffer.Parent,remoteOffer.Revision,remoteOffer.Reverse) : null;
                                var agreement = offer==null ? null : qc.AgreeRoute(guid,offer,remoteOffer!,handshakePeer);
                                byte[] payload = qc.GenerateHandshakePayload(decidedResponse, decidedPort, connectionType, guid, localCandidates, transport,
                                    qc.GetControlTimestamp(transport, handshakePeer, remoteEndPoint as IPEndPoint),offer:offer);
                                if (decidedResponse == HandShakeType.Accept)
                                {
                                    session.MarkCompleted();
                                }
                                else
                                {
                                    session.MarkRejected();
                                }
                                session.ResponsePayloadTcs.TrySetResult(payload);
                                try { await qc.SendResponseAsync(payload, remoteEndPoint, transport, torChannel).ConfigureAwait(false); }
                                catch (SocketException ex) when (transport == TransportType.Wan && !token.IsCancellationRequested)
                                {
                                    // A transient UDP send error must not abandon an accepted
                                    // handshake. Follow-up sends and duplicate requests can recover it.
                                    QuicPunchLog.Info($"[HANDSHAKE] Initial response to {remoteEndPoint} could not be sent: {ex.SocketErrorCode}.");
                                }

                                if (transport == TransportType.Wan)
                                {
                                    _ = Task.Run(async () =>
                                    {
                                        for (int i = 0; i < 3; i++)
                                        {
                                            if (token.IsCancellationRequested) break;
                                            try { await Task.Delay(25, token).ConfigureAwait(false); } catch { break; }
                                            try { await qc.SendResponseAsync(payload, remoteEndPoint, transport, torChannel).ConfigureAwait(false); }
                                            catch (Exception ex) when (!token.IsCancellationRequested)
                                            {
                                                QuicPunchLog.Info($"[HANDSHAKE] Follow-up response to {remoteEndPoint} could not be sent: {ex.Message}");
                                                break;
                                            }
                                        }
                                    });
                                }

                                token.ThrowIfCancellationRequested();

                                if (decidedResponse == HandShakeType.Accept && (handler != null || isMultiplexerTunnel))
                                {
                                    if (!qc.AvailablePeers.TryGetValue(peerId, out var targetPeer))
                                    {
                                        targetPeer = handshakePeer;
                                    }

                                    if (transport == TransportType.Wan && nudp != null)
                                    {
                                        using var probeKey = new ProbeKey(qc.CertManager.Device.Decapsulate(encapsulation[..1088]));
                                        var connection = await QuicPunchConnection.InitQuicConnectionCore(qc, qc.GetCurrentPeer(transport), nudp, targetPeer, remoteCandidates, remotePort, guid, qc.GetCertManager(transport).Device, token, probeKey.Bytes,agreement,alternateControl).ConfigureAwait(false);

                                        token.ThrowIfCancellationRequested();

                                        if (connection.Connection != null && connection.Stream != null)
                                        {
                                            bool isServer = agreement!.Server;
                                            var mux = new Multiplexer.QuicPeerMultiplexer(
                                                connection.Connection,
                                                targetPeer,
                                                isServer,
                                                protocolLookup: id => qc.ProtocolHandlers.TryGetValue(id, out var h) ? h : null,
                                                accessCheck: qc.IsTrustedPeer,
                                                sessionAccessCheck: (p, id, ct) => qc.AuthorizeIncomingSessionAsync(p, id, TransportType.Wan, ct),
                                                initialControlStream: connection.Stream,
                                                sessionRegisteredCallback: (protoId, conn, str) => qc.RegisterProtocolSessionAsync(targetPeer.Id, protoId, conn, str, workerGen),
                                                sessionUnregisteredCallback: (protoId, conn) => qc.UnregisterProtocolSessionAsync(targetPeer.Id, protoId, conn),
                                                recoveryConsent: qc.AuthorizeRecoverableSessionAsync,
                                                cancelRecoverableConsent: qc.CancelRecoverableConsent,
                                                recoveryFinished: qc.FinishRecoverableSession,
                                                sessionStateChanged: qc.RaiseSessionState,
                                                transportOptions: qc.PeerTransport,
                                                recoveryHandlerFinished: qc.RecoveryHandlerFinished,
                                                protocolAccessCheck: (p, id) => qc.CanAccessApplicationProtocol(p, id, TransportType.Wan));

                                            if (predecessor!=null)
                                            {
                                                await qc.PromoteAsync(predecessor,mux,connection.Stream,token).ConfigureAwait(false);
                                                predecessor=null;
                                            }
                                            else
                                            {
                                                await mux.StartAsync(token).ConfigureAwait(false);
                                                qc.RegisterPeerMultiplexer(targetPeer.Id, mux);
                                                sessionHandedOff = true;
                                                handshakeCts.CancelAfter(Timeout.InfiniteTimeSpan);
                                            }
                                        }
                                    }
                                    else if (transport == TransportType.Tor && (torChannel != null || handshakePeer.TorChannel != null))
                                    {
                                        var activeChannel = torChannel ?? handshakePeer.TorChannel!;
                                        var dummyConn = await activeChannel.OpenSecureAsync(qc,targetPeer,guid,token).ConfigureAwait(false);
                                        try
                                        {
                                            // The handshake initiator is not necessarily the logical QUIC client.
                                            // Let the multiplexer establish its control stream according to the same
                                            // deterministic identity ordering used by the native QUIC path instead of
                                            // unconditionally waiting for an inbound stream as the legacy Tor path did.
                                            bool isServer = QuicPunchConnection.AmIServer(qc.GetCurrentPeer(transport), targetPeer);
                                            var mux = new Multiplexer.QuicPeerMultiplexer(
                                                dummyConn,
                                                targetPeer,
                                                isServer,
                                                protocolLookup: id => qc.ProtocolHandlers.TryGetValue(id, out var h) ? h : null,
                                                accessCheck: qc.IsTrustedPeer,
                                                sessionAccessCheck: (p, id, ct) => qc.AuthorizeIncomingSessionAsync(p, id, TransportType.Tor, ct),
                                                sessionRegisteredCallback: (protoId, conn, str) => qc.RegisterProtocolSessionAsync(targetPeer.Id, protoId, conn, str, workerGen),
                                                sessionUnregisteredCallback: (protoId, conn) => qc.UnregisterProtocolSessionAsync(targetPeer.Id, protoId, conn),
                                                recoveryConsent: qc.AuthorizeRecoverableSessionAsync,
                                                cancelRecoverableConsent: qc.CancelRecoverableConsent,
                                                recoveryFinished: qc.FinishRecoverableSession,
                                                sessionStateChanged: qc.RaiseSessionState,
                                                transportOptions: qc.PeerTransport,
                                                recoveryHandlerFinished: qc.RecoveryHandlerFinished,
                                                protocolAccessCheck: (p, id) => qc.CanAccessApplicationProtocol(p, id, TransportType.Tor));

                                            await qc.StartTorMultiplexerAsync(targetPeer, mux, token).ConfigureAwait(false);

                                            sessionHandedOff = true;
                                            handshakeCts.CancelAfter(Timeout.InfiniteTimeSpan);
                                        }
                                        catch (OperationCanceledException)
                                        {
                                            try { await dummyConn.DisposeAsync().ConfigureAwait(false); } catch { }
                                            throw;
                                        }
                                        catch (Exception ex)
                                        {
                                            QuicPunchLog.Error("[TOR QUIC HANDLER ERROR]", ex);
                                            try { await dummyConn.DisposeAsync().ConfigureAwait(false); } catch { }
                                        }
                                    }
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                session.MarkRejected();
                                session.ResponsePayloadTcs.TrySetResult(Array.Empty<byte>());
                                try { nudp?.Dispose(); } catch { }
                            }
                            catch (InvalidOperationException)
                            {
                                session.MarkRejected();
                                session.ResponsePayloadTcs.TrySetResult(Array.Empty<byte>());
                                try { nudp?.Dispose(); } catch { }
                            }
                            catch (Exception ex)
                            {
                                session.MarkRejected();
                                session.ResponsePayloadTcs.TrySetResult(Array.Empty<byte>());
                                QuicPunchLog.Error("[HandshakeHandler] Error processing handshake request", ex);
                                try { nudp?.Dispose(); } catch { }
                            }
                            finally
                            {
                                if (predecessor!=null) qc.ReleaseOverlap(predecessor);
                                qc.UnregisterIncomingWorker(guid);
                                if (transportReserved) qc.ReleasePeerTransport(peerId, transportGeneration);
                                if (!sessionHandedOff)
                                {
                                    try { decisionLinkedCts?.Dispose(); } catch { }
                                    try { handshakeCts.Dispose(); } catch { }
                                }
                            }
                        });
                        _ = worker.Task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                        return;
                    }

                case HandShakeType.Accept:
                    if ((transport == TransportType.Tor || remotePort > 0) && qc._manager.CompleteRemote(guid, peerId, handshakePeer.CertHash, connectionType,
                        transport, remoteEndPoint, new HandshakeDecision(true, remotePort, null, remoteCandidates) { Offer=remoteOffer, ControlRoute=alternateControl }, alternateRoute))
                    {
                        QuicPunchLog.Info($"Received handshake ACCEPT from {remoteEndPoint} (Candidates: {remoteCandidates.Count})");
                    }
                    return;

                case HandShakeType.Decline or HandShakeType.Unsupported:
                    QuicPunchLog.Info($"Handshake {handShakeType} from {remoteEndPoint}");
                    qc._manager.CompleteRemote(guid, peerId, handshakePeer.CertHash, connectionType,
                        transport, remoteEndPoint, new HandshakeDecision(false, null, null), alternateRoute);
                    return;
            }
        }

        private static void ResendCachedResponse(QuicPunch qc, IncomingHandshakeSession session, EndPoint remoteEndPoint, TransportType transport, TorQuicConnectionManager? torChannel)
        {
            // Preparation may still be gathering candidates or awaiting a local
            // decision. The worker sends the first response; only replay a response
            // that actually exists, without queuing a task for every duplicate.
            if (!session.ResponsePayloadTcs.Task.IsCompletedSuccessfully || session.ResponsePayloadTcs.Task.Result.Length == 0)
                return;
            QuicPunchLog.Info($"[HANDSHAKE IDEMPOTENT] Duplicate Handshake Request received for existing session {session.ConnectionGuid}. Resending cached response.");
            _ = Task.Run(async () =>
            {
                try
                {
                    var cachedPayload = await session.ResponsePayloadTcs.Task.WaitAsync(qc.LifecycleToken).ConfigureAwait(false);
                    if (cachedPayload != null && cachedPayload.Length > 0)
                    {
                        await qc.SendResponseAsync(cachedPayload, remoteEndPoint, transport, torChannel).ConfigureAwait(false);
                    }
                }
                catch (Exception swallowed) { QuicPunchLog.Recovered("Cached handshake response not resent", swallowed); }
            });
        }
    }
}
