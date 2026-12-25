// Lo que necesita un relé para alojarse: configuración, certificado automático, puerto del router, proxy delante y descarga de
// versiones, contra servidores de mentira en este equipo. scripts/test-relay-hosting.sh repite lo mismo con programas reales.
using System.Buffers.Text;
using System.Formats.Asn1;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using QuicNet.Relay;
using QuicPunchTests.Fixtures;

namespace QuicPunchTests.Tests;

internal static class RelayHostingTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        Options();
        Addresses();
        await Task.WhenAll(CertificateAsync(token), OwnCertificateAsync(token), RouterAsync(token), ProxyAsync(token), DownloadAsync(token));
    }

    private static string Folder() => Directory.CreateTempSubdirectory("quicnet-relay-test-").FullName;

    private static void Options()
    {
        string folder = Folder(), path = Path.Combine(folder, "relay.json");
        File.WriteAllText(path, """{ "contact": "file", "limits": { "totalMbps": 5, "monthlyGigabytes": 7 } }""");
        RelayOptions Load(params (string Name, string Value)[] variables) => RelayOptions.Load(null, name => variables.FirstOrDefault(item => item.Name == name).Value);
        var options = Load(("RELAY_CONFIG", path), ("RELAY_TOTAL_MBPS", "2.5"), ("RELAY_DOMAIN", "auto"), ("RELAY_ACCESS_KEY", ""));
        Check(options is { Contact: "file", Domain: "auto", Limits: { TotalMbps: 2.5, MonthlyGigabytes: 7 }, Port: null, AccessKey: "" }, "Variables override the file, and empty ones do not");
        bool Rejected(params (string, string)[] variables) { try { Load(variables); return false; } catch (InvalidDataException) { return true; } }
        Check(Rejected(("RELAY_PORT", "443x")) && Rejected(("RELAY_PORT", "70000")) && Rejected(("RELAY_DOMAIN", "https://relay.example.org")) && Rejected(("RELAY_OPEN_PORT", "maybe")) &&
            Rejected(("RELAY_TOTAL_MBPS", "-1")) && Rejected(("RELAY_DOMAIN", "a.example"), ("RELAY_CERTIFICATE", "x.pem")), "Invalid settings are explained instead of ignored");
        Check(Rejected(("RELAY_HTTP", "true")) && Rejected(("RELAY_HTTP", "true"), ("RELAY_TRUSTED_PROXIES", "nginx")) && !Rejected(("RELAY_HTTP", "true"), ("RELAY_TRUSTED_PROXIES", "10.0.0.0/8, ::1")),
            "Plain HTTP requires saying which proxy to trust");
        Directory.Delete(folder, true);
        string merged = RelayService.Merge("# Note\n#RELAY_DOMAIN=auto\nRELAY_PORT=1\nOTHER=x\nRELAY_PORT=2\n", new Dictionary<string, string> { ["RELAY_PORT"] = "3", ["RELAY_DOMAIN"] = "a.example", ["RELAY_CONTACT"] = "me" });
        Check(merged == "# Note\nRELAY_DOMAIN=\"a.example\"\nRELAY_PORT=\"3\"\nOTHER=x\nRELAY_CONTACT=\"me\"\n", "Installing again changes only the settings given");
    }

    private static void Addresses()
    {
        string[] inside = ["10.1.2.3", "172.31.0.1", "192.168.1.1", "100.64.0.1", "100.127.9.9", "169.254.1.1", "127.0.0.1", "198.18.0.1", "::1", "fe80::1", "fd00::1", "::ffff:10.0.0.1", "0.0.0.0", "224.0.0.1"];
        string[] outside = ["1.1.1.1", "100.128.0.1", "172.32.0.1", "192.169.0.1", "198.51.100.1", "198.20.0.1", "2001:db8::1", "::ffff:8.8.8.8"];
        Check(inside.All(text => !RelayHost.IsPublic(IPAddress.Parse(text))) && outside.All(text => RelayHost.IsPublic(IPAddress.Parse(text))), "Internal and shared (CGNAT) addresses are told apart from public ones");
    }

    // Windows solo envía el intermedio si conoce la raíz, que aquí es inventada.
    private static bool Complete(int sent) => sent >= 1 || OperatingSystem.IsWindows();

    // En Windows, .NET guarda los intermedios en el almacén del usuario: se quita el de la prueba.
    private static void Forget(X509Certificate2 intermediate)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser, OpenFlags.ReadWrite);
        store.Remove(intermediate);
    }

    private static CertificateRequest Authority(string name, ECDsa key)
    {
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request;
    }

    private static async Task<(X509Certificate2 Leaf, int Sent)> SeenAsync(int port, CancellationToken token, string? protocol = null)
    {
        X509Certificate2? leaf = null;
        int sent = 0;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, token);
        await using var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "relay.test",
            ApplicationProtocols = protocol == null ? null : [new(protocol)],
            RemoteCertificateValidationCallback = (_, certificate, chain, _) => { leaf = new X509Certificate2(certificate!); sent = chain!.ChainPolicy.ExtraStore.Count; return true; }
        }, token);
        if (protocol != null && tls.NegotiatedApplicationProtocol != new SslApplicationProtocol(protocol)) throw new Exception("The protocol was not negotiated.");
        return (leaf!, sent);
    }

    // Una autoridad mínima que comprueba de verdad las firmas y se conecta al relé como haría Let's Encrypt.
    private static async Task CertificateAsync(CancellationToken token)
    {
        string folder = Folder();
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var middleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        using var root = Authority("Test root", rootKey).CreateSelfSigned(now.AddDays(-2), now.AddDays(100));
        using var middle = Authority("Test intermediate", middleKey).Create(root, now.AddDays(-2), now.AddDays(90), [1, 2]);
        int relayPort = 0, orders = 0, badNonces = 0;
        string ordinary = "", accountKey = "", problem = "";
        JsonObject? jwk = null;
        byte[] issued = [];
        var nonces = new HashSet<string>();
        await using var acme = await WebAsync(async (context, address) =>
        {
            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
            lock (nonces) nonces.Add(nonce);
            context.Response.Headers["Replay-Nonce"] = nonce;
            string path = context.Request.Path.Value!;
            if (path == "/directory") return new JsonObject { ["newNonce"] = address + "nonce", ["newAccount"] = address + "account", ["newOrder"] = address + "order" };
            if (path == "/nonce") return null;
            var message = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync(token))!;
            string head = message["protected"]!.GetValue<string>(), body = message["payload"]!.GetValue<string>();
            var header = JsonNode.Parse(Base64Url.DecodeFromChars(head))!;
            jwk ??= header["jwk"]!.DeepClone().AsObject();
            using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = Base64Url.DecodeFromChars(jwk["x"]!.GetValue<string>()), Y = Base64Url.DecodeFromChars(jwk["y"]!.GetValue<string>()) } });
            if (!key.VerifyData(Encoding.ASCII.GetBytes($"{head}.{body}"), Base64Url.DecodeFromChars(message["signature"]!.GetValue<string>()), HashAlgorithmName.SHA256) ||
                header["url"]!.GetValue<string>() != address + path[1..]) problem = "bad signature or url at " + path;
            bool known;
            lock (nonces) known = nonces.Remove(header["nonce"]!.GetValue<string>());
            if (!known) problem = "reused nonce at " + path;
            if (path == "/order" && badNonces++ == 0) { context.Response.StatusCode = 400; return new JsonObject { ["type"] = "urn:ietf:params:acme:error:badNonce" }; }
            context.Response.Headers.Location = address + (path == "/account" ? "accounts/1" : "orders/1");
            switch (path)
            {
                case "/account": accountKey = jwk["x"]!.GetValue<string>(); return new JsonObject { ["status"] = "valid" };
                case "/order" or "/orders/1":
                    if (path == "/order") { orders++; issued = []; }
                    if (orders == 1) { context.Response.StatusCode = 403; return new JsonObject { ["detail"] = "Not this time" }; }
                    return new JsonObject { ["status"] = issued.Length > 0 ? "valid" : "pending", ["authorizations"] = new JsonArray(address + "authorization"), ["finalize"] = address + "finalize", ["certificate"] = address + "certificate" };
                case "/authorization": return new JsonObject { ["status"] = ordinary == "" ? "pending" : "valid", ["challenges"] = new JsonArray(new JsonObject { ["type"] = "http-01" }, new JsonObject { ["type"] = "tls-alpn-01", ["url"] = address + "challenge", ["token"] = "proof" }) };
                case "/challenge":
                    var (challenge, _) = await SeenAsync(relayPort, token, "acme-tls/1");
                    string thumbprint = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes($$"""{"crv":"P-256","kty":"EC","x":"{{jwk["x"]}}","y":"{{jwk["y"]}}"}""")));
                    var extension = challenge.Extensions["1.3.6.1.5.5.7.1.31"];
                    if (extension is not { Critical: true } || !AsnDecoder.ReadOctetString(extension.RawData, AsnEncodingRules.DER, out _).AsSpan().SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes("proof." + thumbprint))) || !challenge.MatchesHostname("relay.test"))
                        problem = "wrong challenge certificate";
                    ordinary = (await SeenAsync(relayPort, token)).Leaf.Subject;
                    return new JsonObject { ["status"] = "processing" };
                case "/finalize":
                    byte[] csr = Base64Url.DecodeFromChars(JsonNode.Parse(Base64Url.DecodeFromChars(body))!["csr"]!.GetValue<string>());
                    var request = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
                    issued = request.Create(middle.SubjectName, X509SignatureGenerator.CreateForECDsa(middleKey), now.AddDays(-1), now.AddDays(60), [3, 4]).RawData;
                    return new JsonObject { ["status"] = "processing" };
                default:
                    using (var leaf = X509CertificateLoader.LoadCertificate(issued)) await context.Response.WriteAsync(leaf.ExportCertificatePem() + "\n" + middle.ExportCertificatePem() + "\n", token);
                    return null;
            }
        });

        var options = new RelayOptions { Address = "127.0.0.1", Port = 0, AdminPort = 0, Domain = "relay.test", AcmeDirectory = acme.Address + "directory", DataDirectory = folder };
        await using (var certificates = new RelayCertificates(options))
        await using (var server = new RelayServer(options, RelayIdentity.Create(), certificates))
        {
            await server.StartAsync(token);
            relayPort = server.Port;
            certificates.Start(() => null, _ => { });
            await UntilAsync(() => certificates.Problem != null, token);
            Check(certificates.Problem!.Contains("Not this time") && certificates.Problem.Contains("443"), "If the authority refuses, the relay keeps working and says why");
        }
        var obtained = new TaskCompletionSource();
        await using (var certificates = new RelayCertificates(options))
        await using (var server = new RelayServer(options, RelayIdentity.Create(), certificates))
        {
            await server.StartAsync(token);
            relayPort = server.Port;
            certificates.Start(() => null, _ => obtained.TrySetResult());
            await obtained.Task.WaitAsync(token);
            var (leaf, sent) = await SeenAsync(relayPort, token);
            Check(problem == "", "Requests to the authority are signed and the proof is correct " + problem);
            Check(ordinary == "CN=localhost", "Visitors are served normally while the authority checks the port");
            Check(leaf.Issuer == middle.Subject && leaf.MatchesHostname("relay.test") && Complete(sent), "The new certificate is used without restarting, with its intermediate");
        }
        string firstKey = accountKey;
        await using (var certificates = new RelayCertificates(options))
        {
            certificates.Start(() => null, _ => { });
            await Task.Delay(300, token);
            Check(certificates.Description.Contains("relay.test") && orders == 2 && firstKey == accountKey, "After a restart the saved certificate is used without asking for another");
        }
        var other = options with { Domain = "auto" };
        await using (var certificates = new RelayCertificates(other))
        {
            certificates.Start(() => null, _ => { });
            await UntilAsync(() => certificates.Problem != null, token);
            Check(certificates.Problem!.Contains("public address") && orders == 2, "Without a known public address, \"auto\" explains it and requests nothing");
        }
        Forget(middle);
        Directory.Delete(folder, true);
    }

    private static async Task UntilAsync(Func<bool> ready, CancellationToken token) { while (!ready()) await Task.Delay(20, token); }

    private static async Task OwnCertificateAsync(CancellationToken token)
    {
        string folder = Folder(), chain = Path.Combine(folder, "chain.pem"), key = Path.Combine(folder, "key.pem");
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var middleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var from = DateTimeOffset.UtcNow.AddHours(-1);
        using var root = Authority("Test root", rootKey).CreateSelfSigned(from, from.AddDays(50));
        using var middle = Authority("Test intermediate", middleKey).Create(root, from, from.AddDays(45), [8]);
        using var leaf = new CertificateRequest("CN=own.test", leafKey, HashAlgorithmName.SHA256).Create(middle.SubjectName, X509SignatureGenerator.CreateForECDsa(middleKey), from, from.AddDays(40), [9]);
        await File.WriteAllTextAsync(chain, leaf.ExportCertificatePem() + "\n" + middle.ExportCertificatePem(), token);
        await File.WriteAllTextAsync(key, leafKey.ExportPkcs8PrivateKeyPem(), token);
        await using var lab = await RelayLab.StartAsync(new() { AdminPort = 0, Certificate = chain, CertificateKey = key });
        var (seen, sent) = await SeenAsync(lab.Server.Port, token);
        Check(seen.Subject == "CN=own.test" && Complete(sent), "Your own PEM certificate is sent with its whole chain");
        Forget(middle);
        Directory.Delete(folder, true);
    }

    private static async Task RouterAsync(CancellationToken token)
    {
        string owner = "", refusal = "";
        var calls = new List<string>();
        string external = "203.0.113.7";
        await using var router = await WebAsync(async (context, _) =>
        {
            context.Response.ContentType = "text/xml";
            if (context.Request.Method == "GET")
            {
                await context.Response.WriteAsync("""<?xml version="1.0"?><root xmlns="urn:schemas-upnp-org:device-1-0"><device><deviceList><device><serviceList><service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>/control</controlURL></service></serviceList></device></deviceList></device></root>""", token);
                return null;
            }
            string action = context.Request.Headers["SOAPAction"].ToString().Split('#')[1].Trim('"'), body = await new StreamReader(context.Request.Body).ReadToEndAsync(token);
            lock (calls) calls.Add(action + (body.Contains("<NewLeaseDuration>0<") ? " permanent" : "") + (body.Contains("<NewInternalPort>7443<") ? " 7443" : ""));
            string? error = action == "GetSpecificPortMappingEntry" && owner == "" ? "714" : action == "AddPortMapping" && refusal != "" && !(refusal == "725" && body.Contains("<NewLeaseDuration>0<")) ? refusal : null;
            if (error != null) context.Response.StatusCode = 500;
            await context.Response.WriteAsync(error != null
                ? $"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><s:Fault><detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>{error}</errorCode><errorDescription>No</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>"
                : $"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><r><NewInternalClient>{owner}</NewInternalClient><NewEnabled>1</NewEnabled><NewExternalIPAddress>{external}</NewExternalIPAddress></r></s:Body></s:Envelope>", token);
            return null;
        });
        using var ssdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        string[] locations = ["http://198.51.100.9/elsewhere.xml", "file:///etc/passwd", router.Address + "description.xml"];
        var answering = Task.Run(async () =>
        {
            var asked = await ssdp.ReceiveAsync(token);
            foreach (string location in locations) await ssdp.SendAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nST: x\r\nLOCATION: {location}\r\n\r\n"), asked.RemoteEndPoint, token);
        }, token);
        using var found = await RouterPort.FindAsync(IPAddress.Loopback, token, (IPEndPoint)ssdp.Client.LocalEndPoint!);
        await answering;
        Check(found != null && found.Router.Equals(IPAddress.Loopback), "The router is found, ignoring answers that point to other computers");
        Check(await found!.OpenAsync(443, 7443, token) == null && calls.Contains("AddPortMapping 7443"), "The router's port 443 is sent to the relay");
        Check((await found.ExternalAddressAsync(token))!.ToString() == external, "The router tells its public address");
        refusal = "725";
        Check(await found.OpenAsync(443, 7443, token) == null && calls.Contains("AddPortMapping permanent 7443"), "Routers that only allow permanent rules also work");
        refusal = "718";
        Check((await found.OpenAsync(443, 7443, token))!.Contains("718"), "A refusal is reported");
        (refusal, owner) = ("", "192.168.1.50");
        calls.Clear();
        Check((await found.OpenAsync(443, 7443, token))!.Contains(owner) && !calls.Exists(call => call.StartsWith("Add")), "A port that belongs to another device is not taken from it");
        owner = "127.0.0.1";
        Check(await found.OpenAsync(443, 7443, token) == null, "Its own rule is renewed");
        await found.CloseAsync(443);
        Check(calls[^1] == "DeletePortMapping", "The port is given back when closing");
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Check(await RouterPort.FindAsync(IPAddress.Loopback, token, (IPEndPoint)silent.Client.LocalEndPoint!) == null, "Without an answer it goes on in a few seconds");
    }

    private sealed class Forwarded(string header) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { request.Headers.Add("X-Forwarded-For", header); return base.SendAsync(request, token); }
    }

    private static async Task ProxyAsync(CancellationToken token)
    {
        async Task<IPAddress?> SeenAsync(RelayOptions options, string header, bool tls)
        {
            await using var lab = await RelayLab.StartAsync(options with { AdminPort = 0 });
            var handler = new Forwarded(header);
            ((SocketsHttpHandler)handler.InnerHandler!).SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            using var http = new HttpMessageInvoker(handler);
            await using var client = await RelayClient.ConnectAsync(new(new Uri($"{(tls ? "https" : "http")}://127.0.0.1:{lab.Server.Port}/"), lab.Server.Identity.Id), http, null, token);
            return client.Welcome.Observed;
        }
        var proxied = new RelayOptions { Http = true, TrustedProxies = ["127.0.0.1", "10.0.0.0/8"] };
        Check((await SeenAsync(proxied, "6.6.6.6, 203.0.113.9, 10.1.1.1", tls: false))!.ToString() == "203.0.113.9", "Behind a proxy the real visitor is used, not what the visitor claims");
        Check((await SeenAsync(new(), "203.0.113.9", tls: true))!.ToString() == "127.0.0.1", "Without a proxy the header is ignored");
        await using var strict = await RelayLab.StartAsync(proxied with { AdminPort = 0, TrustedProxies = ["10.0.0.0/8"] });
        using var plain = new HttpClient();
        Check((await plain.GetAsync($"http://127.0.0.1:{strict.Server.Port}/", token)).StatusCode == HttpStatusCode.Forbidden, "Only the proxy can use the port without TLS");
    }

    private static async Task DownloadAsync(CancellationToken token)
    {
        byte[] program = RandomNumberGenerator.GetBytes(200_000);
        byte[] Layer(string name, byte[] content)
        {
            using var data = new MemoryStream();
            using (var zip = new GZipStream(data, CompressionLevel.Fastest, true)) using (var tar = new TarWriter(zip)) tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) });
            return data.ToArray();
        }
        string Digest(byte[] data) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(data));
        byte[] first = Layer("quicnet-relay", program), second = Layer("data/readme", [1]);
        byte[] manifest = Encoding.UTF8.GetBytes(new JsonObject { ["layers"] = new JsonArray(new JsonObject { ["digest"] = Digest(first) }, new JsonObject { ["digest"] = Digest(second) }) }.ToJsonString());
        JsonObject Platform(string cpu, string digest) => new() { ["digest"] = digest, ["platform"] = new JsonObject { ["os"] = "linux", ["architecture"] = cpu } };
        string own = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "amd64";
        byte[] index = Encoding.UTF8.GetBytes(new JsonObject { ["manifests"] = new JsonArray(Platform("other", Digest(second)), Platform(own, Digest(manifest))) }.ToJsonString());
        bool damaged = false;
        await using var registry = await WebAsync(async (context, _) =>
        {
            string path = context.Request.Path.Value!;
            byte[]? data = path.EndsWith("/manifests/latest") ? index : new[] { first, second, manifest }.FirstOrDefault(item => path.EndsWith(Digest(item)));
            if (data == null) { context.Response.StatusCode = 404; return null; }
            if (damaged && data == first) data = [.. data[..^1], (byte)(data[^1] ^ 1)];
            await context.Response.Body.WriteAsync(data, token);
            return null;
        });
        string image = new Uri(registry.Address).Authority + "/someone/relay:latest";
        var (digest, received) = await new RelayUpdate(image).DownloadAsync(null, token);
        Check(digest == Digest(index) && received.AsSpan().SequenceEqual(program), "The program for this computer is taken from the published image");
        Check((await new RelayUpdate(image).DownloadAsync(digest, token)).Program == null, "The same version is not downloaded twice");
        damaged = true;
        try { await new RelayUpdate(image).DownloadAsync(null, token); Check(false, "Altered download"); }
        catch (IOException e) { Check(e.Message.Contains("altered"), "An altered download is refused"); }
    }

    private sealed record Web(Microsoft.AspNetCore.Builder.WebApplication App, string Address) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { await App.StopAsync(); await App.DisposeAsync(); }
    }

    private static async Task<Web> WebAsync(Func<HttpContext, string, Task<JsonNode?>> answer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        string address = "";
        app.Run(async context => { if (await answer(context, address) is { } body) { context.Response.ContentType = "application/json"; await context.Response.WriteAsync(body.ToJsonString()); } });
        await app.StartAsync();
        address = app.Urls.First().TrimEnd('/') + "/";
        return new(app, address);
    }
}
