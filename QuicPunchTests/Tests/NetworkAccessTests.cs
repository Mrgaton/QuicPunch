using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using QuicNet.Diagnostics;
using QuicNet.WebUi;
using QuicPunch;
using QuicPunch.Diagnostics;
using Obstacle = QuicPunch.Diagnostics.NetworkObstacle;

namespace QuicPunchTests.Tests;

// Qué se le dice al usuario cuando la red no deja conectar. RunLabAsync usa la red falsa de scripts/test-restricted-net.sh.
internal static class NetworkAccessTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static string Kinds(NetworkEvidence seen) => string.Join(",", NetworkAccess.Evaluate(seen).Select(problem => problem.Kind));

    public static async Task RunAsync()
    {
        var healthy = new NetworkEvidence { TrustedHttps = true, UdpAnswered = true, UdpTested = true };
        Check(Kinds(healthy) == "", "A working network reports nothing");
        Check(Kinds(healthy with { UdpAnswered = false }) == "UdpBlocked", "Working HTTPS without UDP answers means UDP is blocked");
        Check(Kinds(healthy with { UdpAnswered = false, UdpTested = false }) == "", "UDP that was never tested is not blamed");
        Check(Kinds(new() { UdpTested = true }) == "NoInternet", "Total silence is not reported as blocked UDP");
        Check(Kinds(new() { LinkUp = false, UdpTested = true }) == "Offline", "Without a link nothing else is guessed");
        Check(Kinds(new() { TrustedHttps = true, UdpAnswered = true, InspectionIssuer = "Corp CA", Proxy = new("proxy:8080", 407, []) }) == "",
            "Working HTTPS wins over old refusals and unused proxies");
        Check(Kinds(new() { Portal = "login.example", PlainWeb = true, UdpTested = true }) == "CaptivePortal", "A captive portal is the only thing to solve first");
        Check(Kinds(new() { InspectionIssuer = "Corp CA", Proxy = new("proxy:8080", 407, []), UdpTested = true }) == "TlsInspection,UdpBlocked",
            "Inspection and blocked UDP are both reported");
        Check(Kinds(new() { Proxy = new("proxy:8080", 407, ["NTLM"]), UdpTested = true }) == "ProxyAuthentication,UdpBlocked" &&
            Kinds(new() { Proxy = new("proxy:8080", 403, []) }) == "ProxyDenied" && Kinds(new() { Proxy = new("proxy:8080", 0, []) }) == "Proxy",
            "Every proxy answer has its own explanation");
        Check(Kinds(new() { OtherHttps = true }) == "DnsBlocked" && Kinds(new() { PlainWeb = true }) == "HttpsBlocked", "Blocked encrypted DNS differs from blocked HTTPS");

        VerifyCertificates();
        var none = Array.Empty<string>().ToLookup(value => value, value => value);
        ILookup<string, string> Location(string url) => new[] { url }.ToLookup(_ => "location", value => value);
        Check(SecureNetwork.PortalOf(301, Location("https://1.1.1.1/")) == null && SecureNetwork.PortalOf(200, none) == null &&
            SecureNetwork.PortalOf(302, Location("/relative")) == null, "The genuine redirect is not a captive portal");
        Check(SecureNetwork.PortalOf(302, Location("http://login.hotel.example/?u=1")) == "login.hotel.example" && SecureNetwork.PortalOf(511, none) == "",
            "A redirect elsewhere or status 511 is a captive portal");
        Check(SecureNetwork.PortalOf(302, Location("//login.hotel.example/x")) == "login.hotel.example" && SecureNetwork.PortalOf(511, Location("/login")) == "" &&
            SecureNetwork.PortalOf(302, Location("file:///etc/passwd")) == null, "Relative and non-web redirects mean the same on every system");

        await VerifyProxyAsync();
        await VerifyTorOnlyAsync();
        VerifyAdvice();
    }

    private static void VerifyCertificates()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        X509Certificate2 Certificate(bool withScts)
        {
            var request = new CertificateRequest("CN=dns.google", key, HashAlgorithmName.SHA256);
            if (withScts) request.CertificateExtensions.Add(new X509Extension("1.3.6.1.4.1.11129.2.4.2", [4, 0], false));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-9), DateTimeOffset.UtcNow.AddDays(-1));
        }
        using var forged = Certificate(false);
        using var expired = Certificate(true);
        using var chain = new X509Chain { ChainPolicy = { RevocationMode = X509RevocationMode.NoCheck, TrustMode = X509ChainTrustMode.CustomRootTrust } };
        chain.ChainPolicy.CustomTrustStore.Add(expired);
        chain.Build(expired);
        Check(SecureNetwork.Classify(forged, null, SslPolicyErrors.None) == SecureNetwork.Refusal.Inspected &&
            SecureNetwork.Classify(forged, null, SslPolicyErrors.RemoteCertificateChainErrors) == SecureNetwork.Refusal.Inspected,
            "A certificate signed on the fly is inspection, whether or not its CA is trusted");
        Check(SecureNetwork.Classify(forged, null, SslPolicyErrors.RemoteCertificateNameMismatch) == SecureNetwork.Refusal.Replaced, "Another site's certificate is a replacement");
        Check(SecureNetwork.Classify(expired, chain, SslPolicyErrors.RemoteCertificateChainErrors) == SecureNetwork.Refusal.Clock &&
            SecureNetwork.Classify(expired, null, SslPolicyErrors.RemoteCertificateChainErrors) == null, "A public certificate outside its dates points to the clock");
    }

    private static async Task VerifyProxyAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new Uri($"http://user:secret@{listener.LocalEndpoint}/");
        var serving = ServeHttpAsync(listener, "407 Proxy Authentication Required", "Proxy-Authenticate: Negotiate\r\nProxy-Authenticate: NTLM\r\nProxy-Authenticate: <b>x</b>\r\n", limit.Token);
        var answer = await SecureNetwork.AskProxyAsync(proxy, limit.Token);
        string request = await serving;
        Check(answer is { Status: 407 } && answer.Schemes.SequenceEqual(["Negotiate", "NTLM"]), "The proxy's authentication methods are read and cleaned");
        Check(request.StartsWith("CONNECT ") && !request.Contains("Authorization") && !answer!.Address.Contains("secret"), "The check never sends or shows proxy credentials");
        listener.Stop();
        Check(await SecureNetwork.AskProxyAsync(proxy, limit.Token) is { Status: 0 }, "A silent proxy is still reported as configured");
    }

    private static async Task<string> ServeHttpAsync(TcpListener listener, string status, string headers, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        byte[] buffer = new byte[4096];
        int read = await stream.ReadAsync(buffer, token);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{headers}Content-Length: 0\r\nConnection: close\r\n\r\n"), token);
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private static async Task VerifyTorOnlyAsync()
    {
        var owner = new object();
        SecureNetwork.SetEgress(owner, () => 0);
        try
        {
            await SecureNetwork.InspectAccessAsync(false, default);
            throw new Exception("The network was checked in Tor-only mode");
        }
        catch (InvalidOperationException) { Console.WriteLine("PASS Tor-only mode forbids every direct check"); }
        finally { SecureNetwork.SetEgress(owner, null); }
    }

    private static void VerifyAdvice()
    {
        var advice = Enum.GetValues<Obstacle>().Select(kind => NetworkAdvisor.Explain(new NetworkProblem(kind, "detalle.example"))).ToArray();
        Check(advice.Select(item => item.Code).Distinct().Count() == advice.Length && advice.Select(item => item.Title).Distinct().Count() == advice.Length &&
            advice.All(item => item.Why.Length > 0 && item.Action.Length > 0), "Every obstacle has its own title, reason and action");
        string json = JsonSerializer.Serialize(advice, WebUiContext.JsonOptions);
        Check(json.Contains("\"code\":\"udp-blocked\"") && json.Contains("\"action\""), "The advice contract is serializable");
    }

    // Una red falsa completa en su propio espacio de red: todas las direcciones públicas llegan a este proceso.
    public static async Task RunLabAsync(string[] args)
    {
        string folder = args[1], scenario = args[2], authority = Path.Combine(folder, "ca.pem");
        if (scenario == "prepare")
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Contoso Inspection CA", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllText(authority, root.ExportCertificatePem());
            File.WriteAllText(authority + ".key", key.ExportPkcs8PrivateKeyPem());
            return;
        }

        if (scenario == "here") { await RunHereAsync(folder); return; }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        int accepted = 0;
        void Listen(int port, Func<Stream, CancellationToken, Task> serve)
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (!limit.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(limit.Token);
                    Interlocked.Increment(ref accepted);
                    _ = Task.Run(async () => { using (client) try { await serve(client.GetStream(), limit.Token); } catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException) { } });
                }
            });
        }
        async Task Http(Stream stream, string head, CancellationToken token)
        {
            await stream.ReadExactlyAsync(new byte[4], token);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {head}\r\nContent-Length: 0\r\n\r\n"), token);
            await Task.Delay(200, token);
        }
        async Task Tls(Stream stream, string? fixedName, CancellationToken token)
        {
            using var root = X509Certificate2.CreateFromPemFile(authority, authority + ".key");
            var secure = new SslStream(stream);
            await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, name) =>
                {
                    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    var request = new CertificateRequest("CN=" + (fixedName ?? name), key, HashAlgorithmName.SHA256);
                    var names = new SubjectAlternativeNameBuilder();
                    names.AddDnsName(fixedName ?? name!);
                    request.CertificateExtensions.Add(names.Build());
                    using var issued = request.Create(root, root.NotBefore, root.NotAfter, RandomNumberGenerator.GetBytes(8));
                    return issued.CopyWithPrivateKey(key);
                }
            }, token);
        }

        const string genuine = "301 Moved Permanently\r\nLocation: https://1.1.1.1/";
        if (scenario is not ("offline" or "no-internet")) StartDns(limit.Token);
        switch (scenario)
        {
            case "portal": Listen(80, (s, t) => Http(s, "302 Found\r\nLocation: http://login.hotel.example/", t)); break;
            case "inspection" or "inspection-untrusted" or "tor-only": Listen(80, (s, t) => Http(s, genuine, t)); Listen(443, (s, t) => Tls(s, null, t)); break;
            case "replaced": Listen(443, (s, t) => Tls(s, "blocked.example", t)); break;
            case "dns-blocked": Listen(80, (s, t) => Http(s, genuine, t)); Listen(443, (s, t) => Tls(s, null, t)); break;
            case "https-blocked": Listen(80, (s, t) => Http(s, genuine, t)); break;
            case "tls-reset": Listen(80, (s, t) => Http(s, genuine, t)); Listen(443, (_, t) => Task.Delay(100, t)); break;
            case "proxy": Listen(3128, (s, t) => Http(s, "200 Connection established", t)); break;
            case "proxy-auth": Listen(3128, (s, t) => Http(s, "407 Proxy Authentication Required\r\nProxy-Authenticate: Negotiate\r\nProxy-Authenticate: NTLM", t)); break;
            case "proxy-denied": Listen(3128, (s, t) => Http(s, "403 Forbidden", t)); break;
        }

        if (scenario == "tor-only")
        {
            SecureNetwork.SetEgress(scenario, () => 0);
            try { await SecureNetwork.InspectAccessAsync(false, limit.Token); throw new Exception("Checked in Tor-only mode"); }
            catch (InvalidOperationException) { }
            await Task.Delay(500);
            Check(accepted == 0, "tor-only: no connection left the application");
            return;
        }

        var (expected, detail) = scenario switch
        {
            "offline" => (Obstacle.Offline, null),
            "no-internet" => (Obstacle.NoInternet, null),
            "portal" => (Obstacle.CaptivePortal, "login.hotel.example"),
            "inspection" or "inspection-untrusted" => (Obstacle.TlsInspection, "Contoso Inspection CA"),
            "replaced" => (Obstacle.ServersReplaced, null),
            "dns-blocked" => (Obstacle.DnsBlocked, null),
            "https-blocked" or "tls-reset" => (Obstacle.HttpsBlocked, null),
            "proxy" => (Obstacle.Proxy, "proxy.corp.example:3128"),
            "proxy-auth" => (Obstacle.ProxyAuthentication, "proxy.corp.example:3128 (Negotiate, NTLM)"),
            "proxy-denied" => (Obstacle.ProxyDenied, (string?)"proxy.corp.example:3128"),
            _ => throw new ArgumentException("Unknown scenario " + scenario)
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var found = NetworkAccess.Evaluate(await SecureNetwork.InspectAccessAsync(false, limit.Token));
        clock.Stop();
        string result = string.Join("; ", found.Select(problem => $"{problem.Kind} {problem.Detail}"));
        Check(found.Length > 0 && found[0].Kind == expected && found[0].Detail == detail && clock.Elapsed < TimeSpan.FromSeconds(8),
            $"{scenario}: {result} in {clock.Elapsed.TotalSeconds:0.0} s");
    }

    // En la red real de este equipo: sin falsas alarmas y, con servidores STUN que no existen, UDP mudo.
    private static async Task RunHereAsync(string folder)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var seen = await SecureNetwork.InspectAccessAsync(false, default);
        Check(seen.TrustedHttps, $"here: encrypted DNS answered in {clock.ElapsedMilliseconds} ms ({Kinds(seen)})");

        await using var node = new global::QuicPunch.QuicPunch(appDataPath: Path.Combine(folder, "node"))
        {
            EnableUpnp = false, RunNostrMailbox = false, LocalNetworkAccessAllowed = () => false,
            StunServerEndpoints = [new IPEndPoint(IPAddress.Parse("192.0.2.1"), 3478)]
        };
        node.Discovery.WanNostrDiscoveryEnabled = false;
        int changes = 0;
        node.NetworkAccessChanged += () => Interlocked.Increment(ref changes);
        await node.StartAsync();
        Check(node.ReadNetworkAccess().Length == 0, "here: nothing is reported before checking");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var found = await node.RefreshNetworkAccessAsync(limit.Token);
        Check(found is [{ Kind: Obstacle.UdpBlocked }] && changes == 1, "here: a node whose STUN servers never answer reports blocked UDP once: " + string.Join(",", found.Select(p => p.Kind)));
        node.WanEnabled = false;
        Check(node.ReadNetworkAccess().Length == 0 && (await node.RefreshNetworkAccessAsync(limit.Token)).Length == 0, "here: Tor-only mode reports and checks nothing");
        node.WanEnabled = true;
        _ = node.NotifyNetworkChangedAsync();
        Check(node.ReadNetworkAccess().Length == 0, "here: another network starts from scratch");
    }

    // El DNS de la red: los nombres públicos van a una dirección que no es la de ningún servidor DoH.
    private static void StartDns(CancellationToken token)
    {
        var server = new UdpClient(new IPEndPoint(IPAddress.Any, 53));
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                var query = await server.ReceiveAsync(token);
                byte[] asked = query.Buffer;
                int end = 12;
                while (asked[end] != 0) end += asked[end] + 1;
                bool ipv4 = asked[end + 2] == 1;
                byte[] reply = [.. asked[..(end + 5)], .. ipv4 ? new byte[] { 192, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 203, 0, 113, 9 } : []];
                (reply[2], reply[3], reply[7], reply[9], reply[11]) = (0x81, 0x80, (byte)(ipv4 ? 1 : 0), 0, 0);
                await server.SendAsync(reply, query.RemoteEndPoint, token);
            }
        });
    }
}
