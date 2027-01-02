using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using QuicPunch.Helpers;
using QuicNet.Hosting;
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
        // Lo que sigue no usa la red: no carga QUIC ni toca el perfil.
        switch (args.FirstOrDefault())
        {
            case EngineGuard.SecureDesktopCommand when OperatingSystem.IsWindows():
                Silence();
                NativeAssetBundle.Prepare();
                Environment.Exit(await EngineGuard.RunSecureDesktopAsync(args, new WindowsSecureDesktop()));
                return;
            case ElevatedStartup.Launch when args.Length == 2 && OperatingSystem.IsWindows() && !DesktopIntegration.IsDevelopmentBuild:
                Silence();
                using (var identity = WindowsIdentity.GetCurrent())
                    if (identity.IsSystem) Environment.ExitCode = await EngineGuard.RunAsSystemAsync(args[1]);
                return;
            case SystemService.HelperCommand: Environment.ExitCode = await SystemService.RunHelperAsync(); return;
            case ServerUpdate.Command: Environment.ExitCode = await ServerUpdate.RunHelperAsync(); return;
            case EngineOptions.Guard:
                SelfProcess.Detach();
                Environment.ExitCode = await EngineGuard.RunAsync(EngineOptions.Parse(args));
                return;
            case WindowProcess.Command:
                Silence();
                // Sin volver por Main: GTK y WebKit siguen teniendo hilos.
                Environment.Exit(await WindowProcess.RunAsync(args));
                return;
            case { } order when EngineLauncher.IsOrder(order) && order != EngineLauncher.Foreground:
                Environment.ExitCode = await EngineLauncher.RunOrderAsync(args);
                return;
        }
        bool managed = args is [ElevatedStartup.Launch];
        if (managed)
        {
            if (DesktopIntegration.IsDevelopmentBuild) return;
            if (OperatingSystem.IsLinux() ? !ElevatedStartup.RestoreLinuxSession() :
                !OperatingSystem.IsWindows() || !WebUi.Modules.LanApiModule.IsRunningAsAdmin()) return;
            args = [EngineOptions.StartupOption];
        }
        if (args is [EngineOptions.StartupOption] && OperatingSystem.IsLinux() && !managed && !DesktopIntegration.IsDevelopmentBuild)
        {
            var saved = new AppPreferencesStore(Path.Combine(new EngineOptions().Directory, AppPreferencesStore.FileName)).Snapshot();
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
        if (args.FirstOrDefault() == "--version" && args.Contains("--update-anchor"))
        {
            Console.WriteLine(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(QuicNet.Updates.UpdateManifest.ReleaseAnchor)));
            return;
        }
        if (args.FirstOrDefault() == "--version" && args.Contains("--channel")) { Console.WriteLine(QuicNet.Updates.ReleaseIdentity.Channel); return; }
        if (args.FirstOrDefault() == "--version") { Console.WriteLine($"{QuicNet.Updates.ReleaseIdentity.Version} ({QuicNet.Updates.ReleaseIdentity.Build}) AOT={!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}"); return; }
        if (args.FirstOrDefault() == "--apply-update") { Environment.ExitCode = await WindowsAutoUpdate.ApplyAsync(args); return; }
        // Quien instala una versión espera a este mismo proceso, así que aquí se queda el guardián.
        if (args is [EngineOptions.HealthOption, var health, ..])
        {
            Environment.ExitCode = await EngineGuard.RunAsync(new()
            {
                UpdateHealth = health, Browser = args.Contains(EngineOptions.BrowserOption), Show = !args.Contains("--background")
            });
            return;
        }

        bool temporary = args is [TemporaryDesktopSession.ChildArgument, _], foreground = args.FirstOrDefault() == EngineLauncher.Foreground;
        if (temporary || foreground || args.FirstOrDefault() is EngineOptions.Core or "--vpn-broker-service" or "--vpn-broker" or "--disk-host-service" or "--disk-host" or "--release-smoke-test")
        {
            await RunNodeAsync(args, temporary, foreground);
            return;
        }

        // Un clic, un enlace o «quicnet» sin más.
        Silence();
        var options = EngineOptions.Parse(args);
        if (options.Startup || args.Contains("--background"))
        {
            var saved = new AppPreferencesStore(Path.Combine(options.Directory, AppPreferencesStore.FileName)).Snapshot();
            if (options.Startup && (!saved.OnboardingCompleted || !saved.StartWithSystem) || managed && !saved.ElevatedStartup) return;
            if (!await EngineLauncher.NeedsStartAsync(options.Directory)) return;
            // La tarea de Windows y el servicio de Linux con permisos siguen a este proceso: el guardián se queda en él.
            if (managed) Environment.ExitCode = await EngineGuard.RunAsync(options);
            else using (Process.Start(SelfProcess.StartInfo(options.Arguments(EngineOptions.Guard)))) { }
            return;
        }
        if (args.Contains(EngineLauncher.Replace)) await EngineLauncher.StopAsync(options.Directory);
        // Any web page can open a qp:// link. It only fills in the invitation dialog;
        // nothing is saved or trusted until the user acts there.
        string? invitation = args.FirstOrDefault(arg => !arg.StartsWith('-') && arg != options.Data);
        Environment.ExitCode = await EngineLauncher.OpenAsync(options, invitation);
    }

    // Published builds have no console of their own. What the user reads there goes before this.
    private static void Silence()
    {
#if DEBUG
        Console.OutputEncoding = Encoding.UTF8;
#else
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
#endif
    }

    /// <summary>Los papeles que tienen un nodo o usan la red.</summary>
    private static async Task RunNodeAsync(string[] args, bool temporary, bool foreground)
    {
        var options = EngineOptions.Parse(args) with { Temporary = temporary, Foreground = foreground };
        if (temporary) TemporaryDesktopSession.ConfigureChild(args[1]);
        // El núcleo resuelve él mismo su perfil, también el de versiones anteriores: la ruta se cambia una sola vez.
        string directory = temporary ? QuicPunch.QuicPunch.AppDataPath : options.Directory;
        if (!temporary && !foreground && args[0] != EngineOptions.Core) QuicPunch.QuicPunch.AppDataPath = directory;
        MsQuicNativeLoader.EnsureLoaded();
        if (!temporary) Diagnostics.CoreErrorReporter.Start(directory, typeof(Program).Assembly);
        QuicNet.Video.X11RemoteInput.InitializeThreads();
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Console.WriteLine($"[FATAL UNHANDLED EXCEPTION] {e.ExceptionObject}");
            if (e.IsTerminating) Diagnostics.CrashLog.Write(directory, e.ExceptionObject);
        };
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            Console.WriteLine($"[UNOBSERVED TASK EXCEPTION] {e.Exception}");
            e.SetObserved();
        };

        switch (args.FirstOrDefault())
        {
            case "--vpn-broker-service": WindowsBrokerService.Run(args.Length > 1 ? args[1] : VpnBrokerConfiguration.DefaultPath); return;
            case "--disk-host-service": WindowsBrokerService.RunService("QuicNetDiskHost", VirtualDiskHost.RunAsync); return;
            case "--release-smoke-test": await ReleaseSmokeTest.RunAsync(); return;
            case "--disk-host": await UntilStoppedAsync(VirtualDiskHost.RunAsync, explain: true); return;
            case "--vpn-broker": await UntilStoppedAsync(token => VpnBrokerHost.RunAsync(args.Length > 1 ? args[1] : VpnBrokerConfiguration.DefaultPath, token), explain: false); return;
        }

        if (!foreground) Silence();
        int code;
        try { code = await EngineCore.RunAsync(options); }
        catch (Exception ex) when (foreground && ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            code = 1;
        }
        if (foreground && code == EngineGuard.Busy) Console.Error.WriteLine("Otro QuicNet ya usa esta carpeta de datos.");
        Environment.Exit(temporary && code == 0 ? Environment.ExitCode : code);
    }

    private static async Task UntilStoppedAsync(Func<CancellationToken, Task> run, bool explain)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        using var termination = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Cancel(); }) : null;
        try { await run(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (explain) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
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
        else if (OperatingSystem.IsLinux()) DesktopAppPlatform.RegisterLinuxApplication(exe);
    }
}
