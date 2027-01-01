using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using QuicNet.Warp;

namespace QuicPunchTests.Tests;

/// <summary>QuicNet.Warp contra una API y un WARP simulados. `--test-warp-live` usa los de Cloudflare.</summary>
public static partial class WarpTests
{
    private static void Check(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }

    public static async Task RunAsync()
    {
        TestEncoding();
        await TestRegistrationAsync();
        await TestTunnelAsync();
        await TestRoutingAsync();
        await TestUdpAsync();
    }

    private static void TestEncoding()
    {
        Check(Qpack.ReadStatus([0, 0, 0xd9]) == 200, "Indexed 200.");
        Check(Qpack.ReadStatus([0, 0, 0xff, 0x05]) == 403, "Indexed 403 needs a two byte index.");
        // Literal con nombre «:status» (índice 25) y «502» en Huffman: 011011 00000 00010.
        Check(Qpack.ReadStatus([0, 0, 0x5f, 0x0a, 0x82, 0x6c, 0x02]) == 502, "Huffman encoded status.");
        Check(Qpack.ReadStatus([0, 0, 0x5f, 0x0a, 0x03, (byte)'4', (byte)'0', (byte)'7']) == 407, "Plain literal status.");
        Check(Qpack.ReadStatus([0, 0]) == 0 && Qpack.ReadStatus([0, 0, 0x23, 0x61]) == 0, "A block without status.");

        byte[] request = Http3Session.CreateRequest("192.0.2.1:443");
        Check(request.AsSpan().SequenceEqual((byte[])[0x01, 18, 0, 0, 0xcf, 0x50, 13, .. "192.0.2.1:443"u8]), "CONNECT carries only :method and :authority.");
    }

    private static async Task TestRegistrationAsync()
    {
        var api = new FakeApi();
        using var http = new HttpClient(api);

        await ExpectAsync<InvalidOperationException>(() => WarpRegistration.RegisterAsync(http, acceptTermsOfService: false), "Registering needs the terms accepted.");
        Check(api.Requests.Count == 0, "Nothing may be sent before the terms are accepted.");

        var account = await WarpRegistration.RegisterAsync(http, acceptTermsOfService: true);
        Check(account is { DeviceId: "device", Token: "token" } && account.Endpoints is ["162.159.198.2", "2606:4700:103::2"], "Account from the API answer.");
        Check(api.Requests is [("POST", null, _), ("PATCH", "Bearer token", _)], "Register, then enroll with the token.");
        Check(api.Requests.All(request => !request.Body.Contains("\\u002B", StringComparison.Ordinal)), "Cloudflare rejects an escaped plus.");
        using (var key = ECDsa.Create())
        {
            key.ImportPkcs8PrivateKey(account.PrivateKey, out _);
            Check(api.Requests[1].Body.Contains(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), StringComparison.Ordinal),
                "The enrolled key is the public half of the saved one.");
        }

        var restored = WarpAccount.FromJson(account.ToJson());
        Check(restored.DeviceId == account.DeviceId && restored.PrivateKey.AsSpan().SequenceEqual(account.PrivateKey) &&
              restored.ServerPublicKey.AsSpan().SequenceEqual(account.ServerPublicKey), "The saved account survives a round trip.");
        Check(!account.ToString().Contains(account.Token, StringComparison.Ordinal), "ToString must not print the token.");
        await ExpectAsync<System.Text.Json.JsonException>(() => Task.FromResult(WarpAccount.FromJson("""{"device_id":"a","token":"b","private_key":"","server_public_key":""}""")), "An empty account is not one.");

        api.Failure = true;
        var error = await ExpectAsync<WarpRegistrationException>(() => WarpRegistration.RegisterAsync(http, acceptTermsOfService: true), "API errors are reported.");
        Check(error.Status == HttpStatusCode.BadRequest && error.Message.Contains("1000 Invalid registration request", StringComparison.Ordinal), "With Cloudflare's reason: " + error.Message);

