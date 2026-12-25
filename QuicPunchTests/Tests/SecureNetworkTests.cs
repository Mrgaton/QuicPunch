using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using QuicPunch;

namespace QuicPunchTests.Tests;

internal static class SecureNetworkTests
{
    internal static async Task RunAsync()
    {
        static void Check(bool success, string message)
        {
            if (!success) throw new InvalidOperationException(message);
        }

        Check(CertificateTransparencyLog.BundledLogCount > 2, "Signed CT list unavailable");
        Check(!CertificateTransparencyLog.VerifyGoogleLogListSignature([1], new byte[512]), "Invalid CT signature accepted");
        CertificateTransparencyLog.StateInfo frozen = new("2026-11-13T17:30:00Z");
        ulong frozenAt = (ulong)DateTimeOffset.Parse(frozen.Timestamp!).ToUnixTimeMilliseconds();
        foreach (CertificateTransparencyLog.State state in new CertificateTransparencyLog.State[] { new(null, frozen, null, null, null, null), new(null, null, frozen, null, null, null) })
            Check(CertificateTransparencyLog.IsAcceptedLogState(state, frozenAt - 1) && !CertificateTransparencyLog.IsAcceptedLogState(state, frozenAt + 1),
                "A frozen CT log vouches only for what it signed before freezing");
        Check(!CertificateTransparencyLog.IsAcceptedLogState(new(null, null, null, null, null, frozen), frozenAt - 1), "Rejected CT log accepted");
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=example.com", key, HashAlgorithmName.SHA256);
        using var leaf = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(leaf);
        Check(chain.Build(leaf), "Local test CA unavailable");
        Check(!CertificateTransparencyLog.Verify(chain, leaf, chain, SslPolicyErrors.None), "Unlogged certificate accepted");

        byte[] response = [.. DnsMessage.Query("example.org", 1),
            192, 12, 0, 5, 0, 1, 0, 0, 0, 30, 0, 4, 1, 97, 192, 12,
            1, 97, 192, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 1];
        response[2] = 129;
        response[7] = 2;
        var answer = DnsMessage.Parse(response, "example.org", 1);
        Check(answer.Ttl == 30 && answer.Addresses.Single().Equals(IPAddress.Parse("192.0.2.1")), "Invalid CNAME result");
        for (int length = 0; length < response.Length; length++)
        {
            try
            {
                DnsMessage.Parse(response[..length], "example.org", 1);
                throw new InvalidOperationException("Accepted truncated DNS packet");
            }
            catch (InvalidDataException) { }
        }

        foreach (string name in new[] { "example.onion", "printer.local", "intranet" })
        {
            try
            {
                await SecureNetwork.ResolveAsync(name);
                throw new InvalidOperationException("Private name accepted");
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.HostNotFound) { }
        }

        var attempts = new List<int>();
        var fallback = await SecureNetwork.QueryWithFallbackAsync((index, _) =>
        {
            attempts.Add(index);
            if (index == 0) throw new HttpRequestException("TLS rejected");
            if (index == 1) throw new OperationCanceledException();
            return Task.FromResult(answer);
        }, 0, TimeSpan.FromSeconds(1), default);
        Check(attempts.SequenceEqual([0, 1, 2]) && fallback.Index == 2, "Resolver failover failed");

        var exhausted = await SecureNetwork.QueryWithFallbackAsync(
            (_, _) => throw new HttpRequestException(), 0, TimeSpan.FromSeconds(1), default);
        Check(exhausted.Index == -1 && exhausted.Addresses.Length == 0, "Exhaustion must fail closed");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var proxy = new WebProxy($"socks5://{listener.LocalEndpoint}");
        var uri = new Uri("wss://example.org/");
        using var transport = NostrDiscovery.CreateRelayTransport("tor", proxy, uri);
        using var socket = new System.Net.WebSockets.ClientWebSocket();
        var connecting = socket.ConnectAsync(uri, transport, timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
        byte[] greeting = new byte[3];
        await connection.GetStream().ReadExactlyAsync(greeting, timeout.Token);
        Check(greeting.SequenceEqual(new byte[] { 5, 1, 0 }), "Expected a SOCKS handshake for DoH");
        await timeout.CancelAsync();
        try { await connecting; }
        catch (OperationCanceledException) { }
        catch (System.Net.WebSockets.WebSocketException) { }

        await BackupAsync();
    }

    // Sin DoH: solo los servidores de la lista tienen respaldo, nunca por Tor, y una IP mala no impide llegar a la buena.
    private static async Task BackupAsync()
    {
        static void Check(bool success, string message)
        {
            if (!success) throw new InvalidOperationException(message);
        }

        Check(NostrDiscovery.DefaultRelays.All(relay => relay.StartsWith("ws://127.", StringComparison.Ordinal) ||
            SecureNetwork.BackupAddresses(new Uri(relay).Host) != null), "A default relay has no built-in address");
        Check(SecureNetwork.BackupAddresses("cdn.gato.ovh")!.All(address =>
                address.ToString() is "104.21.6.242" or "172.67.135.125" || address.AddressFamily == AddressFamily.InterNetworkV6),
            "Our own domain must only use the addresses assigned to it");
        Check(SecureNetwork.BackupAddresses("example.com") == null, "Unlisted name has built-in addresses");

        using (SecureNetwork.HoldEgress())
        {
            try
            {
                await SecureNetwork.ResolveAsync("nostr.oxtr.dev");
                throw new InvalidOperationException("Tor-only mode used a built-in address");
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.HostNotFound) { }
        }

        using var good = ServerCertificate("relay.test");
        using var foreign = ServerCertificate("other.test");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IPAddress silentIp = IPAddress.Loopback, foreignIp = IPAddress.Parse("127.0.0.2"), goodIp = IPAddress.Parse("127.0.0.3");
        using var silent = new TcpListener(silentIp, 0); // Accepts TCP and never speaks TLS.
        silent.Start();
        int port = ((IPEndPoint)silent.LocalEndpoint).Port;
        using var wrong = new TcpListener(foreignIp, port);
        using var right = new TcpListener(goodIp, port);
        wrong.Start();
        right.Start();
        Task[] servers = [ServeAsync(wrong, foreign, stop.Token), ServeAsync(right, good, stop.Token)];

        using var handler = new SocketsHttpHandler();
        string expected = good.GetCertHashString();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.GetCertHashString() == expected;
        handler.ConnectCallback = (_, token) =>
            SecureNetwork.ConnectBackupAsync(handler.SslOptions, "relay.test", port, [silentIp, foreignIp, goodIp], token);
        using (var client = new HttpClient(handler, disposeHandler: false))
        {
            // Cada conexión empieza por una candidata distinta; las tres deben acabar en la buena.
            for (int i = 0; i < 3; i++)
                Check(await client.GetStringAsync($"https://relay.test:{port}/", stop.Token) == "ok", "Backup connection failed");
        }

        try
        {
            await SecureNetwork.ConnectBackupAsync(handler.SslOptions, "relay.test", port, [foreignIp], stop.Token);
            throw new InvalidOperationException("Accepted a foreign certificate");
        }
        catch (HttpRequestException) { }

        await stop.CancelAsync();
        try { await Task.WhenAll(servers); }
        catch (OperationCanceledException) { }
    }

    private static X509Certificate2 ServerCertificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows no usa en TLS una clave efímera: hay que cargarla desde un PFX.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    private static async Task ServeAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken token)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            try
            {
                await using var secure = new SslStream(client.GetStream());
                await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
                byte[] request = new byte[4096];
                if (await secure.ReadAsync(request, token) == 0) continue;
                await secure.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), token);
                await secure.ShutdownAsync();
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { }
        }
    }
}
