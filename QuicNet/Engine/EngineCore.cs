// El núcleo: la identidad, las conexiones, los protocolos y la interfaz local, sin ninguna ventana. Es el mismo en Windows, en
// el escritorio de Linux y en un servidor. La ventana y las órdenes le hablan por el canal local (EngineCore.Orders.cs).
using System.Runtime.InteropServices;
using QuicNet.Hosting;
using QuicNet.Protocols;
using QuicNet.Updates;
using QuicNet.Vpn;
using QuicNet.Watch;
using QuicPunch.Helpers;

namespace QuicNet;

internal sealed partial class EngineCore : IEngineHost
{
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(20);
    private readonly EngineOptions _options;
    private readonly string _data;
    private readonly AppPreferencesStore _preferences;
    private readonly bool _screen = DesktopSession.IsReachable();
    private readonly CancellationTokenSource _lifetime;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _exitCode, _confirmed;
    private WebUiServer _web = null!;
    private DesktopAppPlatform? _platform;
    private EngineWindows? _windows;

    internal static EngineCore? Current { get; private set; }
    public QuicPunch.QuicPunch Node { get; private set; } = null!;
    public AutoUpdateService? Updates { get; private set; }
    public VpnZoneWorkspace? Zones { get; private set; }
    public Administration.SystemAdminHandler System => _web.SystemAdministration!;
    public AdminAccessHandler Verification => _web.Verification!;
    public bool Configured => _preferences.Snapshot().OnboardingCompleted && _web.Onboarding?.Required != true;
    public bool Attended => _web.Attended;
    internal bool InBackground => _windows?.InBackground != false;

    private EngineCore(EngineOptions options, string data, AppPreferencesStore preferences, CancellationTokenSource lifetime) =>
        (_options, _data, _preferences, _lifetime) = (options, data, preferences, lifetime);

