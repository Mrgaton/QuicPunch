using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using QuicPunch.Helpers;
using QuicNet.Protocols;
using QuicNet.Settings;
using QuicNet.WebUi;
using QuicNet.Watch;
using QuicNet.Vpn;
using QuicPunch.Vpn.Broker;

namespace QuicNet;

internal static class Program
{
    [STAThread]
    private static async Task Main(string[] args)
    {
        if (args.FirstOrDefault() == WindowsUninstall.Command)
        {
            Environment.ExitCode = args.Length == 1 ? await WindowsUninstall.RunAsync() : 2;
            return;
        }
        if (args.FirstOrDefault() == ElevatedStartup.Configure)
        {
            Environment.ExitCode = ElevatedStartup.ConfigureSystem(args);
            return;
        }
        if (args.FirstOrDefault() == Video.VirtualScreen.Command)
        {
            Environment.ExitCode = Video.VirtualScreen.RunCommand(args[1..]);
            return;
        }
        bool managed = args is [ElevatedStartup.Launch];
        if (managed)
        {
            if (DesktopIntegration.IsDevelopmentBuild) return;
            if (OperatingSystem.IsLinux() ? !ElevatedStartup.RestoreLinuxSession() :
                !OperatingSystem.IsWindows() || !WebUi.Modules.LanApiModule.IsRunningAsAdmin()) return;
            args = ["--startup"];
        }
        var profile = AppProfile.Resolve(QuicPunch.QuicPunch.AppDataPath);
        QuicPunch.QuicPunch.AppDataPath = profile.Directory;
        if (args is ["--startup"] && OperatingSystem.IsLinux() && !managed && !DesktopIntegration.IsDevelopmentBuild)
        {
            var saved = new AppPreferencesStore(Path.Combine(QuicPunch.QuicPunch.AppDataPath, AppPreferencesStore.FileName)).Snapshot();
            if (saved.ElevatedStartup && await ElevatedStartup.RequestLinuxLoginAsync()) return;
        }
        if (args is ["--version", TemporaryDesktopSession.LaunchArgument])
        {
            Console.WriteLine("quicnet-temporary-v1");
            return;
        }
        if (args is [TemporaryDesktopSession.LaunchArgument])
        {
            Environment.ExitCode = await TemporaryDesktopSession.RunAsync();
            return;
        }
        bool temporary = args is [TemporaryDesktopSession.ChildArgument, _];
        if (temporary)
        {
            TemporaryDesktopSession.ConfigureChild(args[1]);
            args = [];
        }
        MsQuicNativeLoader.EnsureLoaded();
        if (!temporary)
            Diagnostics.CoreErrorReporter.Start(QuicPunch.QuicPunch.AppDataPath, typeof(Program).Assembly);
        QuicNet.Video.X11RemoteInput.InitializeThreads();
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Console.WriteLine($"[FATAL UNHANDLED EXCEPTION] {e.ExceptionObject}");
            if (e.IsTerminating) Diagnostics.CrashLog.Write(QuicPunch.QuicPunch.AppDataPath, e.ExceptionObject);
        };
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            Console.WriteLine($"[UNOBSERVED TASK EXCEPTION] {e.Exception}");
            e.SetObserved();
        };

        if (args.FirstOrDefault() == "--vpn-broker-service")
        {
            WindowsBrokerService.Run(args.Length > 1 ? args[1] : VpnBrokerConfiguration.DefaultPath);
            return;
        }
        if (args.FirstOrDefault() == "--disk-host-service")
        {
            WindowsBrokerService.RunService("QuicNetDiskHost", VirtualDiskHost.RunAsync);
            return;
        }
        if (args.FirstOrDefault() == "--disk-host")
        {
            using var diskStop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; diskStop.Cancel(); };
            using var termination = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; diskStop.Cancel(); }) : null;
            try { await VirtualDiskHost.RunAsync(diskStop.Token); }
            catch (OperationCanceledException) when (diskStop.IsCancellationRequested) { }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
            return;
        }
        if (args.FirstOrDefault() == "--vpn-broker")
        {
            using var brokerStop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; brokerStop.Cancel(); };
            using var termination = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; brokerStop.Cancel(); }) : null;
            try { await VpnBrokerHost.RunAsync(args.Length > 1 ? args[1] : VpnBrokerConfiguration.DefaultPath, brokerStop.Token); }
            catch (OperationCanceledException) when (brokerStop.IsCancellationRequested) { }
            return;
        }

        if (args.FirstOrDefault() == "--apply-update") { Environment.ExitCode = await WindowsAutoUpdate.ApplyAsync(args); return; }
        if (args.FirstOrDefault() == "--release-smoke-test") { await ReleaseSmokeTest.RunAsync(); return; }
        if (args.FirstOrDefault() == "--version" && args.Contains("--update-anchor"))
        {
            Console.WriteLine(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(QuicNet.Updates.UpdateManifest.ReleaseAnchor)));
            return;
        }
        if (args.FirstOrDefault() == "--version" && args.Contains("--channel")) { Console.WriteLine(QuicNet.Updates.ReleaseIdentity.Channel); return; }
        if (args.FirstOrDefault() == "--version") { Console.WriteLine($"{QuicNet.Updates.ReleaseIdentity.Version} ({QuicNet.Updates.ReleaseIdentity.Build}) AOT={!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}"); return; }
        string? updateHealth = args.Length >= 2 && args[0] == "--update-health" ? args[1] : null;
        if (updateHealth != null) args = args[2..];
        bool browserMode = args.Contains("--browser", StringComparer.Ordinal);
        if (browserMode) args = args.Where(arg => arg != "--browser").ToArray();
