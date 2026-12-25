// Programas de verdad: esta misma prueba se relanza como aplicación encaminada, obediente o no.
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using QuicNet.Routing;

namespace QuicPunchTests.Tests;

public static partial class AppRoutingTests
{
    private static readonly string Self = typeof(AppRoutingTests).Assembly.Location;

    // Los modos del programa encaminado. Termina con 0 si vio lo que se esperaba de él.
    internal static async Task<int> ProbeAsync(string[] args)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = limit.Token;
        switch (args[0])
        {
            case "proxy":
                // Como cualquier programa .NET: HttpClient toma el proxy de las variables de entorno.
                using (var http = new HttpClient())
                    return (await http.GetStringAsync($"http://{Site}/from-app", token)).Contains("/from-app", StringComparison.Ordinal) ? 0 : 1;
            case "anonymous":
                // Sin contraseña: la pasarela debe reconocer el proceso.
                await using (var connection = await new Socks5Tunnel(IPEndPoint.Parse(args[1])) { Name = "app" }.ConnectAsync(Site, 80, token))
                    await connection.Stream.WriteAsync("GET / HTTP/1.1\r\n\r\n"u8.ToArray(), token);
                return 0;
            case "leak":
                // Ignora el proxy y conecta por su cuenta.
                using (var socket = new Socket(SocketType.Stream, ProtocolType.Tcp))
                {
                    await socket.ConnectAsync(IPEndPoint.Parse(args[1]), token);
                    await Task.Delay(TimeSpan.FromSeconds(args.Length > 2 ? 20 : 2), token);
                }
                return 0;
            case "child":
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                foreach (string argument in SelfArguments("leak", args[1])) start.ArgumentList.Add(argument);
                using (var child = Process.Start(start)!)
                    await child.WaitForExitAsync(token);
                return 0;
            case "isolated":
                return await IsolatedAsync(token);
            case "raw":
                return await RawAsync(token);
            default:
                return 2;
        }
    }

    private static string[] SelfArguments(params string[] probe)
    {
        string[] arguments = ["--test-app-routing", "probe", .. probe];
        return Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? [Self, .. arguments] : arguments;
    }

    private static async Task TestProcessesAsync(CancellationToken token)
    {
        if (!ProcessSockets.IsSupported) { Console.WriteLine("SKIP process routing: needs Windows or Linux"); return; }
        await using var server = new Echo();
        var exit = new FakeExit(server.Port);
        var router = new AppRouter(exit);
        var profile = new RouteProfile { Name = "probe", Tunnel = "fake" };

        async Task<(int Exit, RoutedApp App)> RunProbeAsync(bool terminate, params string[] probe)
        {
            var app = RoutedApp.Start(router, new RoutedAppOptions
            {
                Profile = profile, FileName = Environment.ProcessPath!, Arguments = SelfArguments(probe),
                TerminateOnLeak = terminate, InspectInterval = TimeSpan.FromMilliseconds(100)
            });
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(40));
            return (await app.WaitForExitAsync(limit.Token), app);
        }

        var (unknown, broken) = await RunProbeAsync(false, "no-such-mode");
        await using (broken)
            Check(unknown == 2, $"The exit code of the routed program is reported ({unknown}).");

        var (code, clean) = await RunProbeAsync(false, "proxy");
        await using (clean)
        {
            Check(code == 0 && exit.Asked.Contains($"{Site}:80"), $"A program that honors the proxy goes through the tunnel ({code}).");
            Check(clean.Leaks.Count == 0, "Nothing outside the tunnel: " + string.Join("; ", clean.Leaks));
        }

        // La prueba no es un proceso de la aplicación: sin contraseña no entra en su pasarela.
        var waiting = RoutedApp.Start(router, new RoutedAppOptions { Profile = profile, FileName = Environment.ProcessPath!,
            Arguments = SelfArguments("proxy"), RedirectOutput = true });
        await using (waiting)
        {
            bool refused = false;
            try { await using var connection = await new Socks5Tunnel(waiting.Gateway.Endpoint) { Name = "other" }.ConnectAsync(Site, 80, token); }
            catch (IOException) { refused = true; }
            Check(refused, "Another process of the same user cannot use the gateway of the application.");
        }

        // Este puerto es fijo para poder decírselo al programa antes de arrancarlo.
        int port;
        using (var reserve = new TcpListener(IPAddress.Loopback, 0)) { reserve.Start(); port = ((IPEndPoint)reserve.LocalEndpoint).Port; }
        var own = new RouteProfile { Name = "probe", Tunnel = "fake" };
        await using (var anonymous = RoutedApp.Start(router, new RoutedAppOptions
        {
            Profile = own, FileName = Environment.ProcessPath!, Arguments = SelfArguments("anonymous", $"127.0.0.1:{port}"),
            Integration = AppIntegration.None, GatewayPort = port
        }))
        {
            Check(await anonymous.WaitForExitAsync(token) == 0, "A process of the application needs no password.");
        }

        IPAddress? lan = NetworkInterface.GetAllNetworkInterfaces()
            .Where(card => card.OperationalStatus == OperationalStatus.Up && card.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(card => card.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        if (lan == null) { Console.WriteLine("SKIP leak detection: this machine has no address besides loopback"); return; }

        // Un servidor en la dirección de la tarjeta: no sale del equipo, pero ya no es la pasarela.
        await using var outside = new Echo(raw: true, lan);
        string target = $"{lan}:{outside.Port}";
        var (_, leaking) = await RunProbeAsync(false, "leak", target);
        await using (leaking)
            Check(leaking.Leaks.Any(leak => leak.Remote?.ToString() == target), "A direct connection is reported: " + string.Join("; ", leaking.Leaks));
        var (_, parent) = await RunProbeAsync(false, "child", target);
        await using (parent)
        {
            Check(parent.Leaks.Any(leak => leak.Remote?.ToString() == target), "A child process is watched too: " + string.Join("; ", parent.Leaks));
            Check(parent.ProcessIds.Count >= 2, "Parent and child were seen.");
        }
        var timer = Stopwatch.StartNew();
        var (killed, stopped) = await RunProbeAsync(true, "leak", target, "long");
        await using (stopped)
            Check(killed != 0 && timer.Elapsed < TimeSpan.FromSeconds(15), $"A leaking application is closed ({killed}, {timer.Elapsed.TotalSeconds:F1} s).");
        Console.WriteLine("PASS processes: proxy, children, authorization by process, leak detection and kill");
    }
}
