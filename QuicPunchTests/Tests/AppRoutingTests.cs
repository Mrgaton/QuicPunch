// Encaminamiento por aplicación: políticas, pasarela, métricas y la ruta de las conexiones propias.
// Los procesos van en AppRoutingTests.Apps.cs, la salida por un contacto en .Peer.cs y Linux en .Linux.cs.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using QuicNet.Routing;
using QuicPunch;

namespace QuicPunchTests.Tests;

public static partial class AppRoutingTests
{
    private const string Site = "app.example.test";

    private static void Check(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }

    public static async Task RunAsync()
    {
        TestPolicy();
        TestAddresses();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await TestGatewayAsync(limit.Token);
        await TestDatagramsAsync(limit.Token);
        await TestSocksUpstreamAsync(limit.Token);
        await TestFailClosedAsync(limit.Token);
        await TestOwnRouteAsync(limit.Token);
        await TestProcessesAsync(limit.Token);
        await TestPeerExitAsync(limit.Token);
        await TestNamespacesAsync(limit.Token);
    }

    private static void TestPolicy()
    {
        var profile = new RouteProfile
        {
            Name = "app", Tunnel = "warp",
            Rules =
            [
                new("*.lan.test", "direct"), new("10.0.0.0/8", "direct"), new("mail.test", "block", 25),
                new("2001:db8::/32", "tor"), new("*", "tor", 9001)
            ]
        };
        foreach (var (host, port, expected) in new[]
        {
            ("example.com", 443, "warp"), ("nas.LAN.test", 80, "direct"), ("lan.test", 80, "direct"), ("evillan.test", 80, "warp"),
            ("10.1.2.3", 80, "direct"), ("::ffff:10.1.2.3", 80, "direct"), ("11.0.0.1", 80, "warp"), ("2001:db8::5", 80, "tor"),
            ("mail.test.", 25, "block"), ("mail.test", 443, "warp"), ("anything", 9001, "tor"),
            // Ni el propio equipo ni direcciones de enlace o de grupo salen por ninguna regla.
            ("localhost", 80, "block"), ("LOCALHOST.", 80, "block"), ("127.0.0.2", 80, "block"), ("::1", 80, "block"),
            ("0.0.0.0", 80, "block"), ("169.254.1.1", 80, "block"), ("224.0.0.251", 5353, "block"), ("fe80::1", 80, "block")
        })
            Check(profile.Select(host, port) == expected, $"Policy of {host}:{port} is {profile.Select(host, port)}, not {expected}.");

        var router = new AppRouter(new DirectTunnel());
        bool refused = false;
        try { router.Validate(new RouteProfile { Name = "app", Tunnel = "missing" }); }
        catch (ArgumentException) { refused = true; }
        Check(refused, "A profile naming an unknown tunnel must not start.");
        Console.WriteLine("PASS routing policy");
    }

    private static void TestAddresses()
    {
        foreach (string address in new[] { "8.8.8.8", "1.1.1.1", "2606:4700::1111", "172.32.0.1", "100.128.0.1" })
            Check(DirectTunnel.IsInternet(IPAddress.Parse(address)), address + " is public.");
        foreach (string address in new[] { "127.0.0.1", "10.0.0.1", "172.16.0.1", "192.168.1.1", "100.64.0.1", "169.254.169.254",
                     "0.0.0.0", "224.0.0.1", "::1", "::", "fe80::1", "fd00::1", "64:ff9b::a00:1", "::ffff:192.168.0.1" })
            Check(!DirectTunnel.IsInternet(IPAddress.Parse(address)), address + " is not public.");
        Check(ProcessSockets.ParseProcAddress("0100007F:1F90").ToString() == "127.0.0.1:8080", "IPv4 of /proc/net/tcp.");
        Check(ProcessSockets.ParseProcAddress("B80D0120000000000000000001000000:0050").Address.ToString() == "2001:db8::1", "IPv6 of /proc/net/tcp6.");
        Console.WriteLine("PASS public addresses");
    }