#if DEBUG
        Console.OutputEncoding = Encoding.UTF8;
#else
        // Keep CLI and service output above, but never run the desktop console in a distribution.
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
#endif
        // An update applied by itself while the window was out of the way reopens it the same way.
        bool background = args.Contains("--background", StringComparer.Ordinal);
        if (background) args = args.Where(arg => arg != "--background").ToArray();
        bool startup = args.FirstOrDefault() == "--startup";
        if (startup) args = [];

        // Any web page can open a qp:// link. It only fills in the invitation dialog;
        // nothing is saved or trusted until the user acts there.
        string? invitation = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : null;

        Directory.CreateDirectory(QuicPunch.QuicPunch.AppDataPath);
        FileStream instance;
        string instanceUrl = Path.Combine(QuicPunch.QuicPunch.AppDataPath, "desktop-url.txt");
        try { instance = new FileStream(Path.Combine(QuicPunch.QuicPunch.AppDataPath, "desktop.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            if (!startup) await RunningInstance.OpenAsync(instanceUrl, invitation);
            return;
        }
        using var instanceLock = instance;

        if (!temporary) profile.ImportUser();
        var preferencesStore = AppPreferencesStore.OpenForApp(QuicPunch.QuicPunch.AppDataPath);
        if (temporary)
            preferencesStore.Update(p => p.RouterPortMappingMode = QuicPunch.Discovery.PortMapping.RouterPortMappingMode.Disabled);
        AppPreferences preferences = preferencesStore.Snapshot();
        // El nodo solo aplica su modo al terminar de crearse; hasta entonces nada puede salir directamente.
        using var egressHold = preferences.OnboardingCompleted && preferences.WanEnabled ? null : QuicPunch.SecureNetwork.HoldEgress();
        Diagnostics.CoreErrorReporter.UsePreferences(preferencesStore);
        if (startup && (!preferences.OnboardingCompleted || !preferences.StartWithSystem)) return;
        if (managed && !preferences.ElevatedStartup) return;
        if (!temporary) TryRegisterProtocolHandler();

        using var cts = new CancellationTokenSource();
        using var uninstallSignal = temporary ? null : WindowsUninstall.Register(cts);
        ConsoleCancelEventHandler cancelSession = (_, e) => { e.Cancel = true; cts.Cancel(); };
        if (temporary) Console.CancelKeyPress += cancelSession;
        using var terminationRegistration = (temporary || managed) && OperatingSystem.IsLinux()
            ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; cts.Cancel(); })
            : null;
        var qcc = new QuicPunch.QuicPunch(cts.Token, requireIdentityConsent: !temporary)
        {
            WanEnabled = preferences.OnboardingCompleted && preferences.WanEnabled
        };
        egressHold?.Dispose();
        qcc.PortMappingMode = preferences.RouterPortMappingMode;
        qcc.SetAggregateMobileData(preferences.LargeTransfersOverMobileData);
        if (temporary)
            qcc.DefaultTorRuntimeOptions = new()
            {
                InstallDirectory = Path.Combine(qcc.NodeAppDataPath, "tor-runtime"),
                DataDirectory = Path.Combine(qcc.NodeAppDataPath, "tor-data")
            };
        else
            _ = DesktopUpdateIdle.ObserveStunActivityAsync(qcc, cts.Token);

        QuicPunch.QuicPunch.EnableLogging = true;
        QuicPunch.QuicPunch.LogHandler = msg => { Console.WriteLine(msg); WebUiServer.LogEvent(msg); };
        QuicPunch.QuicPunch.ErrorHandler = msg => { Console.Error.WriteLine(msg); WebUiServer.LogEvent(msg); };

        Task StartNodeAsync(AppPreferences selected)
        {
            LocalUserProfile.Apply(qcc, selected);
            qcc.WanEnabled = selected.WanEnabled;
            qcc.Discovery.WanNostrDiscoveryEnabled = selected.WanNostrDiscoveryEnabled;
            qcc.Discovery.TorNostrDiscoveryEnabled = selected.TorNostrDiscoveryEnabled;
            return qcc.StartAsync(cts.Token);
        }
        if (preferences.OnboardingCompleted && !qcc.IdentityPending) await StartNodeAsync(preferences);


        var chatHandler = new ChatHandler();
        if (!temporary && OperatingSystem.IsWindows()) QuicNet.Video.WindowsAudioDefaults.Recover();
        if (OperatingSystem.IsWindows())
        {
            try { QuicNet.Video.DisplayScaleGuard.Shared.Recover(); }
            catch (Exception ex) { QuicPunch.QuicPunchLog.Info("[SCREEN SCALE] " + ex.Message); }
        }
        using var voiceCallHandler = new VoiceCallHandler(qcc);
        if (!temporary && OperatingSystem.IsWindows()) voiceCallHandler.ConfirmVirtualScreen = WindowsVirtualScreenDialog.AskAsync;
        using var speedTestHandler = new SpeedTestHandler();

        qcc.RegisterProtocol(chatHandler);
        qcc.RegisterProtocol(voiceCallHandler);
        qcc.RegisterProtocol(voiceCallHandler.VirtualDevices);
        qcc.RegisterProtocol(speedTestHandler);

        await using var watch = temporary ? null : new WatchApplication(qcc, cts);
        var watchWeb = watch?.Web;

        var webUi = new WebUiServer(qcc, chatHandler, voiceCallHandler, speedTestHandler, preferencesStore, cts, watchWeb,
            startAfterOnboarding: StartNodeAsync, temporary: temporary, previousProfile: temporary ? null : profile.PreviousDirectory,
            previousVersion: temporary ? null : WindowsAutoUpdate.PreviousVersionPath);
        var zoneWorkspace = temporary ? null : new VpnZoneWorkspace(qcc,
            QuicPunch.Vpn.Routing.VpnRouteManager.ReadSystemPrefixes);
        await using var zoneProtocol = zoneWorkspace == null ? null : new VpnZoneProtocol(qcc, zoneWorkspace, cts.Token);
        if (zoneWorkspace != null) webUi.SetVpnZones(zoneWorkspace);
        if (!temporary) profile.SeparateUpdates();
        using var updater = temporary ? null : new QuicNet.Updates.AutoUpdateService(profile.Directory, OperatingSystem.IsLinux() ? "linux-x64" : "win-x64",
            WindowsAutoUpdate.InstallAsync, getIdleTime: DesktopUpdateIdle.GetIdleTime,
            canStartAutomaticInstallation: System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? _ => false : null,
            manualInstallationMessage: "Esta compilación de desarrollo no se actualiza automáticamente. Descarga y abre la versión de escritorio desde https://cdn.gato.ovh/QuicNet/.",
            executablePath: OperatingSystem.IsLinux() ? Environment.ProcessPath : null,
            userInstaller: WindowsAutoUpdate.CanInstallForUser ? WindowsAutoUpdate.InstallForUserAsync : null);
        webUi.Updates = updater;
        webUi.ExternalOpener = DesktopWindowManager.OpenExternal;
        webUi.Start();
        string initialRoute = WebUiServer.InvitationRoute(invitation);
        using var appPlatform = temporary ? null : new DesktopAppPlatform(qcc.NodeAppDataPath, cts);
        webUi.AppPlatform = appPlatform;
        try
        {
            if (preferences.OnboardingCompleted && appPlatform?.StartupSupported == true)
                DesktopAppPlatform.SynchronizeStartup(preferences.StartWithSystem, preferences.ElevatedStartup);
        }
        catch (Exception ex) { WebUiServer.LogEvent("No se pudo aplicar el inicio automático: " + ex.Message); }
        webUi.OpenRequested = route =>
        {
            if (appPlatform != null) appPlatform.Open(route == "/" ? null : route);
            else DesktopWindowManager.OpenBrowser(webUi.CreateLaunchUrl(route));
        };
        if (appPlatform != null)
        {
            var trayActions = new DesktopTrayActions(webUi, appPlatform.Open, cts.Cancel);
            appPlatform.SetTrayMenu(() => DesktopTrayMenu.Build(webUi.ReadTrayState(), trayActions, DateTimeOffset.Now),
                () => qcc.IsTorStarted && !qcc.IsWanStarted);
        }
        RunningInstance.Publish(instanceUrl, webUi.Url, webUi.AccessKey);
        updater?.Start(cts.Token, startupUpdate: updateHealth == null);
        if (updateHealth != null && updater != null) webUi.ArmUpdateStartup(() =>
        {
            File.WriteAllText(updateHealth, "ready");
            updater.ReportDesktopStartup();
            DesktopWindowManager.ReleaseHiddenWindow();
        });
        if (browserMode)
        {
            appPlatform?.SetWindowOpener(route => DesktopWindowManager.OpenBrowser(webUi.CreateLaunchUrl(route)));
            if (!startup || !preferences.RunInBackground) DesktopWindowManager.OpenBrowser(webUi.CreateLaunchUrl(initialRoute));
        }
        else
        {
            DesktopWindowManager.ShowWindow(webUi.CreateLaunchUrl, qcc.NodeAppDataPath, cts, watchWeb,
                () => !temporary && preferencesStore.Snapshot().RunInBackground, background || startup && preferences.RunInBackground,
                appPlatform == null ? null : appPlatform.SetWindowOpener,
                setFfmpegPicker: picker => webUi.FfmpegExecutablePicker = picker, temporary: temporary,
                // Tras una actualización la página tiene que cargar para confirmar que la versión nueva arranca.
                loadWhenHidden: updateHealth != null, backgroundWindow: () => appPlatform?.TrayWindow ?? 0);
            if (invitation != null) appPlatform?.Open(initialRoute);
        }

        if (preferences.OnboardingCompleted && !qcc.IdentityPending) _ = webUi.RestoreTorAsync();

