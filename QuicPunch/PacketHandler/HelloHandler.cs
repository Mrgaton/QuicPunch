using QuicPunch.Helpers;
using System.IO.Hashing;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TransportType = QuicPunch.QuicPunch.TransportType;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunch.PacketHandler
{
    internal class HelloHandler
    {
        private const int MaxCertificateBytes = 16 * 1024;

        private static async Task ReplyAsync(QuicPunch qc, byte[] payload, EndPoint endpoint,
            TransportType transport, TorQuicConnectionManager? channel)
        {
            try { await qc.SendResponseAsync(payload, endpoint, transport, channel).ConfigureAwait(false); }
            // A simultaneous Tor dial may retire this exact lane before its Hello or ACK is written.
            catch (Exception ex) when (channel is { IsClosed: true } && ex is IOException or ObjectDisposedException or OperationCanceledException) { QuicPunchLog.Recovered("Hello response not sent", ex); }
            catch (Exception ex) { QuicPunchLog.Error("[HELLO HANDLER] Could not send response", ex); }
        }

        private static byte[] ReadRequiredBytes(BinaryReader reader, int count)
        {
            byte[] value = reader.ReadBytes(count);
            if (value.Length != count)
                throw new InvalidDataException($"Truncated Hello payload: expected {count} bytes, received {value.Length}.");
            return value;
        }

        internal static void HandleHello(QuicPunch qc, BinaryReader r, UdpClient? udp, EndPoint remoteEndPoint, byte[] buffer, byte messageType, TransportType transport = TransportType.Wan, TorQuicConnectionManager? torChannel = null, bool isLanDiscovery = false) {
            try
            {
                if (qc.LifecycleState == QuicPunch.QuicPunchLifecycleState.Disposed || qc.LifecycleState == QuicPunch.QuicPunchLifecycleState.Stopped)
                    return;

                bool lanRequest = messageType == (byte)MessageType.LanChallenge;
                bool lanReply = messageType == (byte)MessageType.LanChallengeReply;
                var certHash = ReadRequiredBytes(r, qc.GetCurrentPeer(transport).CertHash.Length);

                if ((qc.CurrentPeer.CertHash != null && CryptographicOperations.FixedTimeEquals(certHash, qc.CurrentPeer.CertHash)) ||
                    (qc.TorCurrentPeer?.CertHash != null && CryptographicOperations.FixedTimeEquals(certHash, qc.TorCurrentPeer.CertHash)))
                {
                    return;
                }

                var peerId = new Guid(XxHash128.Hash(certHash));
                bool isKnownPeer = qc.AvailablePeers.TryGetValue(peerId, out var peer) && peer?.DeviceCertificate != null;

                var flags = new ConnectionFlags(r.ReadByte());

                IPAddress[] addresses = EndpointAddressCodec.ReadList(r);

                ushort[] portArray = PortAdvertisementCodec.ReadDiscovery(r, flags, "Hello");
                ushort hostPort = PortAdvertisementCodec.ReadHostPort(r, flags);
                int senderControlPort = portArray.Length > 0
                    ? portArray[0]
                    : (remoteEndPoint is IPEndPoint ipPort ? ipPort.Port : 0);

                IPEndPoint targetControlEndPoint;
                if (remoteEndPoint is IPEndPoint remoteIpEp)
                {
                    if (!lanRequest && !lanReply && senderControlPort > 0 &&
                        (isLanDiscovery || remoteIpEp.Port == qc.Discovery.LanDiscoveryPort || IPAddress.Broadcast.Equals(remoteIpEp.Address)))
                    {
                        targetControlEndPoint = new IPEndPoint(remoteIpEp.Address, senderControlPort);
                    }
                    else
                    {
                        targetControlEndPoint = remoteIpEp;
                    }
                }
                else
                {
                    targetControlEndPoint = new IPEndPoint(IPAddress.Loopback, senderControlPort);
                }

                byte nameSize = r.ReadByte();
                var nameBytes = ReadRequiredBytes(r, nameSize);

                var certSize = r.ReadUInt16();
                if (certSize == 0 || certSize > MaxCertificateBytes)
                    throw new InvalidDataException($"Invalid certificate size in Hello: {certSize}.");
                var certBytes = ReadRequiredBytes(r, certSize);

                var remoteTicks = r.ReadInt64();
                long nowTicks = PreciseTime.GetCorrectTime().Ticks;
                if ((lanRequest || lanReply) && (remoteTicks <= DateTime.MinValue.Ticks || remoteTicks > DateTime.MaxValue.Ticks)) return;

                var challengeNonce = ReadRequiredBytes(r, 24);
                byte[] remoteSessionNonce = ReadRequiredBytes(r, 32);
                int kemLength = r.ReadUInt16();
                if (kemLength is < 1 or > 2048) return;
                byte[] kem = ReadRequiredBytes(r, kemLength);
                if (lanRequest && (qc.CurrentPeer.CertHash is not { Length: > 0 } localHash ||
                    !CryptographicOperations.FixedTimeEquals(ReadRequiredBytes(r, localHash.Length), localHash)))
                    return;
                if (r.BaseStream.Length - r.BaseStream.Position != CertManager.SignatureLength)
                    return;

                int payloadLength = (int)r.BaseStream.Position;
                byte[] signature = new byte[CertManager.SignatureLength];
                r.ReadExactly(signature);

                byte scope = transport == TransportType.Tor ? (byte)2 : (byte)1;
                // El origen UDP se puede falsificar y cada firma cuesta CPU: quien no escribe desde la
                // dirección conocida de un contacto comparte un presupuesto global.
                if (transport == TransportType.Wan && !(isKnownPeer && remoteEndPoint is IPEndPoint known &&
                    known.Address.Equals(peer!.ActiveEndPoint?.Address)) && !qc.UnknownVerifications.TryTake())
                    return;
                if (!qc.GetCertManager(transport).Device.Accepts(certHash, certBytes) ||
                    !PqIdentity.Verify(certBytes, buffer.AsSpan(0, payloadLength).ToArray(), signature))
                {
                    qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.RejectedIdentity, remoteEndPoint.ToString(), onlyKnown: true);
                    return;
                }
                if (isKnownPeer && (!CryptographicOperations.FixedTimeEquals(peer!.CertHash, certHash) ||
                    peer.DeviceScope != scope))
                {
                    qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.RejectedIdentity, remoteEndPoint.ToString(), onlyKnown: true);
                    return;
                }

                {
                    if (lanRequest)
                    {
                        qc.AnswerLanChallenge(peerId, certHash, challengeNonce, targetControlEndPoint, isKnownPeer ? peer : null);
                        return;
                    }

                    var lanProof = lanReply ? qc.ConsumeLanChallenge(peerId, challengeNonce, certHash, targetControlEndPoint) : null;
                    if (lanReply && lanProof == null) return;
                    using var pendingChallenge = lanReply || isLanDiscovery ? null : qc.ConsumePendingChallenge(challengeNonce);
                    string? routeProbeId = pendingChallenge?.RouteProbeId;
                    if (routeProbeId != null && !qc.ActiveInterrogations.ContainsKey(routeProbeId))
                        return;
                    bool isChallengeFresh = pendingChallenge != null || lanProof != null;
                    if (isLanDiscovery && Math.Abs(nowTicks - (decimal)remoteTicks) > TimeSpan.FromSeconds(2).Ticks)
                        qc.ProbeLanControl(peerId, certHash, targetControlEndPoint, isKnownPeer ? peer : null);
                    // A signed answer to our unexpired one-use challenge proves freshness
                    // without requiring synchronized wall clocks.
                    if (!isChallengeFresh && !PreciseTime.IsTimestampFresh(remoteTicks, nowTicks))
                    {
                        qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.RejectedClock,
                            ((remoteTicks - nowTicks) / TimeSpan.TicksPerSecond).ToString(System.Globalization.CultureInfo.InvariantCulture));
                        return;
                    }
                    if (pendingChallenge?.ExpectedCertHash is { Length: > 0 } expectedCertHash &&
                        !CryptographicOperations.FixedTimeEquals(expectedCertHash, certHash))
                    {
                        QuicPunchLog.Info($"HELLO: certificate identity did not match the token used for interrogation from {remoteEndPoint}.");
                        return;
                    }

                    if (isKnownPeer && !peer!.AdmitVerifiedHello(certBytes, certHash, scope, remoteTicks, isChallengeFresh))
                        return;
                    qc.ConnectionTraces.Record(peerId, global::QuicPunch.Diagnostics.ConnectionStep.Reply, remoteEndPoint.ToString());
                    QuicPunchLog.Info($"[HELLO HANDLER] Received {(MessageType)messageType} from {remoteEndPoint} over {transport}");
                    string? peerName = Encoding.UTF8.GetString(nameBytes);
                    if (transport == TransportType.Tor && string.IsNullOrWhiteSpace(peerName))
                    {
                        peerName = "tor-" + Convert.ToHexString(certHash.AsSpan(0,8)).ToLowerInvariant();
                    }
                    // A Tor ACK can advertise third-party certificate hashes. Share
                    // them only after trust and a fresh reply to our own challenge.
                    bool sharePeers = false; // No contact list before channel authorization.
                    if (!isKnownPeer)
                    {
                        var peerInfo = new PeerInfo()
                        {
                            ActiveEndPoint = targetControlEndPoint,
                            ActiveTransport = transport,
                            TorChannel = torChannel,
                            OnionAddress = torChannel?.RemoteOnion,
                            Addresses = addresses,
                            Name = peerName,
                            NetworkType = Utilities.GetNetworkType(flags),
                            ConnectionFlags = flags,
                            PortArray = portArray,
                            PreferredPort = hostPort,
                            LastSeenHelloTicks = remoteTicks,
                            ProbePublicKey = kem,
                            SessionNonce = remoteSessionNonce
                        };

                        peerInfo.SetDevice(certBytes, certHash, scope);
                        bool certTransferred = false;
                        try
                        {
                            pendingChallenge?.ApplyLocalEntropy(peerInfo);
                            peerInfo.InitSession(transport);
                            if (transport == TransportType.Wan)
                                qc.SelectControlRoute(peerInfo, targetControlEndPoint, reset: true);
                            if (lanProof != null) QuicPunch.RecordLanClock(peerInfo, lanProof, remoteTicks);
                            peerInfo.MarkAvailabilityConfirmed();

                            if (qc.TryAdmitAuthenticatedPeer(peerInfo))
                            {
                                certTransferred = true;
                                QuicPunchLog.Info($"[HELLO HANDLER] Node '{qc.GetCurrentPeer(transport).Name}' added peer {peerId} ({peerInfo.Name}) to AvailablePeers!");
                                qc.RaisePeerAvailable(peerInfo);
                                qc.CancelMatchingInterrogations(peerInfo, routeProbeId);
                                qc.UpdateSavedPeerIfPresent(peerInfo);
                                qc.RecordAuthenticatedPeerActivity(peerInfo);

                                if (!lanReply)
                                {
                                    var responseHello = qc.GenerateHelloPayload(MessageType.Hello, true, challengeNonce, transport, targetPeer: peerInfo);
                                    _ = ReplyAsync(qc, responseHello, targetControlEndPoint, transport, torChannel);
                                    _ = ReplyAsync(qc, qc.GenerateAck(sharePeers, transport), targetControlEndPoint, transport, torChannel);
                                }


                            }
                            else
                            {
                                peerInfo.Dispose();
                                certTransferred = true;
                            }
                        }
                        catch
                        {
                            // Once admitted, the node owns this peer. An application
                            // callback failure must not dispose its live certificate.
                            if (!certTransferred) peerInfo.Dispose();
                            certTransferred = true;
                            throw;
                        }

                        return;
                    }
                    else
                    {
                        if (torChannel != null)
                        {
                            lock (qc.HandshakeCoordinationLock)
                            {
                                if (peer!.TorChannel is { IsClosed: false } current && !ReferenceEquals(current, torChannel))
                                {
                                    if (current.HasSecureTunnel ||
                                        (qc.TryGetPeerMultiplexer(peer.Id, out var mux) && mux is { IsDisposed: false }) ||
                                        !TorQuicConnectionManager.PreferCandidate(qc.GetCurrentPeer(transport).Id, peer.Id,
                                            current.Role, current.ConnectionId, torChannel.Role, torChannel.ConnectionId))
                                    {
                                        torChannel.Dispose();
                                        return;
                                    }
                                    peer.TorChannel = torChannel;
                                    current.Dispose();
                                }
                                peer.TorChannel = torChannel;
                                peer.OnionAddress = torChannel.RemoteOnion;
                            }
                        }

                        // A known peer may be answering a mobility/rebind challenge.
                        // Reuse the exact local entropy that was advertised with that
                        // challenge before deriving the replacement session keys.
                        pendingChallenge?.ApplyLocalEntropy(peer!);

                        IPEndPoint? previousControlEndPoint = peer!.ActiveEndPoint;
                        bool remoteChanged = peer.SessionNonce == null || !CryptographicOperations.FixedTimeEquals(peer.SessionNonce, remoteSessionNonce);
                        var selected = transport == TransportType.Wan
                            ? qc.SelectControlRoute(peer, targetControlEndPoint,
                                remoteChanged || peer.ActiveTransport != transport || lanProof != null || routeProbeId != null)
                            : targetControlEndPoint;
                        peer.ActiveEndPoint = selected;
                        peer.ActiveTransport = transport;
                        if (addresses != null && addresses.Length > 0)
                        {
                            peer.Addresses = addresses;
                        }
                        peer.ConnectionFlags = flags;
                        peer.PreferredPort = hostPort;
                        if (portArray.Length > 0) peer.PortArray = portArray;
                        peer.NetworkType = Utilities.GetNetworkType(flags);

                        bool localChanged = peer.ActiveLocalSessionNonce == null || !CryptographicOperations.FixedTimeEquals(peer.ActiveLocalSessionNonce, peer.LocalSessionNonce);
                        bool sessionChanged = remoteChanged || localChanged;

                        peer.ProbePublicKey = kem;
                        peer.SessionNonce = remoteSessionNonce;


                        peer.Name = peerName;

                        if (!peer.IsSessionReady || sessionChanged)
                        {
                            peer.InitSession(transport);
                        }

                        if (transport == TransportType.Wan && peer.IsSessionReady && !Equals(previousControlEndPoint, selected))
                            qc.OnWanControlRouteChanged(peer.Id, selected);

                        if (lanProof != null) QuicPunch.RecordLanClock(peer, lanProof, remoteTicks);

                        if (!lanReply && (messageType == (byte)MessageType.Interrogation || sessionChanged))
                        {
                            var responseHello = qc.GenerateHelloPayload(MessageType.Hello, true, challengeNonce, transport, targetPeer: peer);
                            _ = ReplyAsync(qc, responseHello, targetControlEndPoint, transport, torChannel);
                        }

                        // Either side can initiate the periodic availability check.
                        if (messageType == (byte)MessageType.Interrogation || lanProof != null || pendingChallenge?.ExpectedCertHash is { Length: > 0 })
                            peer.MarkAvailabilityConfirmed();
                        else
                            peer.MarkSeen();
                        qc.CancelMatchingInterrogations(peer, routeProbeId);
                        qc.UpdateSavedPeerIfPresent(peer);
                        qc.RecordAuthenticatedPeerActivity(peer);


                    }

                    if (!lanReply)
                        _ = ReplyAsync(qc, qc.GenerateAck(sharePeers, transport), remoteEndPoint, transport, torChannel);
                }
            }
            catch (ObjectDisposedException)
            {
                QuicPunchLog.Info($"[HELLO HANDLER] Packet from {remoteEndPoint} ignored: local cryptographic context or peer already disposed.");
            }
            catch (Exception ex)
            {
                QuicPunchLog.Error($"[HELLO HANDLER ERROR] From {remoteEndPoint}", ex);
            }
        }
    }
}
