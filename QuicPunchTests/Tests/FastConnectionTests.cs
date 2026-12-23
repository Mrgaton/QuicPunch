using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using QuicPunch;
using QuicPunch.Discovery.PortMapping;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;
using QP = QuicPunch.QuicPunch;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunchTests.Tests;

// Esperas fijas que retrasaban una conexión posible: recogida STUN, búsqueda repetida del router,
// túnel anterior muerto, acuerdos que llegan por otra dirección y el aviso QUIC_READY firmado.
internal static class FastConnectionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }

    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        await TestGatheringEndsWithTheAnswers();
        await TestTunnelReusesTheKnownRouter();
        await TestDeadTunnelWithSessions();
        await TestCompactReady();
        await TestAlternateRoute();
    }

    private static async Task<QP> Node(bool wan)
    {
        var node = new QP(appDataPath: Path.Combine(Path.GetTempPath(), "qp-fast-" + Guid.NewGuid().ToString("N")), listeningPort: 0)
        {
            WanEnabled = wan, EnableUpnp = false, RunNostrMailbox = false, StunServerEndpoints = [],
            PeerTransport = new() { AutoConnectDiscoveredPeers = false }
        };
        node.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
        node.Discovery.LanDiscoveryPort = 0;
        await node.StartAsync();
        node.CurrentPeer.Addresses = [IPAddress.Loopback];
        node.CurrentPeer.PortArray = [(ushort)(wan ? node.LocalBoundPort : 41500)];
        return node;
    }

    private static async Task TestGatheringEndsWithTheAnswers()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _ = Answer(first, 45000, 0);
        _ = Answer(second, 45001, 15);

        var watch = Stopwatch.StartNew();
        var found = await SimpleStunClient.GatherCandidatesAsync(socket, 12345, [Local(silent), Local(first), Local(second)],
            TimeSpan.FromSeconds(4), stop.Token);
        var ports = found.Where(c => c.Type == CandidateType.ServerReflexive).Select(c => c.EndPoint.Port).Order().ToArray();
        Check(watch.Elapsed < TimeSpan.FromSeconds(1.5) && ports.SequenceEqual([45000, 45001]),
            $"gathering ends shortly after the first answer and still sees a second NAT port ({watch.ElapsedMilliseconds} ms of 4000)");

        using var quiet = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        watch.Restart();
        found = await SimpleStunClient.GatherCandidatesAsync(quiet, 12345, [Local(silent)], TimeSpan.FromMilliseconds(500), stop.Token);
        Check(watch.ElapsedMilliseconds >= 450 && found.All(c => c.Type == CandidateType.Host), "without an answer the whole period is still used");

        static IPEndPoint Local(UdpClient client) => (IPEndPoint)client.Client.LocalEndPoint!;
        async Task Answer(UdpClient server, int port, int delay)
        {
            try
            {
                while (true)
                {
                    var request = await server.ReceiveAsync(stop.Token);
                    await Task.Delay(delay, stop.Token);
                    byte[] reply = new byte[32];
                    request.Buffer.AsSpan(0, 20).CopyTo(reply);
                    BinaryPrimitives.WriteUInt16BigEndian(reply, 0x0101);
                    BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), 12);
                    BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(20), 0x0020);
                    BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(22), 8);
                    reply[25] = 1;
                    BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(26), (ushort)(port ^ 0x2112));
                    byte[] address = [93, 184, 216, 34];
                    for (int i = 0; i < 4; i++) reply[28 + i] = (byte)(address[i] ^ reply[4 + i]);
                    await server.SendAsync(reply, request.RemoteEndPoint, stop.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }
    }

    // The mock router answers or refuses every request, so this never searches for the real one.
    private static async Task TestTunnelReusesTheKnownRouter()
    {
        using var server = new HttpListener();
        int port;
        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        bool refuse = false;
        var actions = new ConcurrentQueue<string>();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await server.GetContextAsync();
                    actions.Enqueue(context.Request.Headers["SOAPAction"] ?? "");
                    context.Response.StatusCode = refuse ? 500 : 200;
                    byte[] body = Encoding.UTF8.GetBytes(refuse
                        ? "<e><errorCode>718</errorCode><errorDescription>ConflictInMappingEntry</errorDescription></e>"
                        : "<r><NewExternalIPAddress>93.184.216.34</NewExternalIPAddress></r>");
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        });

        using var control = new PortMappingCoordinator(RouterPortMappingMode.Upnp);
        void Known(string property, object value) => typeof(global::QuicPunch.Discovery.UpnpPortMapper).GetProperty(property)!.SetValue(control.UpnpMapper, value);
        Known("ServiceType", "urn:schemas-upnp-org:service:WANIPConnection:1");
        Known("ControlUrl", new Uri($"http://127.0.0.1:{port}/control"));

        var watch = Stopwatch.StartNew();
        await using (var lease = ManagedPortMapping.Start(45678, "tunnel", RouterPortMappingMode.Upnp, _ => { }, default, default, control))
        {
            await lease.InitialAttempt.WaitAsync(TimeSpan.FromSeconds(5));
            Check(lease.Lease != null && watch.ElapsedMilliseconds < 1000 && actions.Count == 2,
                $"a tunnel is mapped through the router that already granted the control port ({watch.ElapsedMilliseconds} ms)");
        }
        Check(actions.Last().Contains("DeletePortMapping"), "the tunnel still releases its own mapping");

        refuse = true;
        watch.Restart();
        await using var refused = ManagedPortMapping.Start(45679, "tunnel", RouterPortMappingMode.Upnp, _ => { }, default, default, control);
        await refused.InitialAttempt.WaitAsync(TimeSpan.FromSeconds(5));
        Check(refused.Lease == null && watch.ElapsedMilliseconds < 1000, "a refusal of the known router does not start another search");
        server.Stop();
    }

    private static async Task TestDeadTunnelWithSessions()
    {
        Check(QuicPeerMultiplexer.ReplacementProbeTimeout(30) == TimeSpan.FromSeconds(1) &&
            QuicPeerMultiplexer.ReplacementProbeTimeout(300) == TimeSpan.FromMilliseconds(1700) &&
            QuicPeerMultiplexer.ReplacementProbeTimeout(5000) == TimeSpan.FromMilliseconds(2500),
            "the wait for the previous tunnel follows its latency, within bounds");

        await using var node = await Node(wan: true);
        await using var remote = await Node(wan: false);
        var endpoint = new IPEndPoint(IPAddress.Loopback, 41002);
        await node.ProcessIncomingPacketAsync(remote.GenerateHelloPayload(MessageType.Interrogation, true), endpoint, QP.TransportType.Wan);
        var peer = node.AvailablePeers[remote.CurrentPeer.Id];
        node.TrustPeer(peer.CertHash);
        using var stream = new SessionRecoveryTests.SilentStream();
        using var silentPeer = new PeerInfo().SetCertificateHash(peer.CertHash);
        await using var stale = new QuicPeerMultiplexer(QuicConnection.FromTransport(new SessionRecoveryTests.SilentConnection()),
            silentPeer, true, _ => null, _ => true, initialControlStream: stream,
            transportOptions: new() { HeartbeatInterval = TimeSpan.FromSeconds(2), HeartbeatTimeout = TimeSpan.FromSeconds(8) });
        await stale.StartAsync();
        node.RegisterPeerMultiplexer(peer.Id, stale);
        Check(!stale.IsDisposed, "the previous tunnel looks open");
        // An open session, as the chat always has.
        typeof(QuicPeerMultiplexer).GetField("_incomingSessionDecisions", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(stale, 1);
        Check(stale.HasApplicationSessions, "the previous tunnel holds application sessions");

        Guid request = Guid.NewGuid();
        var watch = Stopwatch.StartNew();
        await node.ProcessIncomingPacketAsync(Fixtures.WanHandshake.Request(remote, node, 45002, request), endpoint, QP.TransportType.Wan);
        while (!stale.IsDisposed && watch.Elapsed < TimeSpan.FromSeconds(6)) await Task.Delay(20);
        Check(stale.IsDisposed && watch.Elapsed > TimeSpan.FromSeconds(0.9) && watch.Elapsed < TimeSpan.FromSeconds(3),
            $"a dead tunnel with sessions gives way without waiting eight seconds ({watch.ElapsedMilliseconds} ms)");
        if (node._activeIncomingWorkers.TryGetValue(request, out var worker))
        {
            worker.Cts.Cancel();
            await worker.Task;
        }
    }

    private static async Task TestCompactReady()
    {
        await using var client = await Node(wan: false);
        await using var server = await Node(wan: false);
        await client.ProcessIncomingPacketAsync(server.GenerateHelloPayload(MessageType.Interrogation, true),
            new IPEndPoint(IPAddress.Loopback, 41002), QP.TransportType.Wan);
        var peer = client.AvailablePeers[server.CurrentPeer.Id];
        var elsewhere = new IPEndPoint(IPAddress.Loopback, 41999);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        Guid attempt = Guid.NewGuid();
        byte[] ready = QP.BuildCompactQuicReady(attempt, 45002, server.CurrentPeer.CertHash, key);
        Check(ready.Length < 100, "the compact notice fits in one datagram without a control exchange");

        await client.ProcessIncomingPacketAsync(ready, elsewhere, QP.TransportType.Wan);
        Check(client.ReceivedQuicReadyCacheCount == 0, "a notice for an attempt nobody started is ignored");

        using (client.ExpectQuicReady(attempt, peer, key))
        {
            byte[] tampered = ready.ToArray();
            tampered[QP.MagicHeader.Length + 1 + 16] ^= 1;
            await client.ProcessIncomingPacketAsync(tampered, elsewhere, QP.TransportType.Wan);
            await client.ProcessIncomingPacketAsync(QP.BuildCompactQuicReady(attempt, 45002, server.CurrentPeer.CertHash,
                RandomNumberGenerator.GetBytes(32)), elsewhere, QP.TransportType.Wan);
            await client.ProcessIncomingPacketAsync(QP.BuildCompactQuicReady(attempt, 45002, client.CurrentPeer.CertHash, key),
                elsewhere, QP.TransportType.Wan);
            Check(client.ReceivedQuicReadyCacheCount == 0, "a modified notice, another key or another server are rejected");

            await client.ProcessIncomingPacketAsync(ready, elsewhere, QP.TransportType.Wan);
            Check(await client.WaitForQuicReadyAsync(attempt, peer.Id, TimeSpan.FromSeconds(1), default) == 45002,
                "a valid notice that arrives before the client waits is delivered");
            var waiting = client.WaitForQuicReadyAsync(attempt, peer.Id, TimeSpan.FromSeconds(1), default);
            await client.ProcessIncomingPacketAsync(ready, elsewhere, QP.TransportType.Wan);
            Check(await waiting == 45002, "a valid notice wakes the waiting client");
            await client.ProcessIncomingPacketAsync(ready, elsewhere, QP.TransportType.Wan);
        }
        Check(client.ReceivedQuicReadyCacheCount == 0, "late repeats leave nothing behind once the attempt ends");
    }

    private static async Task TestAlternateRoute()
    {
        var log = new ConcurrentQueue<string>();
        var (previous, enabled) = (QuicPunchLog.LogHandler, QuicPunchLog.EnableLogging);
        QuicPunchLog.LogHandler = log.Enqueue;
        QuicPunchLog.EnableLogging = true;
        try
        {
            await using var a = await Node(wan: true);
            await using var b = await Node(wan: true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var atA = new IPEndPoint(IPAddress.Loopback, a.LocalBoundPort);
            var atB = new IPEndPoint(IPAddress.Loopback, b.LocalBoundPort);
            await a.ProcessIncomingPacketAsync(b.GenerateHelloPayload(MessageType.Interrogation, true), atB, QP.TransportType.Wan);
            await b.ProcessIncomingPacketAsync(a.GenerateHelloPayload(MessageType.Interrogation, true), atA, QP.TransportType.Wan);
            var peerB = a.AvailablePeers[b.CurrentPeer.Id];
            var peerA = b.AvailablePeers[a.CurrentPeer.Id];
            a.TrustPeer(peerB.CertHash);
            b.TrustPeer(peerA.CertHash);

            // Let the greetings end: a late one would rightly correct the route changed below.
            await Task.Delay(400, deadline.Token);

            // b believes that a answers at another address, as happens between IPv6, LAN and public routes.
            using var other = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var stale = (IPEndPoint)other.Client.LocalEndPoint!;
            peerA.ActiveEndPoint = stale;
            using (var brief = new CancellationTokenSource(TimeSpan.FromSeconds(2.5)))
            {
                try { await a.EnsureMultiplexerConnectedAsync(peerB, cancellationToken: brief.Token); }
                catch (OperationCanceledException) { }
            }
            Check(b.IncomingHandshakeSessions.IsEmpty && log.Any(line => line.Contains("Ignored authenticated Request")),
                "a first contact cannot negotiate through an address that discovery has not verified");

            peerA.ActiveEndPoint = atA;
            var firstMux = await a.EnsureMultiplexerConnectedAsync(peerB, cancellationToken: deadline.Token);
            await firstMux.DisposeAsync();
            while (b.TryGetPeerMultiplexer(peerA.Id, out var old) && old is { IsDisposed: false }) await Task.Delay(20, deadline.Token);

            await Task.Delay(400, deadline.Token);
            peerA.ActiveEndPoint = stale;
            log.Clear();
            var watch = Stopwatch.StartNew();
            var mux = await a.EnsureMultiplexerConnectedAsync(peerB, cancellationToken: deadline.Token);
            Check(await mux.ProbeLivenessAsync(deadline.Token) && log.Any(line => line.Contains("Request from") && line.Contains("accepted through")),
                $"a known contact connects through another proven address ({watch.ElapsedMilliseconds} ms)");
            Check(stale.Equals(peerA.ActiveEndPoint), "the alternative address does not become the control route");
            Check(log.Any(line => line.Contains("compact QUIC_READY")), "the client starts with the compact notice");
        }
        catch
        {
            foreach (string line in log.TakeLast(80)) Console.WriteLine(line);
            throw;
        }
        finally
        {
            QuicPunchLog.LogHandler = previous;
            QuicPunchLog.EnableLogging = enabled;
        }
    }
}
