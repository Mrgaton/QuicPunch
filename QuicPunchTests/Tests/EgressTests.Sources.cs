// Recorre el código fuente: nadie crea un socket, un cliente HTTP, una consulta DNS o un proceso fuera de los lugares revisados.
using System.Text.RegularExpressions;

namespace QuicPunchTests.Tests;

internal static partial class EgressTests
{
    // Proyectos que acaban en la aplicación. Los de laboratorio y publicación no se ejecutan en el equipo del usuario.
    private static readonly string[] ShippedProjects =
        ["QuicPunch", "QuicPunch.Vpn", "QuicNet", "QuicNet.Shared", "QuicNet.AndroidApp", "QuicNet.MsQuicProbe.Shared",
            "QuicNet.Routing"];

    private const string Sockets = "Socket|UdpClient|TcpClient|TcpListener|QuicListener|HttpClientHandler|SocketsHttpHandler|WinHttpHandler|HttpListener|ClientWebSocket|WebClient|SmtpClient|Ping|HttpClient|AndroidMessageHandler";
    [GeneratedRegex($@"\bnew\s+(?:[\w.]+\.)?(?:{Sockets})\s*[({{]|\b(?:{Sockets})\??\s+\w+\s*(?:\{{[^}}]*\}}\s*)?=\s*new\s*\(|\b(?:Dns\.\w|WebRequest\.Create|FtpWebRequest|UdpClient\.Create|QuicListener\.ListenAsync|QuicConnection\s*\.ConnectAsync|MsQuicBridgeNative\.(?:Listen|Connect)|HttpURLConnection|Java\.Net\.(?!Inet)|DownloadManager)|DllImport\(""(?:ws2_32|winhttp|wininet|urlmon|dnsapi)")]
    private static partial Regex NetworkUse();

    [GeneratedRegex(@"\bProcess\s*\.Start\(|new Process\b")]
    private static partial Regex ProcessUse();

    [GeneratedRegex(@"^\s*(?://|\*|/\*).*$|(?<!:)//(?!/).*$", RegexOptions.Multiline)]
    private static partial Regex Comments();