#if DEBUG
        if (preferences.OnboardingCompleted && !qcc.IdentityPending)
        {
            string myToken = qcc.GetToken();
            Console.WriteLine($"Your public endpoints: {string.Join(", ", qcc.CurrentPeer?.Addresses ?? [])}\n");
            if (string.IsNullOrEmpty(myToken))
            {
                Console.WriteLine("Your WAN token is not available yet. Start WAN or wait for endpoint discovery.\n");
            }
            else
            {
                Console.WriteLine($"Your token: {myToken}\n");
                Console.WriteLine($"Share this URI for quick connection: qp://{myToken}\n");
            }
        }

        qcc.OnPeerAvailable += peer => Console.WriteLine($"Peer available: {peer.Name}");

        while (!cts.Token.IsCancellationRequested)
        {
            try
            {
                if (!qcc.IsStarted || Console.IsInputRedirected)
                {
                    await Task.Delay(1000, cts.Token).ConfigureAwait(false);
                    continue;
                }
                Console.WriteLine("\nSelect a trusted peer to open an application, or use the web console.");
                Console.WriteLine("0: Enter token manually");
                var trustedPeers = qcc.AvailablePeers.Values.Where(qcc.IsTrustedPeer).ToArray();
                for (int i = 0; i < trustedPeers.Length; i++)
                    Console.WriteLine($"{i + 1}: {trustedPeers[i].Name} ({trustedPeers[i].Ping}) - {trustedPeers[i].Id}");
                if (qcc.AvailablePeers.Count > trustedPeers.Length)
                    Console.WriteLine($"{qcc.AvailablePeers.Count - trustedPeers.Length} untrusted peer(s) await review in the dashboard.");
                Console.WriteLine("R: Refresh");

                while (!cts.Token.IsCancellationRequested && !Console.KeyAvailable)
                {
                    await Task.Delay(150, cts.Token).ConfigureAwait(false);
                }
                if (cts.Token.IsCancellationRequested) break;

                var input = Console.ReadKey(true);
                if (char.ToLowerInvariant(input.KeyChar) == 'r') continue;
                if (input.KeyChar == '0')
                {
                    Console.Write("\nEnter token: ");
                    string? token = Console.ReadLine();
                    if (!string.IsNullOrWhiteSpace(token)) _ = qcc.PeerInterrogation(token, cts.Token);
                    continue;
                }

                int index = input.KeyChar - '1';
                if (index < 0 || index >= trustedPeers.Length) continue;
                var peer = trustedPeers[index];

                Console.WriteLine("\nSelect protocol:");
                for (int i = 0; i < qcc.ProtocolHandlers.Count; i++)
                    Console.WriteLine($"{i}: {qcc.ProtocolHandlers.ElementAt(i).Value.ProtocolName}");

                while (!cts.Token.IsCancellationRequested && !Console.KeyAvailable)
                {
                    await Task.Delay(150, cts.Token).ConfigureAwait(false);
                }
                if (cts.Token.IsCancellationRequested) break;

                var protocolInput = Console.ReadKey(true);
                int protocolIndex = protocolInput.KeyChar - '0';
                if (protocolIndex >= 0 && protocolIndex < qcc.ProtocolHandlers.Count)
                {
                    Guid protocolId = qcc.ProtocolHandlers.ElementAt(protocolIndex).Key;
                    _ = Task.Run(() => qcc.InitQuicConnection(protocolId, peer, 0, cts.Token));
                }
            }
            catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Diagnostics.CoreErrorReporter.Report("Consola de escritorio", ex);
                Console.WriteLine($"Console loop error: {ex.Message}");
                try { await Task.Delay(1000, cts.Token); } catch (OperationCanceledException) { break; }
            }
        }

