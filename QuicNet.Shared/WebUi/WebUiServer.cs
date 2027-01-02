using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Permissions;
using QuicNet.Protocols;
using QuicNet.Settings;
using QuicNet.WebUi.Modules;
using QuicNet.Watch.Web;

namespace QuicNet.WebUi;

public sealed partial class WebUiServer
{
    private static WebUiServer? _instance;
    public static WebUiServer? Instance => _instance;

    private readonly QuicPunch.QuicPunch? _qcc;
    private readonly ChatHandler? _chatHandler;
    private readonly bool _temporary;
    internal bool IsTemporary => _temporary;
    private readonly VoiceCallHandler? _voiceHandler;
    private readonly SpeedTestHandler? _speedTestHandler;
    private readonly AppPreferencesStore? _preferences;
    private readonly OnboardingApiModule? _onboarding;
    private readonly CancellationTokenSource _cts;
    private readonly SemaphoreSlim _requestSlots = new(WebUiContext.MaxConcurrentHttpRequests, WebUiContext.MaxConcurrentHttpRequests);
    private readonly SemaphoreSlim _webSocketSlots = new(WebUiContext.MaxConcurrentWebSocketRequests, WebUiContext.MaxConcurrentWebSocketRequests);
    private readonly string _csrfToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private readonly WebUiWebSocketHub _hub;
    private readonly ChatApiModule? _chatModule;
    private readonly VoiceApiModule? _voiceModule;
    private readonly LanApiModule? _lanModule;
    internal void SetVpnZones(QuicNet.Vpn.VpnZoneWorkspace zones)
    {
        if (_lanModule == null || _qcc == null) return;
        _lanModule.Zones = zones;
        var invitations = _lanModule.Invitations = new(_qcc, zones, _cts.Token);
        invitations.Answered += (peer, zone, answer) => Notifications?.Publish("system", zone, answer switch
        {
            QuicNet.Vpn.VpnInvitationAnswer.Joined => $"{ContactName(peer)} ya está en la red.",
            QuicNet.Vpn.VpnInvitationAnswer.Declined => $"{ContactName(peer)} no ha aceptado la invitación.",
            QuicNet.Vpn.VpnInvitationAnswer.Failed => $"{ContactName(peer)} no ha podido unirse. Puede que la subred coincida con otra que ya usa su equipo.",
            _ => $"La invitación no ha llegado a {ContactName(peer)}. Envíale el código."
        }, "/vpn.html", Convert.ToHexString(peer.CertHash));
        invitations.JoinedAutomatically += (peer, zone, error) => Notifications?.Publish("system", zone, error == null
            ? $"{ContactName(peer)} ha añadido este equipo a su red, como le tienes permitido."
            : $"No se ha podido entrar en la red de {ContactName(peer)}. {error}", "/vpn.html", Convert.ToHexString(peer.CertHash));
    }

    private string ContactName(PeerInfo peer) => peer.TryGetCertificateHash(out var hash) && _qcc?.PeerStore?.TryGet(hash, out var saved) == true &&
        !string.IsNullOrWhiteSpace(saved!.Name) ? saved.Name : peer.Name ?? "Un contacto";
    private readonly SpeedTestApiModule? _speedTestModule;
    private readonly PeerApiModule? _peerModule;
    private readonly AdminAccessApiModule? _adminModule;
    private readonly SystemAdminApiModule? _systemModule;
    private readonly PermissionsApiModule? _permissionsModule;
    private readonly PoolsApiModule? _poolsModule;
    private readonly StatusApiModule? _statusModule;
    private readonly AppSettingsApiModule? _appSettingsModule;
    private readonly QuicNet.Notifications.NoticePictures? _noticePictures;
    private readonly QuicNet.Presence.UserPresenceService? _presence;
    private readonly QuicNet.Notifications.ContactReviewNotifier? _contactReviews;
    internal QuicNet.Notifications.AppNotificationService? Notifications { get; }
    public QuicNet.Notifications.IAppPlatform? AppPlatform { get => Notifications?.Platform; set { if (Notifications != null) Notifications.Platform = value; } }
    public IChatFileOpener? ChatFiles
    {
        get => _chatModule?.FileOpener;
        set { if (_chatModule != null) _chatModule.FileOpener = value; }
    }
    internal QuicNet.Video.IPlatformScreenCapture? PlatformScreenCapture { get; set; }
    internal Func<Task<string?>>? FfmpegExecutablePicker { get; set; }
    /// <summary>Cerrar la interfaz no cierra el núcleo, aunque el usuario no lo quiera en segundo plano.</summary>
    internal volatile bool StayOpen;
    /// <summary>No hay pantalla en este equipo: sin una página abierta nadie puede contestar una petición.</summary>
    internal bool Headless { get; init; }
    internal bool Attended => !Headless || _hub?.HasClients == true;
    internal OnboardingApiModule? Onboarding => _onboarding;
    internal AdminAccessHandler? Verification => _adminModule?.Handler;
    internal Administration.SystemAdminHandler? SystemAdministration => _systemModule?.Handler;
    internal CancellationToken Lifetime => _cts.Token;
    private sealed record UpdateStartup(string Token, Action Confirm);
    private UpdateStartup? _updateStartup;

