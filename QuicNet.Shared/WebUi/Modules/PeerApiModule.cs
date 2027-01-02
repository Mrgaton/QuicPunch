using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Permissions;
using QuicNet.Protocols;
using QuicNet.Serialization;
using QuicNet.Settings;

namespace QuicNet.WebUi.Modules;

internal sealed partial class PeerApiModule
{
    private readonly QuicPunch.QuicPunch _qcc;
    private readonly ChatHandler _chatHandler;
    private readonly VoiceCallHandler _voiceHandler;
    private readonly SpeedTestHandler _speedTestHandler;
    private readonly AppPreferencesStore _preferences;
    private readonly WebUiWebSocketHub _hub;
    private readonly CancellationTokenSource _cts;
    private readonly QuicNet.Networking.ConnectionModeController _connectionModes;
    private readonly SemaphoreSlim _discoveryChanges = new(1, 1);

    internal async Task SetDiscoveryAsync(string type, bool enabled, bool pendingOnly = false)
    {
        await _discoveryChanges.WaitAsync(_cts.Token).ConfigureAwait(false);
        try
        {
            bool tor = type == "tor";
            var previous = _preferences.Snapshot();
            if (pendingOnly && (tor ? previous.TorDiscoveryChoiceMade : previous.WanDiscoveryChoice.HasValue)) return;

            void Save(AppPreferences preferences, bool? choice)
            {
                if (tor)
                {
                    preferences.TorDiscoveryChoiceMade = choice.HasValue;
                    preferences.TorDiscoveryRiskAcknowledged = preferences.TorNostrDiscoveryEnabled = choice == true;
                }
                else
                {
                    preferences.WanDiscoveryChoice = choice;
                    preferences.WanNostrDiscoveryEnabled = choice == true;
                }
            }

            _preferences.Update(p => Save(p, enabled));
            try
            {
                if (tor) await _qcc.Discovery.SetTorPeerDiscoveryEnabledAsync(enabled, _cts.Token).ConfigureAwait(false);
                else if (_qcc.IsWanStarted)
                    await _qcc.Discovery.SetWanPeerDiscoveryEnabledAsync(enabled, _cts.Token).ConfigureAwait(false);
                else
                {
                    _qcc.Discovery.WanNostrDiscoveryEnabled = enabled;
                    if (!enabled) await _qcc.Discovery.StopWanNostrDiscoveryAsync().ConfigureAwait(false);
                }
            }
            catch when (enabled)
            {
                if (tor) _qcc.Discovery.TorNostrDiscoveryEnabled = previous.TorNostrDiscoveryEnabled;
                else _qcc.Discovery.WanNostrDiscoveryEnabled = previous.WanNostrDiscoveryEnabled;
                _preferences.Update(p => Save(p, tor
                    ? previous.TorDiscoveryChoiceMade ? previous.TorNostrDiscoveryEnabled : null
                    : previous.WanDiscoveryChoice));
                throw;
            }

            WebUiServer.LogEvent($"[DISCOVERY] {type.ToUpperInvariant()} Nostr discovery {(enabled ? "enabled" : "disabled")}");
            WebUiServer.BroadcastStatusUpdate();
        }
        finally { _discoveryChanges.Release(); }
    }

    private readonly SemaphoreSlim _routerPortChanges = new(1, 1);

    public ConcurrentDictionary<Guid, WebUiServer.PendingPetitionItem> PendingPetitions { get; } = new();
    public ConcurrentDictionary<(Guid PeerId, Guid ProtocolId), Guid> InFlightConnections { get; } = new();
    private readonly ConcurrentDictionary<Guid, OutgoingVoiceAttempt> _outgoingVoice = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _connectionCancellations = new();
    public ConcurrentQueue<WebUiServer.ClipboardItem> ClipboardItems { get; } = new();

    // Keep only display data and the authenticated root. Never retain a live channel, invitation or private endpoint.
    private readonly Dictionary<Guid, VerifiedContact> _verified = new();
    private const int MaxRemembered = 4096;

    internal void RememberIdentity(PeerInfo peer)
    {
        if (!peer.HasCertificate || !peer.IsSessionReady || !peer.TryGetCertificateHash(out var hash)) return;
        bool tor = peer.ActiveTransport == QuicPunch.QuicPunch.TransportType.Tor;
        lock (_verified)
        {
            if (_verified.Count >= MaxRemembered && !_verified.ContainsKey(peer.Id)) _verified.Remove(_verified.Keys.First());
            _verified[peer.Id] = new(peer.Id.ToString(), Convert.ToBase64String(hash), Utilities.ToCanonicalPeerId(hash),
                tor ? "Contacto Tor" : peer.Name ?? "Contacto", tor, false);
        }
    }

