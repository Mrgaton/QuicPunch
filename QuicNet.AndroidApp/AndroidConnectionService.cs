using Android.App;
using Android.Content;
using Android.Content.PM;
using QuicNet.Protocols;
using QuicNet.Settings;
using QuicNet.WebUi;
using QuicNet.Watch;
using QuicNet.MsQuicProbe.Shared;

namespace QuicNet.AndroidApp;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice | ForegroundService.TypeMicrophone, Name = InstalledComponents.Prefix + "AndroidConnectionService")]
public sealed class AndroidConnectionService : Service
{
    internal static Uri? WebUiOrigin { get; private set; }
    // Other apps can reach the loopback port; only our WebView gets this cookie.
    internal static string? WebUiSessionCookie { get; private set; }
    internal static event Action? WebUiChanged;
    private static readonly bool HasProductionUpdater = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
        System.Runtime.InteropServices.Architecture.Arm64;
    private static readonly int WebPort = HasProductionUpdater ? 5071 : 5072;
    private const string ChannelId = "quicpunch-connections";
    private const string StopAction = "org.quicpunch.androidprobe.STOP";
    private const string StopDevicesAction = "org.quicpunch.androidprobe.STOP_DEVICES";
    private const int DevicesNotice = 5073;
    // A node that is closing still owns the port and the database, so the next service waits for it.
    private static readonly SemaphoreSlim NodeSlot = new(1, 1);
    private static int _crashLogReady;
    private bool _started, _starting, _destroyed, _microphoneAllowed;
    private WebUiServer? _server;
    private QuicNet.Updates.AutoUpdateService? _updater;
    private AndroidDeviceIdle? _deviceIdle;
    private CancellationTokenSource? _cts;
    private global::QuicPunch.QuicPunch? _qcc;
    private ChatHandler? _chatHandler;
    private VoiceCallHandler? _voiceCallHandler;
    private SpeedTestHandler? _speedTestHandler;
    private WatchApplication? _watch;
    private AndroidWatchFilePicker? _watchPicker;
    private AppPreferencesStore? _preferences;
    private readonly object _multicastGate = new();
    private int _localNetworkAccess;
    private Android.Net.Wifi.WifiManager.MulticastLock? _multicastLock;
    private Android.Net.ConnectivityManager? _connectivity;
    private NetworkObserver? _networkObserver;
    private LanLinkObserver? _lanLinkObserver;
    private AndroidUplinks? _uplinks;
    private readonly object _networkObserverGate = new();
    private int _torNetworkGeneration;

