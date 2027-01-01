using QuicPunch.Discovery;
using QuicPunch.Helpers;
using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace QuicPunch
{
    // Public endpoint discovery, keep-alive pings and the advertised NAT mapping.
    public partial class QuicPunch
    {
        public Task StartStunRequest() => StartStunRequest(_lifecycleGeneration, LifecycleToken);

        private async Task StartStunRequest(long generation, CancellationToken token)
        {
            await SendLocalLanDiscoveryAsync().ConfigureAwait(false);

            while (IsLifecycleWorkerCurrent(generation, token))
            {
                try
                {
                    await StunRequest(cancellationToken: token, generation: generation).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                        QuicPunchLog.Error("[QuicPunch] Error in STUN loop", ex);
                }

                try
                {
                    await Task.Delay(20000, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        public Task StartPingLoopAsync() => StartPingLoopAsync(_lifecycleGeneration, LifecycleToken);

        private async Task StartPingLoopAsync(long generation, CancellationToken token)
        {
            while (IsLifecycleWorkerCurrent(generation, token))
            {
                Beat("ping");
                try
                {
                    if (!AvailablePeers.IsEmpty)
                    {
                        foreach (var peer in AvailablePeers.Values)
                        {
                            // The multiplexer owns its heartbeat. This loop only samples active tunnels.
                            bool hasActiveMux = TryGetPeerMultiplexer(peer.Id, out var mux) && mux != null && !mux.IsDisposed;
                            if (hasActiveMux)
                            {
                                RefreshSavedConnectionEndpoint(peer);
                                if (peer.LastPingResponseUtc is { } responseUtc) RecordAuthenticatedPeerActivity(peer, responseUtc);
                                if (mux!.TryGetTelemetry(out var qTelem))
                                {
                                    peer.LastTelemetry = qTelem;
                                    peer.Ping = TimeSpan.FromMilliseconds(Math.Max(0.1, Math.Round(qTelem.RttMs, 1)));

                                }
                            }

                            if (hasActiveMux && !mux!.IsDisposed) continue;

                            // Prune peers that have had no response for more than 1 minute (60 seconds)
                            if (!peer.HasRecentActivity(TimeSpan.FromMinutes(1)))
                            {
                                QuicPunchLog.Info($"[PEER TIMEOUT] Peer {peer.Name} ({peer.Id}) has not responded for > 60s. Removing from available peers (no active QUIC tunnel).");
                                DisconnectPeer(peer.Id);
                                continue;
                            }

                            if (peer.ActiveTransport == TransportType.Tor && peer.TorChannel is not { IsClosed: false }) continue;
                            if (System.Diagnostics.Stopwatch.GetElapsedTime(peer.LastActivityTimestampMonotonic) < TimeSpan.FromSeconds(20)
                                || (peer.LastAvailabilityProbeTimestamp != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(peer.LastAvailabilityProbeTimestamp) < TimeSpan.FromSeconds(20)))
                                continue;
                            peer.LastAvailabilityProbeTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                            var availabilityTransport = peer.ActiveTransport == TransportType.Tor || (peer.TorChannel != null && !peer.TorChannel.IsClosed)
                                ? TransportType.Tor : TransportType.Wan;
                            var availabilityProbe = GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true, transport: availabilityTransport, targetPeer: peer);

                            if (peer.ActiveTransport == TransportType.Tor || (peer.TorChannel != null && !peer.TorChannel.IsClosed))
                            {
                                if (IsTorStarted && peer.TorChannel != null && !peer.TorChannel.IsClosed)
                                {
                                    try
                                    {
                                        await peer.TorChannel.SendMessageAsync(availabilityProbe, token).ConfigureAwait(false);
                                    }
                                    catch (Exception ex)
                                    {
                                        QuicPunchLog.Info($"[TOR AVAILABILITY] Notice: signed probe to {peer.Name} failed: {ex.Message}");
                                    }
                                }
                            }
                            else if (udp != null && peer.ActiveEndPoint != null)
                            {
                                await udp.SendAsync(_controlExchange.Publish(availabilityProbe), peer.ActiveEndPoint, token).ConfigureAwait(false);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch { }

                try { await Task.Delay(2000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        public Task SendLocalLanDiscoveryAsync() =>
            Discovery.SendLocalLanDiscoveryAsync();

        public async Task<bool> RefreshStunEndpointsAsync(bool force = false, CancellationToken cancellationToken = default, long generation = 0, UdpClient? expectedUdp = null)
        {
            CancellationToken token = cancellationToken.CanBeCanceled ? cancellationToken : LifecycleToken;
            try
            {
                var stunEndpoints = await StunGatherer.GatherStunEndpoints(forceRefresh: force, ct: token).ConfigureAwait(false);
                if (token.IsCancellationRequested || (generation != 0 && !IsLifecycleWorkerCurrent(generation, token, expectedUdp)))
                    return false;

                if (stunEndpoints.Count > 0)
                {
                    NatCoordinator.SetServerEndpoints(stunEndpoints);
                    QuicPunchLog.Info($"[STUN RECOVERY] Refreshed STUN endpoints. Active server count: {stunEndpoints.Count}");
                    return true;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    QuicPunchLog.Info($"[STUN REFRESH] Could not refresh STUN endpoints: {ex.Message}");
            }
            return false;
        }

        public Dictionary<IPEndPoint, int> GetStunHitsSnapshot() => NatCoordinator.GetStunHitsSnapshot();

        private void OnNatMappingChanged(object? sender, NatMappingResult mapping)
        {
            lock (_tokenCacheLock)
                UpdateNatAdvertisement(mapping);
        }

        private void UpdateNatAdvertisement(NatMappingResult mapping)
        {
            bool endpointsChanged = false;
            ushort localPreferredPort = LocalDiscoveryPort is > 0 and <= ushort.MaxValue
                ? (ushort)LocalDiscoveryPort
                : (ushort)0;
            if (CurrentPeer.PreferredPort != localPreferredPort)
            {
                CurrentPeer.PreferredPort = localPreferredPort;
                endpointsChanged = true;
            }
            var router = _advertisedMapping is { Success: true } r && r.InternalPort == LocalDiscoveryPort ? r : null;
            // A successful mapping on a publicly addressed router is an exact,
            // renewed port lease. Random STUN mappings must not dilute it into a
            // range. A private/CGNAT gateway does not prove external reachability.
            var publicRouter = router is { IsPublic: true } ? router : null;
            var localIps = Utilities.GetValidLocalIPAddresses();
            if (router?.ExternalIp is { AddressFamily: AddressFamily.InterNetwork } externalIp) localIps.Add(externalIp);
            var allAddresses = (publicRouter?.ExternalIp is { } mappedAddress
                    ? new[] { mappedAddress } : mapping.DiscoveredAddresses ?? Array.Empty<IPAddress>())
                .Concat(localIps)
                .Distinct()
                .OrderBy(a => a.AddressFamily).ThenBy(a => a.ToString(), StringComparer.Ordinal)
                .ToArray();

            IPEndPoint[] observed = publicRouter is { ExternalIp: { } publicIp, ExternalPort: > 0 and <= 65535 }
                ? [new IPEndPoint(publicIp, publicRouter.ExternalPort)]
                : mapping.AggregatedHits.OrderByDescending(x => x.Value).Select(x => x.Key)
                    .Where(x => allAddresses.Contains(x.Address)).Take(32).ToArray();
            IPEndPoint[] exact = EndpointAddressCodec.NormalizeWanCandidates(observed.Concat(localIps
                .Where(ip => localPreferredPort > 0 && !SimpleStunClient.IsBogonOrLocalhost(ip))
                .Select(ip => new IPEndPoint(ip, localPreferredPort))));
            if (!(CurrentPeer.WanCandidates ?? []).SequenceEqual(exact))
            {
                CurrentPeer.WanCandidates = exact;
                endpointsChanged = true;
            }

            if (CurrentPeer.Addresses == null || !CurrentPeer.Addresses.SequenceEqual(allAddresses))
            {
                CurrentPeer.Addresses = allAddresses;
                endpointsChanged = true;
            }

            // WAN advertisements describe externally reachable ports. The local
            // control port is advertised separately by LAN beacons and must not
            // widen a public NAT range when it differs from the mapped port.
            var advertisedPorts = publicRouter is { ExternalPort: > 0 and <= 65535 }
                ? [(ushort)publicRouter.ExternalPort]
                : PortAdvertisementCodec.Normalize(mapping.PortArray);
            if (advertisedPorts.Length == 0 && LocalDiscoveryPort > 0)
                advertisedPorts = [(ushort)LocalDiscoveryPort];

            if (advertisedPorts.Length > 0)
            {
                PortMode advertisedMode = publicRouter != null ? PortMode.Single : PortAdvertisementCodec.ResolveMode(
                    advertisedPorts,
                    mapping.ConnectionFlags.PortMode);
                advertisedPorts = PortAdvertisementCodec.NormalizeForMode(advertisedPorts, advertisedMode);
                if (CurrentPeer.PortArray == null || !CurrentPeer.PortArray.SequenceEqual(advertisedPorts))
                {
                    CurrentPeer.PortArray = advertisedPorts;
                    endpointsChanged = true;
                }

                if (CurrentPeer.ConnectionFlags.PortMode != advertisedMode)
                {
                    CurrentPeer.ConnectionFlags.PortMode = advertisedMode;
                    endpointsChanged = true;
                }
            }

            bool multipleIps = allAddresses.Length > 1;
            bool isNat = mapping.ConnectionFlags.IsNat || router != null;
            bool externalPortMayDiffer = CurrentPeer.ConnectionFlags.PortMode != PortMode.Single ||
                CurrentPeer.PortArray.Any(port => LocalDiscoveryPort > 0 && port != LocalDiscoveryPort);
            if (CurrentPeer.ConnectionFlags.ExternalPortMayDiffer != externalPortMayDiffer)
            {
                CurrentPeer.ConnectionFlags.ExternalPortMayDiffer = externalPortMayDiffer;
                endpointsChanged = true;
            }
            if (CurrentPeer.ConnectionFlags.MultipleIps != multipleIps || CurrentPeer.ConnectionFlags.IsNat != isNat)
            {
                CurrentPeer.ConnectionFlags.MultipleIps = multipleIps;
                CurrentPeer.ConnectionFlags.IsNat = isNat;
                endpointsChanged = true;
            }

            bool dynamicPorts = CurrentPeer.ConnectionFlags.PortMode != PortMode.Single;
            NetworkType advertisedNetworkType = multipleIps
                ? (dynamicPorts ? NetworkType.DynamicPortAndAddress : NetworkType.DynamicAddress)
                : (dynamicPorts ? NetworkType.DynamicPort : NetworkType.Static);
            if (CurrentPeer.NetworkType != advertisedNetworkType)
            {
                CurrentPeer.NetworkType = advertisedNetworkType;
                endpointsChanged = true;
            }

            if (endpointsChanged)
            {
                InvalidateTokenCache();
                QuicPunchLog.Info($"[WAN RECOVERY] Updated local advertisement ({exact.Length} public candidates).");
                Discovery.QueueWanAnnouncement();
            }
        }

        private async Task StunRequest(bool resetOnFailure = false, CancellationToken cancellationToken = default, long generation = 0, UdpClient? expectedUdp = null)
        {
            CancellationToken token = cancellationToken.CanBeCanceled ? cancellationToken : LifecycleToken;
            if (generation != 0 && !IsLifecycleWorkerCurrent(generation, token, expectedUdp))
                return;

            await NatCoordinator.ExecuteBurstAsync(token).ConfigureAwait(false);
        }
    }
}
