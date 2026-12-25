// Puerta única de los sockets directos: rechazo en solo Tor, cierre al cambiar de modo, descarga de Tor y permisos para salir de Tor.
using System.Net;
using System.Net.Sockets;
using QuicNet.Protocols;
using QuicNet.Settings;
using QuicNet.WebUi;
using QuicPunch;
using QuicPunch.Helpers;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static partial class EgressTests
{
    private static readonly IPAddress Unreachable = IPAddress.Parse("192.0.2.1"); // TEST-NET-1: nunca es un equipo real.

    private static void Blocked(string what, Action open)
    {
        try { open(); }
        catch (DirectTrafficBlockedException) { Console.WriteLine($"PASS {what} is refused in Tor-only mode"); return; }
        throw new Exception($"{what} must be refused in Tor-only mode");
    }

    private static async Task BlockedAsync(string what, Func<Task> open)
    {
        try { await open(); }
        catch (Exception ex) when (ex is DirectTrafficBlockedException || ex.GetBaseException() is DirectTrafficBlockedException)
        {
            Console.WriteLine($"PASS {what} is refused in Tor-only mode");
            return;
        }
        throw new Exception($"{what} must be refused in Tor-only mode");
    }

    private static async Task TestGuardAsync(CancellationToken token)
    {
        using var identity = PqIdentity.Ephemeral();
        using (SecureNetwork.HoldEgress())
        {
            Check(SecureNetwork.EgressProblem != null, "Waiting for Tor has a reason to show");
            Blocked("A UDP socket", () => SecureNetwork.OpenUdp(AddressFamily.InterNetwork).Dispose());
            Blocked("The node socket", () => EndpointAddressCodec.CreateUdpClient().Dispose());
            Blocked("A router request", () => SecureNetwork.OpenRouterUdp(new(Unreachable, 5351)).Dispose());
            Check(SecureNetwork.LocalAddressToward(new(Unreachable, 80)) == null, "Route probes are skipped in Tor-only mode");
            await BlockedAsync("UPnP control", async () =>
            {
                using var client = new HttpClient(SecureNetwork.CreateRouterHandler());
                using var response = await client.GetAsync("http://192.0.2.1:80/", token);
            });
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                await using var listener = MsQuicBridgeTransport.Create(identity, identity.Pin);
                Blocked("A QUIC listener", () => listener.Listen(0));
                await using var dialer = MsQuicBridgeTransport.Create(identity, identity.Pin, new(Unreachable, 4433));
                Blocked("A QUIC connection", () => dialer.Connect(new(Unreachable, 4433), 0));
            }
            using (var local = SecureNetwork.OpenUdp(new IPEndPoint(IPAddress.Loopback, 0)))
                Check(local.Client.IsBound, "Loopback sockets keep working in Tor-only mode");

            string root = Path.Combine(Path.GetTempPath(), "qp-egress-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                await using var node = new QP(appDataPath: root) { WanEnabled = false, EnableUpnp = false };
                await node.StartAsync(token);
                await BlockedAsync("Starting WAN", () => node.StartWanAsync(cancellationToken: token));
                Check(!node.IsWanStarted && node.WanLastError?.Contains("solo usa Tor") == true, "The user sees why WAN did not start");
                Check(node.TorUnavailableReason.Contains("Actívalo"), "A Tor contact explains that Tor is not running");
            }
            finally { Directory.Delete(root, recursive: true); }
        }
        Check(SecureNetwork.DirectDatagramsAllowed && SecureNetwork.EgressProblem == null, "Releasing the startup hold restores direct traffic");
    }

    // Tráfico real entre dos sockets de este equipo por su dirección de red, no por loopback.
    private static async Task TestTransitionAsync(CancellationToken token)
    {
        var address = Utilities.GetValidLocalIPAddresses().FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(item));
        if (address == null) { Console.WriteLine("SKIP transition: this device has no network address"); return; }

        using var receiver = new UdpClient(new IPEndPoint(address, 0));
        var target = (IPEndPoint)receiver.Client.LocalEndPoint!;
        using var sender = SecureNetwork.OpenUdp(AddressFamily.InterNetwork);
        await sender.SendAsync(new byte[] { 1 }, target, token);
        Check((await receiver.ReceiveAsync(token)).Buffer.Length == 1, "Direct UDP works before the change");

        var listener = new TcpListener(address, 0);
        listener.Start();
        try
        {
            using var client = new HttpClient(SecureNetwork.CreateRouterHandler());
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var request = client.GetAsync($"http://{listener.LocalEndpoint}/", stop.Token);
            using var accepted = await listener.AcceptTcpClientAsync(token);
            await accepted.GetStream().ReadExactlyAsync(new byte[16], token);

            using (SecureNetwork.HoldEgress())
            {
                bool failed = false;
                try { await sender.SendAsync(new byte[] { 2 }, target, token); }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException) { failed = true; }
                Check(failed, "Switching to Tor-only closes an open UDP socket");
                try { await request.WaitAsync(TimeSpan.FromSeconds(5), token); throw new Exception("The open direct request survived the switch"); }
                catch (HttpRequestException) { Console.WriteLine("PASS Switching to Tor-only cuts an open direct connection"); }
                await Task.Delay(200, token);
                Check(receiver.Available == 0, "No datagram arrives after the switch");
            }

            // Los puertos abiertos en el router se retiran aunque ya solo se use Tor; nada más puede usar esa excepción.
            using (SecureNetwork.HoldEgress())
            {
                bool released = false;
                await SecureNetwork.ReleaseRouterAsync(() =>
                {
                    using var router = SecureNetwork.OpenRouterUdp(target);
                    released = router.Client.Connected;
                    Blocked("Any other socket while the router is released", () => SecureNetwork.OpenUdp(AddressFamily.InterNetwork).Dispose());
                    return Task.CompletedTask;
                });
                Check(released, "Router ports can still be withdrawn");
                Blocked("The router after the release", () => SecureNetwork.OpenRouterUdp(target).Dispose());
            }
        }
        finally { listener.Stop(); }
    }

    // Un socket que se crea a la vez que cambia el modo no puede quedar abierto.
    private static async Task TestRaceAsync()
    {
        for (int round = 0; round < 200; round++)
        {
            var opened = new UdpClient?[8];
            using var start = new ManualResetEventSlim();
            var openers = Enumerable.Range(0, opened.Length).Select(index => Task.Run(() =>
            {
                start.Wait();
                try { opened[index] = SecureNetwork.OpenUdp(AddressFamily.InterNetwork); }
                catch (DirectTrafficBlockedException) { }
            })).ToArray();
            var hold = Task.Run(() => { start.Wait(); return SecureNetwork.HoldEgress(); });
            start.Set();
            await Task.WhenAll(openers);
            using var restriction = await hold;
            foreach (var client in opened)
            {
                if (client == null) continue;
                bool closed = false;
                try { _ = client.Client?.Available; closed = client.Client == null; }
                catch (ObjectDisposedException) { closed = true; }
                client.Dispose();
                if (!closed) throw new Exception($"A socket opened during the switch stayed open (round {round})");
            }
        }
        Console.WriteLine("PASS 1600 sockets opened during 200 switches were closed or refused");
    }

    private static async Task TestTorDownloadAsync(CancellationToken token)
    {
        string root = Path.Combine(Path.GetTempPath(), "qp-egress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using (var node = new QP(appDataPath: root) { WanEnabled = false, EnableUpnp = false })
            {
                node.DefaultTorRuntimeOptions = new() { InstallDirectory = Path.Combine(root, "tor-missing") };
                await node.StartAsync(token);
                bool asked = false;
                try { await node.StartTorAsync(cancellationToken: token); }
                catch (TorDownloadRequiredException) { asked = true; }
                Check(asked && node.TorDownloadRequired && node.TorLastError?.Contains("conexión directa") == true,
                    "A missing Tor is never downloaded without permission, and the reason is visible");
                Check(!Directory.Exists(Path.Combine(root, "tor-missing")), "Nothing was downloaded");
            }

            using var hold = SecureNetwork.HoldEgress();
            // La descarga aceptada puede salir, pero solo ella y solo hacia torproject.org.
            using var download = new HttpClient(SecureNetwork.CreateTorDownloadHandler()) { Timeout = TimeSpan.FromSeconds(10) };
            using var other = new HttpClient(SecureNetwork.CreateHandler());
            async Task<string> TryAsync(HttpClient client, string url)
            {
                try { using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token); return "connected"; }
                catch (HttpRequestException ex) { return ex.GetBaseException().Message; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { return "timeout"; }
            }
            var allowed = TryAsync(download, "https://archive.torproject.org/");
            Check((await TryAsync(other, "https://192.0.2.1/")).Contains("Tor todavía no está listo"), "Other requests stay blocked during the Tor download");
            Blocked("A UDP socket during the Tor download", () => SecureNetwork.OpenUdp(AddressFamily.InterNetwork).Dispose());
            foreach (string url in new[] { "https://192.0.2.1/", "https://example.com/", "https://torproject.org.example.com/", "https://eviltorproject.org/" })
                Check((await TryAsync(download, url)).Contains("only downloaded from torproject.org"), "The Tor download cannot reach " + url);
            string outcome = await allowed;
            Check(!outcome.Contains("Tor todavía no está listo") && !outcome.Contains("solo usa Tor"), $"The accepted Tor download may leave directly ({outcome})");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestOutsideTorGate()
    {
        var clock = new ManualClock();
        var gate = new OutsideTorGate(() => true, clock);
        string ticket = gate.Issue("link", "https://example.com/");
        Check(!gate.Redeem(ticket, "link", "https://example.com/"), "A permission is not valid before the countdown ends");
        clock.Advance(OutsideTorGate.Wait);
        Check(!gate.Redeem(ticket, "link", "https://example.com/"), "An early attempt also spends the permission");

        string other = gate.Issue("link", "https://example.com/");
        clock.Advance(OutsideTorGate.Wait);
        Check(!gate.Redeem(other, "link", "https://example.net/"), "A permission only opens the address that was shown");
        string good = gate.Issue("link", "https://example.com/");
        clock.Advance(OutsideTorGate.Wait);
        Check(gate.Redeem(good, "link", "https://example.com/") && !gate.Redeem(good, "link", "https://example.com/"), "A permission works once");
        string old = gate.Issue("link", "https://example.com/");
        clock.Advance(TimeSpan.FromMinutes(11));
        Check(!gate.Redeem(old, "link", "https://example.com/") && !gate.Redeem(null, "link", "") && !gate.Redeem("x", "link", ""), "Old or invented permissions are refused");

        foreach (string bad in new[] { "file:///C:/x.exe", "javascript:alert(1)", "ms-settings:sound", "\\\\host\\share", "calc.exe", "https://", "http://abc.onion/", "https://a.onion./", "", "https://a\n.com" })
        {
            bool refused = false;
            try { OutsideTorGate.ParseExternal(bad); } catch (InvalidDataException) { refused = true; }
            if (!refused) throw new Exception("This address must not be opened: " + bad);
        }
        Check(OutsideTorGate.ParseExternal("https://example.com/a?b=1").Host == "example.com" &&
            OutsideTorGate.ParseExternal("mailto:a@example.com").Scheme == "mailto", "Only web and mail addresses can be opened outside Tor");
    }

    // El servidor local de verdad: abrir algo fuera de Tor exige el permiso, por mucho que se le pida directamente.
    private static async Task TestExternalOpenAsync(CancellationToken token)
    {
        string root = Path.Combine(Path.GetTempPath(), "qp-egress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var node = new QP(appDataPath: root) { WanEnabled = false, EnableUpnp = false };
            using var voice = new VoiceCallHandler(node);
            using var speed = new SpeedTestHandler();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var preferences = new AppPreferencesStore(Path.Combine(root, "settings.json"));
            preferences.Update(p => { p.OnboardingCompleted = true; p.WanEnabled = false; p.TorEnabled = true; });
            var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            List<string> opened = [];
            var server = new WebUiServer(node, new ChatHandler(), voice, speed, preferences, stop, port: port) { ExternalOpener = uri => opened.Add(uri.AbsoluteUri) };
            server.Start();
            using var http = new HttpClient { BaseAddress = new Uri(server.Url) };
            http.DefaultRequestHeaders.Add(WebUiServer.AccessHeader, server.AccessKey);
            using var page = await http.GetAsync("onboarding.html", token);
            string policy = page.Headers.GetValues("Content-Security-Policy").Single();
            Check(policy.Contains("default-src 'self'") && policy.Contains("form-action 'self'") && !policy.Contains("https:") && !policy.Contains(" *") &&
                page.Headers.GetValues("X-DNS-Prefetch-Control").Single() == "off", "The interface cannot load, send or resolve anything remote by itself");
            string html = await page.Content.ReadAsStringAsync(token);
            const string marker = "const csrf=\"";
            int at = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
            http.DefaultRequestHeaders.Add("X-QuicPunch-CSRF", html[at..html.IndexOf('"', at)]);

            async Task<(int Status, string? Ticket)> PostAsync(string path, object body)
            {
                using var response = await http.PostAsync(path, new StringContent(System.Text.Json.JsonSerializer.Serialize(body)), token);
                using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                return ((int)response.StatusCode, json.RootElement.TryGetProperty("outsideTor", out var asked) ? asked.GetProperty("ticket").GetString() : null);
            }
            const string url = "https://example.com/a";
            var first = await PostAsync("api/external/open", new { url });
            Check(first is { Status: 409, Ticket.Length: > 0 }, "With Tor enabled the server asks before opening a link");
            var early = await PostAsync("api/external/open", new { url, outsideTor = first.Ticket });
            Check(early is { Status: 409 } && opened.Count == 0, "Answering before the countdown opens nothing");
            await Task.Delay(OutsideTorGate.Wait + TimeSpan.FromMilliseconds(50), token);
            var other = await PostAsync("api/external/open", new { url = "https://example.net/", outsideTor = early.Ticket });
            Check(other.Status == 409 && opened.Count == 0, "The permission of one link does not open another");
            await Task.Delay(OutsideTorGate.Wait + TimeSpan.FromMilliseconds(50), token);
            Check((await PostAsync("api/external/open", new { url = "https://example.net/", outsideTor = other.Ticket })).Status == 200 &&
                opened.SequenceEqual(["https://example.net/"]), "After the countdown the accepted link opens once");
            Check((await PostAsync("api/external/open", new { url = "http://abcdef.onion/" })).Status == 400 &&
                (await PostAsync("api/external/open", new { url = "file:///etc/passwd" })).Status == 400 && opened.Count == 1, "Onion and local addresses are never opened");
            Check(await PostAsync("api/tor-download", new { }) is { Status: 409, Ticket.Length: > 0 } && !node.AllowTorDownload, "Downloading Tor needs the warning");

            preferences.Update(p => { p.WanEnabled = true; p.TorEnabled = false; });
            Check((await PostAsync("api/external/open", new { url })).Status == 200 && opened.Count == 2, "Without Tor a link opens at once");
            Check((await PostAsync("api/tor-download", new { })).Status == 409, "Downloading Tor needs the warning with the direct connection too");

            bool refused = false;
            try { QuicNet.DesktopWindowManager.OpenBrowser("https://example.com/"); } catch (ArgumentException) { refused = true; }
            Check(refused, "The desktop window only opens the local interface by itself");
            stop.Cancel();
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan time) => _now += time.Ticks;
    }
}
