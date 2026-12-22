using QuicPunch.Helpers;
using QuicPunch.PacketHandler;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunch
{
    // Contacting a peer from a token, a saved contact or a discovery announcement.
    public partial class QuicPunch
    {
        public class ActiveInterrogationSession
        {
            private readonly SemaphoreSlim _immediateProbe = new(0, 1);

            public string Id { get; } = Guid.NewGuid().ToString();
            public PeerInfo Peer { get; }
            public DateTime StartTime { get; } = DateTime.Now;
            public CancellationTokenSource Cts { get; }
            public bool OwnsPeer { get; }
            public bool IsAutomaticContact { get; }

            private int _rounds;
            public int ProbeRounds => Volatile.Read(ref _rounds);
            internal void RecordProbe() => Interlocked.Increment(ref _rounds);
            internal bool VerifyRoute { get; }

            public ActiveInterrogationSession(PeerInfo peer, CancellationTokenSource cts, bool ownsPeer = false, bool automaticContact = false, bool verifyRoute = false)
            {
                Peer = peer;
                Cts = cts;
                OwnsPeer = ownsPeer;
                IsAutomaticContact = automaticContact;
                VerifyRoute = verifyRoute;
            }

            internal void RequestImmediateProbe()
            {
                lock (_immediateProbe)
                {
                    if (_immediateProbe.CurrentCount == 0) _immediateProbe.Release();
                }
            }

            internal Task<bool> WaitForImmediateProbeAsync(int delayMs, CancellationToken token) =>
                _immediateProbe.WaitAsync(delayMs, token);
        }

        public ConcurrentDictionary<string, ActiveInterrogationSession> ActiveInterrogations { get; } = new();

        public bool CancelInterrogation(string id)
        {
            if (ActiveInterrogations.TryRemove(id, out var session))
            {
                try { session.Cts.Cancel(); } catch { }
                return true;
            }
            return false;
        }

        public async Task PeerInterrogation(string token, CancellationToken cancellationToken = default)
        {
            var p = Utilities.DecodeEndpointToken(token);
            bool ownsDecodedPeer = p.Addresses != null && p.Addresses.Length > 0;
            await PeerInterrogationCore(p, cancellationToken, ownsDecodedPeer, useDiscoveryBudget: false).ConfigureAwait(false);
        }

        private static bool PeerTargetsMatch(PeerInfo a, PeerInfo b) => Utilities.PeerTargetsMatch(a, b);
        private static bool EndpointMatchesPeer(IPEndPoint endpoint, PeerInfo peer) => Utilities.EndpointMatchesPeer(endpoint, peer);

        private PeerInfo? ResolveAvailablePeer(PeerInfo candidate)
        {
            if (candidate.TryGetId(out var peerId) && AvailablePeers.TryGetValue(peerId, out var byId))
                return byId;

            if (candidate.TryGetCertificateHash(out var certHash) && TryGetPeerByCertHash(certHash, out var byCert))
                return byCert;

            return AvailablePeers.Values.FirstOrDefault(p => PeerTargetsMatch(p, candidate));
        }

        internal void CancelMatchingInterrogations(PeerInfo peer, string? verifiedRouteProbe = null)
        {
            var keys = ActiveInterrogations
                .Where(kv => PeerTargetsMatch(kv.Value.Peer, peer) &&
                    (!kv.Value.VerifyRoute || kv.Key == verifiedRouteProbe))
                .Select(kv => kv.Key)
                .ToList();

            foreach (var key in keys)
                CancelInterrogation(key);
        }

        public Task PeerInterrogation(PeerInfo peer, CancellationToken cancellationToken = default)
        {
            return PeerInterrogationCore(peer, cancellationToken, ownsPeer: false, useDiscoveryBudget: false);
        }

        internal Task PeerInterrogationDiscovered(PeerInfo peer, CancellationToken cancellationToken = default)
        {
            return PeerInterrogationCore(peer, cancellationToken, ownsPeer: true, useDiscoveryBudget: true);
        }

        private async Task PeerInterrogationCore(PeerInfo peer, CancellationToken cancellationToken, bool ownsPeer, bool useDiscoveryBudget, bool automaticContact = false, bool verifyRoute = false)
        {
            if (peer == null)
                throw new ArgumentNullException(nameof(peer));

            if (IsConnectionPaused(peer.Id))
            {
                if (ownsPeer) peer.Dispose();
                return;
            }

            if (peer.TryGetCertificateHash(out var peerHash))
            {
                if (CurrentPeer != null && CurrentPeer.TryGetCertificateHash(out var currentHash) && CryptographicOperations.FixedTimeEquals(peerHash, currentHash))
                {
                    if (ownsPeer) peer.Dispose();
                    return;
                }

                if (TorCurrentPeer != null && TorCurrentPeer.TryGetCertificateHash(out var torCurrentHash) && CryptographicOperations.FixedTimeEquals(peerHash, torCurrentHash))
                {
                    if (ownsPeer) peer.Dispose();
                    return;
                }
            }

            if (peer.UsesTor)
            {
                try
                {
                    if (!IsTorStarted)
                        throw new InvalidOperationException("Cannot connect to Tor token: Tor service is not started. Start Tor first.");
                    if (string.IsNullOrWhiteSpace(peer.OnionAddress))
                        throw new InvalidDataException("Falta la dirección onion del contacto.");
                    await ConnectTorAsync(peer.OnionAddress, peer.PortArray is [var port, ..] ? port : 443, cancellationToken, peer).ConfigureAwait(false);
                }
                finally
                {
                    if (ownsPeer) peer.Dispose();
                }
                return;
            }

            if (peer.Addresses is not { Length: > 0 })
            {
                if (ownsPeer) peer.Dispose();
                return;
            }

            if (!IsStarted || udp == null)
            {
                if (ownsPeer) peer.Dispose();
                throw new InvalidOperationException("Cannot connect to WAN token: WAN/UDP transport is not active. Start WAN service first.");
            }

            bool discoverySlotAcquired = false;
            if (useDiscoveryBudget)
            {
                // Nostr/shared-peer discovery is untrusted input. Keep only a small
                // fixed number of automatic hole-punch attempts active at once.
                if (!_discoveryInterrogationSlots.Wait(0))
                {
                    if (ownsPeer) peer.Dispose();
                    return;
                }
                discoverySlotAcquired = true;
            }

            CancellationTokenSource? lcts = null;
            try
            {
                lcts = CancellationTokenSource.CreateLinkedTokenSource(CancellationSource.Token, cancellationToken);
                if (!automaticContact) lcts.CancelAfter(TimeSpan.FromSeconds(useDiscoveryBudget ? 30 : 45));
                var session = new ActiveInterrogationSession(peer, lcts, ownsPeer, automaticContact, verifyRoute);

                var existingKeys = ActiveInterrogations
                    .Where(kv => MatchesInterrogation(kv.Value.Peer, peer))
                    .Select(kv => kv.Key).ToList();
                foreach (var k in existingKeys)
                {
                    CancelInterrogation(k);
                }

                ActiveInterrogations[session.Id] = session;

                WriteLine($"Starting interrogation for {string.Join(", ", peer.Addresses)}...");
                var sendSocket = udp!;
                var sessionCts = lcts!;
                bool releaseDiscoverySlot = discoverySlotAcquired;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await SendLoopAsync(sendSocket, session, sessionCts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        ActiveInterrogations.TryRemove(session.Id, out _);
                        sessionCts.Dispose();
                        if (session.OwnsPeer)
                            session.Peer.Dispose();
                        if (releaseDiscoverySlot)
                            _discoveryInterrogationSlots.Release();
                    }
                });

                // The background interrogation now owns both sessionCts and, for
                // discovered/manual WAN tokens, the temporary PeerInfo.
                lcts = null;
                discoverySlotAcquired = false;
            }
            catch
            {
                lcts?.Dispose();
                if (discoverySlotAcquired)
                    _discoveryInterrogationSlots.Release();
                if (ownsPeer) peer.Dispose();
                throw;
            }
        }

        private static bool MatchesInterrogation(PeerInfo existing, PeerInfo peer)
        {
            if (PeerTargetsMatch(existing, peer)) return true;
            if (existing.TryGetCertificateHash(out _) && peer.TryGetCertificateHash(out _)) return false;
            return !string.IsNullOrWhiteSpace(existing.Name) && !string.IsNullOrWhiteSpace(peer.Name) &&
                existing.Name is not ("Peer" or "Saved Peer" or "Discovered Peer") &&
                string.Equals(existing.Name, peer.Name, StringComparison.OrdinalIgnoreCase);
        }

        private async Task SendLoopAsync(UdpClient udp, ActiveInterrogationSession session, CancellationToken token)
        {
            PeerInfo peer = session.Peer;
            int tries = 0;
            var schedule = new PortProbeSchedule();
            bool dynamicPorts = IsTrustedPeer(peer) && (peer.ConnectionFlags.PortMode != PortMode.Single ||
                QuicPunchConnection.HasTranslatedSinglePort(peer));

            bool includePassword = PasswordHash != null;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (IsConnectionPaused(peer.Id)) return;
                    if (dynamicPorts) schedule.NextRound();
                    PeerInfo? availablePeer = ResolveAvailablePeer(peer);
                    bool peerResponded = availablePeer is { HasCertificate: true, IsSessionReady: true } &&
                        availablePeer.IsAvailableAndResponsive();

                    bool hasFreshCandidate = false;
                    if (peerResponded && availablePeer!.ActiveEndPoint != null)
                    {
                        if (peer.ActiveEndPoint != null && !peer.ActiveEndPoint.Equals(availablePeer.ActiveEndPoint))
                        {
                            hasFreshCandidate = true;
                        }
                        else if (!Utilities.EndpointMatchesPeer(availablePeer.ActiveEndPoint, peer))
                        {
                            hasFreshCandidate = true;
                        }
                    }

                    if (session.VerifyRoute)
                    {
                        // Keep the established session entropy when checking another address.
                        var payload = PacketBuilder.GenerateHelloPayload(this, MessageType.Interrogation, true,
                            targetPeer: availablePeer ?? peer, routeProbeId: session.Id);
                        await udp.BigSendAsync(_controlExchange.Publish(payload), peer, dynamicPorts ? schedule : null, token,
                            tryAll: true, translate: TranslateWanTarget).ConfigureAwait(false);
                    }
                    else if (peerResponded && availablePeer!.ActiveEndPoint != null)
                    {
                        // Keep the last authenticated path alive while probing the
                        // fresh rendezvous candidate. Identity is unchanged; only a
                        // signed Hello may promote a new endpoint.
                        if (hasFreshCandidate)
                        {
                            var challenge = GenerateHelloPayload(MessageType.Interrogation, true, targetPeer: availablePeer);
                            await udp.BigSendAsync(_controlExchange.Publish(challenge), peer, dynamicPorts ? schedule : null, token,
                                tryAll: true, translate: TranslateWanTarget).ConfigureAwait(false);
                        }
                        else
                        {
                            var hello = GenerateHelloPayload(MessageType.Hello, includePassword, targetPeer: availablePeer);
                            await udp.SendAsync(_controlExchange.Publish(hello), TranslateWanTarget(availablePeer.ActiveEndPoint), token).ConfigureAwait(false);
                            QuicPunchLog.Info($"Peer {peer} interrogation resolved and session ready.");
                            break;
                        }
                    }
                    else
                    {
                        var payload = GenerateHelloPayload(MessageType.Interrogation, true, targetPeer: peer);
                        await udp.BigSendAsync(_controlExchange.Publish(payload), peer, dynamicPorts ? schedule : null, token,
                            tryAll: true, translate: TranslateWanTarget).ConfigureAwait(false);
                    }

                    session.RecordProbe();
                    tries++;
                    ConnectionTraces.Record(peer.Id, global::QuicPunch.Diagnostics.ConnectionStep.ProbeSent,
                        $"{string.Join(", ", peer.Addresses.AsEnumerable())} · {peer.PortArray.Length} puerto(s)");

                    int delayMs;
                    delayMs = AutomaticContactRetryDelayMilliseconds(tries);

                    QuicPunchLog.Info($"[WAN] Hello round {session.ProbeRounds}, authenticated peer available: {peerResponded}, next probe in {delayMs} ms.");

                    // An explicit connection can have a shorter deadline than the background retry delay.
                    if (await session.WaitForImmediateProbeAsync(delayMs, token).ConfigureAwait(false)) tries = 0;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    QuicPunchLog.Error("[QuicPunch] Error in periodic hello loop", ex);
                    try { await Task.Delay(250, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
    }
}