    private sealed class NetworkObserver : Android.Net.ConnectivityManager.NetworkCallback
    {
        private readonly AndroidConnectionService _owner;
        private readonly NetworkPathTracker _path;
        private readonly CancellationToken _lifetime;
        public NetworkObserver(AndroidConnectionService owner)
        {
            _owner = owner;
            _lifetime = owner._cts!.Token;
            var network = owner._connectivity?.ActiveNetwork;
            var properties = network == null ? null : owner._connectivity?.GetLinkProperties(network);
            _path = new NetworkPathTracker(network?.ToString(), Fingerprint(properties));
            owner._qcc?.SetWanNat64Prefix(Nat64Prefix(properties));
        }
        internal static string? Nat64Prefix(Android.Net.LinkProperties? properties)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(30) || properties == null ||
                properties.Routes.Any(route => route.IsDefaultRoute && route.Destination?.Address is Java.Net.Inet4Address))
                return null;
            var prefix = properties.Nat64Prefix;
            return prefix?.Address?.HostAddress is { } address ? address + "/" + prefix.PrefixLength : null;
        }
        private static string Fingerprint(Android.Net.LinkProperties? properties)
        {
            if (properties == null) return "";
            // Include default IPv6 routing and NAT64 changes while ignoring
            // individual IPv6 privacy address rotations and link statistics.
            var addresses = properties.LinkAddresses.Where(a => a.Address is Java.Net.Inet4Address)
                .Select(a => a.ToString()).Order(StringComparer.Ordinal);
            var routes = properties.Routes.Where(r => r.IsDefaultRoute || r.Destination?.Address is Java.Net.Inet4Address)
                .Select(r => r.ToString()).Order(StringComparer.Ordinal);
            return properties.InterfaceName + "|" + string.Join(",", addresses) + "|" + string.Join(",", routes) + "|" + Nat64Prefix(properties);
        }
        private bool _metered=true, _vpn=true;
        public override void OnCapabilitiesChanged(Android.Net.Network network, Android.Net.NetworkCapabilities capabilities)
        {
            _metered=!capabilities.HasCapability(Android.Net.NetCapability.NotMetered);
            _vpn=capabilities.HasTransport(Android.Net.TransportType.Vpn);
            _owner._qcc?.SetMobilePathPolicy(_metered,_vpn);
            _owner._qcc?.SetCaptivePortal(capabilities.HasCapability(Android.Net.NetCapability.CaptivePortal));
        }
        public override void OnAvailable(Android.Net.Network network)
        {
            _metered=true; _vpn=true;
            _owner._qcc?.SetMobilePathPolicy(true,true);
        }
        private void Changed(Android.Net.Network network, Android.Net.LinkProperties? properties)
        {
            if (!_lifetime.IsCancellationRequested && _path.Update(network.ToString(), Fingerprint(properties)))
            {
                _owner._qcc?.SetWanNat64Prefix(Nat64Prefix(properties));
                _ = _owner.RefreshNetworkAsync(_lifetime,global::QuicPunch.PathNotice.Preferred,_metered,_vpn);
                _ = _owner.RefreshTorNetworkAsync(Interlocked.Increment(ref _owner._torNetworkGeneration), _lifetime);
            }
        }
        // API 26+ delivers OnLinkPropertiesChanged immediately after OnAvailable.
        // A synchronous GetLinkProperties in OnAvailable can return stale/null
        // data and falsely cancel handshakes before the ordered callback arrives.
        public override void OnLost(Android.Net.Network network)
        {
            if (!_lifetime.IsCancellationRequested && _path.Lost(network.ToString()))
            {
                _owner._qcc?.SetWanNat64Prefix(null);
                Interlocked.Increment(ref _owner._torNetworkGeneration);
                _ = _owner.RefreshNetworkAsync(_lifetime,global::QuicPunch.PathNotice.Lost,true,true);
            }
        }
        public override void OnLinkPropertiesChanged(Android.Net.Network network, Android.Net.LinkProperties properties) =>
            Changed(network, properties);
    }

    private sealed class LanLinkObserver(AndroidConnectionService service, CancellationToken token) : Android.Net.ConnectivityManager.NetworkCallback
    {
        // Android serializes network callbacks on its connectivity handler thread.
        private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);

        public override void OnLinkPropertiesChanged(Android.Net.Network network, Android.Net.LinkProperties properties)
        {
            if (token.IsCancellationRequested) return;
            string key = network.ToString();
            string addresses = properties.InterfaceName + "|" + string.Join(",", properties.LinkAddresses.Select(a => a.ToString()).Order(StringComparer.Ordinal));
            if (_links.TryGetValue(key, out var previous) && previous == addresses) return;
            _links[key] = addresses;
            _ = service.RefreshLanLinkAsync(token);
        }

        public override void OnLost(Android.Net.Network network)
        {
            if (!token.IsCancellationRequested && _links.Remove(network.ToString()))
                _ = service.RefreshLanLinkAsync(token);
        }
    }

    private async Task RefreshLanLinkAsync(CancellationToken token)
    {
        try { if (_qcc is { } node) await node.RefreshLanNetworkAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Android.Util.Log.Warn("QuicPunch", $"[LAN CHANGE] {ex.Message}"); }
    }

    private async Task RefreshNetworkAsync(CancellationToken lifetime,global::QuicPunch.PathNotice notice,bool metered,bool vpn)
    {
        try { if (!lifetime.IsCancellationRequested && _qcc != null) await _qcc.ReportPathAsync(notice,metered,vpn,lifetime).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Android.Util.Log.Warn("QuicPunch", $"[NETWORK CHANGE] {ex.Message}"); }
    }

    private async Task RefreshTorNetworkAsync(int generation, CancellationToken lifetime)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), lifetime).ConfigureAwait(false);
            if (generation == Volatile.Read(ref _torNetworkGeneration) && _server is { } server)
                await server.RecoverTorAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Android.Util.Log.Warn("QuicPunch", $"[TOR NETWORK CHANGE] {ex.Message}"); }
    }

    private string[] ReadTorBridges()
    {
        try
        {
            using var bridges = Assets!.Open("tor/pt_config.json");
            return global::QuicPunch.TorBridges.ReadPackagedBridges(bridges);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or Java.IO.IOException)
        {
            Android.Util.Log.Warn("QuicPunch", $"[TOR] Packaged bridge configuration could not be loaded: {ex.Message}");
            return [];
        }
    }

    public override Android.OS.IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == StopDevicesAction)
        {
            if (Guid.TryParse(intent.GetStringExtra("session"), out var session))
                try { _voiceCallHandler?.VirtualDevices.Respond(session, "stop"); } catch (ArgumentException) { }
            if (!_started && !_starting) StopSelf();
            return RestartMode();
        }
        if (intent?.Action == StopAction) { StopSelf(); return StartCommandResult.NotSticky; }
        if (FilesDir?.AbsolutePath is { } dataDirectory)
        {
            QuicNet.Diagnostics.CoreErrorReporter.Start(dataDirectory, typeof(AndroidConnectionService).Assembly);
            if (Interlocked.Exchange(ref _crashLogReady, 1) == 0)
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                {
                    if (e.IsTerminating) QuicNet.Diagnostics.CrashLog.Write(dataDirectory, e.ExceptionObject);
                };
        }
        try
        {
            // Android can recreate a sticky service with no intent. Recheck the latest
            // preference, and never replay the activity's request for microphone access.
            if (intent == null && !AndroidAppPlatform.Preferences(this).CanResumeInBackground)
            {
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }
            _microphoneAllowed = CheckSelfPermission(Android.Manifest.Permission.RecordAudio) == Permission.Granted &&
                (_microphoneAllowed || intent?.GetBooleanExtra("allowMicrophone", false) == true);
            var manager = (NotificationManager)GetSystemService(NotificationService)!;
            manager.CreateNotificationChannel(new NotificationChannel(ChannelId, "Conexiones de QuicNet", NotificationImportance.Low));
            var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)), PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            var stop = PendingIntent.GetService(this, 1, new Intent(this, typeof(AndroidConnectionService)).SetAction(StopAction), PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            var notification = new Notification.Builder(this, ChannelId)
                .SetContentTitle("QuicNet activo")
                .SetContentText("Pulsa para abrir QuicNet.")
                .SetSmallIcon(Resource.Drawable.ic_stat_quicnet)
                .SetContentIntent(open).SetOngoing(true)
                .AddAction(new Notification.Action.Builder(Android.Graphics.Drawables.Icon.CreateWithResource(this, Android.Resource.Drawable.IcMenuCloseClearCancel), "Desconectar", stop).Build())
                .Build();
            var serviceType = ForegroundService.TypeConnectedDevice;
            if (_microphoneAllowed && OperatingSystem.IsAndroidVersionAtLeast(30))
                serviceType |= ForegroundService.TypeMicrophone;
            StartForeground(5071, notification, serviceType);
            if (!_started && !_starting)
            {
                _starting = true;
                _ = Task.Run(StartAsync);
            }
            return RestartMode();
        }
        catch (Exception ex)
        {
            QuicNet.Diagnostics.CoreErrorReporter.Report("Servicio Android", ex);
            Android.Util.Log.Error("QuicPunch", $"[ANDROID SERVICE] {ex}");
            StopSelf();
            WebUiChanged?.Invoke();
        }
        return StartCommandResult.NotSticky;
    }

    // Opening the identity, the database and the network takes seconds on a slow phone. On the main thread, Android
    // would report that the app is not responding. Only the outcome returns there, where OnDestroy also runs.
    private async Task StartAsync()
    {
        Exception? failure = null;
        await NodeSlot.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Volatile.Read(ref _destroyed))
            {
                InitializeNode();
                if (_server?.ListeningUrl == null) throw new IOException("El servidor local de QuicNet no pudo iniciarse.");
            }
        }
        catch (Exception ex) { failure = ex; }
        new Android.OS.Handler(Android.OS.Looper.MainLooper!).Post(() =>
        {
            _starting = false;
            if (_destroyed) { ReleaseNode(); return; }
            _started = true;
            if (failure == null)
            {
                WebUiOrigin = new Uri(_server!.ListeningUrl!);
                WebUiSessionCookie = _server.SessionCookie;
            }
            else
            {
                QuicNet.Diagnostics.CoreErrorReporter.Report("Servicio Android", failure);
                Android.Util.Log.Error("QuicPunch", $"[ANDROID SERVICE] {failure}");
                StopSelf();
            }
            WebUiChanged?.Invoke();
        });
    }

    private StartCommandResult RestartMode() => (_preferences?.Snapshot() ?? AndroidAppPlatform.Preferences(this)).CanResumeInBackground
        ? StartCommandResult.Sticky : StartCommandResult.NotSticky;

    private void InitializeNode()
    {
        QuicProbe.LoadNative(ApplicationInfo?.NativeLibraryDir);

        var profile = AppProfile.Resolve(AndroidAppPlatform.DataRoot(this));
        string appDataDir = profile.Directory;
        Directory.CreateDirectory(appDataDir);
        profile.ImportUser();
        var preferencesStore = AppPreferencesStore.OpenForApp(appDataDir);
        AppPreferences preferences = preferencesStore.Snapshot();
        // El nodo solo aplica su modo al terminar de crearse; hasta entonces nada puede salir directamente.
        using var egressHold = preferences.OnboardingCompleted && preferences.WanEnabled ? null : global::QuicPunch.SecureNetwork.HoldEgress();
        QuicNet.Diagnostics.CoreErrorReporter.UsePreferences(preferencesStore);

        _cts = new CancellationTokenSource();
        _chatHandler = new ChatHandler();
        if (GetSystemService(ConnectivityService) is Android.Net.ConnectivityManager connectivity)
            _uplinks = new AndroidUplinks(connectivity, NetworkObserver.Nat64Prefix);
        _qcc = new global::QuicPunch.QuicPunch(_cts.Token, appDataPath: appDataDir, requireIdentityConsent: true)
        {
            WanEnabled = preferences.OnboardingCompleted && preferences.WanEnabled,
            RunNostrMailbox = _chatHandler.NostrMessagingEnabled,
            LanDiscoveryInterval = () => TimeSpan.FromSeconds(MainActivity.IsVisible ? 2 : 30),
            PeerMaintenanceInterval = () => MainActivity.IsVisible ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2),
            PeerTransport = new() { IdleHeartbeatInterval = () => MainActivity.IsVisible ? TimeSpan.Zero : TimeSpan.FromSeconds(10) },
            NetworkUplinks = () => _uplinks?.List() ?? [],
            LocalNetworkAccessAllowed = () => AndroidAppPlatform.HasLocalNetworkAccess(this),
            DefaultTorRuntimeOptions = new global::QuicPunch.TorRuntimeOptions
            {
                ExecutablePath = Path.Combine(ApplicationInfo!.NativeLibraryDir!, "libtor.so"),
                InstallDirectory = ApplicationInfo.NativeLibraryDir,
                CustomBridges = ReadTorBridges()
            }
        };
        egressHold?.Dispose();
        if (_uplinks is { } uplinks)
        {
            var node = _qcc;
            uplinks.Changed += node.RefreshUplinks;
            node.UplinksNeeded += uplinks.SetNeeded;
        }
        _qcc.PortMappingMode = preferences.RouterPortMappingMode;
        _qcc.Discovery.NostrRelayKeepAliveInterval = TimeSpan.FromSeconds(30);
        _qcc.NatCoordinator.Clock = new AndroidElapsedRealtime();
        if (GetSystemService(PowerService) is Android.OS.PowerManager power)
        {
            _deviceIdle = new AndroidDeviceIdle(power, _qcc.NatCoordinator.SetDeviceIdleTime);
            _deviceIdle.Register(this);
        }
        _preferences = preferencesStore;
        _resumeInBackground = preferences.CanResumeInBackground;
        _preferences.Changed += PreferencesChanged;
        MainActivity.VisibilityChanged += UpdateMulticastLock;
        MainActivity.LocalNetworkPermissionChanged += UpdateLocalNetworkAccess;
        UpdateLocalNetworkAccess();
        LocalUserProfile.DeviceName = Android.OS.Build.Model ?? Environment.MachineName;