    private static bool HasHistory(PeerStore.SavedPeer p) => !p.NeedsNewInvitation &&
        (p.LastAuthenticatedActivityUtc.HasValue || p.LastConnectedUtc.HasValue);

    internal VerifiedContact[] GetVerifiedContacts(IEnumerable<AvailablePeerStatus> active, IEnumerable<PeerStore.SavedPeer> saved)
    {
        var live = active.Where(p => p.identityVerified).Select(p => p.certHash).ToHashSet(StringComparer.Ordinal);
        VerifiedContact[] cached;
        lock (_verified) cached = _verified.Values.ToArray();
        return cached.Concat(saved.Where(HasHistory).Select(p => new VerifiedContact(p.PeerId.ToString(),
            Convert.ToBase64String(p.CertHash), Utilities.ToCanonicalPeerId(p.CertHash), p.Name ?? "Contacto",
            p.NetworkType == QuicPunch.QuicPunch.NetworkType.Tor, false)))
            .Where(p => !live.Contains(p.certHash)).DistinctBy(p => p.certHash)
            .Select(p => p with { isTrusted = _qcc.IsTrustedPeer(Convert.FromBase64String(p.certHash)) }).ToArray();
    }

    private byte[]? ReviewIdentity(Guid id)
    {
        if (_qcc.AvailablePeers.TryGetValue(id, out var peer) && peer.HasCertificate && peer.IsSessionReady)
            return peer.CertHash;
        lock (_verified)
            if (_verified.TryGetValue(id, out var cached)) return Convert.FromBase64String(cached.certHash);
        return _qcc.PeerStore?.SavedPeers.FirstOrDefault(p => p.PeerId == id && HasHistory(p))?.CertHash;
    }

    private async Task FindInvitationAsync(string token, HttpListenerResponse resp)
    {
        try
        {
            var hash = await _qcc.FindVerifiedInvitationAsync(token, _cts.Token).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new PeerApiModuleMessage16(true, true, Convert.ToBase64String(hash),
                _qcc.IsTrustedPeer(hash))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            await WebUiContext.WriteJsonAsync(resp, new PeerApiModuleMessage3(false, ex.Message), 504).ConfigureAwait(false);
        }
    }

    public PeerApiModule(
        QuicPunch.QuicPunch qcc,
        ChatHandler chatHandler,
        VoiceCallHandler voiceHandler,
        SpeedTestHandler speedTestHandler,
        AppPreferencesStore preferences,
        WebUiWebSocketHub hub,
        CancellationTokenSource cts)
    {
        _qcc = qcc;
        _chatHandler = chatHandler;
        _voiceHandler = voiceHandler;
        _speedTestHandler = speedTestHandler;
        _preferences = preferences;
        _hub = hub;
        _cts = cts;
        _connectionModes = new(
            () => { var p = _preferences.Snapshot(); return (p.WanEnabled, p.TorEnabled); },
            (wan, tor) => { _preferences.Update(p => { p.WanEnabled = wan; p.TorEnabled = tor; }); _qcc.WanEnabled = wan; },
            async (enabled, port, ct) => {
                if (enabled) { await _qcc.StartWanAsync((ushort)port, _cts.Token, ct); ct.ThrowIfCancellationRequested(); await _qcc.StartMailboxRelaysAsync(_cts.Token); }
                else { await _qcc.Mailbox.StopAsync(); await _qcc.StopWanAsync(); }
            },
            async (enabled, port, ct) => {
                if (enabled)
                {
                    var saved = _preferences.Snapshot();
                    var transport = Enum.TryParse<TorTransportMode>(saved.TorTransportMode, out var mode) ? mode : TorTransportMode.AutoCascade;
                    await _qcc.StartTorAsync(port > 0 ? port : saved.TorVirtualPort, null, null, _cts.Token, ct, transport);
                    ct.ThrowIfCancellationRequested();
                    await _qcc.StartMailboxRelaysAsync(_cts.Token);
                }
                else { await _qcc.Mailbox.StopAsync(); await _qcc.StopTorAsync(); }
            },
            () => WebUiServer.BroadcastStatusUpdate());
        _qcc.TorBootstrapChanged += () => WebUiServer.BroadcastStatusUpdate();

        _qcc.Manager.HandshakeRequested += HandleHandshakeRequestAsync;
        _voiceHandler.OnCallEstablished += peer => _outgoingVoice.TryRemove(peer.Id, out _);
        _qcc.OnPeerAvailable += peer =>
        {
            WebUiServer.LogEvent($"[DISCOVERY] Peer available: {peer.Name} ({peer.Id})");
            _hub.Broadcast("peer_available", new global::QuicNet.Serialization.PeerApiModuleMessage1(peer.Id.ToString(), peer.Name));
        };
        _qcc.OnPeerDisconnected += peer =>
        {
            WebUiServer.LogEvent($"[NETWORK] Peer {peer.Name ?? "Unknown"} disconnected");
            _hub.Broadcast("peer_network_disconnected", new global::QuicNet.Serialization.PeerApiModuleMessage1(peer.Id.ToString(), peer.Name));
        };
    }

