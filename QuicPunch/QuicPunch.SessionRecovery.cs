using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using QuicPunch.Helpers;

namespace QuicPunch;

public partial class QuicPunch
{
    private sealed record WanNat64Network(IPNetwork Prefix);
    private WanNat64Network? _wanNat64Network;

    /// <summary>Sets the NAT64 prefix supplied by an IPv6-only default network.</summary>
    public void SetWanNat64Prefix(string? prefix) =>
        Volatile.Write(ref _wanNat64Network, IPNetwork.TryParse(prefix, out var parsed) && Nat64Prefix.IsSupported(parsed)
            ? new WanNat64Network(parsed) : null);

    internal IPEndPoint TranslateWanTarget(IPEndPoint target) =>
        Volatile.Read(ref _wanNat64Network) is { } network &&
        target.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        !SimpleStunClient.IsBogonOrLocalhost(target.Address)
            ? new IPEndPoint(Nat64Prefix.Embed(network.Prefix, target.Address), target.Port)
            : target;

    private readonly SessionRecoveryRegistry _sessionRecovery = new();
    private readonly ConcurrentDictionary<(Guid Peer, Guid Protocol), SessionIntent> _sessionIntents = new();
    private readonly SemaphoreSlim _networkRefreshGate = new(1, 1);
    private readonly object _networkPathGate = new();
    private long _networkGeneration;
    private TaskCompletionSource _networkChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public event Action<SessionStateChange>? OnSessionStateChanged;
    public bool HasLogicalProtocolSession(Guid peerId, Guid protocolId) =>
        _sessionIntents.ContainsKey((peerId, protocolId)) || _sessionRecovery.Contains(peerId, protocolId, PeerTransport.SessionRecoveryWindow);

    private sealed class SessionIntent(Guid sessionId, CancellationTokenSource lifetime)
    {
        internal Guid Id => sessionId;
        internal volatile bool Recovering;
        internal void Cancel() { try { lifetime.Cancel(); } catch (ObjectDisposedException) { } }
    }
    private bool HasRecoveringSession(Guid peerId) => _sessionIntents.Any(x => x.Key.Peer == peerId && x.Value.Recovering);