#else
        try { await Task.Delay(Timeout.Infinite, cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
#endif
        try { webUi.Stop(); } catch { }
        try { await qcc.DisposeAsync(); } catch { }
        try { if (watch != null) await watch.DisposeAsync(); } catch { }
        if (temporary) Console.CancelKeyPress -= cancelSession;
        Environment.Exit(temporary ? Environment.ExitCode : 0);
    }

    internal static void TryRegisterProtocolHandler()
    {
        if (DesktopIntegration.IsDevelopmentBuild) return;
        const string scheme = "qp";
        string exe = Environment.ProcessPath ?? Assembly.GetExecutingAssembly().Location;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var existing = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{scheme}\shell\open\command");
                if (existing?.GetValue("") is string command && command.Contains(exe, StringComparison.OrdinalIgnoreCase))
                    return;

                using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{scheme}");
                key.SetValue("", $"URL:{scheme} Protocol");
                key.SetValue("URL Protocol", "");
                using var cmd = key.CreateSubKey(@"shell\open\command");
                cmd.SetValue("", $"\"{exe}\" \"%1\"");
            }
            catch (Exception ex)
            {
                Diagnostics.CoreErrorReporter.Report("Registrar protocolo de Windows", ex);
                Console.Error.WriteLine($"Protocol setup failed: {ex.Message}");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                string appsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "applications");
                Directory.CreateDirectory(appsDir);
                string desktopFile = Path.Combine(appsDir, "quicpunch.desktop");
                string content = $"[Desktop Entry]\nType=Application\nName=QuicPunch\nExec=\"{exe}\" %u\nMimeType=x-scheme-handler/qp;x-scheme-handler/qphp;\nNoDisplay=true\nTerminal=false\n";
                if (!File.Exists(desktopFile) || File.ReadAllText(desktopFile) != content)
                {
                    File.WriteAllText(desktopFile, content);
                    Process.Start(new ProcessStartInfo("xdg-mime", "default quicpunch.desktop x-scheme-handler/qp") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit(1000);
                }
            }
            catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Contact links not registered", ex); }
        }
    }
}