    private static async Task TestGatewayAsync(CancellationToken token)
    {
        await using var server = new Echo();
        var exit = new FakeExit(server.Port);
        var router = new AppRouter(exit);
        var profile = new RouteProfile { Name = "app", Tunnel = "fake", Rules = [new("blocked.test", "block")] };
        await using var gateway = new LocalGateway(router, profile);

        // HTTP en claro con URL absoluta, que es como HttpClient usa un proxy HTTP.
        using (var http = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy(gateway.Endpoint.ToString()) { Credentials = gateway.Credential } }))
        {
            string body = await http.GetStringAsync($"http://{Site}/path?q=1", token);
            Check(body.StartsWith("GET /path?q=1 HTTP/1.1", StringComparison.Ordinal), "The request reaches the server in origin form: " + body);
            Check(!body.Contains("Proxy-", StringComparison.OrdinalIgnoreCase), "Proxy credentials never reach the server.");
            var posted = await http.PostAsync($"http://{Site}/upload", new StringContent("payload-123"), token);
            Check((await posted.Content.ReadAsStringAsync(token)).Contains("payload-123", StringComparison.Ordinal), "A body goes through.");
            using var blocked = await http.GetAsync("http://blocked.test/", token);
            Check(blocked.StatusCode == HttpStatusCode.Forbidden, "A blocked destination answers 403.");
            using var self = await http.GetAsync($"http://127.0.0.2:{gateway.Endpoint.Port}/", token);
            Check(self.StatusCode == HttpStatusCode.Forbidden, "The gateway never connects to this device, so it cannot loop.");
        }

        // CONNECT, como para HTTPS.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(gateway.Endpoint, token);
            var stream = client.GetStream();
            string authorization = Convert.ToBase64String(Encoding.ASCII.GetBytes($"route:{gateway.Credential.Password}"));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"CONNECT {Site}:443 HTTP/1.1\r\nHost: {Site}:443\r\nProxy-Authorization: Basic {authorization}\r\n\r\nGET /inside HTTP/1.1\r\n\r\n"), token);
            string answer = await ReadUntilAsync(stream, "/inside", token);
            Check(answer.StartsWith("HTTP/1.1 200 Connection established", StringComparison.Ordinal), "CONNECT: " + answer);
        }

        // Sin credenciales y sin ser un proceso autorizado no se entra, ni por HTTP ni por SOCKS.
        using (var http = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy(gateway.Endpoint.ToString()) }))
        {
            using var denied = await http.GetAsync($"http://{Site}/", token);
            Check(denied.StatusCode == HttpStatusCode.ProxyAuthenticationRequired, "Anonymous HTTP is refused.");
        }
        int before = exit.Asked.Count;
        foreach (var intruder in new[]
        {
            new Socks5Tunnel(gateway.Endpoint) { Name = "anonymous" },
            new Socks5Tunnel(gateway.Endpoint) { Name = "guess", UserName = "route", Password = "wrong" }
        })
        {
            bool refused = false;
            try { await using var connection = await intruder.ConnectAsync(Site, 80, token); }
            catch (IOException) { refused = true; }
            Check(refused, $"SOCKS from {intruder.Name} must be refused.");
        }
        Check(exit.Asked.Count == before, "A refused client opens nothing.");

        // SOCKS5 con credenciales: el nombre llega sin resolver al túnel.
        var socks = new Socks5Tunnel(gateway.Endpoint) { Name = "app", UserName = "route", Password = gateway.Credential.Password };
        await using (var connection = await socks.ConnectAsync("only-the-exit-knows.test", 8080, token))
        {
            await connection.Stream.WriteAsync("GET /socks HTTP/1.1\r\n\r\n"u8.ToArray(), token);
            await ReadUntilAsync(connection.Stream, "/socks", token);
        }
        Check(exit.Asked.Contains("only-the-exit-knows.test:8080"), "Names are resolved at the exit, never here.");

        await WaitAsync(() => router.Metrics.Recent.All(flow => flow.State != FlowState.Open), token);
        var total = router.Metrics.Totals.Single(entry => entry.Tunnel == "fake");
        Check(total is { Flows: >= 4, Failed: 0 } && total.BytesUp > 0 && total.BytesDown > total.BytesUp / 2, "Flows and bytes are counted: " + total);
        Check(router.Metrics.Totals.Any(entry => entry.Tunnel == "block" && entry.Blocked >= 2), "Blocked flows are counted.");
        await TestPerformanceAsync(router, profile, server.Port, token);
        Console.WriteLine("PASS gateway: HTTP, CONNECT, SOCKS5, authorization, policy and metrics");
    }

    // Cuánto cuesta pasar por la pasarela frente a conectar directamente, en el mismo equipo.
    private static async Task TestPerformanceAsync(AppRouter router, RouteProfile profile, int port, CancellationToken token)
    {
        await using var sink = new Echo(raw: true);
        var fast = new AppRouter(new FakeExit(sink.Port));
        await using var gateway = new LocalGateway(fast, profile);
        var socks = new Socks5Tunnel(gateway.Endpoint) { Name = "bench", UserName = "route", Password = gateway.Credential.Password };

        foreach (var (name, tunnel) in new (string, IAppTunnel)[] { ("direct", new FakeExit(sink.Port)), ("gateway", socks) })
        {
            var connect = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
                await using (await tunnel.ConnectAsync(Site, 80, token)) { }
            double each = connect.Elapsed.TotalMilliseconds / 100;

            await using var connection = await tunnel.ConnectAsync(Site, 80, token);
            byte[] block = new byte[64 * 1024];
            const int Blocks = 8192;
            var processor = Process.GetCurrentProcess().TotalProcessorTime;
            var transfer = Stopwatch.StartNew();
            var sending = Task.Run(async () =>
            {
                for (int i = 0; i < Blocks; i++) await connection.Stream.WriteAsync(block, token);
            }, token);
            byte[] received = new byte[block.Length];
            for (long remaining = (long)Blocks * block.Length; remaining > 0;)
            {
                int read = await connection.Stream.ReadAsync(received, token);
                Check(read > 0, "The echo ended early.");
                remaining -= read;
            }
            await sending;
            // Incluye el cliente y el servidor de eco, que van en este proceso: lo que importa es la diferencia.
            double cpu = (Process.GetCurrentProcess().TotalProcessorTime - processor).TotalMilliseconds;
            Console.WriteLine($"MEASURE {name}: {each:F2} ms per connection, {Blocks * 64 / 1024.0 / transfer.Elapsed.TotalSeconds:F0} MiB/s each way, " +
                              $"{cpu * 1024 / (Blocks * 64 / 1024.0) / 2:F0} ms of CPU per GiB");
        }

        // Memoria de 200 conexiones abiertas y quietas a través de la pasarela.
        long before = GC.GetTotalMemory(forceFullCollection: true);
        var open = new List<TunnelConnection>();
        for (int i = 0; i < 200; i++) open.Add(await socks.ConnectAsync(Site, 80, token));
        Console.WriteLine($"MEASURE gateway: {(GC.GetTotalMemory(forceFullCollection: true) - before) / 200 / 1024} KiB of managed memory per open connection, both ends included");
        foreach (var connection in open) await connection.DisposeAsync();
    }

    private static async Task TestDatagramsAsync(CancellationToken token)
    {
        var exit = new FakeExit(0);
        var router = new AppRouter(exit, new TcpOnly());
        var profile = new RouteProfile { Name = "app", Tunnel = "fake", Rules = [new("203.0.113.9", "tcp-only")] };
        await using var gateway = new LocalGateway(router, profile);

        using var control = new TcpClient();
        await control.ConnectAsync(gateway.Endpoint, token);
        var stream = control.GetStream();
        byte[] password = Encoding.ASCII.GetBytes(gateway.Credential.Password);
        await stream.WriteAsync(new byte[] { 5, 1, 2 }, token);
        byte[] reply = new byte[10];
        await stream.ReadExactlyAsync(reply.AsMemory(0, 2), token);
        await stream.WriteAsync((byte[])[1, 5, .. "route"u8, (byte)password.Length, .. password], token);
        await stream.ReadExactlyAsync(reply.AsMemory(0, 2), token);
        await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
        await stream.ReadExactlyAsync(reply, token);
        Check(reply[1] == 0, "UDP ASSOCIATE accepted.");
        var relay = new IPEndPoint(IPAddress.Loopback, reply[8] << 8 | reply[9]);

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendAsync((byte[])[0, 0, 0, 1, 203, 0, 113, 9, 0, 53, .. "lost"u8], relay, token);
        await udp.SendAsync((byte[])[0, 0, 0, 3, 4, .. "name"u8, 0, 53, .. "lost"u8], relay, token);
        await udp.SendAsync((byte[])[0, 0, 0, 1, 203, 0, 113, 7, 0, 53, .. "query"u8], relay, token);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(10));
        var answer = await udp.ReceiveAsync(wait.Token);
        Check(answer.Buffer.AsSpan().SequenceEqual((byte[])[0, 0, 0, 1, 203, 0, 113, 7, 0, 53, .. "query"u8]), "The reply keeps its real source.");
        await WaitAsync(() => router.Metrics.Recent.Count(flow => flow.State == FlowState.Blocked) == 2, token);
        Check(exit.Datagrams.SequenceEqual(["203.0.113.7:53"]), "Only the allowed destination leaves: " + string.Join(", ", exit.Datagrams));
        Console.WriteLine("PASS UDP through the gateway; a tunnel without UDP blocks it instead of leaking");
    }

    private static async Task TestSocksUpstreamAsync(CancellationToken token)
    {
        await using var server = new Echo();
        var inner = new FakeExit(server.Port);
        // Una pasarela hace de SOCKS5 ajeno, como el de Tor.
        await using var upstream = new LocalGateway(new AppRouter(inner), new RouteProfile { Name = "tor", Tunnel = "fake" });
        var tor = new Socks5Tunnel(upstream.Endpoint) { Name = "tor", UserName = "route", Password = upstream.Credential.Password, EncryptsTransport = true };
        var router = new AppRouter(tor);
        var (connection, flow) = await router.ConnectAsync(new RouteProfile { Name = "app", Tunnel = "tor" }, "hidden.onion", 80, token);
        await using (connection)
        {
            await connection.Stream.WriteAsync("GET /onion HTTP/1.1\r\n\r\n"u8.ToArray(), token);
            await ReadUntilAsync(connection.Stream, "/onion", token);
        }
        Check(inner.Asked.SequenceEqual(["hidden.onion:80"]) && flow.Tunnel == "tor", "The name reaches the SOCKS5 server.");
        Console.WriteLine("PASS tunnel through an existing SOCKS5 server");
    }

    private static async Task TestFailClosedAsync(CancellationToken token)
    {
        using var direct = new TcpListener(IPAddress.Loopback, 0);
        direct.Start();
        var leaks = new FakeExit(((IPEndPoint)direct.LocalEndpoint).Port) { Name = "direct" };
        var router = new AppRouter(new Broken(), leaks) { ConnectTimeout = TimeSpan.FromMilliseconds(500) };

        var strict = new RouteProfile { Name = "strict", Tunnel = "broken" };
        foreach (string host in new[] { "down.test", "slow.test" })
        {
            Exception? error = null;
            try { await router.ConnectAsync(strict, host, 80, token); }
            catch (Exception ex) { error = ex; }
            Check(error is IOException or TimeoutException, $"{host} must fail: {error?.GetType().Name}");
        }
        Check(leaks.Asked.IsEmpty, "Fail-closed: a broken tunnel never becomes a direct connection.");
        Check(router.Metrics.Totals.Single(total => total.Tunnel == "broken").Failed == 2, "Failures are counted.");

        var lenient = strict with { Name = "lenient", AllowDirectFallback = true };
        var (connection, flow) = await router.ConnectAsync(lenient, "down.test", 80, token);
        await connection.DisposeAsync();
        Check(flow.Tunnel == "direct" && flow.Error != null && leaks.Asked.Count == 1, "The fallback is explicit and recorded.");
        Console.WriteLine("PASS fail-closed");
    }

    private static async Task TestOwnRouteAsync(CancellationToken token)
    {
        var asked = new ConcurrentQueue<string>();
        SecureNetwork.UseRoute((host, port, _) =>
        {
            asked.Enqueue($"{host}:{port}");
            throw new IOException("The route is down.");
        });
        try
        {
            using var http = new HttpClient(SecureNetwork.CreateHandler());
            bool failed = false;
            try { await http.GetAsync("https://discovery.example.com/", token); }
            catch (Exception ex) when (ex is HttpRequestException or SocketException) { failed = true; }
            // Las consultas DoH son las primeras en usar la ruta: con ella caída no se pregunta a nadie por fuera.
            Check(failed && asked.Any(item => item is "1.1.1.1:443" or "8.8.8.8:443"), "Own connections use the route: " + string.Join(", ", asked));
        }
        finally { SecureNetwork.UseRoute(null); }
        Console.WriteLine("PASS QuicNet's own connections follow the chosen route");
    }

    private static async Task WaitAsync(Func<bool> done, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!done()) await Task.Delay(10, limit.Token);
    }

    private static async Task<string> ReadUntilAsync(Stream stream, string marker, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var text = new StringBuilder();
        byte[] buffer = new byte[4096];
        while (!text.ToString().Contains(marker, StringComparison.Ordinal))
        {
            int read = await stream.ReadAsync(buffer, limit.Token);
            Check(read > 0, "Connection closed early: " + text);
            text.Append(Encoding.Latin1.GetString(buffer, 0, read));
        }
        return text.ToString();
    }

    /// <summary>An exit that sends every destination to a local server and remembers what it was asked.</summary>
    private sealed class FakeExit(int port) : IAppTunnel
    {
        public string Name { get; init; } = "fake";
        public bool EncryptsTransport => true;
        public ConcurrentQueue<string> Asked { get; } = new();
        public ConcurrentQueue<string> Datagrams { get; } = new();

        public async ValueTask<TunnelConnection> ConnectAsync(string host, int target, CancellationToken token)
        {
            Asked.Enqueue($"{host}:{target}");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(IPAddress.Loopback, port, token);
            return new TunnelConnection(new NetworkStream(socket, ownsSocket: true), () => socket.Shutdown(SocketShutdown.Send));
        }

        public ValueTask<ITunnelDatagrams?> OpenDatagramsAsync(CancellationToken token) => new(new EchoDatagrams(Datagrams));

        private sealed class EchoDatagrams(ConcurrentQueue<string> sent) : ITunnelDatagrams
        {
            private readonly System.Threading.Channels.Channel<TunnelDatagram> replies = System.Threading.Channels.Channel.CreateUnbounded<TunnelDatagram>();

            public ValueTask SendAsync(ReadOnlyMemory<byte> data, IPEndPoint destination, CancellationToken token)
            {
                sent.Enqueue(destination.ToString());
                replies.Writer.TryWrite(new(data.ToArray(), destination));
                return ValueTask.CompletedTask;
            }

            public ValueTask<TunnelDatagram> ReceiveAsync(CancellationToken token) => replies.Reader.ReadAsync(token);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class TcpOnly : IAppTunnel
    {
        public string Name => "tcp-only";
        public bool EncryptsTransport => true;
        public ValueTask<TunnelConnection> ConnectAsync(string host, int port, CancellationToken token) => throw new IOException("unused");
    }

    private sealed class Broken : IAppTunnel
    {
        public string Name => "broken";
        public bool EncryptsTransport => true;

        public async ValueTask<TunnelConnection> ConnectAsync(string host, int port, CancellationToken token)
        {
            if (host == "slow.test") await Task.Delay(Timeout.Infinite, token);
            throw new IOException("The tunnel is down.");
        }
    }

    /// <summary>Answers each HTTP request with the request itself, or echoes raw bytes.</summary>
    private sealed class Echo : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource stop = new();
        private readonly bool raw;

        public Echo(bool raw = false, IPAddress? address = null)
        {
            this.raw = raw;
            listener = new TcpListener(address ?? IPAddress.Loopback, 0);
            listener.Start(512);
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        private async Task AcceptAsync()
        {
            try
            {
                while (true) _ = ServeAsync(await listener.AcceptTcpClientAsync(stop.Token));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    if (raw)
                    {
                        await stream.CopyToAsync(stream, stop.Token);
                        return;
                    }
                    var request = new MemoryStream();
                    byte[] buffer = new byte[4096];
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer, stop.Token);
                        if (read == 0) return;
                        request.Write(buffer, 0, read);
                        string text = Encoding.Latin1.GetString(request.ToArray());
                        int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (end < 0) continue;
                        var length = System.Text.RegularExpressions.Regex.Match(text, @"Content-Length: (\d+)");
                        if (text.Length < end + 4 + (length.Success ? int.Parse(length.Groups[1].Value) : 0)) continue;
                        byte[] body = request.ToArray();
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), stop.Token);
                        await stream.WriteAsync(body, stop.Token);
                        return;
                    }
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
            }
        }

        public ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            return ValueTask.CompletedTask;
        }
    }
}