    // Archivo, usos admitidos y por qué no salen de Tor. Un uso más, aunque sea en el mismo archivo, hace fallar la prueba.
    private static readonly (string File, int Uses, string Reason)[] AllowedNetwork =
    [
        ("QuicPunch/Tor/SecureNetwork.Egress.cs", 5, "la puerta única y la descarga consentida de Tor, solo hacia torproject.org"),
        ("QuicPunch/Security/SecureNetwork.cs", 2, "conexiones HTTPS y DoH, con OnDirectConnection"),
        ("QuicPunch/Security/SecureNetwork.Access.cs", 2, "diagnóstico de red; RequireDirect lo impide en solo Tor"),
        ("QuicPunch/Discovery/NostrDiscovery.cs", 1, "WebSocket sobre CreateRelayHandler"),
        ("QuicPunch/Discovery/NostrMailbox.cs", 1, "WebSocket sobre CreateRelayHandler"),
        ("QuicPunch/Tor/MsQuicBridgeTransport.cs", 4, "QUIC, con GuardDirect"),
        ("QuicPunch/Tor/QuicConnection.cs", 1, "QUIC de .NET, con GuardDirect"),
        ("QuicPunch/Tor/TorControlClient.cs", 1, "puerto de control de Tor en loopback"),
        ("QuicPunch/Tor/TorManager.cs", 3, "SOCKS y oyentes de Tor en loopback"),
        ("QuicPunch/Tor/TorRuntimeManager.cs", 3, "puertos de Tor en loopback y descarga con CreateTorDownloadHandler"),
        ("QuicPunch/Tor/TorQuicConnectionManager.cs", 1, "túnel de datagramas de Tor en loopback"),
        ("QuicPunch.Vpn/Broker/BrokerTransport.cs", 2, "socket Unix local"),
        ("QuicNet/ReleaseSmokeTest.cs", 4, "comprueba la interfaz local de una compilación"),
        ("QuicNet/Engine/SelfProcess.cs", 1, "socket Unix de la pantalla"),
        ("QuicNet/Engine/SystemService.cs", 1, "socket Unix de systemd"),
        ("QuicNet/Engine/ServerUpdate.cs", 1, "socket Unix del ayudante de actualización"),
        ("QuicNet.Shared/Hosting/ControlChannel.cs", 2, "socket Unix de las órdenes y la ventana"),
        ("QuicNet.Shared/Administration/SystemHelper.cs", 1, "socket Unix del ayudante de administración"),
        ("QuicNet.Shared/WebUi/WebUiServer.cs", 2, "interfaz en 127.0.0.1"),
        ("QuicNet.Shared/WebUi/Modules/VirtualDiskApiModule.Mounts.cs", 1, "WebDAV en 127.0.0.1"),
        ("QuicNet.Shared/Video/WaylandConnection.cs", 1, "socket Unix del compositor"),
        ("QuicNet.Shared/Video/LinuxCompositor.cs", 1, "socket Unix de Hyprland o Sway"),
        ("QuicNet.MsQuicProbe.Shared/QuicProbe.cs", 1, "sonda manual de Android; WebUiServer la impide en solo Tor"),
        ("QuicNet.Routing/Tunnels/DirectTunnel.cs", 3, "salida directa; QuicNet la crea con Allowed y GuardDirect"),
        ("QuicNet.Routing/Tunnels/Socks5Tunnel.cs", 1, "hacia un SOCKS5 configurado, como el de Tor"),
        ("QuicNet.Routing/Gateway/LocalGateway.cs", 1, "pasarela en 127.0.0.1"),
        ("QuicNet.Routing/Gateway/LocalGateway.Socks.cs", 1, "UDP de la pasarela en 127.0.0.1"),
    ];

    // Programas externos: los que usan la red piden permiso con OutsideTorGate; los demás solo cambian este equipo.
    private static readonly HashSet<string> AllowedProcesses = new(StringComparer.Ordinal)
    {
        "QuicPunch/Audio/PulseAudioBackend.cs", "QuicPunch/Audio/PulseEchoCancel.cs", "QuicPunch/Tor/TorRuntimeManager.cs",
        "QuicPunch.Vpn/VpnCommand.cs", "QuicPunch.Vpn/Windows/WindowsVpnAdapter.cs",
        "QuicNet/DesktopAppPlatform.cs", "QuicNet/DesktopAppPlatform.LinuxInstall.cs", "QuicNet/DesktopWindowManager.cs", "QuicNet/ElevatedStartup.cs",
        "QuicNet/Program.cs", "QuicNet/TemporaryDesktopSession.cs", "QuicNet/WindowsAutoUpdate.cs", "QuicNet/WindowsFirewallDiagnostics.cs",
        "QuicNet/WindowsUninstall.cs",
        // QuicNet se arranca a sí mismo en otro papel: el guardián, el núcleo y la ventana.
        "QuicNet/Engine/SelfProcess.cs", "QuicNet/Engine/EngineGuard.cs", "QuicNet/Engine/EngineLauncher.cs", "QuicNet/Engine/EngineCore.Orders.cs",
        "QuicNet.Shared/Video/FfmpegInstallation.cs", "QuicNet.Shared/Video/FfmpegScreenEncoder.cs", "QuicNet.Shared/Video/LinuxScreenPortal.cs",
        "QuicNet.Shared/Video/WindowsRdpAudioTrial.cs", "QuicNet.Shared/Video/WindowsVirtualDeviceInstaller.cs", "QuicNet.Shared/Video/WindowsVirtualDevices.cs",
        // La pantalla virtual solo vuelve a abrir QuicNet: el vigilante que la deshace y la instalación con permisos.
        "QuicNet.Shared/Video/VirtualScreen.cs", "QuicNet.Shared/Video/WindowsVirtualScreenDriver.cs",
        "QuicNet.Shared/WebUi/Modules/ChatApiModule.Files.cs", "QuicNet.Shared/WebUi/Modules/LanApiModule.cs", "QuicNet.Shared/WebUi/Modules/LinuxDiskMount.cs",
        "QuicNet.Shared/WebUi/Modules/VirtualDiskApiModule.Mounts.cs", "QuicNet.Shared/WebUi/Modules/VirtualDiskWebDav.cs",
        "QuicNet.Shared/WebUi/Modules/VoiceApiModule.VirtualDevices.cs",
        // Solo systemctl y journalctl, sin intérprete de órdenes.
        "QuicNet.Shared/Administration/SystemInspector.cs",
        // El programa que el usuario elige encaminar; QuicNet todavía no lo ofrece en su interfaz.
        "QuicNet.Routing/Processes/RoutedApp.cs",
    };

