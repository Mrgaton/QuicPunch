using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

internal static class Ipv6ConnectivityTests
{
    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        if (!Socket.OSSupportsIPv6) throw new Exception("IPv6 unavailable on this test host.");
        Check(Utilities.ResolveEndpoint("[::1]:3478")?.Single().Equals(new IPEndPoint(IPAddress.IPv6Loopback, 3478)) == true,
            "literal IPv6 STUN endpoints resolve without IPv4 filtering");
        using var peer = new PeerInfo().SetCertificateHash(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        peer.Addresses = [IPAddress.Loopback, IPAddress.IPv6Loopback, IPAddress.Parse("2001:4860:4860::8888")];
        peer.PortArray = [45000];
        using var decoded = Utilities.DecodeEndpointToken(Utilities.EncodeEndpointToken(peer));
        Check(decoded.Addresses.SequenceEqual(peer.Addresses), "mixed IPv4/IPv6 token roundtrip");
        peer.PreferredPort = 40000;
        var targets = QuicPunchConnection.BuildProbeTargets(peer, [], 0);
        Check(targets.Contains(new IPEndPoint(peer.Addresses[2], 40000)) && !targets.Contains(new IPEndPoint(peer.Addresses[2], 45000)),
            "IPv6 uses its host port instead of unrelated IPv4 NAT ports");
        using (var nat = new QuicPunch.Discovery.NatPinCoordinator())
        {
            nat.AddManualSample(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 45000), 10);
            nat.AddManualSample(new IPEndPoint(peer.Addresses[2], 40000), 10);
            Check(nat.CurrentMapping.DiscoveredAddresses.Length == 2 && nat.CurrentMapping.PortArray.SequenceEqual(new ushort[] { 45000 }),
                "dual-stack STUN preserves both families without corrupting IPv4 port prediction");
        }
        using var writerStream = new MemoryStream();
        using (var writer = new BinaryWriter(writerStream, System.Text.Encoding.UTF8, true))
            EndpointAddressCodec.WriteList(writer, peer.Addresses);
        writerStream.Position = 0;
        using var reader = new BinaryReader(writerStream);
        Check(EndpointAddressCodec.ReadList(reader).SequenceEqual(peer.Addresses), "versioned address list roundtrip");
        foreach (byte[] malformed in new byte[][] { [129, 15], [161], [129, 16, 1, 2] })
        {
            try { EndpointAddressCodec.ReadList(new BinaryReader(new MemoryStream(malformed))); throw new Exception("Malformed address accepted."); }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        using var client = EndpointAddressCodec.CreateUdpClient();
        client.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        var stun = new SimpleStunClient(client, [(IPEndPoint)server.Client.LocalEndPoint!]);
        await stun.SendRequest(deadline.Token);
        var request = await server.ReceiveAsync(deadline.Token);
        byte[] response = new byte[44];
        request.Buffer.CopyTo(response, 0);
        BinaryPrimitives.WriteUInt16BigEndian(response, 0x101);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), 24);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(20), 0x20);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(22), 20);
        response[25] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(26), (ushort)(45000 ^ 0x2112));
        byte[] address = peer.Addresses[2].GetAddressBytes();
        for (int i = 0; i < 16; i++) response[28 + i] = (byte)(address[i] ^ response[4 + i]);
        Check(stun.TryProcessIncoming(response, (IPEndPoint)server.Client.LocalEndPoint!) &&
            stun.GetActiveHitsSnapshot().Keys.Single().Address.Equals(peer.Addresses[2]), "IPv6 XOR-MAPPED-ADDRESS with transaction mask");
        string root = Path.Combine(Path.GetTempPath(), "qp-ipv6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var a = new QuicPunch.QuicPunch(appDataPath: Path.Combine(root, "a"));
            using var b = new QuicPunch.QuicPunch(appDataPath: Path.Combine(root, "b"));
            using var socketA = EndpointAddressCodec.CreateUdpClient();
            using var socketB = EndpointAddressCodec.CreateUdpClient();
            socketA.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            socketB.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            var epA = new IPEndPoint(IPAddress.IPv6Loopback, ((IPEndPoint)socketA.Client.LocalEndPoint!).Port);
            var epB = new IPEndPoint(IPAddress.IPv6Loopback, ((IPEndPoint)socketB.Client.LocalEndPoint!).Port);
            Guid attempt = Guid.NewGuid();
            byte[] probeSecret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var paths = await Task.WhenAll(
                QuicPunchConnection.OpenPortCore(a.CurrentPeer, socketA, b.CurrentPeer, [new(epB, CandidateType.Host)], (ushort)epB.Port, attempt, deadline.Token, null, probeSecret),
                QuicPunchConnection.OpenPortCore(b.CurrentPeer, socketB, a.CurrentPeer, [new(epA, CandidateType.Host)], (ushort)epA.Port, attempt, deadline.Token, null, probeSecret));
            Check(paths[0].remoteEndpoint?.Equals(epB) == true && paths[1].remoteEndpoint?.Equals(epA) == true,
                "authenticated IPv6 connectivity checks nominate the actual endpoints");
            socketA.Close(); socketB.Close();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listening = QuicPunchConnection.TryRunServer(epA.Port, a.CertManager.Device, b.CurrentPeer.CertHash,
                null, deadline.Token, () => { ready.TrySetResult(); return Task.CompletedTask; });
            await ready.Task.WaitAsync(deadline.Token);
            var connected = await QuicPunchConnection.TryRunClient(epA, b.CertManager.Device, a.CurrentPeer.CertHash,
                epB.Port, null, deadline.Token);
            var accepted = await listening;
            await using var clientConnection = connected.Connection!;
            await using var serverConnection = accepted.Connection!;
            await using var clientStream = connected.Stream!;
            await using var serverStream = accepted.Stream!;
            await clientStream.WriteAsync(new byte[] { 42 }, deadline.Token);
            byte[] data = new byte[1];
            await serverStream.ReadExactlyAsync(data, deadline.Token);
            Check(data[0] == 42, "production pinned-certificate QUIC transfers data over IPv6");
            await TestVerifiedFallback(a, b);
            if (OperatingSystem.IsWindows()) await TestWindowsLinkLocal(a, b);
        }
        finally { Directory.Delete(root, true); }
        await SessionRecoveryTests.RunIpv6Async();
    }

    private static async Task TestVerifiedFallback(QuicPunch.QuicPunch a, QuicPunch.QuicPunch b)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = EndpointAddressCodec.CreateUdpClient();
        using var client = EndpointAddressCodec.CreateUdpClient();
        server.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        client.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        ushort serverPort = (ushort)((IPEndPoint)server.Client.LocalEndPoint!).Port;
        ushort clientPort = (ushort)((IPEndPoint)client.Client.LocalEndPoint!).Port;
        var id = Guid.NewGuid();
        static CandidateEndpoint[] Targets(int port) =>
            [new(new(IPAddress.IPv6Loopback, port), CandidateType.Host), new(new(IPAddress.Loopback, port), CandidateType.Host)];
        byte[] probeSecret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var paths = await Task.WhenAll(
            QuicPunchConnection.OpenPortCore(a.CurrentPeer, server, b.CurrentPeer, Targets(clientPort), clientPort,
                id, timeout.Token, null, probeSecret, isOnLocalLink: IPAddress.IsLoopback),
            QuicPunchConnection.OpenPortCore(b.CurrentPeer, client, a.CurrentPeer, Targets(serverPort), serverPort,
                id, timeout.Token, null, probeSecret, isOnLocalLink: IPAddress.IsLoopback));
        var verified = new[] { paths[1].remoteEndpoint, paths[1].alternate };
        var v4 = new IPEndPoint(IPAddress.Loopback, serverPort);
        var v6 = new IPEndPoint(IPAddress.IPv6Loopback, serverPort);
        Check(paths.All(p => p.Success) && verified.Contains(v4) && verified.Contains(v6),
            "both address families prove the return path on the same UDP socket and attempt");

        var calls = new List<IPEndPoint>();
        var error = MsQuicBridgeTransport.ConnectionFailure("establishment", unchecked((int)0x80072741));
        var selected = await QuicPunchConnection.ConnectVerifiedPathsAsync(v6, v4, target =>
        {
            calls.Add(target);
            if (target.Equals(v6)) throw error;
            return Task.FromResult(target);
        }, timeout.Token);
        Check(selected.Equals(v4) && calls.SequenceEqual([v6, v4]), "10049 switches once to verified IPv4");
        calls.Clear();
        try
        {
            await QuicPunchConnection.ConnectVerifiedPathsAsync<bool>(v6, null, target =>
            {
                calls.Add(target);
                throw error;
            }, timeout.Token);
            throw new Exception("Unavailable single path was accepted.");
        }
        catch (IOException ex) when (ReferenceEquals(ex, error)) { }
        Check(calls.SequenceEqual([v6]), "no retries on an unavailable single route");
        Check(MsQuicBridgeTransport.ConnectionFailure("start", unchecked((int)0x80072740))
            is not MsQuicBridgeTransport.AddressUnavailableException, "address in use remains retryable");
        using var cancel = new CancellationTokenSource();
        calls.Clear();
        try
        {
            await QuicPunchConnection.ConnectVerifiedPathsAsync<bool>(v6, v4, target =>
            {
                calls.Add(target);
                cancel.Cancel();
                throw error;
            }, cancel.Token);
            throw new Exception("Canceled fallback was accepted.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(calls.SequenceEqual([v6]), "cancellation prevents trying the second path");
    }

    private static async Task TestWindowsLinkLocal(QuicPunch.QuicPunch a, QuicPunch.QuicPunch b)
    {
        var address = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast &&
                n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .FirstOrDefault(ip => ip.Address is { IsIPv6LinkLocal: true, ScopeId: > 0 } &&
                ip.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)?.Address;
        if (address == null)
        {
            Console.WriteLine("SKIP: no active Windows interface with a scoped IPv6 link-local address");
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 3; i++)
        {
            using var listener = new UdpClient(new IPEndPoint(IPAddress.IPv6Any, 0));
            using var probe = new UdpClient(new IPEndPoint(IPAddress.IPv6Any, 0));
            var target = new IPEndPoint(address, ((IPEndPoint)listener.Client.LocalEndPoint!).Port);
            ushort localPort = (ushort)((IPEndPoint)probe.Client.LocalEndPoint!).Port;
            await probe.SendAsync(new byte[] { 1 }, target, timeout.Token);
            Check((await listener.ReceiveAsync(timeout.Token)).RemoteEndPoint.Port == localPort, "UDP probe uses the selected port");
            await using var server = MsQuicBridgeTransport.Create(a.CertManager.Device, b.CurrentPeer.CertHash);
            await using var client = MsQuicBridgeTransport.Create(b.CertManager.Device, a.CurrentPeer.CertHash, target);
            listener.Close();
            server.Listen((ushort)target.Port);
            probe.Close();
            client.Connect(target, localPort);
            await Task.WhenAll(server.WaitConnectedAsync(timeout.Token), client.WaitConnectedAsync(timeout.Token));
            Check(client.LocalEndPoint is IPEndPoint bound && bound.Port == localPort &&
                target.Equals(client.RemoteEndPoint), $"Windows link-local QUIC retains scope {address.ScopeId} and UDP port {localPort}");
        }
    }

    private static void Check(bool value, string message)
    { if (!value) throw new Exception(message); Console.WriteLine("PASS: " + message); }
}