    internal static async Task<int> RunAsync(EngineOptions options, CancellationToken stop = default, Action<string>? log = null)
    {
        var profile = options.Data == null && !options.Temporary ? AppProfile.Resolve(QuicPunch.QuicPunch.AppDataPath) : null;
        string data = profile?.Directory ?? options.Data ?? QuicPunch.QuicPunch.AppDataPath;
        QuicPunch.QuicPunch.AppDataPath = data;
        NodeHost.CreatePrivateDirectory(data);
        using var owner = NodeHost.TryLock(data);
        if (owner == null) return EngineGuard.Busy;

        profile?.ImportUser();
        var store = AppPreferencesStore.OpenForApp(data);
        if (options.Temporary)
            store.Update(p => p.RouterPortMappingMode = QuicPunch.Discovery.PortMapping.RouterPortMappingMode.Disabled);
        if (!options.Temporary) Diagnostics.CoreErrorReporter.UsePreferences(store);
        // Las versiones anteriores dejaban aquí la dirección y la clave de la interfaz.
        File.Delete(Path.Combine(data, "desktop-url.txt"));

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var core = new EngineCore(options, data, store, lifetime);
        Current = core;
        using var interrupted = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; core.Stop(0); });
        using var terminated = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; core.Stop(0); });
        ConsoleCancelEventHandler cancelled = (_, e) => { e.Cancel = true; core.Stop(0); };
        if (OperatingSystem.IsWindows()) Console.CancelKeyPress += cancelled;
        try { await core.ComposeAsync(profile, log ?? Console.WriteLine).ConfigureAwait(false); }
        finally
        {
            if (OperatingSystem.IsWindows()) Console.CancelKeyPress -= cancelled;
            Current = null;
        }
        return core._exitCode;
    }

    /// <summary>Cierra el núcleo con orden. Si algo no termina, el proceso acaba igualmente.</summary>
    internal void Stop(int code)
    {
        if (_lifetime.IsCancellationRequested) return;
        _exitCode = code;
        if (Current == this && !_options.Foreground)
            _ = Task.Run(async () => { await Task.Delay(ExitLimit).ConfigureAwait(false); Environment.Exit(code); });
        try { _lifetime.Cancel(); }
        catch (ObjectDisposedException) { /* Ya había terminado. */ }
    }

    private async Task ComposeAsync(AppProfile? profile, Action<string> log)
    {
        var token = _lifetime.Token;
        bool temporary = _options.Temporary, desktop = !temporary && !_options.Foreground;
        AppPreferences preferences = _preferences.Snapshot();
        if (_options.UpdateHealth != null) _ = WatchGuardAsync();
        using var uninstallSignal = desktop ? WindowsUninstall.Register(_lifetime) : null;
        if (desktop)
        {
            Program.TryRegisterProtocolHandler();
            WebUi.Modules.LanApiModule.RelaunchArguments = [EngineLauncher.Replace, .. (_options with { GuardChannel = null }).Arguments(EngineOptions.Core).Skip(1)
                .Where(arg => arg is not (EngineOptions.StartupOption or EngineOptions.ShowOption or EngineOptions.HealthOption) && arg != _options.UpdateHealth)];
        }

        // El nodo solo aplica su modo al terminar de crearse; hasta entonces nada puede salir directamente.
        var hold = preferences.OnboardingCompleted && preferences.WanEnabled ? null : QuicPunch.SecureNetwork.HoldEgress();
        QuicPunch.QuicPunch node;
        try { node = Node = NodeHost.CreateNode(_data, preferences, token, requireIdentityConsent: !temporary); }
        finally { hold?.Dispose(); }
        await using var nodeLifetime = node;
        if (temporary)
            node.DefaultTorRuntimeOptions = new()
            {
                InstallDirectory = Path.Combine(node.NodeAppDataPath, "tor-runtime"),
                DataDirectory = Path.Combine(node.NodeAppDataPath, "tor-data")
            };
        else if (_screen) _ = DesktopUpdateIdle.ObserveStunActivityAsync(node, token);

        QuicPunch.QuicPunch.EnableLogging = true;
        QuicPunch.QuicPunch.LogHandler = message => { log(message); WebUiServer.LogEvent(message); };
        QuicPunch.QuicPunch.ErrorHandler = message => { Console.Error.WriteLine(message); WebUiServer.LogEvent(message); };

        Task StartNodeAsync(AppPreferences selected) => NodeHost.StartAsync(node, selected, token);
        bool configured = preferences.OnboardingCompleted && !node.IdentityPending;
        if (configured) await StartNodeAsync(preferences).ConfigureAwait(false);

        var chat = new ChatHandler();
        if (!temporary && OperatingSystem.IsWindows()) Video.WindowsAudioDefaults.Recover();
        if (OperatingSystem.IsWindows())
        {
            try { Video.DisplayScaleGuard.Shared.Recover(); }
            catch (Exception ex) { QuicPunch.QuicPunchLog.Info("[SCREEN SCALE] " + ex.Message); }
        }
        using var voice = new VoiceCallHandler(node);
        if (_options.GuardChannel is { } guard) voice.ConnectSecureDesktop = ct => EngineGuard.ConnectAsync(guard, ct);
        if (!temporary && OperatingSystem.IsWindows()) voice.ConfirmVirtualScreen = WindowsVirtualScreenDialog.AskAsync;
        using var speed = new SpeedTestHandler();
        node.RegisterProtocol(chat);
        node.RegisterProtocol(voice);
        node.RegisterProtocol(voice.VirtualDevices);
        node.RegisterProtocol(speed);

        await using var watch = temporary ? null : new WatchApplication(node, _lifetime);
        var web = _web = new WebUiServer(node, chat, voice, speed, _preferences, _lifetime, watch?.Web, startAfterOnboarding: StartNodeAsync,
            temporary: temporary, previousProfile: profile?.PreviousDirectory, previousVersion: desktop ? WindowsAutoUpdate.PreviousVersionPath : null)
        { Headless = !_screen, StayOpen = _options.Foreground || !_screen };
        var zones = Zones = temporary ? null : new VpnZoneWorkspace(node, QuicPunch.Vpn.Routing.VpnRouteManager.ReadSystemPrefixes);
        await using var zoneProtocol = zones == null ? null : new VpnZoneProtocol(node, zones, token);
        if (zones != null) web.SetVpnZones(zones);
        profile?.SeparateUpdates();
        using var updater = Updates = CreateUpdater(desktop);
        web.Updates = updater;
        web.ExternalOpener = DesktopWindowManager.OpenExternal;
        web.Start();

        using var platform = _platform = desktop && _screen ? new DesktopAppPlatform(node.NodeAppDataPath, _lifetime) : null;
        web.AppPlatform = platform;
        try
        {
            if (preferences.OnboardingCompleted && platform?.StartupSupported == true)
                DesktopAppPlatform.SynchronizeStartup(preferences.StartWithSystem, preferences.ElevatedStartup);
        }
        catch (Exception ex) { WebUiServer.LogEvent("No se pudo aplicar el inicio automático: " + ex.Message); }
        if (!temporary) PrepareWindows(web, voice, watch?.Web);
        if (platform != null)
        {
            platform.SetWindowOpener(route => OpenInterface(route, null));
            var actions = new DesktopTrayActions(web, platform.Open, () => Stop(0));
            platform.SetTrayMenu(() => DesktopTrayMenu.Build(web.ReadTrayState(), actions, DateTimeOffset.Now), () => node.IsTorStarted && !node.IsWanStarted);
        }

        // Desde aquí la ventana y las órdenes pueden entrar.
        using var channel = temporary ? null : new ControlChannel(_data, ExecuteAsync, (stream, _, _) => _windows!.AttachAsync(stream));
        Task serving = channel?.ServeAsync(token) ?? Task.CompletedTask;
        updater?.Start(token, startupUpdate: _options.UpdateHealth == null);
        if (_options.UpdateHealth is { } health) ConfirmUpdateWhenReady(web, updater, health);
        if (temporary) ShowTemporaryWindow(web, voice);
        else if (_options.Show || _options.Startup && !preferences.RunInBackground) OpenInterface(null, null);
        else if (_options.UpdateHealth != null && !_options.Browser) _windows!.Open(null, hidden: true);
        if (configured) _ = web.RestoreTorAsync();
        if (_options.Foreground && !configured) log("Falta la configuración inicial: quicnet setup --name NOMBRE");
        SystemService.Notify("READY=1");
        _ready.TrySetResult();

        try { await SystemService.FeedWatchdogAsync(() => node.GetHealth().Responsive, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        SystemService.Notify("STOPPING=1");

        // Al reiniciar, la ventana espera al núcleo siguiente.
        if (_windows != null && _exitCode != EngineGuard.Restart) await _windows.CloseAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _windows?.Dispose();
        try { web.Stop(); } catch (Exception ex) { WebUiServer.LogEvent("[WebUI] " + ex.Message); }
        try { await serving.ConfigureAwait(false); } catch (OperationCanceledException) { }
    }

    private AutoUpdateService? CreateUpdater(bool desktop)
    {
        if (_options.Temporary || ReleaseIdentity.DesktopPlatform is not { } platform) return null;
        if (!desktop)
            // La versión nueva la instala systemd con sus permisos. Otro supervisor tiene su propia manera de cambiar de versión.
            return !ServerUpdate.Available ? null : new AutoUpdateService(_data, platform, ServerUpdate.InstallAsync, getIdleTime: () => TimeSpan.FromDays(1));
        return new AutoUpdateService(_data, platform,
            WindowsAutoUpdate.InstallAsync, getIdleTime: DesktopUpdateIdle.GetIdleTime,
            canStartAutomaticInstallation: global::System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? _ => false : null,
            manualInstallationMessage: "Esta compilación de desarrollo no se actualiza automáticamente. Descarga y abre la versión de escritorio desde https://cdn.gato.ovh/QuicNet/.",
            executablePath: OperatingSystem.IsLinux() ? Environment.ProcessPath : null,
            userInstaller: WindowsAutoUpdate.CanInstallForUser ? WindowsAutoUpdate.InstallForUserAsync : null);
    }

    private void ConfirmUpdateWhenReady(WebUiServer web, AutoUpdateService? updater, string health)
    {
        void Confirm()
        {
            if (Interlocked.Exchange(ref _confirmed, 1) != 0) return;
            File.WriteAllText(health, "ready");
            updater?.ReportDesktopStartup();
        }
        // Tras una actualización la página tiene que cargar para confirmar que la versión nueva arranca.
        web.ArmUpdateStartup(() =>
        {
            Confirm();
            _ = Task.Run(async () =>
            {
                // La página aún está recibiendo la respuesta a su confirmación de arranque.
                await Task.Delay(2000).ConfigureAwait(false);
                if (!_options.Show && _windows is { InBackground: true } windows) await windows.CloseAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            });
        });
        // En el navegador o sin pantalla no hay una ventana que lo diga, así que basta con que el núcleo funcione.
        if (!_options.Browser && _screen) return;
        _ = Task.Run(async () =>
        {
            await _ready.Task.ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (Node.GetHealth().Responsive) Confirm();
        });
    }

    // Mientras la versión nueva no se ha confirmado, quien la instaló puede matar al guardián para volver a la anterior.
    private Task WatchGuardAsync() => Task.Run(() =>
    {
        if (!Console.IsInputRedirected) return;
        using var input = Console.OpenStandardInput();
        try { while (input.Read(new byte[64]) > 0) { } }
        catch (IOException) { }
        if (Volatile.Read(ref _confirmed) == 0) Environment.Exit(1);
    });
}
