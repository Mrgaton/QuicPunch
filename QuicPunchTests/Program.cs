using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using QuicPunch.Helpers;
using QuicPunchTests.Tests;

namespace QuicPunchTests;

internal static class Program
{
    private const string PreviewCommand = "--serve-webui-preview";

    private sealed record Suite(
        string Flag,
        Func<string[], Task> Run,
        string[]? Aliases = null,
        bool SupportsLoopback = false,
        bool DisableJsonReflection = false,
        string? Description = null);

    private static readonly Suite[] Suites =
    [
        new("--test-native-video", _ => NativeVideoTests.RunAsync()),
        new("--test-app-routing", _ => AppRoutingTests.RunAsync(), Description: "Per-application tunnels; the isolation cases need Linux"),
        new("--test-doh", _ => SecureNetworkTests.RunAsync()),
        new("--test-warp", _ => WarpTests.RunAsync()),
        new("--test-warp-addon", _ => WarpTests.RunAddOnAsync()),
        new("--test-warp-live", WarpTests.RunLiveAsync, Description: "Real Cloudflare WARP with the saved device; --accept-terms registers one"),
        new("--test-stun-validation", _ => StunValidationTests.RunAsync()),
        new("--test-wan-mobility", _ => WanMobilityTests.RunAsync(), SupportsLoopback: true),
        new("--test-ipv6", _ => Ipv6ConnectivityTests.RunAsync()),
        new("--test-lan-link", LanLinkTests.RunAsync, Description: "Two-node laboratory, invoked by scripts/test-lan-link.sh"),
        new("--test-nat-search", _ => NatSearchTests.RunAsync(), Description: "Port search against simulated NATs, and QUIC masking"),
        new("--test-nat-lab", NatSearchTests.RunLabAsync, Description: "One of the two nodes of scripts/test-nat-lab.sh, behind real Linux NATs"),
        new("--test-quic-migration", QuicMigrationTests.RunAsync, Description: "Moves a live client between two addresses of this host; scripts/test-quic-migration.sh runs it with lost addresses and a closed NAT"),
        new("--test-multipath", MultipathTests.RunAsync, Description: "One connection over Wi-Fi and mobile data; --throughput compares its cost"),
        new("--test-voice-mobility", VoiceMobilityTests.RunAsync),
        new("--test-virtual-devices", _ => VirtualDeviceTests.RunAsync()),
        new("--test-watch-reliability", _ => WatchReliabilityTests.RunAsync(), SupportsLoopback: true),
        new("--test-output", _ => TestOutputTests.RunAsync()),
        new("--test-virtual-disk", _ => VirtualDiskTests.RunAsync()),
        new("--test-notifications", _ => NotificationTests.RunAsync()),
        new("--test-linux-capture", LinuxCaptureTests.RunAsync, Description: "Cameras, windows, system audio and Wayland control on Linux, in an invisible desktop"),
        new("--test-linux-install", _ => LinuxInstallTests.RunAsync(), Description: "Menu entry of an installed Linux copy, in a temporary folder"),
        new("--test-tray-menu", _ => TrayMenuTests.RunAsync()),
        new("--test-linux-desktop", _ => LinuxDesktopTests.RunAsync()),
        new("--test-linux-desktop-live", LinuxDesktopTests.RunLiveAsync, Description: "Shows a tray icon and two notices on the open desktop for a few seconds"),
        new("--test-onboarding", _ => OnboardingTests.RunAsync(), SupportsLoopback: true),
        new("--test-updates", _ => AutoUpdateTests.RunAsync()),
        new("--test-core-logs", _ => CoreErrorReporterTests.RunAsync()),
        new("--test-connection-diagnosis", _ => ConnectionDiagnosisTests.RunAsync()),
        new("--test-network-access", _ => NetworkAccessTests.RunAsync()),
        new("--test-restricted-net", NetworkAccessTests.RunLabAsync, Description: "One case of scripts/test-restricted-net.sh, inside its fake network"),
        new("--test-discovery-announcements", _ => DiscoveryAnnouncementTests.RunAsync(), SupportsLoopback: true, DisableJsonReflection: true, Description: "Android/AOT with JSON reflection disabled"),
        new("--test-aot-json", _ => VerifyAotJsonContractAsync()),
        new("--test-critical-reliability", _ => CriticalReliabilityTests.RunAsync()),
        new("--test-chat-delivery", _ => ChatDeliveryTests.RunAsync()),
        new("--test-resumable-files", _ => ResumableFileTests.RunAsync()),
        new("--test-session-recovery", _ => SessionRecoveryTests.RunAsync()),
        new("--test-vpn-policy", _ => VpnPolicyTests.RunAsync()),
        new("--test-vpn-config", _ => VpnConfigTests.RunAsync()),
        new("--test-vpn-orchestration", _ => VpnOrchestrationTests.RunAsync()),
        new("--test-vpn-wintun-zones", _ => VpnOrchestrationTests.ExerciseWintunZonesAsync(), Description: "Elevated Windows, two temporary VPN interfaces"),
        new("--test-vpn-broker", _ => VpnBrokerTests.RunAsync()),
        new("--test-connection-recovery", _ => ConnectionRecoveryTests.RunAsync()),
        new("--test-supervision", _ => SupervisionTests.RunAsync()),
        new("--test-system-admin", _ => SystemAdminTests.RunAsync()),
        new("--test-engine", _ => EngineTests.RunAsync()),
        new("--test-fast-connection", _ => FastConnectionTests.RunAsync()),
        new("--test-automatic-transport", _ => AutomaticPeerTransportTests.RunAsync(), SupportsLoopback: true),
        new("--test-ffmpeg-installation", _ => FfmpegInstallationTests.RunAsync()),
        new("--test-speech-model", _ => SpeechModelTests.RunAsync()),
        new("--test-speech-live", _ => SpeechModelTests.RunLiveAsync(), Description: "Downloads the public 430 MB light speech model"),
        new("--test-ffmpeg-screen", _ => FfmpegScreenEncoderTests.RunAsync()),
        new("--test-platform-video", _ => PlatformVideoTests.RunAsync()),
        new("--test-screen-audio", _ => ScreenAudioTests.RunAsync()),
        new("--test-sound-share", _ => SoundShareTests.RunAsync()),
        new("--test-clipboard-share", _ => ClipboardShareTests.RunAsync()),
        new("--test-system-clipboard", _ => ClipboardShareTests.RunSystemAsync(), Description: "The real clipboard, in a desktop of its own; on Linux it needs broadwayd and GDK_BACKEND=broadway"),
        new("--test-redundancy", _ => RedundancyTests.RunAsync()),
        new("--test-peer-state", _ => PeerConnectionStateTests.RunAsync()),
        new("--test-peer-registry", _ => AvailablePeerRegistryTests.RunAsync()),
        new("--test-connectivity-security", _ => ConnectivitySecurityTests.RunAsync()),
        new("--test-punch-packet", _ => QuicPunchHolePacketTests.RunAsync(), Aliases: ["--test-hole-packet"]),
        new("--test-multiplexer", _ => QuicPeerMultiplexerTests.RunAsync(), Aliases: ["--test-mux"]),
        new("--test-speedtest", _ => SpeedTestTests.RunAsync(), Aliases: ["--test-speed-test", "--test-benchmark"]),
        new("--test-screenshare", _ => ScreenShareTests.RunAsync(), Aliases: ["--test-screen-share", "--test-screen"]),
        new("--test-display-scale", _ => DisplayScaleTests.RunAsync()),
        new("--test-virtual-screen", _ => VirtualScreenTests.RunAsync()),
        new("--test-secure-desktop", SecureDesktopTests.RunAsync),
        new("--test-secure-desktop-live", SecureDesktopTests.RunLiveAsync, Description: "Captures the main monitor in memory as the guard does with the lock screen; shows its notice for a few seconds"),
        new("--test-virtual-screen-live", VirtualScreenTests.RunLiveAsync, Description: "Moves the real desktop to the virtual screen for a few seconds; needs its driver"),
        new("--setup-virtual-screen", VirtualScreenTests.RunSetupAsync, Description: "Installs the driver of the virtual screen on this computer, or removes it with --remove"),
        new("--test-display-scale-live", _ => DisplayScaleTests.RunLiveAsync(), Description: "Changes the scale of a real secondary screen for a moment"),
        new("--test-datagram-categorization", _ => QuicDatagramCategorizationTests.RunAllTestsAsync(), Aliases: ["--test-datagram-framing"]),
        new("--test-rooms", _ => DiscoveryRoomTests.RunAsync(), SupportsLoopback: true),
        new("--test-pools", _ => DiscoveryPoolTests.RunAsync(), SupportsLoopback: true, Description: "Private discovery pools: keys, invitation, relay, rotation and local API"),
        new("--test-security", _ => SecurityDiscoveryTests.RunAsync()),
        new("--test-control-exchange", _ => ControlExchangeTests.RunAsync()),
        new("--test-elevated-paths", _ => ElevatedProcessTests.RunAsync()),
        new("--test-stranger-capacity", _ => StrangerCapacityTests.RunAsync(), SupportsLoopback: true),
        new("--test-egress", _ => EgressTests.RunAsync()),
        new("--test-relay-protocol", _ => RelayProtocolTests.RunAsync()),
        new("--test-relay-circuits", _ => RelayCircuitTests.RunAsync(), Description: "Public relay behind TLS inspectors, with QuicNet's QUIC inside"),
        new("--test-relay-limits", _ => RelayLimitTests.RunAsync()),
        new("--test-relay-hosting", _ => RelayHostingTests.RunAsync()),
        new("--test-relay-net", RelayNetTests.RunLabAsync, Description: "One node of scripts/test-relay-net.sh: relay, callee or caller"),
        new("--test-tor-privacy", _ => TorIdentityPrivacyTests.RunAsync()),
        new("--test-nostr-trust", _ => SecurityDiscoveryTests.RunNostrTrustTestsAsync()),
        new("--test-singleflight", _ => SecurityDiscoveryTests.RunSingleFlightTestAsync()),
        new("--test-handshake-cancellation", _ => HandshakeCancellationLifecycleTests.RunAsync()),
        new("--test-webui-security", _ => WebUiSecurityTests.RunAsync()),
        new("--test-webui-status", _ => WebUiStatusTests.RunAsync()),
        new("--benchmark-webui-status", _ => WebUiStatusTests.BenchmarkAsync(), Description: "Status projection and serialization with synthetic contacts"),
        new("--test-rotating-logger", _ => RotatingLoggerTests.RunAsync(), SupportsLoopback: true),
        new("--test-peer-acl", _ => PeerAccessControllerTests.RunAsync()),
        new("--test-admin-2fa", _ => AdminVerificationTests.RunAsync()),
        new("--test-permissions", _ => PermissionTests.RunAsync()),
        new("--test-nostr-mailbox", _ => NostrMailboxTests.RunAsync(), Aliases: ["--test-mailbox"]),
        new("--test-lan-discovery", _ => SecurityDiscoveryTests.TestLanDiscoveryWithDifferentControlPorts()),
        new("--test-birthday-punch", _ => BirthdayPunchTests.RunAsync(), SupportsLoopback: true),
        new("--test-lan-ports", _ => LanPortAdvertisementTests.RunAsync()),
        new("--test-nat-pin-coordinator", _ => NatPinCoordinatorTests.RunAsync()),
        new("--test-vpn-adapter", _ => VpnAdapterTests.RunAsync()),
        new("--benchmark-quic", QuicPerformanceTests.RunAsync, Description: "Prepared BBR and mux [--rtt-ms=80] [--loss-every=500]"),
        new("--test-screen-latency", _ => ScreenLatencyTests.RunAsync()),
        new("--benchmark-screen-latency", ScreenLatencyTests.RunBenchmarkAsync, Description: "Shared screen over simulated networks [--network=wifi] [--seconds=14]"),
        new("--benchmark-screen-capture", ScreenLatencyTests.RunCaptureBenchmarkAsync, Description: "Captures and encodes the main monitor in memory; needs NVENC, or [--mf] Media Foundation"),
        new("--benchmark-quic-cubic", QuicPerformanceTests.RunCubicAsync, Description: "Prepared CUBIC and mux [--rtt-ms=80] [--loss-every=500]"),
        new("--benchmark-quic-default", QuicPerformanceTests.RunBaselineAsync, Description: "CUBIC without mux [--rtt-ms=80] [--loss-every=500]"),
        new("--test-quic-bbr", _ => TestQuicCongestionControlTuning(), Aliases: ["--inspect-quic"]),
        new("--test-quic-datagrams", _ => QuicDatagramTests.RunAsync()),
        new("--test-wan-listener", _ => WanNativeProbe.RunAsync()),
        new("--test-quic-telemetry", _ => QuicAdvancedNativeTests.RunAsync()),
        new("--test-quic-optimizations", _ => NativeQuicOptimizationsTests.RunAsync(), Aliases: ["--test-native-quic"]),
        new("--test-pqc", _ => PqcHandshakeTests.RunAsync(), Aliases: ["--test-pqc-handshake"]),
        new("--test-discovery-presence", _ => DiscoveryPresenceTests.RunAsync(), SupportsLoopback: true),
        new("--test-connection-modes", _ => ConnectionModeTests.RunAsync()),
        new("--test-contact-history", _ => ContactHistoryTests.RunAsync(), SupportsLoopback: true),
        new("--test-contact-reconnect", _ => AutomaticContactReconnectTests.RunAsync(), SupportsLoopback: true, Description: "Persistent UDP retries, approximately one minute"),
        new("--test-token-readiness", _ => TokenReadinessTests.RunAsync()),
        new("--test-upnp", _ => UpnpTests.RunAsync()),
        new("--test-port-openers", _ => PortOpenerTests.RunAsync()),
        new("--test-opus", _ => { OpusCodecTests.Run(); return Task.CompletedTask; }),
        new("--test-native-audio", _ => NativeAudioServiceTests.RunAsync(), Aliases: ["--test-audio"]),
        new("--test-sha3", _ => { Sha3Tests.Run(); return Task.CompletedTask; }),
        new("--test-tor", TestTorFileShare.RunAsync),
        new("--test-tor-cascade", _ => TorBypassTests.RunAsync(), DisableJsonReflection: true, Aliases: ["--test-tor-fallback"]),
    ];

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Console.Error.WriteLine($"[FATAL UNHANDLED EXCEPTION] {e.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            if (!QuicPunch.Helpers.AbandonedSocketRead.Matches(e.Exception)) Console.Error.WriteLine($"[UNOBSERVED TASK EXCEPTION] {e.Exception}");
            e.SetObserved();
        };