    internal void ArmUpdateStartup(Action confirm)
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        Volatile.Write(ref _updateStartup, new(token, confirm));
    }
    private readonly LocalProfileApiModule? _profileModule;
    private readonly SpeechApiModule? _speechModule;
    private readonly WatchWebServer? _watchWeb;
    private readonly VirtualDiskApiModule? _diskModule;
    public QuicNet.VirtualDisk.IVirtualDiskDocuments? DiskDocuments
    {
        get => _diskModule?.Service.Documents;
        set
        {
            if (_diskModule != null) _diskModule.Service.Documents = value;
            if (_chatModule != null) _chatModule.PhotoDocuments = value;
        }
    }

    private HttpListener? _listener;
    private int _port;

    public NodeCapabilities Capabilities { get; set; }
    public Func<string, ushort, string, string>? ProbePingHandler { get; set; }
    /// <summary>Opens a web or mail address with the application chosen in the system, outside Tor.</summary>
    public Action<Uri>? ExternalOpener { get; set; }
    internal OutsideTorGate OutsideTor { get; private set; } = new(static () => true);
    private QuicNet.Updates.AutoUpdateService? _updates;
    public QuicNet.Updates.AutoUpdateService? Updates
    {
        get => _updates;
        set
        {
            if (_updates != null) _updates.StatusChanged -= _hub.NotifyUpdatesChanged;
            _updates = value;
            if (_updates != null) _updates.StatusChanged += _hub.NotifyUpdatesChanged;
            _hub.NotifyUpdatesChanged();
        }
    }

    private void ConfigureUpdateSocket()
    {
        _hub.GetUpdateSnapshot = () => Updates?.Status;
        _hub.ExecuteCommand = (command, data) => UpdatesApiModule.ExecuteAsync(Updates, _voiceHandler, command, data);
    }
    public string Url => $"http://127.0.0.1:{_port}/";
    public string? ListeningUrl => _listener is { IsListening: true } ? Url : null;

    public static ConcurrentQueue<string> EventLogs { get; } = new();
    public static ConcurrentQueue<UserNotification> UserNotifications { get; } = new();

    public static ConcurrentQueue<ChatMessage> ChatMessages => _instance?._chatModule?.ChatMessages ?? _emptyChatMessages;
    public static ConcurrentQueue<(string PeerId, string SignalType)> CallSignals => _instance?._voiceModule?.CallSignals ?? _emptyCallSignals;
    public static ConcurrentQueue<ClipboardItem> ClipboardItems => _instance?._peerModule?.ClipboardItems ?? _emptyClipboardItems;
    public static ConcurrentDictionary<Guid, PendingPetitionItem> PendingPetitions => _instance?._peerModule?.PendingPetitions ?? _emptyPetitions;
    internal static PendingPetitionItem? PendingCall(Guid id) =>
        PendingPetitions.TryGetValue(id, out var item) && item.ProtocolId == _instance?._voiceHandler?.ProtocolId ? item : null;

    internal static bool TryRespondToCall(PendingPetitionItem call, bool accept) =>
        _instance is { } server && call.ProtocolId == server._voiceHandler?.ProtocolId &&
        server._peerModule?.TryRespondToPetition(call, accept) == true;

    public static ConcurrentDictionary<(Guid PeerId, Guid ProtocolId), Guid> InFlightConnections => _instance?._peerModule?.InFlightConnections ?? _emptyInFlight;
    internal static bool CancelPendingConnection(Guid peerId, Guid protocolId, Guid? expectedAttempt = null) =>
        _instance?._peerModule?.CancelPendingConnection(peerId, protocolId, expectedAttempt) == true;

    private static readonly ConcurrentQueue<ChatMessage> _emptyChatMessages = new();
    private static readonly ConcurrentQueue<(string PeerId, string SignalType)> _emptyCallSignals = new();
    private static readonly ConcurrentQueue<ClipboardItem> _emptyClipboardItems = new();
    private static readonly ConcurrentDictionary<Guid, PendingPetitionItem> _emptyPetitions = new();
    private static readonly ConcurrentDictionary<(Guid PeerId, Guid ProtocolId), Guid> _emptyInFlight = new();

    public record ChatMessage(string PeerId, string MsgId, string Sender, string Message, DateTime Timestamp, bool IsMe, bool IsConfirmed, DateTime? ExpiresAtUtc = null)
    {
        public string DeliveryState { get; init; } = "sent";
        public bool IsRead { get; init; }
    }
    public record ClipboardItem(string PeerId, string PeerName, string Text, DateTime Timestamp, bool IsMe);
    public record PendingPetitionItem(Guid RequestId, Guid ProtocolId, string ProtocolName, string PeerName, Guid PeerId, TaskCompletionSource<HandshakeDecision> Tcs, bool Notify = true)
    {
        public string? Detail { get; init; }
        public string? Capability { get; init; }
        /// <summary>La respuesta se puede guardar como permiso del contacto.</summary>
        public bool CanRemember { get; init; }
    }
    public record UserNotification(string Id, string Type, string Message, DateTime Timestamp);

    public static void AddNotification(string type, string message)
    {
        var notification = new UserNotification(Guid.NewGuid().ToString("N"), type, message, DateTime.UtcNow);
        UserNotifications.Enqueue(notification);
        while (UserNotifications.Count > 60) UserNotifications.TryDequeue(out _);
        _instance?._hub.Broadcast("notification", notification);
        if (!string.Equals(type, "error", StringComparison.OrdinalIgnoreCase))
            _instance?.Notifications?.Publish("system", "QuicNet", message);
    }

    public static void LogEvent(string message)
    {
        string entry = DiagnosticLogs.LiveEntry(message);
        EventLogs.Enqueue(entry);
        while (EventLogs.Count > 150) EventLogs.TryDequeue(out _);
    }

    public static void ClearPeerPetitions(Guid peerId, Guid? protocolId = null) => _instance?._peerModule?.ClearPeerPetitions(peerId, protocolId);
    public static (bool Reused, bool InProgress) StartProtocolConnection(PeerInfo peer, Guid protocolId) => _instance?._peerModule?.StartProtocolConnection(peer, protocolId) ?? (false, false);

    // Full constructor (Desktop / Full Node)
    internal WebUiServer(
        QuicPunch.QuicPunch qcc,
        ChatHandler chatHandler,
        VoiceCallHandler voiceHandler,
        SpeedTestHandler speedTestHandler,
        AppPreferencesStore preferences,
        CancellationTokenSource cts,
        WatchWebServer? watchWeb = null,
        int port = 5000,
        NodeCapabilities? capabilities = null,
        Func<AppPreferences, Task>? startAfterOnboarding = null,
        bool temporary = false,
        string? previousProfile = null,
        string? previousVersion = null)
    {
        _qcc = qcc;
        OutsideTor = new(() => preferences.Snapshot().TorEnabled || qcc.IsTorStarted);
        _chatHandler = chatHandler;
        _voiceHandler = voiceHandler;
        _speedTestHandler = speedTestHandler;
        _preferences = preferences;
        _profileModule = new LocalProfileApiModule(qcc, preferences, chatHandler, cts.Token);
        _cts = cts;
        _watchWeb = watchWeb;
        _port = port;
        _temporary = temporary;
        Capabilities = capabilities ?? NodeCapabilities.CreateDesktop();
        if (temporary)
        {
            Capabilities.Vpn = new(false, "No disponible en una sesión temporal");
            Capabilities.Watch = new(false, "No disponible en una sesión temporal");
        }
        else
        {
            _diskModule = new(qcc, cts.Token);
            cts.Token.Register(_diskModule.Dispose);
        }
        _speechModule = new(new(QuicPunch.QuicPunch.AppDataPath, cts.Token));

        _hub = new WebUiWebSocketHub(_cts, shutdownWhenNoClients: Capabilities.Platform != "android");
        _hub.KeepRunning = () => StayOpen || !temporary && _preferences.Snapshot().RunInBackground;
        Notifications = new(_preferences, notice => _hub.Broadcast("app_notice", notice));
        _noticePictures = new(Path.Combine(preferences.StorageDirectory, "notice-pictures"), peer => qcc.IsTrustedPeer(peer) ||
            qcc.PeerStore?.SavedPeers.Any(saved => new Guid(System.IO.Hashing.XxHash128.Hash(saved.CertHash)) == peer && qcc.IsTrustedPeer(saved.CertHash)) == true);
        Notifications.PictureOf = _noticePictures.Find;
        _contactReviews = new(qcc, preferences, Notifications, () => ScheduleStatusBroadcast(), cts.Token);
        if (_diskModule != null)
            _diskModule.Service.FileReceived += receipt => Notifications.Publish("files", "Archivo recibido",
                Path.GetFileName(receipt.Path), "/virtual-disk.html?share=" + receipt.ShareId,
                Convert.ToHexString(Convert.FromBase64String(receipt.Actor)), tag: "disk:" + receipt.ShareId);
        _presence = new(qcc, preferences, () => Notifications.Platform, cts.Token);
        _appSettingsModule = new(_preferences, Notifications, _presence);
        _instance = this;
        _qcc.OnIncomingSessionRequested += (peer, protocol) =>
        {
            // Una llamada que se contesta sola se anuncia siempre, salvo que se haya permitido lo contrario.
            if (protocol == _voiceHandler.ProtocolId && _qcc.IncomingSessionPermission(peer, protocol) == PermissionEffect.Allow &&
                !_qcc.Allows(peer, PermissionCatalog.VoiceSilent))
                Notifications.Publish("calls", peer.Name ?? "Llamada", "Llamada entrante", "/call.html", Convert.ToHexString(peer.CertHash));
        };
        _chatModule = new ChatApiModule(_qcc, _chatHandler, _hub,
            downloadsPath: temporary ? Path.Combine(qcc.NodeAppDataPath, "downloads") : null);
        _voiceModule = new VoiceApiModule(_voiceHandler, _hub, _preferences);
        _lanModule = new LanApiModule();
        _speedTestModule = new SpeedTestApiModule(_qcc, _speedTestHandler, _hub, _cts);
        _peerModule = new PeerApiModule(_qcc, _chatHandler, _voiceHandler, _speedTestHandler, _preferences, _hub, _cts);
        _permissionsModule = new(_qcc);
        _poolsModule = new(_qcc);
        _adminModule = new(_qcc, _voiceHandler, (title, message, pin) => Notifications.Publish("system", title, message, "/", pin));
        _systemModule = new(_qcc, (title, message, pin) => Notifications.Publish("system", title, message, "/", pin));
        Func<AppPreferences, Task>? startNode = null;
        if (startAfterOnboarding != null)
        {
            startNode = async selected =>
            {
                qcc.ApproveIdentity();
                await startAfterOnboarding(selected).ConfigureAwait(false);
                ObservePeerStore();
                _ = RestoreTorAsync();
            };
        }
        _onboarding = new(preferences, () => Notifications.Platform, startNode, _peerModule.SetDiscoveryAsync,
            qcc.TorCurrentPeer.Name ?? "", qcc.IdentityPending, previousProfile, previousVersion);
        _statusModule = new StatusApiModule(_qcc, _chatHandler, _voiceHandler, _preferences, _peerModule, _chatModule, _profileModule, _presence, Notifications, _contactReviews);

        _hub.GetStatusSnapshot = () => _statusModule.GetStatusObject();
        ConfigureUpdateSocket();

        _qcc.OnPeerAvailable += peer => { _peerModule.RememberIdentity(peer); BroadcastStatusUpdate(); };
        foreach (var peer in _qcc.AvailablePeers.Values) _peerModule.RememberIdentity(peer);
        _qcc.OnPeerDisconnected += _ => BroadcastStatusUpdate();
        _qcc.OnTransportChanged += () => BroadcastStatusUpdate();
        _qcc.RouterPortMappingsChanged += () => BroadcastStatusUpdate();
        _qcc.Discovery.PeerDiscovered += (_, _) => BroadcastStatusUpdate();
        _qcc.Discovery.PeerUpdated += (_, _) => BroadcastStatusUpdate();
        if (_qcc.NatCoordinator != null)
        {
            _qcc.NatCoordinator.MappingChanged += (_, _) => { BroadcastStatusUpdate(); };
        }
        ObservePeerStore();    }

    internal void ObservePeerStore()
    {
        if (_qcc?.PeerStore is not { } store) return;
        store.PeerAdded += (_, _) => BroadcastStatusUpdate();
        store.PeerModified += (peer, _) =>
        {
            // Un pase que se abre o caduca cambia lo que las sesiones en curso pueden hacer.
            _voiceHandler?.VirtualDevices.RefreshAuthorization(peer.CertHash);
            if (!peer.Trusted) ForgetNoticesOf(peer.CertHash);
            _voiceHandler?.RefreshShares();
            BroadcastStatusUpdate();
        };
        store.PeerRemoved += (peer, _) => { ForgetNoticesOf(peer.CertHash); BroadcastStatusUpdate(); };
    }

    // Whoever stops being a contact leaves no photo here nor in the system.
    private void ForgetNoticesOf(byte[] certHash)
    {
        var id = new Guid(System.IO.Hashing.XxHash128.Hash(certHash));
        _noticePictures?.Forget(id);
        Notifications?.Platform?.ForgetContact(id);
    }

    internal Task RecoverTorAsync() => _peerModule?.RecoverTorAsync() ?? Task.CompletedTask;

    internal async Task RestoreTorAsync()
    {
        if (_peerModule == null || _preferences?.Snapshot().TorEnabled != true) return;
        try { await _peerModule.RestoreTorAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_qcc?.TorDownloadRequired != true) Diagnostics.CoreErrorReporter.Report("Inicio automático de Tor", ex);
            LogEvent($"[TOR] Automatic startup failed: {ex.Message}");
        }
    }

    // Standalone Web UI constructor (Mobile / Probe)
    public WebUiServer(
        NodeCapabilities? capabilities = null,
        CancellationTokenSource? cts = null,
        int port = 5071)
    {
        _cts = cts ?? new CancellationTokenSource();
        _port = port;
        Capabilities = capabilities ?? NodeCapabilities.CreateAndroid();

        _hub = new WebUiWebSocketHub(_cts, shutdownWhenNoClients: Capabilities.Platform != "android");
        _instance = this;
        _hub.GetStatusSnapshot = GetFallbackStatusObject;
        ConfigureUpdateSocket();
    }

    public static void BroadcastStatusUpdate(int delayMs = 50)
    {
        _instance?.ScheduleStatusBroadcast(delayMs);
    }

    public void ScheduleStatusBroadcast(int delayMs = 50)
    {
        _hub.NotifyStatusChanged();
    }

    public int Port => _port;
    public string CsrfToken => _csrfToken;

    public void Start()
    {
        const int nearbyPorts = 20;
        Exception? failure = null;
        for (int attempt = 0; attempt <= nearbyPorts; attempt++, _port++)
        {
            // Windows reserves whole blocks of ports for Hyper-V and WSL, so every nearby port can be refused.
            if (attempt == nearbyPorts) _port = FindFreePort();
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
                _listener.Start();
                break;
            }
            catch (Exception ex)
            {
                failure = ex;
                try { _listener?.Close(); } catch { }
                _listener = null;
            }
        }

        if (_listener == null || !_listener.IsListening)
        {
            Console.WriteLine($"[WebUI] Could not start the local web server: {failure?.Message}");
            return;
        }

        string url = $"http://127.0.0.1:{_port}/";
        Console.WriteLine($"\nQuicPunch Console: {url}\n");
        // Capture before scheduling: the owner can stop and dispose its source
        // while the listener is completing an accepted request.
        CancellationToken stopToken = _cts.Token;
        _ = Task.Run(() => ListenLoopAsync(stopToken));
        if (_onboarding?.Required != true) _diskModule?.StartAutoMounts(_port);
    }

    private static int FindFreePort()
    {
        using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    public void Stop()
    {
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _profileModule?.Dispose();
        _chatModule?.Dispose();
        _voiceModule?.Dispose();
        _diskModule?.Dispose();
        _adminModule?.Dispose();
        _systemModule?.Dispose();
        _lanModule?.Invitations?.Dispose();
        _contactReviews?.Dispose();
        Notifications?.Dispose();
        _presence?.Dispose();
        Updates = null;
        _ = _hub.DisposeAsync();
        Interlocked.CompareExchange(ref _instance, null, this);
    }

    private async Task ListenLoopAsync(CancellationToken stopToken)
    {
        while (!stopToken.IsCancellationRequested && _listener is { IsListening: true })
        {
            try
            {
                HttpListenerContext context = await _listener.GetContextAsync().ConfigureAwait(false);
                // An upgraded socket keeps its handler alive until disconnect.
                // Reserve it separately so open tabs cannot consume HTTP capacity.
                // Never wait in the accept loop: a full pool must not block the other.
                SemaphoreSlim slots = context.Request.IsWebSocketRequest ? _webSocketSlots : _requestSlots;
                if (!slots.Wait(0))
                {
                    try
                    {
                        ApplySecurityHeaders(context.Response);
                        context.Response.StatusCode = 503;
                        context.Response.Headers["Retry-After"] = "1";
                        context.Response.ContentLength64 = 0;
                        context.Response.Close();
                    }
                    catch { try { context.Response.Abort(); } catch { } }
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await HandleRequestAsync(context).ConfigureAwait(false); }
                    finally { slots.Release(); }
                });
            }
            catch (ObjectDisposedException) { break; }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Diagnostics.CoreErrorReporter.Report("Servidor HTTP local", ex);
                LogEvent($"[HTTP] {ex.Message}");
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        HttpListenerRequest req = context.Request;
        HttpListenerResponse resp = context.Response;
        bool isWebSocket = false;
        try
        {
            string path = req.Url?.AbsolutePath.ToLowerInvariant() ?? "/";

            ApplySecurityHeaders(resp);

            if (!IsAllowedHost(req) || !IsAllowedOrigin(req))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false, "Cross-origin requests are not allowed."), 403).ConfigureAwait(false);
                return;
            }

            // Mounted drives cannot send the session cookie; their URL carries its own
            // random token. Match it exactly and never let such a request reach another route.
            bool diskRoute = req.Url?.AbsolutePath.StartsWith("/virtual-disk-dav/", StringComparison.Ordinal) == true;
            if (!diskRoute && await HandleAccessAsync(req, resp).ConfigureAwait(false)) return;

            bool onboardingRequired = _onboarding?.Required == true;
            bool onboardingPage = path == "/onboarding.html";
            bool privacyPage = path == "/privacy.html";
            bool peerRoute = path == "/watch" || path.StartsWith("/watch/", StringComparison.Ordinal) ||
                path.StartsWith("/virtual-disk-dav/", StringComparison.Ordinal);
            if (req.HttpMethod == "GET" && ((onboardingPage && !onboardingRequired &&
                    (_onboarding == null || (!_onboarding.PrivacyPending && req.QueryString["privacy"] != "embedded"))) ||
                (onboardingRequired && !onboardingPage && !privacyPage && (path == "/" || path.EndsWith(".html") || peerRoute) && !req.IsWebSocketRequest)))
            {
                resp.Redirect(onboardingRequired ? "/onboarding.html" : "/");
                return;
            }
            if (onboardingRequired && (peerRoute || req.IsWebSocketRequest ||
                (path.StartsWith("/api/", StringComparison.Ordinal) && path is not ("/api/onboarding" or "/api/updates/startup-ready" or "/api/client-closing" or "/api/shutdown"))))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false,
                    "Completa la configuración inicial de QuicNet."), 409).ConfigureAwait(false);
                return;
            }

            if (_watchWeb != null && (path == "/watch" || path.StartsWith("/watch/", StringComparison.Ordinal)))
            {
                isWebSocket = req.IsWebSocketRequest && path == "/watch/ws";
                await _watchWeb.HandleAsync(context).ConfigureAwait(false);
                return;
            }

            if (diskRoute)
            {
                if (_diskModule == null || !await _diskModule.HandleAsync(path, req, resp).ConfigureAwait(false))
                    resp.StatusCode = 404;
                return;
            }

            // WebSocket Upgrade Handler (Protected with Origin + CSRF verification)
            if (req.IsWebSocketRequest && (path == "/ws" || path == "/api/ws"))
            {
                string? wsCsrf = req.QueryString["csrf"];
                if (string.IsNullOrWhiteSpace(wsCsrf) || !string.Equals(wsCsrf, _csrfToken, StringComparison.Ordinal))
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false, "Invalid or missing WebSocket CSRF token."), 403).ConfigureAwait(false);
                    return;
                }

                isWebSocket = true;
                await _hub.AcceptSocketAsync(context).ConfigureAwait(false);
                return;
            }

            if (path == "/api/capabilities" && req.HttpMethod == "GET")
            {
                await WebUiContext.WriteJsonAsync(resp, Capabilities.ToResponseObject()).ConfigureAwait(false);
                return;
            }

            if (path == "/api/client-closing")
            {
                if (req.HttpMethod != "POST")
                {
                    resp.StatusCode = 405;
                    return;
                }

                string? headerCsrf = req.Headers["X-QuicPunch-CSRF"];
                string? queryCsrf = req.QueryString["csrf"];
                if (!string.Equals(headerCsrf, _csrfToken, StringComparison.Ordinal) &&
                    !string.Equals(queryCsrf, _csrfToken, StringComparison.Ordinal))
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false, "Invalid CSRF token."), 403).ConfigureAwait(false);
                    return;
                }

                _hub.CheckAutoShutdown(TimeSpan.FromSeconds(2.5));
                resp.StatusCode = 204;
                return;
            }

            if (path == "/api/shutdown" && req.HttpMethod == "POST")
            {
                if (!string.Equals(req.Headers["X-QuicPunch-CSRF"], _csrfToken, StringComparison.Ordinal))
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false, "Invalid CSRF token."), 403).ConfigureAwait(false);
                    return;
                }
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    try { _cts.Cancel(); } catch { }
                    // Cerrar con orden puede tardar; esto solo cubre que algo no termine.
                    await Task.Delay(10_000);
                    Environment.Exit(0);
                });
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage4(true)).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST")
            {
                if (!string.Equals(req.Headers["X-QuicPunch-CSRF"], _csrfToken, StringComparison.Ordinal))
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false, "Invalid CSRF token."), 403).ConfigureAwait(false);
                    return;
                }
                if (req.ContentLength64 > WebUiContext.GetRequestBodyLimit(path))
                {
                    if (!OperatingSystem.IsWindows()) await WebUiContext.DiscardRequestBodyAsync(req).ConfigureAwait(false);
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false, "La solicitud es demasiado grande."), 413).ConfigureAwait(false);
                    return;
                }
            }

            if (path == "/api/onboarding" && _onboarding != null)
            {
                await _onboarding.HandleAsync(req, resp).ConfigureAwait(false);
                return;
            }

            if (path == "/api/updates/startup-ready" && req.HttpMethod == "POST")
            {
                if (!req.IsLocal || Volatile.Read(ref _updateStartup) is not { } startup ||
                    !string.Equals(req.Headers["X-QuicNet-Update"], startup.Token, StringComparison.Ordinal) ||
                    Interlocked.CompareExchange(ref _updateStartup, null, startup) != startup)
                {
                    resp.StatusCode = 404;
                    return;
                }
                startup.Confirm();
                resp.StatusCode = 204;
                return;
            }

            if (path == "/api/diagnostics/history" && req.HttpMethod == "POST")
            {
                resp.Headers["Cache-Control"] = "no-store";
                if (!req.IsLocal || _temporary || !QuicPunchLog.EnableFileLogging)
                {
                    await WebUiContext.WriteJsonAsync(resp, DiagnosticLogs.Unavailable);
                    return;
                }
                using var query = await WebUiContext.ReadJsonAsync(req, path);
                var result = await DiagnosticLogs.QueryAsync(QuicPunchLog.FileLogger, query.RootElement, _cts.Token);
                await WebUiContext.WriteJsonAsync(resp, result);
                return;
            }

            if (path == FeedbackApiModule.Path)
            {
                bool useTor = _preferences?.Snapshot().TorEnabled == true;
                var proxy = useTor && _qcc?.IsTorStarted == true ? _qcc.GetTorSocksProxy() : null;
                await FeedbackApiModule.HandleAsync(req, resp, Updates?.Status, useTor, proxy, _cts.Token).ConfigureAwait(false);
                return;
            }

            // Probe handlers can initiate network activity, so they must run only
            // after the same CSRF and body-size checks as the other API writes.
            if ((path == "/api/probe/ping" || path == "/api/mobile/ping") && req.HttpMethod == "POST")
            {
                using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                string host = doc.RootElement.TryGetProperty("host", out var hEl) ? hEl.GetString() ?? "" : "";
                int pingPort = doc.RootElement.TryGetProperty("port", out var pEl) ? pEl.GetInt32() : 0;
                string fingerprint = doc.RootElement.TryGetProperty("fingerprint", out var fEl) ? fEl.GetString() ?? "" : "";
                string message = !SecureNetwork.DirectDatagramsAllowed
                    ? "Las conexiones directas están desactivadas: QuicNet solo usa Tor."
                    : ProbePingHandler != null && pingPort is > 0 and <= 65535 && fingerprint.Length == 64
                    ? ProbePingHandler(host, (ushort)pingPort, fingerprint)
                    : "Probe ping handler not configured or invalid parameters.";
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage3(true, message)).ConfigureAwait(false);
                return;
            }

            if (path == "/api/external/open" && req.HttpMethod == "POST")
            {
                using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                var uri = OutsideTorGate.ParseExternal(doc.RootElement.TryGetProperty("url", out var link) && link.ValueKind == JsonValueKind.String ? link.GetString() : null);
                if (!req.IsLocal || ExternalOpener is not { } open)
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false, "No se puede abrir el enlace desde aquí. Cópialo y ábrelo en tu navegador."), 501).ConfigureAwait(false);
                    return;
                }
                if (!await OutsideTor.ConfirmAsync(resp, doc.RootElement, "link", uri.AbsoluteUri).ConfigureAwait(false)) return;
                open(uri);
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage4(true)).ConfigureAwait(false);
                return;
            }

            if (await TryServeStaticAsync(path, req, resp).ConfigureAwait(false)) return;

            if (_temporary && req.HttpMethod == "POST" &&
                path is "/api/wan/router-ports" or "/api/wan/router-ports/retry" or "/api/voice/ffmpeg/install"
                    or "/api/voice/virtual-devices/sound-settings" or "/api/voice/virtual-devices/install" or "/api/voice/virtual-devices/rdp-audio" or "/api/chat/open-file"
                    or "/api/speech/install" or "/api/speech/remove")
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(
                    false, "Esta acción no está disponible en una sesión temporal."), 403).ConfigureAwait(false);
                return;
            }

            if (await UpdatesApiModule.HandleAsync(Updates, path, req, resp).ConfigureAwait(false)) return;
            if (_appSettingsModule != null && await _appSettingsModule.HandleAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_noticePictures != null && await _noticePictures.HandleAsync(path, req, resp).ConfigureAwait(false)) return;
            // Route through sub-modules if available
            if (_profileModule != null && await _profileModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_statusModule != null && await _statusModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_statusModule == null && path == "/api/status" && req.HttpMethod == "GET")
            {
                await WebUiContext.WriteJsonAsync(resp, GetFallbackStatusObject()).ConfigureAwait(false);
                return;
            }

            if (_chatModule != null && await _chatModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_diskModule != null && await _diskModule.HandleAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_voiceModule != null && await _voiceModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_lanModule != null && await _lanModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_speechModule != null && await _speechModule.HandleAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_speedTestModule != null && await _speedTestModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_permissionsModule != null && await _permissionsModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_poolsModule != null && await _poolsModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_adminModule != null && await _adminModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_systemModule != null && await _systemModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;
            if (_peerModule != null && await _peerModule.HandleRequestAsync(path, req, resp).ConfigureAwait(false)) return;

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false, "Not found."), 404).ConfigureAwait(false);
        }
        catch (HttpListenerException)
        {
            AbortHttpResponse(resp);
        }
        catch (InvalidDataException ex)
        {
            await WriteHttpErrorAsync(resp, ex.Message, 400).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            await WriteHttpErrorAsync(resp, $"Invalid JSON: {ex.Message}", 400).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Diagnostics.CoreErrorReporter.Report("Petición HTTP local", ex);
            LogEvent($"[HTTP] {ex.Message}");
            await WriteHttpErrorAsync(resp, ex.Message, 500).ConfigureAwait(false);
        }
        finally
        {
            if (!isWebSocket)
            {
                try { resp.Close(); } catch { }
            }
        }
    }

    internal static async Task WriteHttpErrorAsync(HttpListenerResponse response, string message, int statusCode)
    {
        try
        {
            await WebUiContext.WriteJsonAsync(response,
                new global::QuicNet.Serialization.WebUiServerMessage2(false, message), statusCode).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or InvalidOperationException)
        {
            // CanWrite remains true after headers are sent, including after a failed socket write.
            AbortHttpResponse(response);
        }
    }

    internal static void AbortHttpResponse(HttpListenerResponse response)
    {
        try { response.Abort(); } catch { }
    }

    private object GetFallbackStatusObject()
    {
        return new global::QuicNet.Serialization.WebUiServerMessage5(false, Capabilities.Platform, Capabilities.ToResponseObject(), new global::QuicNet.Serialization.WebUiServerMessage6(Guid.Empty.ToString(), Capabilities.Platform == "android" ? "QuicPunch Android" : "QuicPunch", "", "", false, false, _port, Array.Empty<string>()), Array.Empty<object>(), Array.Empty<object>(), EventLogs.ToArray(), UserNotifications.ToArray(), Array.Empty<object>(), Array.Empty<object>(), Array.Empty<object>(), new Dictionary<string, int>(), new global::QuicNet.Serialization.WebUiServerMessage7(new global::QuicNet.Serialization.WebUiServerMessage8(0, ""), new global::QuicNet.Serialization.WebUiServerMessage8(0, ""), new global::QuicNet.Serialization.WebUiServerMessage8(0, ""), new global::QuicNet.Serialization.WebUiServerMessage8(0, "")), new global::QuicNet.Serialization.WebUiServerMessage9(Array.Empty<string>(), Array.Empty<object>(), Array.Empty<ushort>(), "Single", Utilities.GetValidLocalIPAddresses().Select(a => a.ToString()).ToArray(), 0, "Unknown"), Array.Empty<object>(), Array.Empty<object>(), (object?)null, Array.Empty<object>(), new global::QuicNet.Serialization.WebUiServerMessage10(false, false, "", false));
    }

    private static readonly string? DevWwwRoot = FindDevWwwRoot();

    private static string? FindDevWwwRoot()
    {
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return null;
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "wwwroot"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "wwwroot")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "QuicNet.Shared", "wwwroot"))
        ];
        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "index.html")))
                return dir;
        }
        return null;
    }

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".mjs"] = "application/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".wasm"] = "application/wasm",
        [".ico"] = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm"
    };

    private async Task<bool> TryServeStaticAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        string cleanPath = path.Split('?')[0].TrimStart('/', '\\').Replace('\\', '/');
        if (string.IsNullOrEmpty(cleanPath) ||
            cleanPath.Equals("index.html", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("chat.html", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("call.html", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("voice.html", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("vpn.html", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("speedtest.html", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("settings.html", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("watch.html", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("virtual-disk.html", StringComparison.OrdinalIgnoreCase))
        {
            cleanPath = "index.html";
        }

        if (!ResourceExists(cleanPath)) return false;

        string ext = Path.GetExtension(cleanPath).ToLowerInvariant();
        string contentType = MimeTypes.GetValueOrDefault(ext, "application/octet-stream");

        byte[]? body;
        if (ext == ".html" || ext == ".htm")
        {
            string content = LoadContent(cleanPath);
            content = InjectSecurityBootstrap(content);
            body = Encoding.UTF8.GetBytes(content);
        }
        else
        {
            // The page itself carries the session token and is never stored. Its files are: the browser asks whether they changed.
            string? known = ResourceTags.GetValueOrDefault(cleanPath);
            if (known != null && req.Headers["If-None-Match"] == known)
            {
                resp.Headers["Cache-Control"] = "no-cache";
                resp.Headers["ETag"] = known;
                resp.StatusCode = 304;
                return true;
            }
            body = ReadRawBytes(cleanPath);
            if (body == null) return false;
            string? diskPath = GetDevResourcePath(cleanPath);
            if (diskPath == null || !File.Exists(diskPath))
            {
                known ??= ResourceTags.GetOrAdd(cleanPath, "\"" + Convert.ToHexStringLower(SHA256.HashData(body))[..32] + "\"");
                resp.Headers["Cache-Control"] = "no-cache";
                resp.Headers["ETag"] = known;
            }
        }

        resp.ContentType = contentType;
        resp.ContentLength64 = body.Length;
        await resp.OutputStream.WriteAsync(body).ConfigureAwait(false);
        return true;
    }

    private string LoadContent(string file)
    {
        string content = ReadRawFile(file);
        if (file.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            content = ResolveIncludes(content);
        }
        return content;
    }

    private bool ResourceExists(string relativePath)
    {
        relativePath = relativePath.TrimStart('/', '\\').Replace('\\', '/');
        if (!IsSafeResourcePath(relativePath)) return false;
        string? diskPath = GetDevResourcePath(relativePath);
        if (diskPath != null)
        {
            if (File.Exists(diskPath)) return true;
        }
        return FindManifestResourceName(relativePath) != null;
    }

    private static readonly Lazy<Dictionary<string, string>> ResourceNames = new(() =>
        typeof(WebUiServer).Assembly.GetManifestResourceNames().DistinctBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, StringComparer.OrdinalIgnoreCase));
    // Only embedded files, which cannot change while the application runs.
    private static readonly ConcurrentDictionary<string, string> ResourceTags = new(StringComparer.OrdinalIgnoreCase);

    private string? FindManifestResourceName(string relativePath)
    {
        if (!IsSafeResourcePath(relativePath)) return null;
        string normalized = relativePath.Replace('/', '.').Replace('\\', '.');
        return ResourceNames.Value.GetValueOrDefault("QuicNet.wwwroot." + normalized);
    }

    private static bool IsSafeResourcePath(string relativePath) =>
        !string.IsNullOrEmpty(relativePath) &&
        !Path.IsPathRooted(relativePath) &&
        !relativePath.Any(c => char.IsControl(c) || c is ':' or '%' or '\\') &&
        relativePath.Split('/').All(segment => segment.Length > 0 && segment == segment.TrimEnd(' ', '.'));

    private static string? GetDevResourcePath(string relativePath)
    {
        if (DevWwwRoot == null || !IsSafeResourcePath(relativePath)) return null;
        string root = Path.GetFullPath(DevWwwRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string candidate = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        return candidate.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? candidate : null;
    }

    private byte[]? ReadRawBytes(string relativePath)
    {
        relativePath = relativePath.TrimStart('/', '\\').Replace('\\', '/');
        if (!IsSafeResourcePath(relativePath)) return null;
        string? diskPath = GetDevResourcePath(relativePath);
        if (diskPath != null)
        {
            if (File.Exists(diskPath))
            {
                try { return File.ReadAllBytes(diskPath); } catch { }
            }
        }
        string? resource = FindManifestResourceName(relativePath);
        if (resource == null) return null;
        using Stream? stream = typeof(WebUiServer).Assembly.GetManifestResourceStream(resource);
        if (stream == null) return null;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private string ReadRawFile(string relativePath)
    {
        byte[]? bytes = ReadRawBytes(relativePath);
        return bytes != null ? Encoding.UTF8.GetString(bytes) : "";
    }

    private string ResolveIncludes(string html)
    {
        return Regex.Replace(html, @"<!--\s*@include\s+[""']?([^""'\s>]+)[""']?\s*-->", m =>
        {
            string includePath = m.Groups[1].Value.Trim();
            string childContent = ReadRawFile(includePath);
            return ResolveIncludes(childContent);
        });
    }

    private string InjectSecurityBootstrap(string html)
    {
        string token = JsonSerializer.Serialize(_csrfToken,global::QuicNet.WebUi.WebUiContext.JsonOptions);
        string caps = JsonSerializer.Serialize(Capabilities.ToResponseObject(), global::QuicNet.WebUi.WebUiContext.JsonOptionsFor(new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        string startup = Volatile.Read(ref _updateStartup) is { } update
            ? "const updateStartup=" + JsonSerializer.Serialize(update.Token, WebUiContext.JsonOptions) + ";" +
              "window.__qp_confirmUpdateStartup=async()=>{const response=await fetch('/api/updates/startup-ready',{method:'POST',headers:{'X-QuicNet-Update':updateStartup}});" +
              "if(!response.ok)throw Error('No se pudo confirmar el inicio de QuicNet.');delete window.__qp_confirmUpdateStartup;};"
            : "";
        string script = "<script>(()=>{const csrf=" + token + ";const caps=" + caps + ";window.__qp_csrf=csrf;window.__qp_capabilities=caps;" +
            "const isAnd=caps.platform==='android'||/Android/i.test(navigator.userAgent);" +
            "document.documentElement.classList.add(isAnd?'platform-android':'platform-desktop');" +
            "window.__qp_is_android=isAnd;" +
            "const original=window.fetch.bind(window);" +
            "window.fetch=(input,init={})=>{const u=new URL(typeof input==='string'?input:input.url,location.href);" +
            "const m=(init.method||(typeof Request!=='undefined'&&input instanceof Request?input.method:'GET')).toUpperCase();" +
            "if(u.origin===location.origin&&!['GET','HEAD','OPTIONS'].includes(m)){const h=new Headers(init.headers||(typeof Request!=='undefined'&&input instanceof Request?input.headers:undefined));h.set('X-QuicPunch-CSRF',csrf);init={...init,headers:h};}" +
            "return original(input,init);};" + startup + "})();</script>";
        int index = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? html.Insert(index, script) : script + html;
    }

    private void ApplySecurityHeaders(HttpListenerResponse resp)
    {
        resp.Headers["X-Content-Type-Options"] = "nosniff";
        resp.Headers["Referrer-Policy"] = "no-referrer";
        // Un enlace recibido no debe provocar ni una consulta DNS hasta que el usuario lo abra.
        resp.Headers["X-DNS-Prefetch-Control"] = "off";
        resp.Headers["Cache-Control"] = "no-store";
        // Página aislada: permite que el reconocimiento de voz use varios hilos cuando no hay GPU.
        resp.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
        resp.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        resp.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; media-src 'self' data: blob:; connect-src 'self' ws://127.0.0.1:* ws://localhost:*; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'self'";
    }

    private bool IsAllowedOrigin(HttpListenerRequest req)
    {
        string? origin = req.Headers["Origin"];
        if (string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttp
            && (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            && uri.Port == _port;
    }
}