    internal Task RestoreTorAsync() => _connectionModes.RestoreTorAsync(_cts.Token);
    internal Task RecoverTorAsync() => _connectionModes.RecoverTorAsync(_cts.Token);
    // Un cambio que falló puede haberse completado después: el nodo sigue intentándolo por su cuenta.
    internal QuicNet.Networking.ConnectionModeTransition? ConnectionMode => _connectionModes.Status is { phase: "failed" } failed
        ? _preferences.Snapshot() is var saved && (!saved.WanEnabled || _qcc.IsWanStarted) && (!saved.TorEnabled || _qcc.IsTorStarted)
            ? failed with { phase = "ready", error = null } : failed
        : _connectionModes.Status;
    internal bool TorBridgesAvailable => !OperatingSystem.IsAndroid() ||
        (_qcc.DefaultTorRuntimeOptions?.InstallDirectory is { } directory && TorRuntimeManager.FindLyrebirdExecutable(directory) != null);

    public Task<HandshakeDecision> HandleHandshakeRequestAsync(HandshakeRequest request, CancellationToken ct)
    {
        PeerInfo? peer = ResolvePeer(request.PeerId, request.CertHash, request.RemoteEndPoint);
        string protocolName = request.Title ?? ResolveProtocolName(request.ProtocolId);
        string peerName = peer?.Name ?? (request.PeerId != Guid.Empty ? $"Peer-{request.PeerId.ToString()[..6]}" : request.RemoteEndPoint.ToString());
        Guid peerId = peer?.Id ?? request.PeerId;

        if (peer == null || !_qcc.IsTrustedPeer(peer))
        {
            WebUiServer.LogEvent($"[SECURITY] Blocked {protocolName} request from untrusted peer {peerName}");
            return Task.FromResult(new HandshakeDecision(false, null, CancellationToken.None));
        }
        _qcc.ProtocolHandlers.TryGetValue(request.ProtocolId, out var handler);
        string capability = request.Capability ?? QuicPunch.QuicPunch.CapabilityOf(handler, request.ProtocolId);
        var permission = request.Capability != null ? _qcc.Permission(peer, capability).Effect : _qcc.IncomingSessionPermission(peer, request.ProtocolId);
        bool sameCertificate = request.CertHash is { Length: > 0 } certHash && peer.TryGetCertificateHash(out var peerHash) &&
            CryptographicOperations.FixedTimeEquals(certHash, peerHash);
        if (permission == PermissionEffect.Deny)
        {
            WebUiServer.LogEvent($"[PERMISSION] Denied {protocolName} from {peerName}");
            return Task.FromResult(new HandshakeDecision(false, null, CancellationToken.None));
        }
        if (permission == PermissionEffect.Allow && sameCertificate)
        {
            WebUiServer.LogEvent($"[PERMISSION] Automatically accepted {protocolName} from {peerName}");
            return Task.FromResult(new HandshakeDecision(true, 0, CancellationToken.None));
        }

        if (WebUiServer.Instance?.Attended == false)
        {
            WebUiServer.LogEvent($"[PERMISSION] Denied {protocolName} from {peerName}: this computer has no screen to ask on");
            return Task.FromResult(new HandshakeDecision(false, null, CancellationToken.None));
        }

        if (PendingPetitions.TryGetValue(request.Id, out var existing))
            return existing.Tcs.Task;

        var samePeer = PendingPetitions.Values.FirstOrDefault(v => v.PeerId == peerId && v.ProtocolId == request.ProtocolId);
        if (samePeer != null)
            return samePeer.Tcs.Task;

        var tcs = new TaskCompletionSource<HandshakeDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool showNotice = WebUiServer.Instance?.Notifications?.AllowsInApp(request.ProtocolId == _voiceHandler.ProtocolId ? "calls" : "system", Convert.ToHexString(peer.CertHash)) ?? true;
        // Donde se pide un código, una respuesta rápida no puede dejar de pedirlo para siempre.
        bool canRemember = sameCertificate && PermissionCatalog.Find(capability) != null && (request.Capability != null || handler?.UsesOwnSessionPermissions != true) &&
            _qcc.PeerStore is { } store && store.TryGet(request.CertHash!, out _) && !store.NeedsCode(request.CertHash!, capability);
        PendingPetitions[request.Id] = new WebUiServer.PendingPetitionItem(request.Id, request.ProtocolId, protocolName, peerName, peerId, tcs, showNotice)
        { Detail = request.Detail, Capability = capability, CanRemember = canRemember };
        if (request.ProtocolId == _voiceHandler.ProtocolId)
        {
            WebUiServer.Instance?.Notifications?.RingIncomingCall(request.Id, peerName, Convert.ToHexString(peer.CertHash), tcs.Task);
        }
        WebUiServer.LogEvent($"[PETITION] {protocolName} request from {peerName}");
        _hub.Broadcast("petition_received", new global::QuicNet.Serialization.PeerApiModuleMessage2(request.Id.ToString(), peerId.ToString(), peerName, request.ProtocolId.ToString(), protocolName, showNotice, request.Detail, capability, canRemember));
        if (!tcs.Task.IsCompleted && !ct.IsCancellationRequested) request.ConfirmPending?.Invoke();

        var expiry = ct.Register(() =>
        {
            if (PendingPetitions.TryRemove(request.Id, out var expired))
            {
                expired.Tcs.TrySetResult(new HandshakeDecision(false, null, CancellationToken.None));
                // Nadie contestó, o quien llamaba se cansó de esperar. Al cerrar QuicNet no se ha perdido nada.
                if (request.ProtocolId == _voiceHandler.ProtocolId && !_cts.IsCancellationRequested)
                    WebUiServer.Instance?.Notifications?.CallMissed(peerName, Convert.ToHexString(peer.CertHash));
                WebUiServer.BroadcastStatusUpdate();
            }
        });
        _ = tcs.Task.ContinueWith(_ => expiry.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return tcs.Task;
    }

    public PeerInfo? ResolvePeer(Guid peerId, byte[]? certHash, IPEndPoint remoteEndPoint)
    {
        if (peerId != Guid.Empty && _qcc.AvailablePeers.TryGetValue(peerId, out var byId)) return byId;
        if (certHash is { Length: > 0 })
        {
            var byHash = _qcc.AvailablePeers.Values.FirstOrDefault(p => p.TryGetCertificateHash(out var hash) && CryptographicOperations.FixedTimeEquals(hash, certHash));
            if (byHash != null) return byHash;
        }
        return _qcc.AvailablePeers.Values.FirstOrDefault(p => p.ActiveEndPoint?.Equals(remoteEndPoint) == true);
    }

    internal bool TryRespondToPetition(WebUiServer.PendingPetitionItem petition, bool accept)
    {
        // A notification can outlive the request while Android asks for microphone access.
        if (!PendingPetitions.TryRemove(new KeyValuePair<Guid, WebUiServer.PendingPetitionItem>(petition.RequestId, petition)))
            return false;
        petition.Tcs.TrySetResult(new HandshakeDecision(accept, accept ? (ushort)0 : null, CancellationToken.None));
        WebUiServer.BroadcastStatusUpdate();
        return true;
    }

    // Se guarda después de contestar: un fallo al escribir no deja a nadie esperando.
    private void RememberAnswer(WebUiServer.PendingPetitionItem petition, bool accept, TimeSpan? duration)
    {
        if (!petition.CanRemember || petition.Capability == null || _qcc.PeerStore is not { } store ||
            !_qcc.AvailablePeers.TryGetValue(petition.PeerId, out var peer) || !peer.TryGetCertificateHash(out var pin) || !store.TryGet(pin, out _)) return;
        store.Permissions.SetContactRule(pin, petition.Capability, accept ? PermissionEffect.Allow : PermissionEffect.Deny, duration);
        WebUiServer.LogEvent($"[PERMISSION] {petition.PeerName}: {petition.Capability} {(accept ? "allowed" : "denied")}{(duration == null ? "" : " for " + duration)}");
    }

    public void ClearPeerPetitions(Guid peerId, Guid? protocolId = null)
    {
        foreach (var key in PendingPetitions.Where(pair => pair.Value.PeerId == peerId && (!protocolId.HasValue || pair.Value.ProtocolId == protocolId.Value)).Select(pair => pair.Key).ToList())
            if (PendingPetitions.TryRemove(key, out var petition))
                petition.Tcs.TrySetResult(new HandshakeDecision(false, null, CancellationToken.None));
    }

    public string ResolveProtocolName(Guid protocolId)
    {
        return _qcc.ProtocolHandlers.TryGetValue(protocolId, out var handler) && !string.IsNullOrWhiteSpace(handler.ProtocolName)
            ? handler.ProtocolName : "Application";
    }

    public Guid ResolveProtocolId(string value)
    {
        if (Guid.TryParse(value, out var parsed)) return parsed;
        return value.Trim().ToLowerInvariant() switch
        {
            "chat" or "direct chat" => _chatHandler.ProtocolId,
            "voice" or "call" or "voice studio" => _voiceHandler.ProtocolId,
            "speedtest" or "speed test" or "benchmark" => _speedTestHandler.ProtocolId,
            "virtual-disk" or "disco virtual" => QuicNet.VirtualDisk.VirtualDiskHandler.Id,
            _ => throw new InvalidDataException("Unknown application protocol.")
        };
    }

    public (bool Reused, bool InProgress) StartProtocolConnection(PeerInfo peer, Guid protocolId)
    {
        var result = StartTrackedProtocolConnection(peer, protocolId);
        return (result.Reused, result.InProgress);
    }

    internal Guid[] OutgoingCalls() => _outgoingVoice.Keys.ToArray();

    /// <summary>Calls a contact with the same conditions as the interface.</summary>
    internal void StartCall(Guid peerId)
    {
        if (!_qcc.AvailablePeers.TryGetValue(peerId, out var peer) || !_qcc.IsTrustedPeer(peer) || _qcc.IsConnectionPaused(peerId))
            throw new InvalidOperationException("El contacto ya no está conectado.");
        StartTrackedProtocolConnection(peer, _voiceHandler.ProtocolId);
    }

    private (bool Reused, bool InProgress, Guid? AttemptId) StartTrackedProtocolConnection(PeerInfo peer, Guid protocolId)
    {
        bool connected = protocolId == _chatHandler.ProtocolId && ChatHandler.ActiveChats.ContainsKey(peer.Id)
            || protocolId == _voiceHandler.ProtocolId && VoiceCallHandler.ActiveCalls.ContainsKey(peer.Id)

            || protocolId == _speedTestHandler.ProtocolId && SpeedTestHandler.ActiveSessions.ContainsKey(peer.Id)
            || _qcc.HasActiveProtocolSession(peer.Id, protocolId);
        if (connected) return (true, false, null);

        var key = (peer.Id, protocolId);
        if (InFlightConnections.TryGetValue(key, out var existing)) return (false, true, existing);
        if (_qcc.HasLogicalProtocolSession(peer.Id, protocolId)) return (true, false, null);
        if (_qcc.IsConnectionInFlight(peer.Id, protocolId)) return (false, true, null);

        Guid attemptId = Guid.NewGuid();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _connectionCancellations[attemptId] = cancellation;
        if (!InFlightConnections.TryAdd(key, attemptId))
        {
            _connectionCancellations.TryRemove(attemptId, out _); cancellation.Dispose();
            return (false, true, InFlightConnections.TryGetValue(key, out existing) ? existing : null);
        }

        ClearPeerPetitions(peer.Id, protocolId);
        bool isVoice = protocolId == _voiceHandler.ProtocolId;
        if (isVoice) PublishAttempt("connecting");
        _ = Task.Run(async () =>
        {
            string? voiceResult = null;
            string? reason = null;
            using var tone = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            bool toneStarted = false;
            try
            {
                QuicPunchLog.Info($"[APP] Starting {ResolveProtocolName(protocolId)} with {peer.Name} (attempt {attemptId}).");
                await _qcc.InitQuicConnection(protocolId, peer, 0, cancellation.Token,
                    isVoice ? PendingChanged : null, isVoice ? Established : null).ConfigureAwait(false);
                _qcc.RecordPeerUsage(peer.Id);
                if (isVoice && _outgoingVoice.ContainsKey(peer.Id)) voiceResult = "call-ended";
            }
            catch (Exception ex)
            {
                bool cancelled = ex is OperationCanceledException && cancellation.IsCancellationRequested;
                if (!cancelled)
                {
                    string protoName = ResolveProtocolName(protocolId);
                    string peerName = peer.Name ?? "Peer";
                    string err = $"Failed to connect {protoName} with {peerName}: {ex.Message}";
                    QuicPunchLog.Info($"[APP] {err} (attempt {attemptId}).");
                    WebUiServer.LogEvent($"[APP] {err}");
                    if (!isVoice) WebUiServer.AddNotification("error", err);
                }
                if (isVoice && _outgoingVoice.ContainsKey(peer.Id))
                {
                    voiceResult = cancelled ? "call-cancelled" : "call-failed";
                    reason = ex switch
                    {
                        QuicPunch.SessionRejectedException => "El destinatario no aceptó la invitación.",
                        QuicPunch.SessionConsentExpiredException when toneStarted => "La invitación caducó sin respuesta.",
                        TimeoutException => "Se agotó el tiempo para conectar con el contacto.",
                        UnauthorizedAccessException => "El contacto no autorizó la llamada.",
                        _ => "No se pudo conectar con el contacto."
                    };
                }
            }
            finally
            {
                tone.Cancel();
                if (isVoice) _outgoingVoice.TryRemove(peer.Id, out _);
                InFlightConnections.TryRemove(new KeyValuePair<(Guid PeerId, Guid ProtocolId), Guid>(key, attemptId));
                _connectionCancellations.TryRemove(attemptId, out _); cancellation.Dispose();
            }
            if (voiceResult != null)
                _hub.Broadcast("voice_signal", new VoiceApiModuleMessage5(peer.Id.ToString(), voiceResult, attemptId, reason));

            void Established()
            {
                if (!_outgoingVoice.TryRemove(peer.Id, out _)) return;
                tone.Cancel();
                _hub.Broadcast("voice_signal", new VoiceApiModuleMessage5(peer.Id.ToString(), "call-accepted", attemptId));
            }

            void PendingChanged(bool pending)
            {
                if (!pending) { if (toneStarted) tone.Cancel(); return; }
                if (cancellation.IsCancellationRequested || !_outgoingVoice.ContainsKey(peer.Id)) return;
                PublishAttempt("pending");
                if (toneStarted) return;
                toneStarted = true;
                _ = WebUiServer.Instance?.Notifications?.PlayOutgoingToneAsync(preview: false, tone.Token);
            }
        });
        return (false, false, attemptId);

        void PublishAttempt(string state)
        {
            var attempt = new OutgoingVoiceAttempt(peer.Id.ToString(), attemptId, state);
            _outgoingVoice[peer.Id] = attempt;
            _hub.Broadcast("voice_signal", new VoiceApiModuleMessage5(attempt.peerId, "call-" + state, attemptId));
        }
    }

    internal bool CancelPendingConnection(Guid peerId, Guid protocolId, Guid? expectedAttempt = null)
    {
        if (!InFlightConnections.TryGetValue((peerId, protocolId), out var attempt) ||
            (expectedAttempt.HasValue && attempt != expectedAttempt) || !_connectionCancellations.TryGetValue(attempt, out var cancellation)) return false;
        try { cancellation.Cancel(); return true; } catch (ObjectDisposedException) { return false; }
    }

    public async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (await HandleDiagnosticsRouteAsync(path, req, resp).ConfigureAwait(false)) return true;
        if (await HandleNetworkRouteAsync(path, req, resp).ConfigureAwait(false)) return true;
        if (await HandleSavedPeersRouteAsync(path, req, resp).ConfigureAwait(false)) return true;
        if (path == "/api/voice/outgoing" && req.HttpMethod == "GET")
        {
            await WebUiContext.WriteJsonAsync(resp, _outgoingVoice.Values.ToArray()).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/peer/connect" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            if (!_qcc.AvailablePeers.TryGetValue(peerId, out var peer))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "No se encuentra el contacto."), 404).ConfigureAwait(false);
                return true;
            }

            try
            {
                _qcc.ResumePeerConnection(peerId);
                await _qcc.EnsureMultiplexerConnectedAsync(peer, cancellationToken: _cts.Token).ConfigureAwait(false);
                WebUiServer.BroadcastStatusUpdate();
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage8(true, true)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, ex.Message), 500).ConfigureAwait(false);
            }
            return true;
        }

        if (path == "/api/connect-saved-peer" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string certHashStr = doc.RootElement.GetProperty("certHash").GetString()?.Trim() ?? "";
            byte[] certHash = WebUiContext.ParseCertHash(certHashStr);
            if (_qcc.PeerStore == null || !_qcc.PeerStore.TryGet(certHash, out var sp) || sp == null)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "No se encuentra el contacto guardado."), 404).ConfigureAwait(false);
                return true;
            }

            if (sp.NeedsNewInvitation)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false,
                    "Este contacto es de una versión anterior. Añádelo como contacto nuevo."), 409).ConfigureAwait(false);
                return true;
            }

            bool automatic = doc.RootElement.TryGetProperty("automatic", out var origin) && origin.GetBoolean();
            if (automatic && _qcc.IsConnectionPaused(sp.PeerId))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "Desconectado manualmente."), 409).ConfigureAwait(false);
                return true;
            }
            if (!automatic) _qcc.ResumePeerConnection(sp.PeerId);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_qcc.IsConnectionPaused(sp.PeerId)) return;
                    if (sp.NetworkType == QuicPunch.QuicPunch.NetworkType.Tor || !string.IsNullOrEmpty(sp.OnionAddress))
                    {
                        using var target = QuicPunch.QuicPunch.CreatePeerInfoFromSavedPeer(sp);
                        await _qcc.EnsureMultiplexerConnectedAsync(target, cancellationToken: _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    if (_qcc.TryGetPeerByCertHash(certHash, out var current) && current != null && current.IsSessionReady)
                    {
                        await _qcc.EnsureMultiplexerConnectedAsync(current, cancellationToken: _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    if (sp.Addresses != null && sp.Addresses.Length > 0 && sp.Addresses.Any(a => !IPAddress.IsLoopback(a)))
                    {
                        var peerInfo = QuicPunch.QuicPunch.CreatePeerInfoFromSavedPeer(sp);
                        WebUiServer.LogEvent($"[PEER] Interrogating saved WAN peer {sp.Name ?? string.Join(", ", sp.Addresses.Select(a => a.ToString()))}...");
                        if (!automatic && sp.ConnectionPaused && !sp.AutoConnect)
                            await _qcc.EnsureMultiplexerConnectedAsync(peerInfo, cancellationToken: _cts.Token).ConfigureAwait(false);
                        else
                            await _qcc.PeerInterrogation(peerInfo, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) { WebUiServer.LogEvent($"[CONNECT SAVED PEER] Error: {ex.Message}"); }
            });

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/local-network/invitations" && req.HttpMethod == "GET")
        {
            var networks = LocalNetworkNames();
            var codes = _qcc.GetLocalInvitationCodes().Select(item => new global::QuicNet.Serialization.LocalInvitationCode(
                item.Address, item.Code, networks.GetValueOrDefault(item.Address))).ToArray();
            await WebUiContext.WriteJsonAsync(resp, codes).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/connect-token" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string token = doc.RootElement.GetProperty("token").GetString()?.Trim() ?? "";
            if (token.Length == 0) throw new InvalidDataException("Token is required.");

            if (QuicPunch.QuicPunch.IsLocalInvitation(token))
            {
                if (!_qcc.IsWanStarted)
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ConnectionTokenTransportError(false,
                        "Activa la conexión directa para usar la invitación local.", "wan"), 409).ConfigureAwait(false);
                    return true;
                }
                await FindInvitationAsync(token, resp).ConfigureAwait(false);
                return true;
            }

            bool tor;
            try
            {
                using var decoded = QuicPunch.Helpers.Utilities.DecodeEndpointToken(token);
                tor = decoded.NetworkType == QuicPunch.QuicPunch.NetworkType.Tor || !string.IsNullOrWhiteSpace(decoded.OnionAddress);
                if (tor ? !_qcc.IsTorStarted : !_qcc.IsWanStarted)
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ConnectionTokenTransportError(false,
                        tor ? _preferences.Snapshot().TorEnabled ? "Este código utiliza Tor. " + _qcc.TorUnavailableReason : "Este código utiliza Tor. Activa Tor para conectar." : "Este código utiliza WAN. Activa la conexión directa para conectar.", tor ? "tor" : "wan"), 409).ConfigureAwait(false);
                    return true;
                }
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"Token format is invalid: {ex.Message}");
            }

            // Advertise our signed endpoint as well, so rendezvous is bidirectional. Only on the network of the token.
            _ = tor ? _qcc.Discovery.PublishTorNostrDiscoveryAsync(_cts.Token) : _qcc.Discovery.PublishWanNostrDiscoveryAsync(_cts.Token);
            // The token selects the endpoint; only the authenticated handshake may update a saved peer.
            await FindInvitationAsync(token, resp).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/connect-discovered-peer" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string token = doc.RootElement.TryGetProperty("token", out var tEl) ? tEl.GetString()?.Trim() ?? "" : "";
            string certHashStr = doc.RootElement.TryGetProperty("certHash", out var cEl) ? cEl.GetString()?.Trim() ?? "" : "";

            if (string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(certHashStr))
            {
                byte[] hash = WebUiContext.ParseCertHash(certHashStr);
                string hexKey = Convert.ToHexString(hash);
                if (_qcc.Discovery.DiscoveredPeers.TryGetValue(hexKey, out var dp))
                    token = dp.Token;
            }

            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidDataException("Token or valid discovered peer hash is required.");

            WebUiServer.LogEvent("[DISCOVERY] Manually initiating connection to discovered peer...");
            using (var invited = Utilities.DecodeEndpointToken(token))
                _qcc.ResumePeerConnection(invited.Id);
            _ = Task.Run(async () =>
            {
                try { await _qcc.PeerInterrogation(token, _cts.Token).ConfigureAwait(false); }
                catch (Exception ex) { WebUiServer.LogEvent($"[CONNECT DISCOVERED] Interrogation failed: {ex.Message}"); }
            });

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/dismiss-discovered-peer" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string certHashStr = doc.RootElement.GetProperty("certHash").GetString()?.Trim() ?? "";
            byte[] hash = WebUiContext.ParseCertHash(certHashStr);
            string hexKey = Convert.ToHexString(hash);
            _qcc.Discovery.DiscoveredPeers.TryRemove(hexKey, out _);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/connect-all-discovered" && req.HttpMethod == "POST")
        {
            int count = 0;
            foreach (var dp in _qcc.Discovery.DiscoveredPeers.Values.ToArray())
            {
                if (!string.IsNullOrWhiteSpace(dp.Token))
                {
                    count++;
                    string tok = dp.Token;
                    _ = Task.Run(async () =>
                    {
                        try { await _qcc.PeerInterrogation(tok, _cts.Token).ConfigureAwait(false); } catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Discovered contact not interrogated", ex); }
                    });
                }
            }
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage17(true, count)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/disconnect-peer" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            _qcc.DisconnectPeerManually(peerId);
            WebUiServer.BroadcastStatusUpdate();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/connect-peer" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            string protocol = doc.RootElement.TryGetProperty("protocol", out var pEl) ? pEl.GetString() ?? "chat" :
                (doc.RootElement.TryGetProperty("protocolId", out var idEl) ? idEl.GetString() ?? "chat" : "chat");
            if (!_qcc.AvailablePeers.TryGetValue(peerId, out var peer))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "No se encuentra el contacto."), 404).ConfigureAwait(false);
                return true;
            }
            if (!_qcc.IsTrustedPeer(peer))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "Marca el contacto como de confianza antes de abrir una conexión con él."), 403).ConfigureAwait(false);
                return true;
            }
            Guid protocolId = ResolveProtocolId(protocol);
            if (_qcc.IsConnectionPaused(peerId))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "Desconectado manualmente. Pulsa Conectar en la ficha del contacto."), 409).ConfigureAwait(false);
                return true;
            }
            var result = StartTrackedProtocolConnection(peer, protocolId);
            await WebUiContext.WriteJsonAsync(resp, new PeerApiModuleMessage19(true, result.Reused, result.InProgress,
                protocolId == _voiceHandler.ProtocolId ? result.AttemptId : null)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/clipboard-send" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            string text = doc.RootElement.GetProperty("text").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("El texto está vacío.");
            if (text.Length > WebUiContext.MaxClipboardChars) text = text[..WebUiContext.MaxClipboardChars];

            if (!_qcc.AvailablePeers.TryGetValue(peerId, out var peer))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "No se encuentra el contacto."), 404).ConfigureAwait(false);
                return true;
            }

            var item = new WebUiServer.ClipboardItem(peer.Id.ToString(), peer.Name ?? "Peer", text, DateTime.Now, true);
            ClipboardItems.Enqueue(item);
            while (ClipboardItems.Count > 500) ClipboardItems.TryDequeue(out _);

            WebUiServer.LogEvent($"[CLIPBOARD] Copied {text.Length} character(s) to clipboard for {peer.Name}");
            _hub.Broadcast("clipboard_item", item);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/respond-petition" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid requestId = WebUiContext.ParseGuid(doc.RootElement, "requestId");
            bool accept = doc.RootElement.TryGetProperty("accept", out var acceptEl) && acceptEl.GetBoolean();
            string remember = doc.RootElement.TryGetProperty("remember", out var keep) && keep.ValueKind == JsonValueKind.String ? keep.GetString()! : "once";
            if (remember is not ("once" or "hour" or "always")) throw new InvalidDataException("No se reconoce la duración del permiso.");
            if (!PendingPetitions.TryGetValue(requestId, out var petition) || !TryRespondToPetition(petition, accept))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage3(false, "La solicitud ya no existe o ha caducado."), 404).ConfigureAwait(false);
                return true;
            }
            if (remember != "once") RememberAnswer(petition, accept, remember == "hour" ? TimeSpan.FromHours(1) : null);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/cancel-interrogation" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string id = doc.RootElement.GetProperty("id").GetString() ?? "";
            bool success = _qcc.StopSearch(id);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.PeerApiModuleMessage11(success), success ? 200 : 404).ConfigureAwait(false);
            return true;
        }

        return false;
    }
}
