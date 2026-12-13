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
        private const int MaxHelloAddresses = 32;
        private const int MaxCertificateBytes = 16 * 1024;
        private const int MaxEphemeralKeyBytes = 1024;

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
                bool isKnownPeer = qc.AvailablePeers.TryGetValue(peerId, out var peer) && peer?.Certificate != null;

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
                var passwordConnection = r.ReadByte() > 0;

                byte[]? passwordNonce = null;
                byte[]? remotePop = null;
                if (passwordConnection && qc.PasswordHash == null)
                {
                    QuicPunchLog.Info("Peer has password connection but current instance doesn't");
                    return;
                }
                else if (passwordConnection)
                {
                    passwordNonce = ReadRequiredBytes(r, 24);
                    remotePop = ReadRequiredBytes(r, 256 / 8);
                }
                else if (qc.PasswordHash != null)
                {
                    if (lanRequest || lanReply) return;
                    QuicPunchLog.Info("Instance requires password authentication, but peer didn't send proof. Requesting re-authentication from " + remoteEndPoint);
                    var challengePayload = qc.GenerateHelloPayload(MessageType.Interrogation, true, transport: transport, targetPeer: peer);
                    _ = qc.SendResponseAsync(challengePayload, targetControlEndPoint, transport, torChannel);
                    return;
                }

                byte[] remoteSessionNonce = ReadRequiredBytes(r, 32);
                ushort ephemeralKeyLen = r.ReadUInt16();
                if (ephemeralKeyLen == 0 || ephemeralKeyLen > MaxEphemeralKeyBytes)
                    throw new InvalidDataException($"Invalid ephemeral ECDH key size in Hello: {ephemeralKeyLen}.");
                byte[] remoteEphemeralKey = ReadRequiredBytes(r, ephemeralKeyLen);

                if (lanRequest && (qc.CurrentPeer.CertHash is not { Length: > 0 } localHash ||
                    !CryptographicOperations.FixedTimeEquals(ReadRequiredBytes(r, localHash.Length), localHash)))
                    return;
                if ((lanRequest || lanReply) && r.BaseStream.Length - r.BaseStream.Position != CertManager.SignatureLength)
                    return;

                int payloadLength = (int)r.BaseStream.Position;
                byte[] signature = new byte[CertManager.SignatureLength];
                r.ReadExactly(signature);

                X509Certificate2? cert = null;
                bool certTransferred = false;
                try
                {
                    byte[] ecdhKeyRaw;
                    if (isKnownPeer)
                    {
                        ecdhKeyRaw = peer!.EcdhPublicKey ?? Array.Empty<byte>();
                    }
                    else
                    {
                        cert = X509CertificateLoader.LoadCertificate(certBytes);

                        var ecdhExt = cert.Extensions[CertManager.EcdhExtensionOid];
                        if (ecdhExt == null)
                        {
                            QuicPunchLog.Info("Certificate missing ECDH extension from " + remoteEndPoint);
                            return;
                        }
                        ecdhKeyRaw = ecdhExt.RawData;

                        var calculatedHash = Sha3Crypto.Hash256(cert.GetPublicKey());
                        if (!CryptographicOperations.FixedTimeEquals(calculatedHash, certHash))
                        {
                            QuicPunchLog.Info("Corrupted cert hash from " + remoteEndPoint);
                            return;
                        }
                    }

                    var signingCert = isKnownPeer ? peer!.Certificate : cert;
                    if (signingCert == null)
                    {
                        QuicPunchLog.Info("HELLO: Missing certificate for signature verification from " + remoteEndPoint);
                        return;
                    }

                    using (var ecdsa = signingCert.GetECDsaPublicKey())
                    {
                        if (ecdsa == null || !Sha3Crypto.VerifyData(ecdsa, buffer.AsSpan(0, payloadLength), signature))
                        {
                            QuicPunchLog.Info("HELLO: Received invalid signature from " + remoteEndPoint);
                            return;
                        }
                    }

                    if (passwordConnection && qc.PasswordHash != null && passwordNonce != null && remotePop != null)
                    {
                        byte[] pop = Sha3Crypto.Hmac256(qc.PasswordHash!, Utilities.Combine(challengeNonce, passwordNonce, certHash));
                        if (!CryptographicOperations.FixedTimeEquals(pop, remotePop))
                        {
                            QuicPunchLog.Info("Error: the peer could not prove password ownership.");
                            return;
                        }
                    }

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
                    if (!isChallengeFresh && !PreciseTime.IsTimestampFresh(remoteTicks, nowTicks)) return;
                    if (pendingChallenge?.ExpectedCertHash is { Length: > 0 } expectedCertHash &&
                        !CryptographicOperations.FixedTimeEquals(expectedCertHash, certHash))
                    {
                        QuicPunchLog.Info($"HELLO: certificate identity did not match the token used for interrogation from {remoteEndPoint}.");
                        return;
                    }

                    if (isKnownPeer)
                    {
                        // The IPv4 and IPv6 receive loops can deliver the same signed
                        // beacon concurrently. Only a fresh one-use proof can reset the clock.
                        long last;
                        do
                        {
                            last = Volatile.Read(ref peer!.LastSeenHelloTicks);
                            if (!isChallengeFresh && remoteTicks <= last)
                            {
                                if (remoteTicks < last)
                                    QuicPunchLog.Info($"HELLO: Replay rejected from {remoteEndPoint}: timestamp {remoteTicks} < last seen {last}.");
                                return;
                            }
                        } while (Interlocked.CompareExchange(ref peer.LastSeenHelloTicks, remoteTicks, last) != last);
                    }
                    QuicPunchLog.Info($"[HELLO HANDLER] Received {(MessageType)messageType} from {remoteEndPoint} over {transport}");
                    string? peerName = Encoding.UTF8.GetString(nameBytes);
                    if (transport == TransportType.Tor && string.IsNullOrWhiteSpace(peerName))
                    {
                        string subject = signingCert.GetNameInfo(X509NameType.SimpleName, false);
                        peerName = subject.Length == 20 && subject.StartsWith("tor-", StringComparison.Ordinal) &&
                            subject.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0 ? CertManager.TorDisplayName(signingCert) : null;
                    }
                    // A Tor ACK can advertise third-party certificate hashes. Share
                    // them only after trust and a fresh reply to our own challenge.
                    bool sharePeers = qc.SharePeers && (transport != TransportType.Tor ||
                        (isChallengeFresh && qc.IsTrustedPeer(certHash)));

                    if (!isKnownPeer)
                    {
                        var peerInfo = new PeerInfo(cert!, ecdhKeyRaw)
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
                            SessionNonce = remoteSessionNonce,
                            EphemeralEcdhPublicKey = remoteEphemeralKey
                        };

                        try
                        {
                            // If this Hello answers one of our interrogations, reuse the
                            // exact local entropy that was sent in that challenge.
                            pendingChallenge?.ApplyLocalEntropy(peerInfo);
                            peerInfo.InitSession(qc, transport);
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
                                    _ = qc.SendResponseAsync(responseHello, targetControlEndPoint, transport, torChannel);
                                    _ = qc.SendResponseAsync(qc.GenerateAck(sharePeers, transport), targetControlEndPoint, transport, torChannel);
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

                        peer.SessionNonce = remoteSessionNonce;
                        peer.EphemeralEcdhPublicKey = remoteEphemeralKey;

                        if (torChannel != null)
                        {
                            bool hasActiveMux = qc.IsPeerMultiplexerActiveOrConnecting(peer.Id)
                                || (qc.TryGetPeerMultiplexer(peer.Id, out var existingMux) && existingMux != null && !existingMux.IsDisposed);

                            if (peer.TorChannel == null || peer.TorChannel.IsClosed)
                            {
                                peer.TorChannel = torChannel;
                                peer.OnionAddress = torChannel.RemoteOnion;
                            }
                            else if (!ReferenceEquals(peer.TorChannel, torChannel))
                            {
                                if (sessionChanged && !hasActiveMux)
                                {
                                    try { peer.TorChannel.Dispose(); } catch { }
                                    peer.TorChannel = torChannel;
                                    peer.OnionAddress = torChannel.RemoteOnion;
                                }
                            }
                        }

                        peer.Name = peerName;

                        if ((!peer.IsSessionReady || sessionChanged) && peer.EcdhPublicKey != null)
                        {
                            peer.InitSession(qc, transport);
                        }

                        if (transport == TransportType.Wan && peer.IsSessionReady && !Equals(previousControlEndPoint, selected))
                            qc.OnWanControlRouteChanged(peer.Id, selected);

                        if (lanProof != null) QuicPunch.RecordLanClock(peer, lanProof, remoteTicks);

                        if (!lanReply && (messageType == (byte)MessageType.Interrogation || sessionChanged))
                        {
                            var responseHello = qc.GenerateHelloPayload(MessageType.Hello, true, challengeNonce, transport, targetPeer: peer);
                            _ = qc.SendResponseAsync(responseHello, targetControlEndPoint, transport, torChannel);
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
                        _ = qc.SendResponseAsync(qc.GenerateAck(sharePeers, transport), remoteEndPoint, transport, torChannel);
                }
                finally
                {
                    if (!certTransferred && cert != null)
                    {
                        cert.Dispose();
                    }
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