#if DEBUG
        _ = Task.Run(async () =>
        {
            try
            {
                using var probe = global::QuicPunch.Helpers.PqIdentity.Ephemeral();
                string result = await global::QuicPunch.QuicPunchConnection.RunAndroidNativeSelfTestAsync(
                    probe, _cts.Token).ConfigureAwait(false);
                Android.Util.Log.Info("QuicPunch", $"[ANDROID QUIC SELFTEST] {result}");
            }
            catch (Exception ex)
            {
                QuicNet.Diagnostics.CoreErrorReporter.Report("Comprobar QUIC en Android", ex);
                Android.Util.Log.Error("QuicPunch", $"[ANDROID QUIC SELFTEST] {ex}");
            }
        });
#endif

        global::QuicPunch.QuicPunch.EnableLogging = true;
        global::QuicPunch.QuicPunch.LogHandler = msg => { Android.Util.Log.Info("QuicPunch", msg); WebUiServer.LogEvent(msg); };
        global::QuicPunch.QuicPunch.ErrorHandler = msg => { Android.Util.Log.Error("QuicPunch", msg); WebUiServer.LogEvent(msg); };

        _voiceCallHandler = new VoiceCallHandler(_qcc, new AndroidAudioBackend());
        _speedTestHandler = new SpeedTestHandler();

        _qcc.RegisterProtocol(_chatHandler);
        _qcc.RegisterProtocol(_voiceCallHandler);
        _voiceCallHandler.VirtualDevices.CreateMicrophone = () => new AndroidAudioBackend();
        _voiceCallHandler.VirtualDevices.Changed += UpdateDeviceNotice;
        _voiceCallHandler.VirtualDevices.PrepareCapture = async (microphone, token) =>
        {
            var activity = await MainActivity.WaitForForegroundAsync(token);
            if (microphone && !await activity.RequestNativeCapturePermissionAsync(Android.Manifest.Permission.RecordAudio, token))
                throw new UnauthorizedAccessException("Android no concedió acceso al micrófono.");
            // Android may deliver the permission result before resuming the activity.
            await MainActivity.WaitForForegroundAsync(token);
        };
        _qcc.RegisterProtocol(_voiceCallHandler.VirtualDevices);
        _qcc.RegisterProtocol(_speedTestHandler);

        _watch = new WatchApplication(_qcc, _cts);
        _watchPicker = new AndroidWatchFilePicker(this, _cts.Token);
        _watch.Web.SetFilePicker(_watchPicker);

        _server = new WebUiServer(
            _qcc,
            _chatHandler,
            _voiceCallHandler,
            _speedTestHandler,
            preferencesStore,
            _cts,
            watchWeb: _watch.Web,
            port: WebPort,
            capabilities: NodeCapabilities.CreateAndroid(),
            startAfterOnboarding: StartNodeAsync,
            previousProfile: profile.PreviousDirectory
        )
        {
            ProbePingHandler = MainActivity.NativePing,
            ExternalOpener = MainActivity.OpenExternal,
            AppPlatform = new AndroidAppPlatform(this),
            ChatFiles = new AndroidChatFileOpener(),
            DiskDocuments = new AndroidDiskDocuments(this),
            PlatformScreenCapture = new AndroidScreenCapture(this)
        };
        if (HasProductionUpdater)
        {
            var lifetime = _cts.Token;
            profile.SeparateUpdates();
            _updater = new QuicNet.Updates.AutoUpdateService(profile.Directory, "android-arm64",
                (path, artifact, automatic) => AndroidAutoUpdate.InstallAsync(this, path, artifact, automatic,
                    commit => _updater!.TryCommitAutomaticInstallation(commit), lifetime), getIdleTime: () => _deviceIdle?.GetIdleTime(),
                canStartAutomaticInstallation: artifact => AndroidAutoUpdate.CanInstallAutomatically(this, artifact));
            _server.Updates = _updater;
        }
        _server.Start();
        _updater?.Start(_cts.Token);

        if (!preferences.OnboardingCompleted || _qcc.IdentityPending) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await StartNodeAsync(preferences).ConfigureAwait(false);
                _server.ObservePeerStore();
                WebUiServer.BroadcastStatusUpdate();
                await _server.RestoreTorAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                WebUiServer.LogEvent($"[P2P STARTUP] {ex.Message}");
            }
        });
    }

    private async Task StartNodeAsync(AppPreferences selected)
    {
        var node = _qcc!;
        var token = _cts!.Token;
        LocalUserProfile.Apply(node, selected);
        node.WanEnabled = selected.WanEnabled;
        node.Discovery.WanNostrDiscoveryEnabled = selected.WanNostrDiscoveryEnabled;
        node.Discovery.TorNostrDiscoveryEnabled = selected.TorNostrDiscoveryEnabled;
        lock (_networkObserverGate)
        {
            token.ThrowIfCancellationRequested();
            _connectivity ??= (Android.Net.ConnectivityManager?)GetSystemService(ConnectivityService);
            _networkObserver ??= new NetworkObserver(this);
        }
        await node.StartAsync(token).ConfigureAwait(false);
        lock (_networkObserverGate)
        {
            token.ThrowIfCancellationRequested();
            _connectivity?.RegisterDefaultNetworkCallback(_networkObserver);
            // .NET no lee el proxy de la Wi‑Fi. Aquí solo se usa para explicar por qué no hay salida.
            global::QuicPunch.SecureNetwork.SystemProxy = _ => _connectivity?.DefaultProxy is { Host.Length: > 0, Port: > 0 } proxy
                ? new UriBuilder("http", proxy.Host, proxy.Port).Uri : null;
            if (_connectivity == null || _lanLinkObserver != null) return;
            using var builder = new Android.Net.NetworkRequest.Builder();
            builder.AddTransportType(Android.Net.TransportType.Wifi);
            builder.AddTransportType(Android.Net.TransportType.Ethernet);
            using var request = builder.Build();
            if (request == null)
            {
                Android.Util.Log.Warn("QuicPunch", "[LAN CHANGE] Could not build local network request.");
                return;
            }
            var observer = new LanLinkObserver(this, token);
            try
            {
                _connectivity.RegisterNetworkCallback(request, observer);
                _lanLinkObserver = observer;
            }
            catch (Exception ex)
            {
                observer.Dispose();
                Android.Util.Log.Warn("QuicPunch", $"[LAN CHANGE] Could not observe local links: {ex.Message}");
            }
        }
    }

    private void UpdateLocalNetworkAccess()
    {
        int allowed = AndroidAppPlatform.HasLocalNetworkAccess(this) ? 1 : 0;
        bool changed = Interlocked.Exchange(ref _localNetworkAccess, allowed) != allowed;
        UpdateMulticastLock();
        WebUiServer.BroadcastStatusUpdate();
        if (changed && _qcc is { IsWanStarted: true } node && _cts is { IsCancellationRequested: false } lifetime)
            _ = RefreshLocalNetworkAccessAsync(node, lifetime.Token);
    }

    private static async Task RefreshLocalNetworkAccessAsync(global::QuicPunch.QuicPunch node, CancellationToken token)
    {
        try { await node.RefreshLocalNetworkAccessAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Android.Util.Log.Warn("QuicPunch", $"[ANDROID SERVICE] Failed to refresh local network access: {ex.Message}"); }
    }

    private bool _resumeInBackground;
    private void PreferencesChanged()
    {
        UpdateMulticastLock();
        bool resume = _preferences?.Snapshot().CanResumeInBackground == true;
        if (resume == _resumeInBackground) return;
        _resumeInBackground = resume;
        // Refresh the restart mode immediately after onboarding or changing the switch.
        if (!_started || !MainActivity.IsVisible) return;
        try { StartForegroundService(new Intent(this, typeof(AndroidConnectionService))); }
        catch (Exception ex) { Android.Util.Log.Warn("QuicNet", "No se pudo actualizar el servicio: " + ex.Message); }
    }

    private void UpdateMulticastLock()
    {
        lock (_multicastGate)
        {
            bool receiveMulticast = _cts?.IsCancellationRequested == false && MainActivity.IsVisible && AndroidAppPlatform.HasLocalNetworkAccess(this) &&
                _preferences?.Snapshot() is { OnboardingCompleted: true, WanEnabled: true };
            try
            {
                if (!receiveMulticast)
                {
                    if (_multicastLock?.IsHeld == true) _multicastLock.Release();
                    return;
                }

                if (_multicastLock == null)
                {
                    using var wifi = (Android.Net.Wifi.WifiManager?)ApplicationContext?.GetSystemService(WifiService);
                    _multicastLock = wifi?.CreateMulticastLock("quicpunch-lan-discovery");
                    _multicastLock?.SetReferenceCounted(false);
                }
                if (_multicastLock?.IsHeld == true) return;
                _multicastLock?.Acquire();
                // Discover immediately after waking, even if the periodic beacon is still waiting.
                if (_qcc is { IsWanStarted: true } node) _ = Task.Run(node.SendLocalLanDiscoveryAsync);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("QuicPunch", $"[ANDROID SERVICE] Multicast lock unavailable: {ex.Message}");
            }
        }
    }

    private void UpdateDeviceNotice(VirtualDeviceStatus status)
    {
        try
        {
            var manager = (NotificationManager)GetSystemService(NotificationService)!;
            // Camera sessions already have a foreground notice and a stop action.
            if (status.session is not { incoming: true, phase: "active", camera: false } s)
            {
                manager.Cancel(DevicesNotice);
                return;
            }
            var open = PendingIntent.GetActivity(this, DevicesNotice,
                new Intent(this, typeof(MainActivity)).PutExtra("quicnetRoute", "/call.html"),
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            var stop = PendingIntent.GetService(this, s.id.GetHashCode(),
                new Intent(this, typeof(AndroidConnectionService)).SetAction(StopDevicesAction).PutExtra("session", s.id.ToString()),
                PendingIntentFlags.Immutable | PendingIntentFlags.OneShot);
            manager.Notify(DevicesNotice, new Notification.Builder(this, ChannelId)
                .SetContentTitle("Compartiendo micrófono").SetContentText(s.peerName).SetContentIntent(open)
                .SetSmallIcon(Resource.Drawable.ic_stat_quicnet).SetOngoing(true)
                .AddAction(new Notification.Action.Builder(null, "Detener", stop).Build()).Build());
        }
        catch (Exception ex) { Android.Util.Log.Warn("QuicNet", ex.Message); }
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        if (!AndroidAppPlatform.Preferences(this).RunInBackground) StopSelf();
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy()
    {
        bool wasReady = WebUiOrigin != null;
        WebUiOrigin = null;
        WebUiSessionCookie = null;
        if (wasReady) WebUiChanged?.Invoke();
        StopService(new Intent(this, typeof(AndroidScreenCaptureService)));
        ((NotificationManager)GetSystemService(NotificationService)!).Cancel(DevicesNotice);
        Volatile.Write(ref _destroyed, true);
        // A start still in progress releases what it opened as soon as it ends.
        if (_started) ReleaseNode();
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }

    /// <summary>Detaches from Android here, on the main thread, and closes the node outside it.</summary>
    private void ReleaseNode()
    {
        _started = false;
        _cts?.Cancel();
        MainActivity.VisibilityChanged -= UpdateMulticastLock;
        MainActivity.LocalNetworkPermissionChanged -= UpdateLocalNetworkAccess;
        if (_preferences != null) _preferences.Changed -= PreferencesChanged;
        UpdateMulticastLock();
        lock (_multicastGate)
        {
            _multicastLock?.Dispose();
            _multicastLock = null;
        }
        // Android already removes the receivers of a service that was destroyed while starting.
        if (_deviceIdle != null) try { UnregisterReceiver(_deviceIdle); } catch (Java.Lang.IllegalArgumentException) { }
        lock (_networkObserverGate)
        {
            if (_networkObserver != null) try { _connectivity?.UnregisterNetworkCallback(_networkObserver); } catch { }
            _networkObserver?.Dispose();
            _networkObserver = null;
            if (_lanLinkObserver != null) try { _connectivity?.UnregisterNetworkCallback(_lanLinkObserver); } catch { }
            _lanLinkObserver?.Dispose();
            _lanLinkObserver = null;
            _uplinks?.Dispose();
            _uplinks = null;
        }
        if (_voiceCallHandler != null) _voiceCallHandler.VirtualDevices.Changed -= UpdateDeviceNotice;
        _ = Task.Run(async () =>
        {
            try
            {
                Close("calls", () => _voiceCallHandler?.Dispose());
                Close("speed test", () => _speedTestHandler?.Dispose());
                Close("web server", () => _server?.Stop());
                if (_watch != null) await DisposeWatchAsync(_watch).ConfigureAwait(false);
                Close("file picker", () => _watchPicker?.Dispose());
                Close("node", () => _qcc?.Dispose());
                Close("updater", () => _updater?.Dispose());
                Close("lifetime", () => _cts?.Dispose());
            }
            finally { NodeSlot.Release(); }
        });
    }

    private static void Close(string part, Action close)
    {
        try { close(); }
        catch (Exception ex) { Android.Util.Log.Warn("QuicPunch", $"[ANDROID SERVICE] Closing the {part} failed: {ex.Message}"); }
    }

    private static async Task DisposeWatchAsync(WatchApplication watch)
    {
        try { await watch.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("QuicPunch", $"[ANDROID SERVICE] QuicWatch cleanup failed: {ex.Message}");
        }
    }

}