        // The installer and the guard of the virtual screen are this same program again.
        if (args is [QuicNet.Video.VirtualScreen.Command, .. var virtualScreen])
            return QuicNet.Video.VirtualScreen.RunCommand(virtualScreen);
        // Dentro del espacio de red de las pruebas de Linux este ejecutable hace de puente, como quicroute.
        if (args is [QuicNet.Routing.Cli.Linux.NamespaceHost.ShimCommand, .. var shim])
            return await QuicNet.Routing.Cli.Linux.NamespaceShim.RunAsync(shim);
        // Y este es el «programa» que encaminan esas pruebas: fuera del corredor de suites para que valga su código.
        if (args is ["--test-app-routing", "probe", .. var probe])
            return await AppRoutingTests.ProbeAsync(probe);

        Console.OutputEncoding = Encoding.UTF8;
        string? command = args.FirstOrDefault();
        if (command == PreviewCommand)
            return await Fixtures.WebUiPreview.ServeAsync(args.ElementAtOrDefault(1));

        Suite? suite = Suites.FirstOrDefault(entry =>
            entry.Flag == command || entry.Aliases?.Contains(command) == true);
        if (suite?.DisableJsonReflection == true)
            AppContext.SetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", false);
        if (args.Contains("--loopback-only"))
        {
            if (suite?.SupportsLoopback != true)
                throw new ArgumentException("Loopback isolation has not been validated for this suite.");
            Fixtures.LoopbackOnlyNetwork.Configure();
        }

