using System.Collections.Concurrent;
using System.Net;
using QuicPunch.Helpers;

namespace QuicPunch;

public partial class QuicPunch
{
    private sealed class WanControlRouteChangedException() : IOException("The authenticated WAN control route changed.");

    internal void OnWanControlRouteChanged(Guid peerId, IPEndPoint current)
    {
        foreach (var item in _activeOutboundNegotiations)
        {
            var flight = item.Value;
            if (item.Key.PeerId != peerId || flight.WanControlEndPoint == null ||
                flight.WanControlEndPoint.Equals(current) || flight.IsYielded || flight.DecisionTcs.Task.IsCompleted)
                continue;
            flight.ControlRouteChanged = true;
            try { flight.Cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        QuicPunchLog.Info("[WAN RECOVERY] Authenticated a new peer control route.");
        Interlocked.Exchange(ref _networkChanged, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        if (TryGetPeerMultiplexer(peerId, out var mux) && mux is { IsDisposed: false } &&
            _wanTransportRechecks.TryAdd(peerId, mux))
            _ = RecheckWanTransportAsync(peerId, mux, LifecycleToken);
    }

    private async Task RecheckWanTransportAsync(Guid peerId, Multiplexer.QuicPeerMultiplexer mux, CancellationToken token)
    {
        try { await mux.ProbeLivenessAsync(token, TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { QuicPunchLog.Info($"[WAN RECOVERY] Transport liveness check deferred: {ex.Message}"); }
        finally { _wanTransportRechecks.TryRemove(new KeyValuePair<Guid, Multiplexer.QuicPeerMultiplexer>(peerId, mux)); }
    }

    private DateTime _automaticContactsStartedUtc;
    private Task? _automaticContactProbeTask;
    // Last verified announcement of each contact in this run.
    private readonly ConcurrentDictionary<string, DateTime> _reactivatedAutomaticContacts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _pendingContactRouteProbes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Multiplexer.QuicPeerMultiplexer> _wanTransportRechecks = new();
    private readonly SemaphoreSlim _automaticContactWake = new(0, 1);
    internal static readonly TimeSpan AutomaticContactActivityWindow = TimeSpan.FromDays(2);
    // Time to find a recent contact again after starting or losing it, before waiting for its announcement.
    internal static readonly TimeSpan AutomaticContactGracePeriod = TimeSpan.FromMinutes(2);

    // Eligibility is anchored to this boot. A contact does not age out mid-run.
    internal bool IsAutomaticContactEligible(PeerStore.SavedPeer contact) => !contact.ConnectionPaused && contact.AutoConnect &&
        (_reactivatedAutomaticContacts.ContainsKey(Convert.ToHexString(contact.CertHash)) ||
         HasRecentAuthenticatedActivity(contact, _automaticContactsStartedUtc));

    private bool ShouldProbeSavedWanContact(PeerStore.SavedPeer contact) =>
        contact.NetworkType != NetworkType.Tor && contact.Addresses.Length > 0 &&
        !contact.ConnectionPaused && contact.AutoConnect &&
        (contact.ContinuousWanSearch || (IsAutomaticContactEligible(contact) && MayBeOnline(contact, DateTime.UtcNow)));

    // While discovery works, a contact that stops announcing itself is treated as switched off: only the
    // continuous search insists. Without discovery there is no such signal, so recent contacts keep being tried.
    private bool MayBeOnline(PeerStore.SavedPeer contact, DateTime now)
    {
        if (Discovery.WanNostrDiscovery is not { ConnectedRelayCount: > 0 }) return true;
        string key = Convert.ToHexString(contact.CertHash);
        return IsRecentSighting(now, _automaticContactsStartedUtc, contact.LastAuthenticatedActivityUtc,
            _reactivatedAutomaticContacts.TryGetValue(key, out var announced) ? announced : null) ||
            (Discovery.DiscoveredPeers.TryGetValue(key, out var discovered) && discovered.DiscoveryAvailableUntilUtc > now);
    }

    internal static bool IsRecentSighting(DateTime now, DateTime startupUtc, DateTime? authenticatedUtc, DateTime? announcedUtc) =>
        now - startupUtc < AutomaticContactGracePeriod ||
        (authenticatedUtc is { } seen && now - seen < AutomaticContactGracePeriod) ||
        (announcedUtc is { } announced && now - announced < NostrDiscovery.AnnouncementMaxAge);

    internal static bool HasRecentAuthenticatedActivity(PeerStore.SavedPeer contact, DateTime startupUtc)
    {
        DateTime activity = contact.LastAuthenticatedActivityUtc ?? DateTime.MinValue;
        if (contact.LastConnectedUtc is { } connected && connected > activity) activity = connected;
        return activity >= startupUtc - AutomaticContactActivityWindow;
    }

    internal static int AutomaticContactRetryDelayMilliseconds(int completedSends) =>
        (int)Math.Min(25000L, 500L << Math.Clamp(completedSends - 1, 0, 6));

    // Called only after discovery has verified the token certificate and author.
    // Saved contacts retain their own opt-out even with global discovery enabled.
    private bool QueueSavedPeerReconnect(PeerInfo peer, bool restartProbe)
    {
        if (!peer.IsCertVerified || !peer.TryGetCertificateHash(out var hash) ||
            PeerStore?.TryGet(hash, out var saved) != true || saved == null) return false;
        if (saved.AutoConnect && !saved.ConnectionPaused)
        {
            string key = Convert.ToHexString(hash);
            _reactivatedAutomaticContacts[key] = DateTime.UtcNow;
            if (restartProbe)
            {
                _pendingContactRouteProbes[key] = 0;
                foreach (var attempt in ActiveInterrogations.Values.Where(x => x.IsAutomaticContact && PeerTargetsMatch(x.Peer, peer)))
                    CancelInterrogation(attempt.Id);
            }
            WakeAutomaticContacts();
        }
        return true;
    }

    // Cancelling an automatic search has to pause the contact: otherwise the probe loop would restart it at once.
    public bool StopSearch(string interrogationId)
    {
        if (ActiveInterrogations.TryGetValue(interrogationId, out var attempt) && attempt.IsAutomaticContact &&
            attempt.Peer.TryGetCertificateHash(out var hash) && PeerStore?.TryGet(hash, out var saved) == true && saved != null)
        {
            DisconnectPeerManually(saved.PeerId);
            CancelInterrogation(interrogationId);
            return true;
        }
        return CancelInterrogation(interrogationId);
    }

    private void WakeAutomaticContacts()
    {
        lock (_automaticContactWake)
            if (_automaticContactWake.CurrentCount == 0)
                _automaticContactWake.Release();
    }

    internal void RecordAuthenticatedPeerActivity(PeerInfo peer, DateTime? observedUtc = null)
    {
        try
        {
            if (peer.HasCertificate && peer.IsSessionReady && peer.TryGetCertificateHash(out var hash))
                PeerStore?.RecordAuthenticatedActivity(hash, observedUtc);
        }
        catch (Exception ex) { QuicPunchLog.Info($"[CONTACT HISTORY] Could not save authenticated activity: {ex.Message}"); }
    }

    private async Task AutomaticContactProbeLoopAsync(long generation, CancellationToken token)
    {
        try
        {
            while (IsLifecycleWorkerCurrent(generation, token))
            {
                Beat("contacts");
                try
                {
                    var store = PeerStore;
                    if (store != null)
                    {
                        foreach (var attempt in ActiveInterrogations.Values.Where(x => x.IsAutomaticContact))
                            if (!attempt.Peer.TryGetCertificateHash(out var hash) ||
                                !store.TryGet(hash, out var saved) || saved == null || !ShouldProbeSavedWanContact(saved))
                                CancelInterrogation(attempt.Id);

                        var probingHashes = ActiveInterrogations.Values
                            .Where(x => x.Peer.TryGetCertificateHash(out _))
                            .Select(x => Convert.ToHexString(x.Peer.CertHash)).ToHashSet(StringComparer.Ordinal);
                        if (IsWanStarted)
                            foreach (var saved in store.SavedPeers.Where(ShouldProbeSavedWanContact))
                            {
                                string key = Convert.ToHexString(saved.CertHash);
                                bool recheckRoute = _pendingContactRouteProbes.ContainsKey(key);
                                if (!recheckRoute && TryGetPeerByCertHash(saved.CertHash, out var available) && available != null &&
                                    ((TryGetPeerMultiplexer(available.Id, out var mux) && mux is { IsDisposed: false }) ||
                                     (available.HasCertificate && available.IsSessionReady && available.IsAvailableAndResponsive()))) continue;
                                if (!probingHashes.Add(key)) continue;

                                recheckRoute = _pendingContactRouteProbes.TryRemove(key, out _);
                                await PeerInterrogationCore(CreatePeerInfoFromSavedPeer(saved), TransportLifetime(TransportType.Wan),
                                    ownsPeer: true, useDiscoveryBudget: false, automaticContact: true,
                                    verifyRoute: recheckRoute).ConfigureAwait(false);
                            }
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                catch (Exception ex) when (!token.IsCancellationRequested)
                { QuicPunchLog.Info($"[AUTO-CONNECT] Contact probe deferred: {ex.Message}"); }
                await _automaticContactWake.WaitAsync(PeerMaintenanceDelay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