    private static List<string> FindNetworkUses(string source)
    {
        source = Comments().Replace(source, "");
        List<string> found = [];
        foreach (Match match in NetworkUse().Matches(source))
        {
            // Un HttpClient es seguro si su manejador sale de SecureNetwork, sea propio o el de las pruebas.
            int end = source.IndexOfAny([';', '{'], match.Index + match.Length - 1);
            string statement = source[match.Index..(end < 0 ? source.Length : end)];
            if (Regex.IsMatch(match.Value, @"\bHttpClient\b") && statement.Contains("SecureNetwork.Create", StringComparison.Ordinal)) continue;
            int line = source.AsSpan(0, match.Index).Count('\n') + 1;
            found.Add($"{line}: {match.Value.Trim()}");
        }
        return found;
    }

    private static void TestSources()
    {
        foreach (string leak in new[] { "using var s = new Socket(a, b, c);", "UdpClient x = new(0);", "private readonly HttpClient _http = new();", "var c = new HttpClient();",
            "await Dns.GetHostAddressesAsync(h);", "new System.Net.NetworkInformation.Ping().Send(h)", "new HttpClientHandler { UseProxy = false }", "await QuicListener.ListenAsync(o)" })
            if (FindNetworkUses(leak).Count == 0) throw new Exception("The source check does not detect: " + leak);
        if (FindNetworkUses("var c = new HttpClient(SecureNetwork.CreateHandler());").Count != 0 || FindNetworkUses("// new Socket(a)").Count != 0)
            throw new Exception("The source check rejects safe code");

        string? root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "QuicPunch", "QuicPunch.csproj"))) root = Path.GetDirectoryName(root);
        if (root == null) { Console.WriteLine("SKIP source check: the repository is not next to the tests"); return; }

        List<string> problems = [];
        int files = 0;
        foreach (string project in ShippedProjects)
            foreach (string path in Directory.EnumerateFiles(Path.Combine(root, project), "*.cs", SearchOption.AllDirectories))
            {
                string file = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (file.Contains("/obj/") || file.Contains("/bin/")) continue;
                files++;
                string source = File.ReadAllText(path);
                var uses = FindNetworkUses(source);
                int allowed = AllowedNetwork.FirstOrDefault(entry => entry.File == file).Uses;
                if (uses.Count > allowed) problems.Add($"{file}: {uses.Count} network uses, {allowed} reviewed -> {string.Join(" | ", uses)}");
                if (ProcessUse().IsMatch(Comments().Replace(source, "")) && !AllowedProcesses.Contains(file)) problems.Add($"{file}: starts a process that was not reviewed");
            }
        if (problems.Count > 0)
            throw new Exception("Use SecureNetwork (OpenUdp, CreateHandler, GuardDirect) or review the exception in EgressTests.Sources.cs:\n" + string.Join('\n', problems));
        Check(files > 200, $"No unreviewed network access or process in {files} source files");
    }
}