        Check(WarpRegistration.ParseAddress("162.159.198.2:0") == "162.159.198.2" && WarpRegistration.ParseAddress("[2606:4700:103::2]:0") == "2606:4700:103::2" &&
              WarpRegistration.ParseAddress("0.0.0.0:0") == null && WarpRegistration.ParseAddress("engage.cloudflareclient.com:2408") == null, "Endpoint formats.");
    }

    private static async Task TestTunnelAsync()
    {
        if (!WarpClient.IsSupported) { Console.WriteLine("SKIP tunnel: QUIC is not available"); return; }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = limit.Token;

        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var serverCertificate = CreateCertificate("warp.test");
        await using var echo = new EchoServer();
        var server = await FakeWarp.StartAsync(0, serverCertificate, device.ExportSubjectPublicKeyInfo(), echo.Port);
        var account = new WarpAccount
        {
            DeviceId = "test", Token = "test", PrivateKey = device.ExportPkcs8PrivateKey(),
            ServerPublicKey = serverCertificate.PublicKey.ExportSubjectPublicKeyInfo()
        };
        var names = new List<string>();
        var options = new WarpOptions
        {
            Endpoints = [new IPEndPoint(IPAddress.Loopback, server.Port)],
            ConnectTimeout = TimeSpan.FromSeconds(10),
            Resolve = (host, _) =>
            {
                lock (names) names.Add(host);
                return ValueTask.FromResult<IPAddress[]>(host == "none.test" ? [] : [IPAddress.Parse("192.0.2.66"), IPAddress.Parse("192.0.2.1")]);
            }
        };
        await using var warp = new WarpClient(account, options);

        // Un nombre se resuelve antes y, si WARP rechaza la primera dirección, se prueba la siguiente.
        await using (var stream = await warp.ConnectAsync("Echo.Test.", 443, token))
            await RoundTripAsync(stream, 100, token);
        Check(names is ["echo.test"], "Names are normalized and resolved by the client.");
        Check(server.Authorities.SequenceEqual(["192.0.2.66:443", "192.0.2.1:443"]), "WARP only receives addresses: " + string.Join(' ', server.Authorities));
        Check(warp.Server?.Port == server.Port, "The server in use is visible.");

        var refused = await ExpectAsync<WarpConnectException>(async () => await warp.ConnectAsync("192.0.2.66", 443, token), "A refusal keeps its status.");
        Check(refused.Status == 403, "Status of the refusal: " + refused.Status);
        await ExpectAsync<SocketException>(async () => await warp.ConnectAsync("none.test", 443, token), "A name without addresses.");
        await ExpectAsync<ArgumentException>(async () => await warp.ConnectAsync("bad host\r\n", 443, token), "No header injection through the name.");

        // Muchas conexiones a la vez, con datos grandes en ambos sentidos, sobre la misma sesión.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            await using var stream = await warp.ConnectAsync("192.0.2.1", 443, token);
            await RoundTripAsync(stream, 512 * 1024, token);
        }));
        Check(server.Connections == 1, "One QUIC connection carries them all: " + server.Connections);

        using (var http = new HttpClient(warp.CreateHandler()))
        {
            using var web = await EchoHttpServer.StartAsync();
            Check(await http.GetStringAsync($"http://127.0.0.1:{web.Port}/", token) == "hola", "HttpClient through the tunnel.");
        }

        // El servidor desaparece y vuelve: la siguiente conexión abre otra sesión sin que nadie lo pida.
        int port = server.Port;
        await server.DisposeAsync();
        server = await FakeWarp.StartAsync(port, serverCertificate, device.ExportSubjectPublicKeyInfo(), echo.Port);
        await using (var stream = await warp.ConnectAsync("192.0.2.1", 443, token))
            await RoundTripAsync(stream, 1000, token);
        Check(server.Connections == 1, "A dead session is replaced.");

        // Sin la clave que dio el registro no se habla con nadie, y un dispositivo ajeno no entra.
        using var other = CreateCertificate("other.test");
        await using (var impostor = new WarpClient(account with { ServerPublicKey = other.PublicKey.ExportSubjectPublicKeyInfo() }, options))
            await ExpectAsync<IOException>(async () => await impostor.ConnectAsync("192.0.2.1", 443, token), "The server key is pinned.");
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await using (var intruder = new WarpClient(account with { PrivateKey = stranger.ExportPkcs8PrivateKey() }, options))
            await ExpectAsync<IOException>(async () => await intruder.ConnectAsync("192.0.2.1", 443, token), "The device authenticates with its own key.");

        await server.DisposeAsync();
        await using (var unreachable = new WarpClient(account, new WarpOptions { Endpoints = options.Endpoints, ConnectTimeout = TimeSpan.FromSeconds(2) }))
            await ExpectAsync<TimeoutException>(async () => await unreachable.ConnectAsync("192.0.2.1", 443, token), "No server means a timeout.");
    }

    // El gancho: un HttpClient corriente, sin saber nada de WARP, sale por el túnel.
    private static async Task TestRoutingAsync()
    {
        if (!WarpClient.IsSupported) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = limit.Token;

        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var serverCertificate = CreateCertificate("warp.test");
        await using var echo = new EchoServer();
        var server = await FakeWarp.StartAsync(0, serverCertificate, device.ExportSubjectPublicKeyInfo(), echo.Port);
        var account = new WarpAccount
        {
            DeviceId = "test", Token = "test", PrivateKey = device.ExportPkcs8PrivateKey(),
            ServerPublicKey = serverCertificate.PublicKey.ExportSubjectPublicKeyInfo()
        };
        await using var warp = new WarpClient(account, new WarpOptions
        {
            Endpoints = [new IPEndPoint(IPAddress.Loopback, server.Port)],
            ConnectTimeout = TimeSpan.FromSeconds(3),
            Resolve = (host, _) => ValueTask.FromResult<IPAddress[]>([host == "blocked.test" ? IPAddress.Parse("192.0.2.66") : IPAddress.Loopback])
        });

        var before = HttpClient.DefaultProxy;
        System.Net.IWebProxy installed;
        using (var web = await EchoHttpServer.StartAsync())
        {
            await using var routing = WarpRouting.Install(warp);
            installed = HttpClient.DefaultProxy;
            await ExpectAsync<InvalidOperationException>(() => Task.FromResult(WarpRouting.Install(warp)), "Only one routing at a time.");

            using var http = new HttpClient();
            Check(await http.GetStringAsync($"http://web.test:{web.Port}/", token) == "hola", "A plain HttpClient goes through the tunnel.");
            Check(server.Authorities.SequenceEqual([$"127.0.0.1:{web.Port}"]), "The request reached WARP: " + string.Join(' ', server.Authorities));

            foreach (string local in new[] { "http://127.0.0.1/", "http://localhost/", "http://192.168.1.4/", "http://10.0.0.1/", "http://100.64.0.1/", "http://[fe80::1]/", "http://router/", "http://nas.local/" })
                Check(installed.IsBypassed(new Uri(local)), "The local network never goes through WARP: " + local);
            Check(!installed.IsBypassed(new Uri("https://example.com/")) && !installed.IsBypassed(new Uri("https://1.1.1.1/")), "Public destinations do.");

            await ExpectAsync<HttpRequestException>(() => http.GetAsync("http://blocked.test/", token), "A refusal by WARP is an error, not a direct connection.");

            using var intruder = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy(routing.ProxyUri) { Credentials = new NetworkCredential("warp", "wrong") } });
            int seen = server.Authorities.Count;
            await ExpectAsync<HttpRequestException>(() => intruder.GetAsync("http://web.test/", token), "The local proxy asks for its password.");
            Check(server.Authorities.Count == seen, "Nothing is opened without it.");
        }
        Check(ReferenceEquals(HttpClient.DefaultProxy, before), "Removing the routing restores the previous proxy.");
        Check(installed.IsBypassed(new Uri("https://example.com/")) == before.IsBypassed(new Uri("https://example.com/")), "Handlers created meanwhile stop using it.");

        // WARP inalcanzable: falla, salvo que se pida seguir en directo.
        await server.DisposeAsync();
        using var listening = new TcpListener(IPAddress.Loopback, 0);
        listening.Start();
        int port = ((IPEndPoint)listening.LocalEndpoint).Port;
        await using var down = new WarpClient(account, new WarpOptions { Endpoints = [new IPEndPoint(IPAddress.Loopback, server.Port)], ConnectTimeout = TimeSpan.FromSeconds(2) });
        await using (var strict = WarpRouting.Install(down))
            await ExpectAsync<TimeoutException>(() => strict.ConnectUpstreamAsync("127.0.0.1", port, token), "By default nothing leaves outside WARP.");
        await using var tolerant = WarpRouting.Install(down, new WarpRoutingOptions { FallbackToDirect = true });
        var (direct, _) = await tolerant.ConnectUpstreamAsync("127.0.0.1", port, token);
        await direct.DisposeAsync();
    }

    /// <summary>Prueba real: `--test-warp-live [--accept-terms]`. Con la cuenta ya guardada sirve durante un bloqueo.</summary>
    public static async Task RunLiveAsync(string[] args)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuicNet", "warp", "device.json");
        if (!File.Exists(path))
        {
            Check(args.Contains("--accept-terms"),
                "No saved WARP device. Pass --accept-terms to register one, which accepts https://www.cloudflare.com/application/terms/");
            using var api = new HttpClient(global::QuicPunch.SecureNetwork.CreateHandler());
            var created = await WarpRegistration.RegisterAsync(api, acceptTermsOfService: true);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, created.ToJson());
            Console.WriteLine("Registered a new device.");
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var account = WarpAccount.FromJson(await File.ReadAllTextAsync(path));
        await using var warp = new WarpClient(account);
        await warp.OpenAsync(limit.Token);
        Console.WriteLine($"Connected to WARP at {warp.Server}.");
        using var http = new HttpClient(warp.CreateHandler()) { Timeout = TimeSpan.FromSeconds(20) };
        string trace = await http.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", limit.Token);
        Check(trace.Contains("warp=on", StringComparison.Ordinal), "Cloudflare does not see the request coming through WARP.");

        // Lo que la aplicación necesita cuando la red bloquea Cloudflare.
        int failed = 0;
        foreach (string relay in new[] { "wss://purplerelay.com", "wss://relay.primal.net", "wss://nostr.oxtr.dev", "wss://offchain.pub", "wss://nostr.bitcoiner.social" })
        {
            try
            {
                using var socket = new ClientWebSocket();
                using var invoker = new HttpMessageInvoker(warp.CreateHandler());
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await socket.ConnectAsync(new Uri(relay), invoker, wait.Token);
                Console.WriteLine($"OK {relay}");
            }
            catch (Exception ex) { failed++; Console.WriteLine($"FAIL {relay}: {ex.GetBaseException().Message}"); }
        }
        using var cdn = await http.GetAsync("https://cdn.gato.ovh/", HttpCompletionOption.ResponseHeadersRead, limit.Token);
        Console.WriteLine($"OK cdn.gato.ovh answered {(int)cdn.StatusCode}");

        // El gancho, con clientes que no saben nada de WARP.
        await using (WarpRouting.Install(warp))
        {
            using var plain = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            Check((await plain.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", limit.Token)).Contains("warp=on", StringComparison.Ordinal),
                "A plain HttpClient does not go through WARP.");
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri("wss://relay.primal.net"), limit.Token);
            Console.WriteLine("OK routing captured HttpClient and ClientWebSocket");
        }
        await CheckLiveUdpAsync(warp, account.Addresses.Length > 1, limit.Token);
        Check(failed == 0, $"{failed} relays did not answer through WARP.");
    }

    private static async Task RoundTripAsync(Stream stream, int size, CancellationToken token)
    {
        byte[] sent = RandomNumberGenerator.GetBytes(size), received = new byte[size];
        var write = stream.WriteAsync(sent, token).AsTask();
        await stream.ReadExactlyAsync(received, token);
        await write;
        Check(sent.AsSpan().SequenceEqual(received), "Data through the tunnel must arrive intact.");
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T ex) { return ex; }
        catch (Exception ex) { throw new InvalidDataException($"{message} Got {ex.GetType().Name}: {ex.Message}", ex); }
        throw new InvalidDataException(message + " Nothing was thrown.");
    }

    private static X509Certificate2 CreateCertificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pfx), null);
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        internal readonly List<(string Method, string? Authorization, string Body)> Requests = [];
        internal bool Failure;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            // La API real rechaza los cuerpos sin longitud.
            Check(request.Content?.Headers.ContentLength > 0, "Requests must declare their length.");
            Requests.Add((request.Method.Method, request.Headers.Authorization?.ToString(), await request.Content!.ReadAsStringAsync(token)));
            if (Failure)
                return new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"success":false,"errors":[{"code":1000,"message":"Invalid registration request"}]}""") };

            using var tunnel = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string pem = tunnel.ExportSubjectPublicKeyInfoPem().Replace("\n", "\\n");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($$$"""{"id":"device","token":"token","config":{"peers":[{"public_key":"{{{pem}}}","endpoint":{"v4":"162.159.198.2:0","v6":"[2606:4700:103::2]:0"}}]}}""")
            };
        }
    }

    // El servidor HTTP/3 es Kestrel: comprueba la librería contra una implementación que no es suya.
    private sealed class FakeWarp : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HashSet<string> connections = [];
        private bool stopped;
        internal readonly List<string> Authorities = [];
        internal int Port { get; private set; }
        internal int Connections { get { lock (connections) return connections.Count; } }

        private FakeWarp(WebApplication app) => this.app = app;

        internal static async Task<FakeWarp> StartAsync(int port, X509Certificate2 certificate, byte[] deviceKey, int echoPort)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.UseQuic();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port, listen =>
            {
                listen.Protocols = HttpProtocols.Http3;
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    ClientCertificateValidation = (client, _, _) => client.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(deviceKey)
                });
            }));
            var app = builder.Build();
            var fake = new FakeWarp(app);
            app.Run(context => fake.ConnectAsync(context, echoPort));
            await app.StartAsync();
            fake.Port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            return fake;
        }

        private async Task ConnectAsync(HttpContext context, int echoPort)
        {
            lock (connections) connections.Add(context.Connection.Id);
            string authority = context.Request.Host.Value ?? "";
            lock (Authorities) Authorities.Add(authority);
            if (context.Request.Method != "CONNECT" || authority.StartsWith("192.0.2.66:", StringComparison.Ordinal))
            {
                context.Response.StatusCode = 403;
                return;
            }

            // Como WARP: un flujo por destino. Aquí cualquier 192.0.2.x es un eco, y 127.0.0.1 es real.
            var target = IPEndPoint.Parse(authority);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, IPAddress.IsLoopback(target.Address) ? target.Port : echoPort, context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            var network = tcp.GetStream();
            await Task.WhenAny(
                CopyAsync(context.Request.Body, network, context.RequestAborted),
                CopyAsync(network, context.Response.Body, context.RequestAborted));
        }

        // Al cerrar un lado se cortan las copias: no es un fallo de la prueba.
        private static async Task CopyAsync(Stream from, Stream to, CancellationToken token)
        {
            try { await from.CopyToAsync(to, token); }
            // Kestrel lanza InvalidOperationException si el flujo HTTP/3 se corta mientras se lee su cuerpo.
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (stopped) return;
            stopped = true;
            using var now = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await app.StopAsync(now.Token);
            await app.DisposeAsync();
        }
    }

    private class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        internal int Port { get; }

        internal EchoServer()
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                            try { await client.GetStream().CopyToAsync(client.GetStream(), stop.Token); }
                            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                    });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
        }
    }

    private sealed class EchoHttpServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        internal int Port { get; private set; }

        internal static Task<EchoHttpServer> StartAsync()
        {
            var server = new EchoHttpServer();
            server.listener.Start();
            server.Port = ((IPEndPoint)server.listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                using var client = await server.listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var request = new StringBuilder();
                byte[] buffer = new byte[1024];
                while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    int read = await stream.ReadAsync(buffer);
                    if (read == 0) return;
                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\nhola"u8.ToArray());
            });
            return Task.FromResult(server);
        }

        public void Dispose() => listener.Stop();
    }
}
