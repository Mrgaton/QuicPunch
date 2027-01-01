using QuicPunch.Helpers;
using QuicPunch.Security;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace QuicPunch
{
    internal partial class QuicPunchConnection
    {
        private static string? _androidQuicUnavailableReason;
        internal static string? AndroidQuicUnavailableReason => Volatile.Read(ref _androidQuicUnavailableReason);

        static QuicPunchConnection()
        {
            MsQuicNativeLoader.EnsureLoaded();
        }

        //TODO: also implement stun to retrieve external port?
        public static async Task<(bool Success, UdpClient? client, IPEndPoint? remoteEndpoint, IPEndPoint? alternate)> OpenPortCore(
            PeerInfo ownPeer, UdpClient nudp, PeerInfo remotePeer, IReadOnlyList<CandidateEndpoint>? remoteCandidates,
            ushort peerPort, Guid connectionGuid, CancellationToken mainCt, byte[]? passwordHash = null,
            Func<IPEndPoint, IPEndPoint>? translate = null, Func<IPEndPoint, long?>? lanTimestamp = null,
            Func<IPAddress, bool>? isOnLocalLink = null, IPAddress? alternateLanAddress = null,
            bool? opensPathsFirst = null, ProbeCapabilities? capabilities = null)
        {
            try
            {
                QuicPunchLog.Info($"[HOLE PUNCH] Starting UDP connectivity checks with peer {remotePeer.Name ?? "Peer"} ({remotePeer.Id}) (Guid: {connectionGuid})");
                using var punchCts = CancellationTokenSource.CreateLinkedTokenSource(mainCt);
                var localTargets = isOnLocalLink == null ? [] : BuildProbeTargets(remotePeer, remoteCandidates, peerPort,
                    exactDataFirst: true, isOnLocalLink: isOnLocalLink)
                    .Where(target => isOnLocalLink(target.Address)).Take(8).ToArray();
                if (alternateLanAddress != null && peerPort != 0 && isOnLocalLink?.Invoke(alternateLanAddress) == true &&
                    remoteCandidates is not { Count: > 0 } && !localTargets.Any(ep => ep.Address.Equals(alternateLanAddress)))
                    localTargets = [.. localTargets, new IPEndPoint(alternateLanAddress, peerPort)];
                bool dualStack = localTargets.Any(ep => ep.AddressFamily == AddressFamily.InterNetwork) &&
                    localTargets.Any(ep => ep.AddressFamily == AddressFamily.InterNetworkV6);
                IPEndPoint? alternate = null;
                Task sender = SendLoopAsync(nudp, remotePeer, remoteCandidates, peerPort,
                    connectionGuid, ownPeer, passwordHash, punchCts.Token, translate, lanTimestamp, localTargets);
                var claim = new PathClaim();
                Task<(UdpClient? Socket, IPEndPoint? Endpoint)> primary = ReceivePrimary();
                Task<(UdpClient? Socket, IPEndPoint? Endpoint)>? birthday = passwordHash == null ? null :
                    SearchPortsAsync(opensPathsFirst ?? !AmIServer(ownPeer, remotePeer), nudp, connectionGuid, ownPeer, remotePeer,
                        remoteCandidates, peerPort, passwordHash, translate, capabilities, punchCts.Token, claim);
                (UdpClient? Socket, IPEndPoint? Endpoint) nominated = (null, null);
                try
                {
                    var pending = new List<Task<(UdpClient? Socket, IPEndPoint? Endpoint)>> { primary };
                    if (birthday != null) pending.Add(birthday);
                    while (pending.Count > 0)
                    {
                        var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                        pending.Remove(completed);
                        var result = await completed.ConfigureAwait(false);
                        if (result.Endpoint == null) continue;
                        nominated = result;
                        break;
                    }
                }
                finally
                {
                    punchCts.Cancel();
                    await sender.ConfigureAwait(false);
                    await primary.ConfigureAwait(false);
                    if (birthday != null)
                    {
                        var extra = await birthday.ConfigureAwait(false);
                        if (extra.Socket != null && !ReferenceEquals(extra.Socket, nominated.Socket)) extra.Socket.Dispose();
                    }
                }
                var remoteEndpoint = nominated.Endpoint;
                async Task<(UdpClient? Socket, IPEndPoint? Endpoint)> ReceivePrimary() =>
                    (nudp, await ReceiveHoleLoopAsync(nudp, connectionGuid, ownPeer, remotePeer, passwordHash,
                        punchCts.Token, lanTimestamp, localTargets.Length > 0 ? isOnLocalLink : null,
                        dualStack ? ep => alternate = ep : null, capabilities, claim: claim).ConfigureAwait(false));

                if (remoteEndpoint == null)
                {
                    QuicPunchLog.Info($"[HOLE PUNCH] Failed to hole-punch with {remotePeer.Name ?? "Peer"}: no candidate response received within timeout.");
                    return default;
                }

                QuicPunchLog.Info($"[HOLE PUNCH] Succeeded! Nominated peer-reflexive endpoint: {remoteEndpoint}");
                if (!ReferenceEquals(nominated.Socket, nudp))
                {
                    nudp.Dispose();
                    alternate = null; // Only valid for the socket that verified the challenge.
                }
                return (true, nominated.Socket, remoteEndpoint, alternate);
            }
            catch (OperationCanceledException)
            {
                QuicPunchLog.Info($"[HOLE PUNCH] Canceled for peer {remotePeer.Name ?? "Peer"}.");
                return default;
            }
            catch (Exception ex)
            {
                QuicPunchLog.Error($"Error in OpenPortCore: {ex.Message}", ex);
                return default;
            }
        }


        public static async Task<(QuicConnection Connection, Stream Stream)> InitQuicConnectionCore(
            QuicPunch? qc, PeerInfo ownPeer, UdpClient nudp, PeerInfo remotePeer, IReadOnlyList<CandidateEndpoint>? remoteCandidates,
            ushort peerPort, Guid connectionGuid, PqIdentity ownCertificate, CancellationToken mainCt, byte[] probeSecret,RouteAgreement? agreement=null, IPEndPoint? controlRoute=null)
        {
            if (qc!=null && (agreement==null || !qc.RouteCurrent(agreement))) throw new IOException("Stale route.");
            using var routeKey = new global::QuicPunch.Security.ProbeKey(agreement==null
                ? probeSecret.ToArray() : Sha3Crypto.Hmac256(probeSecret,agreement.Digest));
            bool isServer = agreement?.Server ?? AmIServer(ownPeer, remotePeer);
            // The server may finish the UDP checks first: accept its notice from the beginning.
            using var readyKey = isServer ? null : qc?.ExpectQuicReady(connectionGuid, remotePeer, routeKey.Bytes);

            using var openPortCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var openPortLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(mainCt, openPortCts.Token);

            Func<IPEndPoint, IPEndPoint>? translate = qc == null ? null : qc.TranslateWanTarget;
            Func<IPEndPoint, long?>? lanTimestamp = qc == null ? null : endpoint => qc.GetLanProbeTimestamp(remotePeer, endpoint);
            void PunchFailed()
            {
                if (!mainCt.IsCancellationRequested)
                    qc?.ConnectionTraces.Record(remotePeer.Id, global::QuicPunch.Diagnostics.ConnectionStep.PunchFailed,
                        $"{remoteCandidates?.Count ?? 0} candidato(s), puerto {peerPort}");
            }

            var capabilities = new ProbeCapabilities(qc?.LocalPathSupport() ?? PathSupport.None);
            (bool Success, UdpClient? client, IPEndPoint? remoteEndpoint, IPEndPoint? alternate) udpResult;
            try
            {
                udpResult = await OpenPortCore(ownPeer, nudp, remotePeer, remoteCandidates, peerPort, connectionGuid, openPortLinkedCts.Token,
                    routeKey.Bytes, translate, lanTimestamp, qc == null ? null : qc.Discovery.IsOnLocalLink,
                    qc?.GetAlternateLanAddress(remotePeer), agreement?.OpensPathsFirst ?? !isServer, capabilities)
                    .WaitAsync(openPortLinkedCts.Token);
            }
            catch (OperationCanceledException)
            {
                PunchFailed();
                throw;
            }

            if (!udpResult.Success || udpResult.remoteEndpoint == null)
            {
                PunchFailed();
                try { nudp.Dispose(); } catch { }
                return (null!, null!);
            }
            qc?.ConnectionTraces.Record(remotePeer.Id, global::QuicPunch.Diagnostics.ConnectionStep.PunchOk, udpResult.remoteEndpoint.ToString());

            nudp = udpResult.client!;
            var localPort = ((IPEndPoint)nudp.Client.LocalEndPoint!).Port;
            if (agreement!=null) MobilityLog.Record(isServer ? "listener" : "client",agreement.Network,
                detail:agreement.Reason+"-"+udpResult.remoteEndpoint.AddressFamily);
            var auth = new PeerAuthentication(connectionGuid, qc?.PasswordHash, qc?.PoolId ?? [],
                remotePeer.DeviceCertificate, () => qc == null || (!qc.IsConnectionPaused(remotePeer.Id) &&
                !qc.AccessController.IsExplicitlyDenied(remotePeer.CertHash) && agreement!=null && qc.RouteCurrent(agreement)),
                () => qc?.IsTrustedPeer(remotePeer)==true,agreement);

            // Both sides have verified a probe of the other one, so both reach the same conclusion.
            using var maskKey = capabilities.PeerMasks && MsQuicBridgeTransport.MaskSupported
                ? new ProbeKey(ConnectivityProbe.MaskKey(routeKey.Bytes)) : null;
            QuicPunchLog.Info($"[QUIC] Headers {(maskKey != null ? "masked with the key of this attempt" : "not masked: one of the two versions does not support it")}.");

            // From here on the sockets belong to the link; QUIC only sees this device.
            var paths = capabilities.UsesPaths && qc != null
                ? new Multipath.MultipathLink(nudp, udpResult.remoteEndpoint, udpResult.alternate, routeKey.Bytes, isServer, qc.PathHost()) : null;
            QuicPunchLog.Info($"[PATHS] {(paths != null ? "Several paths at once" : "A single path")} (this device: {capabilities.Paths}, peer: {capabilities.PeerPaths}).");

            QuicConnection? connection = null;
            QuicStream? stream = null;
            string? failure = null;

            QuicPunchLog.Info($"\n--- QUIC Establishment: Acting as {(isServer ? "SERVER" : "CLIENT")} --- LocalPort: {localPort} -> Nominated Remote: {udpResult.remoteEndpoint}");

            using var attemptCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(mainCt, attemptCts.Token);

            try
            {
                if (isServer)
                {
                    (connection, stream) = await TryRunBridgeServer(localPort, ownCertificate, remotePeer.CertHash, paths == null ? nudp : null, linkedCts.Token, async () =>
                    {
                        if (qc != null)
                        {
                            QuicPunchLog.Info($"[QUIC SERVER] Bound listener on port {localPort}. Sending QUIC_READY signal to client...");
                            await qc.SendQuicReadyAsync(remotePeer, connectionGuid, (ushort)localPort, QuicPunch.TransportType.Wan, linkedCts.Token, routeKey.Bytes, controlRoute).ConfigureAwait(false);
                        }
                    }, auth, maskKey?.Bytes, paths).ConfigureAwait(false);
                }
                else
                {
                    if (qc != null)
                    {
                        QuicPunchLog.Info($"[QUIC CLIENT] Awaiting QUIC_READY signal from server {remotePeer.Name}...");
                        try
                        {
                            // QUIC_READY can be lost during UDP rebinding. The listener is
                            // normally up within milliseconds; retrying a real connection is
                            // more useful than waiting most of the handshake budget here.
                            await qc.WaitForQuicReadyAsync(connectionGuid, remotePeer.Id, QuicReadyPatience, linkedCts.Token).ConfigureAwait(false);
                            QuicPunchLog.Info($"[QUIC CLIENT] Received QUIC_READY signal from server {remotePeer.Name}. Proceeding to connect...");
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex)
                        {
                            QuicPunchLog.Info($"[QUIC CLIENT] WaitForQuicReady notice: {ex.Message}");
                        }
                        finally
                        {
                            qc.UnregisterPendingQuicReady(connectionGuid);
                        }
                    }

                    (connection, stream) = paths != null
                        ? await TryRunBridgeClient(udpResult.remoteEndpoint, ownCertificate, remotePeer.CertHash, 0, null, linkedCts.Token, NoServerName, auth, maskKey?.Bytes, paths).ConfigureAwait(false)
                        : await ConnectVerifiedPathsAsync(udpResult.remoteEndpoint, udpResult.alternate,
                        target => TryRunClient(target, ownCertificate, remotePeer.CertHash, localPort, nudp, linkedCts.Token, authentication: auth, mask: maskKey?.Bytes),
                        linkedCts.Token).ConfigureAwait(false);
                }

                if (connection != null && stream != null)
                {
                    paths?.Activate();
                    var connectedEndpoint = connection.RemoteEndPoint is IPEndPoint actual
                        ? EndpointAddressCodec.Normalize(actual) : udpResult.remoteEndpoint;
                    QuicPunchLog.Info($"[SUCCESS] QUIC connection established with {remotePeer.Name ?? "Peer"} ({connectedEndpoint})! Path MTU: {connection.PathMtu} bytes");

                    if (agreement?.Revision is null or 0) UpdateQuicEndPoint(remotePeer, connectedEndpoint);
                    // The QUIC socket has a different port from the control socket.
                    if (connection.DatagramChannel != null)
                    {
                        connection.DatagramChannel.OnPeerAddressChanged += newEp =>
                        {
                            if (qc!=null && (!qc.TryGetPeerMultiplexer(remotePeer.Id,out var owner) ||
                                !ReferenceEquals(owner?.PhysicalConnection,connection))) return;
                            UpdateQuicEndPoint(remotePeer, newEp);
                        };
                    }

                    if (agreement?.Revision is null or 0 && connection.TryGetTelemetry(out var telem))
                    {
                        remotePeer.LastTelemetry = telem;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                QuicPunchLog.Info($"[QUIC] {(isServer ? "Listening" : "Connecting")} timed out.");
                failure = "tiempo de espera agotado";
            }
            catch (Exception ex)
            {
                if (OperatingSystem.IsAndroid() && ex.GetBaseException() is DllNotFoundException missingLibrary)
                    Volatile.Write(ref _androidQuicUnavailableReason,
                        $"Android native MsQuic transport could not load: {missingLibrary.Message}");
                QuicPunchLog.Error("[QUIC] Failure", ex);
                failure = ex.GetBaseException().Message;
            }
            finally
            {
                if (paths == null) try { nudp?.Dispose(); } catch { }
            }

            if (connection == null || stream == null)
            {
                if (paths != null) await paths.DisposeAsync().ConfigureAwait(false);
                if (connection != null)
                    try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }

                if (stream != null)
                    try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }

                QuicPunchLog.Info(mainCt.IsCancellationRequested
                    ? $"[QUIC] Connection attempt with {remotePeer.Name ?? "Peer"} canceled."
                    : $"[QUIC] Could not establish connection with {remotePeer.Name ?? "Peer"}.");
                if (!mainCt.IsCancellationRequested)
                    qc?.ConnectionTraces.Record(remotePeer.Id, global::QuicPunch.Diagnostics.ConnectionStep.QuicFailed, failure);
                return (null!, null!);
            }

            qc?.ConnectionTraces.Record(remotePeer.Id, global::QuicPunch.Diagnostics.ConnectionStep.QuicOk, connection.RemoteEndPoint?.ToString());
            return (connection, stream);
        }

        private static readonly TimeSpan QuicReadyPatience = TimeSpan.FromMilliseconds(600);

        internal static void UpdateQuicEndPoint(PeerInfo peer, IPEndPoint endpoint) =>
            peer.QuicEndPoint = new IPEndPoint(endpoint.Address, endpoint.Port);

        public static async Task<IPEndPoint?> ReceiveHoleLoopAsync(
            UdpClient udp, Guid connectionGuid, PeerInfo ownPeer, PeerInfo remotePeer,
            byte[]? passwordHash, CancellationToken token, Func<IPEndPoint, long?>? lanTimestamp = null,
            Func<IPAddress, bool>? isOnLocalLink = null, Action<IPEndPoint>? verifiedAlternate = null,
            ProbeCapabilities? capabilities = null, int bufferSize = 65536, PathClaim? claim = null)
        {
            if (passwordHash == null) return null;
            var challenges = new Dictionary<IPEndPoint, Guid>();
            var answersFrom = new Dictionary<IPEndPoint, long>();
            using var receiveWindow = CancellationTokenSource.CreateLinkedTokenSource(token);
            CancellationToken receiveToken = receiveWindow.Token;
            IPEndPoint? fallback = null;
            IPEndPoint? firstLocal = null;

            byte[] receiveBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                while (!receiveToken.IsCancellationRequested)
                {
                    try
                    {
                        EndPoint remoteEndPoint = udp.Client.AddressFamily == AddressFamily.InterNetworkV6
                            ? new IPEndPoint(IPAddress.IPv6Any, 0)
                            : new IPEndPoint(IPAddress.Any, 0);

                        SocketReceiveFromResult result = await udp.Client.ReceiveFromAsync(
                            receiveBuffer.AsMemory(0, bufferSize),
                            SocketFlags.None,
                            remoteEndPoint,
                            receiveToken).ConfigureAwait(false);

                        int bytesRead = result.ReceivedBytes;

                        if (!ConnectivityProbe.TryVerify(receiveBuffer.AsSpan(0, bytesRead), connectionGuid,
                            ownPeer, remotePeer, passwordHash, out var challenge, out var echo))
                            continue;
                        capabilities?.Read(challenge, passwordHash);

                        var senderEp = EndpointAddressCodec.Normalize((IPEndPoint)result.RemoteEndPoint);
                        if (!challenges.TryGetValue(senderEp, out var expectedEcho))
                        {
                            // Bound memory even if an authenticated peer advertises many paths.
                            if (challenges.Count >= 64) continue;
                            expectedEcho = ConnectivityProbe.NewChallenge(passwordHash, paths: capabilities?.Paths ?? PathSupport.None);
                            challenges.Add(senderEp, expectedEcho);
                        }
                        bool verifiedReturnPath = echo == expectedEcho;
                        // We already sent the final burst for this endpoint. While waiting
                        // for the other family, don't echo the peer's final burst back.
                        if (verifiedReturnPath && (senderEp.Equals(firstLocal) || senderEp.Equals(fallback))) continue;
                        if (claim is { Competing: true })
                        {
                            // Returning the challenge of an answer lets the peer choose this path. While several
                            // sockets compete only the one that owns the attempt may do it; the others ask again.
                            if (verifiedReturnPath && !claim.TryTake(udp)) continue;
                            if (!verifiedReturnPath && echo != Guid.Empty) challenge = Guid.Empty;
                        }
                        byte[] reply = ConnectivityProbe.Create(connectionGuid, expectedEcho, challenge,
                            ownPeer, remotePeer, passwordHash, lanTimestamp?.Invoke(senderEp));
                        if (!verifiedReturnPath && CrossesNats(senderEp))
                        {
                            if (answersFrom.TryAdd(senderEp, Environment.TickCount64 + (long)AnswerHold.TotalMilliseconds))
                            {
                                _ = AnswerLaterAsync(reply, senderEp);
                                continue;
                            }
                            if (Environment.TickCount64 < answersFrom[senderEp]) continue;
                        }
                        for (int attempt = 0; attempt < (verifiedReturnPath ? 4 : 1); attempt++)
                            await udp.SendAsync(reply, senderEp, receiveToken).ConfigureAwait(false);
                        if (!verifiedReturnPath) continue;
                        if (isOnLocalLink == null) return senderEp;
                        if (isOnLocalLink(senderEp.Address))
                        {
                            if (verifiedAlternate == null) return senderEp;
                            if (firstLocal == null)
                            {
                                // Allow one more fast probe round. Duplicates must not extend it.
                                firstLocal = senderEp;
                                receiveWindow.CancelAfter(TimeSpan.FromMilliseconds(40));
                            }
                            else if (senderEp.AddressFamily != firstLocal.AddressFamily)
                            {
                                verifiedAlternate(senderEp);
                                return firstLocal;
                            }
                            continue;
                        }
                        // A hairpin can answer before the direct link. Keep that verified
                        // result as a fallback while the local probes finish.
                        if (firstLocal == null && fallback == null)
                        {
                            fallback = senderEp;
                            receiveWindow.CancelAfter(TimeSpan.FromMilliseconds(350));
                        }
                    }
                    catch (OperationCanceledException) when (receiveToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize) { continue; }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.OperationAborted
                                                         or SocketError.Interrupted)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        QuicPunchLog.Error($"Error in ReceiveLoopAsync: {ex.Message}");
                        if (receiveToken.IsCancellationRequested)
                            break;
                        try
                        {
                            await Task.Delay(20, receiveToken);
                        }
                        catch
                        {
                            break;
                        }
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(receiveBuffer);
            }

            // A path counts only when something sent after hearing the peer comes back, so a dead one is never chosen.
            if (firstLocal == null && fallback == null && challenges.Count > 0 && claim is not { Competing: true })
                QuicPunchLog.Info($"[HOLE PUNCH] The peer was heard from {challenges.Count} address(es), but no answer came back through this socket: one-way path, or another one won.");
            return token.IsCancellationRequested ? null : firstLocal ?? fallback;

            async Task AnswerLaterAsync(byte[] reply, IPEndPoint target)
            {
                try
                {
                    await Task.Delay(AnswerHold, receiveToken).ConfigureAwait(false);
                    await udp.SendAsync(reply, target, receiveToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { } // The next probe asks again.
            }
        }

        public static async Task SendLoopAsync(
            UdpClient udp, PeerInfo peer, IReadOnlyList<CandidateEndpoint>? remoteCandidates,
            ushort askedPort, Guid connectionGuid, PeerInfo ownPeer,
            byte[]? passwordHash, CancellationToken token,
            Func<IPEndPoint, IPEndPoint>? translate = null, Func<IPEndPoint, long?>? lanTimestamp = null,
            IReadOnlyList<IPEndPoint>? localTargets = null)
        {
            try
            {
                if (passwordHash == null) return;

                var schedule = new PortProbeSchedule();
                IPEndPoint Translate(IPEndPoint target) => translate?.Invoke(target) ?? target;
                byte[] Probe(long? timestamp = null) => ConnectivityProbe.Create(connectionGuid,
                    ConnectivityProbe.NewChallenge(passwordHash), Guid.Empty, ownPeer, peer, passwordHash, timestamp);

                // Paths that cross two NATs open in two steps; the local ones and IPv6 do not wait for them.
                var opening = BuildProbeTargets(peer, remoteCandidates, askedPort, maxEndpoints: 16, exactDataFirst: true)
                    .Concat(localTargets ?? []).Distinct().ToArray();
                var crossing = opening.Select(Translate).Where(CrossesNats).Distinct().Take(SalvoTargets).ToArray();
                if (crossing.Length > 0 && await OpenOwnNatAsync(udp, crossing, Probe(), token).ConfigureAwait(false))
                {
                    var direct = opening.Where(target => !CrossesNats(Translate(target))).ToArray();
                    long started = Environment.TickCount64;
                    for (long left; (left = (long)CrossingDelay.TotalMilliseconds - (Environment.TickCount64 - started)) > 0;)
                    {
                        foreach (var target in direct)
                            try { await udp.SendAsync(Probe(lanTimestamp?.Invoke(target)), Translate(target), token).ConfigureAwait(false); }
                            catch (SocketException swallowed) { QuicPunchLog.Recovered("UDP hole punch probe not sent", swallowed, target); }
                        await Task.Delay((int)Math.Min(25, left), token).ConfigureAwait(false);
                    }
                }

                int tries = 0;
                while (!token.IsCancellationRequested)
                {
                    tries++;
                    schedule.NextRound();
                    const int maxEndpoints = 16;
                    var candidates = BuildProbeTargets(peer, remoteCandidates, askedPort,
                        maxEndpoints: maxEndpoints, schedule: schedule, exactDataFirst: tries <= 3);
                    // Give the direct link the first fast burst before opening a hairpin.
                    IReadOnlyList<IPEndPoint> targetEndPoints = localTargets is { Count: > 0 }
                        ? (tries <= 3 ? localTargets.Take(maxEndpoints).ToArray() :
                            localTargets.Concat(candidates).Distinct().Take(maxEndpoints).ToArray())
                        : candidates;
                    if (tries == 1) QuicPunchLog.Info($"[HOLE PUNCH] Probing {targetEndPoints.Count} endpoint(s); dynamic public ports rotate per round.");
                    byte[]? regularProbe = null;
                    byte[]? localProbe = null;
                    foreach (var ep in targetEndPoints)
                    {
                        if (token.IsCancellationRequested) break;
                        try
                        {
                            long? timestamp = lanTimestamp?.Invoke(ep);
                            byte[] probe = timestamp.HasValue
                                ? localProbe ??= Probe(timestamp)
                                : regularProbe ??= Probe();
                            var destination = Translate(ep);
                            if (tries == 1 && crossing.Contains(destination)) await SendSalvoAsync(udp, destination, probe, token).ConfigureAwait(false);
                            else await udp.SendAsync(probe, destination, token).ConfigureAwait(false);
                        }
                        catch (SocketException swallowed) { QuicPunchLog.Recovered("UDP hole punch probe not sent", swallowed, ep); }
                        catch (ObjectDisposedException) { }
                    }
                    // Fast burst on the first 3 cycles (25ms), then 125ms interval
                    int delayMs = tries <= 3 ? 25 : 125;
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException swallowed) { QuicPunchLog.Recovered("UDP hole punch send loop stopped", swallowed); }
            catch (Exception ex)
            {
                QuicPunchLog.Info($"[QuicPunchConnection] SendLoopAsync notice: {ex.Message}");
            }
        }

        internal static IReadOnlyList<IPEndPoint> BuildProbeTargets(
            PeerInfo peer,
            IReadOnlyList<CandidateEndpoint>? remoteCandidates,
            ushort askedPort,
            int maxEndpoints = PortAdvertisementCodec.MaxProbeEndpoints,
            PortProbeSchedule? schedule = null,
            bool exactDataFirst = false,
            Func<IPAddress, bool>? isOnLocalLink = null)
        {
            ArgumentNullException.ThrowIfNull(peer);
            if (maxEndpoints <= 0)
                return Array.Empty<IPEndPoint>();

            var targets = new List<IPEndPoint>(maxEndpoints);
            var seen = new HashSet<IPEndPoint>();

            void Add(IPAddress? address, int port, bool proven = false)
            {
                if (targets.Count >= maxEndpoints || address == null || port is < 1 or > 65535)
                    return;
                bool observedScopedAddress = address.IsIPv6LinkLocal && address.ScopeId > 0 &&
                    (proven || peer.ActiveEndPoint?.Address.Equals(address) == true);
                if (!observedScopedAddress && !EndpointAddressCodec.CanAdvertise(address)) return;

                var endpoint = new IPEndPoint(address, port);
                if (seen.Add(endpoint))
                    targets.Add(endpoint);
            }

            bool HasHostCandidate(IPAddress address) => remoteCandidates?.Any(candidate =>
                candidate.Type == CandidateType.Host && candidate.EndPoint.Address.Equals(address)) == true;
            bool exactData = exactDataFirst &&
                remoteCandidates?.Any(candidate => candidate.Type == CandidateType.ServerReflexive) == true;

            if (peer.ActiveEndPoint is { } active)
            {
                if (askedPort == 0) Add(active.Address, active.Port);
                else if (active.Address.IsIPv6LinkLocal ||
                    (isOnLocalLink?.Invoke(active.Address) == true && !HasHostCandidate(active.Address)) ||
                    (!exactData && (!Utilities.IsPrivateLanAddress(active.Address) || !HasHostCandidate(active.Address))))
                    Add(active.Address, askedPort);
            }

            if (remoteCandidates != null)
            {
                foreach (CandidateEndpoint candidate in remoteCandidates)
                {
                    if (targets.Count >= maxEndpoints) break;
                    // A scope never travels in a message, so only a source we observed ourselves can carry one.
                    Add(candidate.EndPoint?.Address, candidate.EndPoint?.Port ?? 0, candidate.Type == CandidateType.PeerReflexive);
                }
            }

            bool advertisedExactControl = askedPort == 0 && remoteCandidates == null && peer.WanCandidates != null;

            // A mobile network or destination-dependent NAT may expose a different
            // public IP to the authenticated control peer than it does to STUN.
            // Try tunnel ports on that current address as well as the advertised one.
            if (!exactData && peer.ActiveEndPoint is { } observed && !observed.Address.IsIPv6LinkLocal &&
                !Utilities.IsPrivateLanAddress(observed.Address) && !IPAddress.IsLoopback(observed.Address) &&
                remoteCandidates != null)
                foreach (var candidate in remoteCandidates.Where(c => c.Type == CandidateType.ServerReflexive &&
                    c.EndPoint.Address.AddressFamily == observed.Address.AddressFamily &&
                    !Utilities.IsPrivateLanAddress(c.EndPoint.Address) && !IPAddress.IsLoopback(c.EndPoint.Address)))
                    Add(observed.Address, candidate.EndPoint.Port);

            IPAddress[] addresses = (peer.Addresses ?? Array.Empty<IPAddress>())
                .Prepend(peer.ActiveEndPoint?.Address ?? IPAddress.None)
                .Where(Utilities.IsValidPeerAddress)
                .Distinct()
                .OrderByDescending(Utilities.IsPrivateLanAddress)
                .Take(32)
                .ToArray();

            // Host candidates belong to their IP. A NAT's observed public ports
            // must not be sprayed across a LAN IP with a known local port.
            bool HasScopedHostPort(IPAddress address) => (Utilities.IsPrivateLanAddress(address) || address.AddressFamily == AddressFamily.InterNetworkV6) &&
                (askedPort == 0 && peer.PreferredPort > 0 || HasHostCandidate(address));

            foreach (IPAddress address in addresses)
            {
                if (HasScopedHostPort(address))
                {
                    if (askedPort == 0 && peer.PreferredPort > 0) Add(address, peer.PreferredPort);
                    continue;
                }
                if (advertisedExactControl && (Utilities.IsPrivateLanAddress(address) || IPAddress.IsLoopback(address)) &&
                    peer.PortArray is [var singlePort])
                    Add(address, singlePort);
                if (askedPort > 0 && !exactData) Add(address, askedPort);
                if (askedPort == 0 && peer.ActiveEndPoint is { Port: > 0 } activeEndpoint && activeEndpoint.Address.Equals(address))
                    Add(address, activeEndpoint.Port);
            }

            if (advertisedExactControl)
            {
                foreach (IPEndPoint candidate in peer.WanCandidates!)
                    Add(candidate.Address, candidate.Port);
                if (schedule is not { Round: >= 4 } || peer.WanCandidates.Length == 0)
                    return PrioritizeLocalSubnet(targets);
            }

            if (exactData)
                return PrioritizeLocalSubnet(targets);

            IPAddress[] wanProbeAddresses = addresses.Where(address => !HasScopedHostPort(address)).ToArray();
            ushort[] advertisedPorts = PortAdvertisementCodec.Normalize(peer.PortArray);
            int remaining = Math.Max(0, maxEndpoints - targets.Count);
            int desiredPortCount = wanProbeAddresses.Length == 0 ? 0 : Math.Max(1, remaining / wanProbeAddresses.Length);
            ushort[] selectedPorts = SelectProbePorts(
                advertisedPorts,
                peer.ConnectionFlags.PortMode,
                schedule != null && peer.ConnectionFlags.PortMode == PortMode.Range && schedule.Round >= 4
                    ? Math.Max(1, desiredPortCount / 2) : desiredPortCount, schedule);

            // Port-major order distributes a bounded budget across all addresses
            // instead of exhausting it on the first address.
            foreach (ushort port in selectedPorts)
            {
                foreach (IPAddress address in wanProbeAddresses)
                {
                    if (targets.Count >= maxEndpoints)
                        return PrioritizeLocalSubnet(targets);
                    Add(address, port);
                }
            }

            // A single STUN port can still be translated by NAT. Search around
            // the tunnel's public candidate, not around its unrelated control
            // port or a private host candidate. Existing lists/ranges keep their
            // original traversal below, and exact Single peers never expand.
            if (schedule != null && HasTranslatedSinglePort(peer))
            {
                bool Public(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork &&
                    !Utilities.IsPrivateLanAddress(address) && !IPAddress.IsLoopback(address) && Utilities.IsValidPeerAddress(address);
                var reflexiveCandidates = remoteCandidates?.Where(c => c.Type == CandidateType.ServerReflexive && Public(c.EndPoint.Address))
                    .OrderByDescending(c => c.Priority).ToArray() ?? [];
                var publicAddresses = wanProbeAddresses.Concat(reflexiveCandidates.Select(c => c.EndPoint.Address))
                    .Where(Public).Distinct().Take(32).ToArray();
                int count = publicAddresses.Length == 0 ? 0 : (maxEndpoints - targets.Count) / publicAddresses.Length;
                foreach (var address in publicAddresses)
                {
                    int port = (reflexiveCandidates.FirstOrDefault(c => c.EndPoint.Address.Equals(address)) ??
                        reflexiveCandidates.FirstOrDefault())?.EndPoint.Port ?? (askedPort > 0 ? askedPort : advertisedPorts.FirstOrDefault());
                    if (port == 0) continue;
                    var window = TranslatedSinglePortWindow(port, schedule.Round);
                    foreach (ushort guess in schedule.Take(window.Minimum, window.Maximum, count)) Add(address, guess);
                }
            }

            // STUN lists/range bounds are observations, not guarantees for a new
            // destination-dependent mapping. After exact candidates, also rotate
            // through the remaining public port space. Never expand LAN targets.
            if (schedule is { Round: >= 4 } && peer.ConnectionFlags.PortMode != PortMode.Single)
            {
                IPAddress[] publicAddresses = wanProbeAddresses.Where(address =>
                    !Utilities.IsPrivateLanAddress(address) && !IPAddress.IsLoopback(address) &&
                    address.AddressFamily == AddressFamily.InterNetwork).ToArray();
                int count = publicAddresses.Length == 0 ? 0 : (maxEndpoints - targets.Count) / publicAddresses.Length;
                foreach (ushort port in schedule.Take(1024, 65535, count))
                    foreach (IPAddress address in publicAddresses) Add(address, port);
            }
            return PrioritizeLocalSubnet(targets);
        }

        private sealed record SubnetSnapshot((byte[] Address, byte[] Mask)[] Subnets, long ReadAt);
        private static SubnetSnapshot? _localSubnets;

        // Listing the adapters takes tens of milliseconds, longer than a probe round, and here it only decides the
        // order of the targets. A short-lived copy keeps the fast rounds at their intended pace.
        private static (byte[] Address, byte[] Mask)[] LocalSubnets()
        {
            if (Volatile.Read(ref _localSubnets) is { } known && System.Diagnostics.Stopwatch.GetElapsedTime(known.ReadAt) < TimeSpan.FromSeconds(3))
                return known.Subnets;
            var subnets = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up)
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork &&
                                  address.IPv4Mask != null)
                .Select(address => (Address: address.Address.GetAddressBytes(), Mask: address.IPv4Mask.GetAddressBytes()))
                .ToArray();
            Volatile.Write(ref _localSubnets, new(subnets, System.Diagnostics.Stopwatch.GetTimestamp()));
            return subnets;
        }

        private static IReadOnlyList<IPEndPoint> PrioritizeLocalSubnet(List<IPEndPoint> targets)
        {
            try
            {
                var localSubnets = LocalSubnets();

                bool SameSubnet(IPAddress remote)
                {
                    if (remote.AddressFamily != AddressFamily.InterNetwork) return false;
                    byte[] bytes = remote.GetAddressBytes();
                    return localSubnets.Any(local => Enumerable.Range(0, 4)
                        .All(index => (local.Address[index] & local.Mask[index]) == (bytes[index] & local.Mask[index])));
                }

                return targets.OrderByDescending(target => IPAddress.IsLoopback(target.Address))
                    .ThenByDescending(target => target.Address.IsIPv6LinkLocal || SameSubnet(target.Address)).ToArray();
            }
            catch (Exception swallowed) { QuicPunchLog.Recovered("Candidate ordering failed", swallowed); return targets; }
        }

        private static ushort[] SelectProbePorts(ushort[] ports, PortMode mode, int maxPorts, PortProbeSchedule? schedule = null)
        {
            if (maxPorts <= 0 || ports.Length == 0)
                return Array.Empty<ushort>();

            if (mode == PortMode.Range && ports.Length >= 2)
            {
                int minPort = ports[0];
                int maxPort = ports[^1];
                if (schedule != null)
                {
                    if (minPort == maxPort || maxPorts == 1) return [(ushort)minPort];
                    var portsToProbe = new List<ushort>(maxPorts) { (ushort)minPort, (ushort)maxPort };
                    // Bounds came from real observations: retry them alongside new
                    // guesses instead of replacing all known ports with random ones.
                    foreach (ushort port in schedule.Take(minPort, maxPort, maxPorts))
                    {
                        if (portsToProbe.Count >= maxPorts) break;
                        if (!portsToProbe.Contains(port)) portsToProbe.Add(port);
                    }
                    return portsToProbe.ToArray();
                }
                if (minPort == maxPort || maxPorts == 1)
                    return [(ushort)minPort];
                if (maxPorts == 2)
                    return [(ushort)minPort, (ushort)maxPort];

                var candidates = new List<ushort>(maxPorts)
                {
                    (ushort)minPort,
                    (ushort)maxPort,
                    (ushort)(minPort + ((maxPort - minPort) / 2))
                };
                for (int slot = 1; candidates.Count < maxPorts && slot < maxPorts - 1; slot++)
                {
                    int port = minPort + (int)Math.Round((double)slot * (maxPort - minPort) / (maxPorts - 1));
                    ushort candidate = (ushort)port;
                    if (!candidates.Contains(candidate))
                        candidates.Add(candidate);
                }
                return candidates.Take(maxPorts).ToArray();
            }

            if (ports.Length <= maxPorts)
                return ports;
            if (maxPorts == 1)
                return [ports[ports.Length / 2]];
            if (maxPorts == 2)
                return [ports[0], ports[^1]];

            var indexes = new SortedSet<int> { 0, ports.Length - 1, ports.Length / 2 };

            for (int delta = 1; delta <= 8 && indexes.Count < maxPorts; delta++)
            {
                if (delta < ports.Length) indexes.Add(delta);
                int upper = ports.Length - 1 - delta;
                if (upper >= 0) indexes.Add(upper);
            }

            for (int slot = 1; indexes.Count < maxPorts && slot < maxPorts; slot++)
            {
                int index = (int)Math.Round((double)slot * (ports.Length - 1) / Math.Max(1, maxPorts - 1));
                indexes.Add(index);
            }

            return indexes.Take(maxPorts).Select(index => ports[index]).ToArray();
        }

        // TLS sends no server name for an IP literal. A name of someone else's site did not hide anything: some
        // networks decrypt the first QUIC packet and block connections by that very name.
        public const string NoServerName = "192.0.2.1";
        public static readonly List<SslApplicationProtocol> SupportedProtocols = new List<SslApplicationProtocol>
        {
            new SslApplicationProtocol("quicnet/2")
        };

        private static async Task<(QuicConnection?, QuicStream?)> TryRunBridgeServer(
            int localPort, PqIdentity ownCertificate, byte[] peerCertHash,
            UdpClient? holePunchUdp, CancellationToken token, Func<Task>? onListening, PeerAuthentication? authentication, byte[]? mask, Multipath.MultipathLink? paths)
        {
            MsQuicBridgeTransport? native = null;
            try
            {
                native = MsQuicBridgeTransport.Create(ownCertificate, peerCertHash, authentication: authentication, mask: mask, paths: paths);
                // A probe socket must release the port before MsQuic owns it.
                holePunchUdp?.Dispose();
                holePunchUdp = null;
                if (paths == null) native.Listen((ushort)localPort);
                else
                {
                    paths.OpenLocal();
                    native.ListenLocal();
                    await paths.AttachAsync(native, token).ConfigureAwait(false);
                }
                if (onListening != null) await onListening().ConfigureAwait(false);
                await native.WaitConnectedAsync(token).ConfigureAwait(false);
                var connection = QuicConnection.FromTransport(native);
                var stream = await connection.AcceptInboundStreamAsync(token).ConfigureAwait(false);
                byte[] preface=new byte[1];
                await stream.ReadExactlyAsync(preface, token).ConfigureAwait(false);
                if (stream.Id!=4 || preface[0]!=0) throw new InvalidDataException("Unexpected control stream.");
                native.OwnsPaths = true;
                return (connection, stream);
            }
            catch
            {
                if (native != null) await native.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            finally { holePunchUdp?.Dispose(); }
        }

        internal static async Task<T> ConnectVerifiedPathsAsync<T>(IPEndPoint primary, IPEndPoint? alternate,
            Func<IPEndPoint, Task<T>> connect, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try { return await connect(primary).ConfigureAwait(false); }
            catch (MsQuicBridgeTransport.AddressUnavailableException) when (alternate != null)
            {
                token.ThrowIfCancellationRequested();
                QuicPunchLog.Info($"[QUIC] Address unavailable for {primary}. Trying verified LAN path {alternate}.");
                return await connect(alternate).ConfigureAwait(false);
            }
        }

        private static async Task<(QuicConnection?, QuicStream?)> TryRunBridgeClient(
            IPEndPoint targetPeer, PqIdentity ownCertificate, byte[] peerCertHash,
            int localPort, UdpClient? holePunchUdp, CancellationToken token, string targetHost, PeerAuthentication? authentication, byte[]? mask, Multipath.MultipathLink? paths)
        {
            int delayMs = 50;
            holePunchUdp?.Dispose();
            while (!token.IsCancellationRequested)
            {
                MsQuicBridgeTransport? native = null;
                try
                {
                    native = MsQuicBridgeTransport.Create(ownCertificate, peerCertHash, targetPeer, targetHost, authentication, mask, paths);
                    if (paths == null) native.Connect(targetPeer, (ushort)localPort);
                    else
                    {
                        native.Connect(paths.OpenLocal(), 0);
                        await paths.AttachAsync(native, token).ConfigureAwait(false);
                    }
                    await native.WaitConnectedAsync(token).ConfigureAwait(false);
                    var connection = QuicConnection.FromTransport(native);
                    var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token).ConfigureAwait(false);
                    await stream.WriteAsync(new byte[] { 0 }, token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                    native.OwnsPaths = true;
                    return (connection, stream);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    if (native != null) await native.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                catch (Exception ex)
                {
                    if (native != null) await native.DisposeAsync().ConfigureAwait(false);
                    if (ex is MsQuicBridgeTransport.AddressUnavailableException) throw;
                    QuicPunchLog.Info($"[QUIC] Connect to {targetPeer}: {ex.Message}; retrying in {delayMs}ms.");
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                    delayMs = Math.Min(delayMs * 2, 400);
                }
            }
            return (null, null);
        }
        public static Task<(QuicConnection? Connection, QuicStream? Stream)> TryRunServer(
            int localPort, PqIdentity ownCertificate, byte[] peerCertificate, UdpClient? holePunchUdp, CancellationToken token, Func<Task>? onListening = null, PeerAuthentication? authentication = null, byte[]? mask = null) =>
            TryRunBridgeServer(localPort, ownCertificate, peerCertificate, holePunchUdp, token, onListening, authentication, mask, null);

        public static Task<(QuicConnection? Connection, QuicStream? Stream)> TryRunClient(
            IPEndPoint targetPeer, PqIdentity ownCertificate, byte[] peerCertificate, int localPort, UdpClient? holePunchUdp, CancellationToken token, string targetHost = NoServerName, PeerAuthentication? authentication = null, byte[]? mask = null) =>
            TryRunBridgeClient(targetPeer, ownCertificate, peerCertificate, localPort, holePunchUdp, token, targetHost, authentication, mask, null);

        public static async Task<string> RunAndroidNativeSelfTestAsync(PqIdentity identity, CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsAndroid()) throw new PlatformNotSupportedException();
            // La prueba escucha en todas las interfaces.
            if (!SecureNetwork.DirectDatagramsAllowed) return "Omitida: QuicNet solo usa Tor.";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            int port = Random.Shared.Next(40000, 50000);
            byte[] identityHash = identity.Pin;
            await using var server = MsQuicBridgeTransport.Create(identity, identityHash);
            server.Listen((ushort)port);
            await using var client = MsQuicBridgeTransport.Create(identity, identityHash,
                new IPEndPoint(IPAddress.Loopback, port));
            client.Connect(new IPEndPoint(IPAddress.Loopback, port), 0);
            await Task.WhenAll(server.WaitConnectedAsync(timeout.Token), client.WaitConnectedAsync(timeout.Token)).ConfigureAwait(false);
            using (var cancelAccept = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            {
                var canceled = server.AcceptInboundStreamAsync(cancelAccept.Token).AsTask();
                cancelAccept.Cancel();
                try { await canceled.ConfigureAwait(false); throw new IOException("Android QUIC accept ignored cancellation."); }
                catch (OperationCanceledException) when (cancelAccept.IsCancellationRequested) { }
            }
            var accept = server.AcceptInboundStreamAsync(timeout.Token);
            await using var outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, timeout.Token).ConfigureAwait(false);
            await outbound.Stream.WriteAsync(new byte[] { 0x51 }, timeout.Token).ConfigureAwait(false);
            await using var inbound = await accept.ConfigureAwait(false);
            byte[] received = new byte[2];
            await inbound.Stream.ReadExactlyAsync(received.AsMemory(0, 1), timeout.Token).ConfigureAwait(false);
            var read = inbound.Stream.ReadExactlyAsync(received.AsMemory(1), timeout.Token);
            await outbound.Stream.WriteAsync(new byte[] { 0x50 }, timeout.Token).ConfigureAwait(false);
            await read.ConfigureAwait(false);
            if (received[0] != 0x51 || received[1] != 0x50) throw new IOException("Android MsQuic stream integrity check failed.");
            var datagram = server.DatagramChannel!.IncomingDatagrams.Reader.ReadAsync(timeout.Token);
            if (!client.SendDatagram(received) || !(await datagram.ConfigureAwait(false)).AsSpan().SequenceEqual(received))
                throw new IOException("Android MsQuic datagram integrity check failed.");
            if (client.NegotiatedTlsGroup != MsQuicPqcHandshake.X25519MlKem768 ||
                server.NegotiatedTlsGroup != MsQuicPqcHandshake.X25519MlKem768)
                throw new IOException($"Android MsQuic PQC check failed: client group {client.NegotiatedTlsGroup}, server group {server.NegotiatedTlsGroup}.");
            return $"Native MsQuic TLS, stream and datagram loopback passed; TLS group: X25519MLKEM768 (4588); receive: {(server.UsesNativeReceiveSignals && client.UsesNativeReceiveSignals ? "native events" : "polling")}";
        }

        public static bool AmIServer(PeerInfo ownPeer, PeerInfo remotePeer)
        {
            if (ownPeer?.CertHash is not { Length: 32 } own || remotePeer?.CertHash is not { Length: 32 } remote)
                throw new CryptographicException("Both root pins are required.");
            int order = own.AsSpan().SequenceCompareTo(remote);
            if (order == 0) throw new CryptographicException("A peer cannot connect to its own root.");
            return order > 0;
        }
    }
}