    internal async Task<bool> AuthorizeRecoverableSessionAsync(PeerInfo peer, Guid protocol, Guid session,
        Guid owner, bool resume, CancellationToken ct, Func<Task>? confirmPending)
    {
        if (!IsStarted || !IsTrustedPeer(peer) || !ProtocolHandlers.TryGetValue(protocol, out var handler) ||
            !handler.SupportsSessionRecovery || !handler.CanStartSession || DeniesIncomingSession(peer, handler)) return false;
        long generation = LifecycleGeneration;
        if (_sessionRecovery.WasDenied(peer.Id, protocol, session, PeerTransport.SessionRecoveryWindow)) return false;
        // The acceptance response may have been lost with the transport. The same
        // authenticated logical request can reclaim its grant after cleanup, without
        // repeating consent or ever running two handlers for that grant.
        resume |= _sessionRecovery.HasGrant(peer.Id, protocol, session);
        if (resume)
        {
            try { await _sessionRecovery.WaitForCleanup(peer.Id, protocol, session).WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        }
        if (!resume)
        {
            var consent = _sessionRecovery.GetDecision(peer.Id, protocol, session, ConsentWindow, DecideAsync);
            if (consent == null) return false;
            var result = consent.Result.Value;
            if (confirmPending != null && await Task.WhenAny(result, consent.Pending.Task).WaitAsync(ct).ConfigureAwait(false) == consent.Pending.Task && !result.IsCompleted)
                await confirmPending().ConfigureAwait(false);
            try
            {
                if (!await result.WaitAsync(ct).ConfigureAwait(false))
                {
                    _sessionRecovery.RememberDenied(peer.Id, protocol, session);
                    return false;
                }
            }
            catch (SessionConsentExpiredException)
            {
                _sessionRecovery.RememberDenied(peer.Id, protocol, session);
                throw;
            }
        }
        ct.ThrowIfCancellationRequested();
        if (_sessionRecovery.WasDenied(peer.Id, protocol, session, PeerTransport.SessionRecoveryWindow)) return false;
        if (!IsStarted || generation != LifecycleGeneration || !IsTrustedPeer(peer) || DeniesIncomingSession(peer, handler)) return false;
        if (_sessionRecovery.TryStart(peer.Id, protocol, session, owner, resume, PeerTransport.SessionRecoveryWindow)) return true;
        if (!resume && _sessionRecovery.HasGrant(peer.Id, protocol, session))
        {
            // The first transport may have committed the grant while this retry
            // awaited their shared consent task. Reclaim only after its handler exits.
            try { await _sessionRecovery.WaitForCleanup(peer.Id, protocol, session).WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
            ct.ThrowIfCancellationRequested();
            return IsStarted && generation == LifecycleGeneration && IsTrustedPeer(peer) &&
                !DeniesIncomingSession(peer, handler) &&
                _sessionRecovery.TryStart(peer.Id, protocol, session, owner, true, PeerTransport.SessionRecoveryWindow);
        }
        return false;

        async Task<bool> DecideAsync(CancellationToken cancelled, Action pending)
        {
            // Consent belongs to the logical request. Losing its transport must not
            // open a second prompt, or forget an answer that arrives during reconnection.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(LifecycleToken, cancelled);
            deadline.CancelAfter(ConsentWindow);
            try
            {
                bool accepted = await AuthorizeIncomingSessionAsync(peer, protocol, peer.ActiveTransport, deadline.Token, pending)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
                if (!accepted) deadline.Token.ThrowIfCancellationRequested();
                return accepted;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (cancelled.IsCancellationRequested || LifecycleToken.IsCancellationRequested) return false;
                throw new SessionConsentExpiredException();
            }
            catch (Exception ex) { QuicPunchLog.Info($"[SESSION] Consent failed: {ex.Message}"); return false; }
        }
    }

    // A person answers this. Whoever invites waits just as long, so the notice must not disappear before.
    private TimeSpan ConsentWindow => PeerTransport.SessionRecoveryWindow > SessionConsentTimeout ? PeerTransport.SessionRecoveryWindow : SessionConsentTimeout;

    internal void CancelRecoverableConsent(PeerInfo peer, Guid protocol, Guid session) =>
        _sessionRecovery.CancelDecision(peer.Id, protocol, session);

    internal void FinishRecoverableSession(PeerInfo peer, Guid protocol, Guid session, Guid owner, bool lost)
    {
        if (_sessionRecovery.Finish(peer.Id, protocol, session, owner, lost && IsStarted && IsTrustedPeer(peer)))
            RaiseSessionState(new(peer.Id, protocol, session, SessionState.Closed));
    }
    internal void RecoveryHandlerFinished(PeerInfo peer, Guid protocol, Guid session, Guid owner) =>
        _sessionRecovery.HandlerFinished(peer.Id, protocol, session, owner);

    internal void RaiseSessionState(SessionStateChange change)
    {
        foreach (Action<SessionStateChange> observer in OnSessionStateChanged?.GetInvocationList() ?? [])
            try { observer(change); } catch (Exception ex) { QuicPunchLog.Info($"[SESSION] Observer failed: {ex.Message}"); }
    }

    /// <summary>Ends an application session, including a suspended recovery attempt.</summary>
    public async Task CloseProtocolSessionAsync(Guid peerId, Guid protocolId)
    {
        _sessionRecovery.Revoke(peerId, protocolId);
        if (_sessionIntents.TryGetValue((peerId, protocolId), out var intent)) intent.Cancel();
        await UnregisterProtocolSessionAsync(peerId, protocolId).ConfigureAwait(false);
    }

    private void RevokeRecovery(Guid peerId)
    {
        Multiplexer.QuicPeerMultiplexer? retired;
        lock (HandshakeCoordinationLock) _overlaps.TryGetValue(peerId,out retired);
        if (retired!=null) _=retired.DisposeAsync();
        _sessionRecovery.Revoke(peerId);
        foreach (var entry in _sessionIntents.Where(x => x.Key.Peer == peerId)) entry.Value.Cancel();
    }

    private async Task<Multiplexer.QuicPeerMultiplexer> EnsureResponsiveSessionTransportAsync(
        PeerInfo peer, ushort port, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(PeerTransport.AttemptTimeout);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var mux = await EnsureMultiplexerConnectedAsync(peer, port, deadline.Token).ConfigureAwait(false);
                // A locally open QUIC connection may already be dead remotely.
                // Check before sending SessionRequest: replacement is then safe
                // without replaying consent or resuming an unaccepted session.
                TimeSpan? patience = mux.PhysicalConnection.IsTor ? null : Multiplexer.QuicPeerMultiplexer.SessionProbeTimeout(mux.SmoothedRttMs);
                if (await mux.ProbeLivenessAsync(deadline.Token, patience).ConfigureAwait(false)) return mux;
                QuicPunchLog.Info($"[SESSION CONNECT] {peer.Name}: transport did not respond; replacing it before requesting the application session.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"No responsive connection with {peer.Name} within {PeerTransport.AttemptTimeout.TotalSeconds:F0}s.");
        }
    }

    private async Task RunProtocolSessionAsync(IProtocolHandler handler, PeerInfo peer, ushort port,
        TaskCompletionSource<object?> connected, CancellationToken callerToken, Action<bool>? pendingChanged, Action? established)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(LifecycleToken, callerToken);
        var intent = new SessionIntent(Guid.NewGuid(), lifetime);
        var key = (peer.Id, handler.ProtocolId);
        if (!_sessionIntents.TryAdd(key, intent)) throw new InvalidOperationException("A logical session already exists.");
        CancellationTokenSource? recoveryDeadline = null;
        bool recovering = false;
        int failures = 0;
        try
        {
            while (true)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (!CanAccessApplicationProtocol(peer, handler.ProtocolId, peer.ActiveTransport) ||
                    (recovering && !IsTrustedPeer(peer)) || handler.IncomingSessionPolicy(peer) == false)
                    throw new UnauthorizedAccessException("Session authority was revoked.");
                QuicConnection? connection = null;
                Multiplexer.QuicPeerMultiplexer? openingMux = null;
                bool lost = false;
                try
                {
                    using var attempt = recoveryDeadline == null
                        ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)
                        : CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, recoveryDeadline.Token);
                    if (recovering) attempt.CancelAfter(PeerTransport.AttemptTimeout);
                    var mux = openingMux = await EnsureResponsiveSessionTransportAsync(peer, port, attempt.Token).ConfigureAwait(false);
                    peer = mux.Peer;
                    connection = await mux.OpenVirtualSessionAsync(handler.ProtocolId, intent.Id, recovering, attempt.Token,
                        connected.Task.IsCompleted ? null : pendingChanged).ConfigureAwait(false);
                    await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, attempt.Token).ConfigureAwait(false);
                    try { stream.Transport.Priority16 = handler.StreamPriority; } catch { }
                    if (!await RegisterProtocolSessionAsync(peer.Id, handler.ProtocolId, connection, stream, LifecycleGeneration).ConfigureAwait(false))
                        throw new OperationCanceledException("Session registration failed.", lifetime.Token);
                    attempt.CancelAfter(Timeout.InfiniteTimeSpan);
                    recoveryDeadline?.Dispose();
                    recoveryDeadline = null;
                    failures = 0;
                    if (connected.TrySetResult(null)) established?.Invoke();
                    RaiseSessionState(new(peer.Id, handler.ProtocolId, intent.Id, recovering ? SessionState.Recovered : SessionState.Connected));
                    if (recovering && peer.ActiveTransport==TransportType.Wan) MobilityLog.Record("recovered",mux.Revision);
                    recovering = false;
                    intent.Recovering = false;
                    using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, connection.ApplicationSessionToken);
                    try { await handler.HandleAsync(connection, stream, peer, session.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (session.IsCancellationRequested && !lifetime.IsCancellationRequested && !connection.TransportLost) { }
                    finally { await UnregisterProtocolSessionAsync(peer.Id, handler.ProtocolId, connection).ConfigureAwait(false); }
                    lost = connection.TransportLost;
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested &&
                    ex is not SessionRejectedException and not UnauthorizedAccessException &&
                    ((recovering && connection == null) || (handler.SupportsSessionRecovery &&
                        (connection?.TransportLost == true || (connection == null && openingMux?.IsDisposed == true)))))
                {
                    lost = true;
                    QuicPunchLog.Info($"[SESSION RECOVERY] {peer.Name}/{handler.ProtocolName}: {ex.Message}");
                }
                finally
                {
                    if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
                }
                if (!lost || !handler.SupportsSessionRecovery) return;
                if (!recovering) RaiseSessionState(new(peer.Id, handler.ProtocolId, intent.Id, SessionState.Reconnecting));
                // Until the first successful registration this is the same initial
                // request, not a claim to a grant the remote may never have created.
                recovering = connected.Task.IsCompletedSuccessfully;
                intent.Recovering = true;
                recoveryDeadline ??= new CancellationTokenSource(PeerTransport.SessionRecoveryWindow);
                using var retry = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, recoveryDeadline.Token);
                double delay = Math.Min(PeerTransport.SessionMaxRetryDelay.TotalMilliseconds,
                    PeerTransport.SessionRetryDelay.TotalMilliseconds * Math.Pow(2, Math.Min(failures++, 8)));
                Task wake = Volatile.Read(ref _networkChanged).Task;
                await Task.WhenAny(Task.Delay(TimeSpan.FromMilliseconds(delay * (0.8 + Random.Shared.NextDouble() * 0.4)), retry.Token), wake).ConfigureAwait(false);
                retry.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested &&
            !callerToken.IsCancellationRequested && IsStarted && !LifecycleToken.IsCancellationRequested) { }
        finally
        {
            recoveryDeadline?.Dispose();
            _sessionIntents.TryRemove(new KeyValuePair<(Guid Peer, Guid Protocol), SessionIntent>(key, intent));
            RaiseSessionState(new(peer.Id, handler.ProtocolId, intent.Id, SessionState.Closed));
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args)
    {
        HurryTransports();
        _ = ObserveNetworkChangeAsync();
    }
    private async Task ObserveNetworkChangeAsync()
    {
        try { await ReportPathAsync(PathNotice.Preferred,false,false,LifecycleToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { QuicPunchLog.Info($"[NETWORK CHANGE] Refresh failed: {ex.Message}"); }
    }

    /// <summary>Host/mobile network adapters can report a route change without restarting the node or identity.</summary>
    public async Task NotifyNetworkChangedAsync(CancellationToken cancellationToken = default)
    {
        if (!IsStarted || cancellationToken.IsCancellationRequested) return;
        CancellationToken wanToken = _wanLoopCts?.Token ?? LifecycleToken;
        long generation;
        lock (_networkPathGate)
        {
            generation = Interlocked.Increment(ref _networkGeneration);
            Volatile.Write(ref _routeSince,Environment.TickCount64);
            if (IsWanStarted)
            {
                _advertisedMapping = null;
                IsUpnpMapped = false;
                ActivePortMappingProtocol = null;
                NatCoordinator.InvalidateNetworkPath();
                OnNatMappingChanged(this, NatCoordinator.CurrentMapping);
            }
        }
        Interlocked.Exchange(ref _networkChanged, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        foreach (var interrogation in ActiveInterrogations.Keys) CancelInterrogation(interrogation);
        foreach (var flight in _activeOutboundNegotiations.Values)
            if (flight.WanControlEndPoint != null)
            {
                flight.ControlRouteChanged = true;
                try { flight.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        foreach (var mux in _peerMultiplexers.Values)
            if (mux.Peer.ActiveTransport == TransportType.Wan)
            {
                mux.TrySendTransportPing();
                _=Task.Run(()=>ReactToRouteAsync(mux,generation,wanToken));
            }
        WakeAutomaticContacts();
        if (!IsWanStarted) return;

        QuicPunchLog.Info($"[WAN RECOVERY] Local network generation {generation} started.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(wanToken, cancellationToken);
        await _networkRefreshGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _networkGeneration) || !IsWanStarted) return;
            // Start all paths before waiting: failed router discovery must never
            // hold up refreshing STUN or replacing relay WebSockets.
            await Task.WhenAll(
                Discovery.RefreshLanDiscoveryAsync(wanToken, lifetime.Token),
                Discovery.RestartWanNostrDiscoveryAsync(lifetime.Token, wanToken),
                Discovery.RestartWanPoolsAsync(lifetime.Token),
                NatCoordinator.ExecuteBurstAsync(lifetime.Token)).ConfigureAwait(false);
            if (generation == Volatile.Read(ref _networkGeneration))
            {
                Discovery.QueueWanAnnouncement();
                _ = ObserveNetworkPortMappingAsync(generation, wanToken);
            }
        }
        finally { _networkRefreshGate.Release(); }
    }

    private async Task ObserveNetworkPortMappingAsync(long generation, CancellationToken lifetime)
    {
        if (generation != Volatile.Read(ref _networkGeneration)) return;
        try { await RefreshPortMappingsForNetworkChangeAsync(lifetime).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { QuicPunchLog.Info($"[WAN RECOVERY] Router mapping refresh deferred: {ex.Message}"); }
    }
}

public sealed class SessionRejectedException(string message) : InvalidOperationException(message);
internal sealed class SessionConsentExpiredException() : TimeoutException("The remote invitation expired.");