        if (suite != null)
            return await TestOutput.RunAsync(command!, () => suite.Run(args), args.Contains("--verbose"));

        if (command == "--list")
        {
            foreach (Suite entry in Suites)
                Console.WriteLine(entry.Flag);
            return 0;
        }

        if (command is not (null or "--help" or "-h"))
        {
            Console.Error.WriteLine($"Unknown test: {command}. Use --help to list suites.");
            return 2;
        }

        Console.WriteLine("Usage: dotnet run --project QuicPunchTests -- [test-flag] [--verbose]");
        Console.WriteLine("Use --list for canonical suite flags, one per line.");
        Console.WriteLine("Add --loopback-only to a suite that supports it.");
        Console.WriteLine("Available test flags:");
        foreach (Suite entry in Suites)
        {
            string aliases = entry.Aliases is { Length: > 0 } ? " / " + string.Join(" / ", entry.Aliases) : "";
            string loopback = entry.SupportsLoopback ? " [--loopback-only]" : "";
            string description = entry.Description is not null ? " (" + entry.Description + ")" : "";
            Console.WriteLine($"  {entry.Flag}{aliases}{loopback}{description}");
        }
        Console.WriteLine($"  {PreviewCommand} (start the WebUI preview server)");
        return 0;
    }

    private static Task VerifyAotJsonContractAsync()
    {
        PeerStore.VerifyAotJsonContract();
        Console.WriteLine($"Verified {QuicNet.Serialization.AotContractValidation.Run()} JSON contracts.");
        return Task.CompletedTask;
    }

    private static Task TestQuicCongestionControlTuning() => NativeBridgeTests.RunAsync();
}
