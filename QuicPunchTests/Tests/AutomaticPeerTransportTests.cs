using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;
using static QuicPunch.QuicPunchStructures;
using QP = QuicPunch.QuicPunch;
using QuicConnection = QuicPunch.QuicConnection;

namespace QuicPunchTests.Tests;

internal static class AutomaticPeerTransportTests
{
    private static readonly Guid Voice = new("00000000-0000-0000-0000-000000000003");

    private sealed class Receiver(Guid protocol) : QP.IProtocolHandler
    {
        public Guid ProtocolId => protocol;
        public string ProtocolName => "Transport policy test";
        public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
        {
            byte[] value = new byte[1];
            await stream.ReadExactlyAsync(value, ct);
            if (value[0] != 42) throw new Exception("Incorrect application data.");
            Received.TrySetResult();
            try { await stream.ReadExactlyAsync(value, ct); }
            catch (EndOfStreamException) { }
            catch (ObjectDisposedException) { }
        }
        public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
        Console.WriteLine($"[PASS] {description}");
    }

    private static async Task Wait(Func<bool> condition, string description, int seconds = 15)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { while (!condition()) await Task.Delay(25, deadline.Token); }
        catch (OperationCanceledException) { throw new Exception($"Timed out: {description}"); }
    }

    private static async Task<QP> Node(string path, PeerTransportOptions? options = null, bool runNostrMailbox = true)
    {
        var node = new QP(appDataPath: path) { EnableUpnp = false, RunNostrMailbox = runNostrMailbox };
        if (options != null) node.PeerTransport = options;
        node.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
        node.Discovery.WanNostrDiscoveryEnabled = false;
        node.Discovery.TorNostrDiscoveryEnabled = false;
        node.Discovery.LanDiscoveryPort = 0;
        node.ReputationFilter?.Dispose();
        node.ReputationFilter = null;
        await node.StartAsync();
        if (runNostrMailbox) await node.Mailbox.StopAsync();
        node.CurrentPeer.Addresses = [IPAddress.Loopback];
        node.CurrentPeer.PortArray = [(ushort)node.LocalBoundPort];
        return node;
    }

    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        string root = Path.Combine(Path.GetTempPath(), "qp-automatic-transport-" + Guid.NewGuid().ToString("N"));
        try
        {
            await TestTorLanes(root);
            await TestWarmTransportAndPermissions(root);
            await TestSavedContactRemainsAvailable(root);
            await TestLimitsAndRetry(root);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static async Task TestTorLanes(string root)
    {
        // A loopback SOCKS endpoint replaces the Tor daemon for the redial.
        using var socks = new TcpListener(IPAddress.Loopback, 0);
        socks.Start();
        await using var runtime = new TorRuntimeManager(new TorRuntimeOptions { SocksPort = ((IPEndPoint)socks.LocalEndpoint).Port });
        await using var manager = (TorManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TorManager));
        typeof(TorManager).GetField("_runtime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(manager, runtime);
        var options = new PeerTransportOptions { AutoConnectDiscoveredPeers = false };
        await using var a = await Node(Path.Combine(root, "tor-a"), options, false);
        await using var b = await Node(Path.Combine(root, "tor-b"), options, false);
        void AttachHub(QP node)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var service = new TorOnionService(manager, TorIdentity.CreateRandom(), 443, listener);
            typeof(QP).GetProperty(nameof(QP.TorManager))!.SetValue(node, manager);
            typeof(QP).GetProperty(nameof(QP.TorHub))!.SetValue(node, new TorPeerTransportHub(manager, service));
            node.TorCurrentPeer.OnionAddress = service.OnionAddress;
            node.TorCurrentPeer.PortArray = [443];
            node.TorCurrentPeer.ConnectionFlags.IsTor = true;
        }

        // Replace only the onion circuit. Keep the actual framing, signed Hello,
        // negotiation, loopback QUIC tunnels, TLS and control stream.
        async Task<(TorQuicConnectionManager Client, TorQuicConnectionManager Server)> Circuit(QP from, QP to)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            var server = await listener.AcceptTcpClientAsync();
            server.NoDelay = true;
            var id = Guid.NewGuid();
            var route = from.TorHub!.RegisterOutgoing(id, new byte[32], to.TorHub!.OnionAddress, 443);
            var incoming = to.TorHub.RegisterOutgoing(id, new byte[32], from.TorHub.OnionAddress, 443);
            route.TryAttachMessageLane(new TorTcpConnection(client, to.TorHub.OnionAddress, 443, false));
            incoming.TryAttachMessageLane(new TorTcpConnection(server, null, 0, true));
            var outbound = new TorQuicConnectionManager(manager, from.TorHub, route, QuicConnectionRole.Client, 65536);
            var inbound = new TorQuicConnectionManager(manager, to.TorHub, incoming, QuicConnectionRole.Server, 65536);
            from.StartTorReceiveLoop(outbound);
            to.StartTorReceiveLoop(inbound);
            return (outbound, inbound);
        }

        AttachHub(a);
        AttachHub(b);
        var ab = await Circuit(a, b);
        var ba = await Circuit(b, a);
        var aid = a.TorCurrentPeer.Id;
        var bid = b.TorCurrentPeer.Id;
        await ab.Client.SendMessageAsync(a.GenerateHelloPayload(MessageType.Interrogation, true, transport: QP.TransportType.Tor));
        await ba.Client.SendMessageAsync(b.GenerateHelloPayload(MessageType.Interrogation, true, transport: QP.TransportType.Tor));
        await Wait(() => a.AvailablePeers.TryGetValue(bid, out var x) && b.AvailablePeers.TryGetValue(aid, out var y)
            && x.TorChannel?.ConnectionId == y.TorChannel?.ConnectionId && (ab.Client.IsClosed || ba.Client.IsClosed),
            "crossed Tor connections converge");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        var (clientNode, serverNode) = QuicPunchConnection.AmIServer(a.TorCurrentPeer, b.TorCurrentPeer) ? (b, a) : (a, b);
        var clientPeer = clientNode.AvailablePeers[serverNode.TorCurrentPeer.Id];
        var serverPeer = serverNode.AvailablePeers[clientNode.TorCurrentPeer.Id];
        var attempt = Guid.NewGuid();
        var opening = clientPeer.TorChannel!.OpenSecureAsync(clientNode, clientPeer, attempt, limit.Token);
        await Task.Delay(TimeSpan.FromSeconds(11), limit.Token);
        var accepting = serverPeer.TorChannel!.OpenSecureAsync(serverNode, serverPeer, attempt, limit.Token);
        var slow = await Task.WhenAll(opening, accepting);
        Check(slow.All(c => c.IsTor), "Tor TLS tolerates a delayed peer beyond the native 10s idle default");
        await Task.WhenAll(slow.Select(c => c.DisposeAsync().AsTask()));
        var pair = await Task.WhenAll(a.EnsureMultiplexerConnectedAsync(a.AvailablePeers[bid], cancellationToken: limit.Token),
            b.EnsureMultiplexerConnectedAsync(b.AvailablePeers[aid], cancellationToken: limit.Token));
        Check(pair.All(m => m.PhysicalConnection.IsTor && !m.IsDisposed), "concurrent Tor negotiation establishes one working tunnel");
        await Task.Delay(TimeSpan.FromSeconds(21), limit.Token);
        Check(await pair[0].ProbeLivenessAsync(limit.Token) && await pair[1].ProbeLivenessAsync(limit.Token),
            "Tor control stream remains usable beyond the incident window");
        await a.AvailablePeers[bid].TorChannel!.DisposeAsync();
        await Wait(() => pair.All(m => m.IsDisposed) && !a.TryGetPeerMultiplexer(bid, out _) &&
            !b.TryGetPeerMultiplexer(aid, out _), "lost Tor lane unregisters both multiplexers", 4);
        var stale = a.AvailablePeers[bid];
        Check(stale.IsSessionReady && !stale.IsAvailableAndResponsive(), "a closed Tor lane is immediately offline despite cached session keys");
        using var missing = new PeerInfo
        {
            NetworkType = QP.NetworkType.Tor, Addresses = [IPAddress.Loopback], PortArray = [9],
            ActiveEndPoint = new IPEndPoint(IPAddress.Loopback, 9)
        }.SetCertificateHash(b.TorCurrentPeer.CertHash);
        try
        {
            await a.SendToPeerAsync(missing, [1]);
            throw new Exception("A missing Tor lane fell through to UDP.");
        }
        catch (IOException) { Check(true, "missing Tor lane rejects control send"); }
        try
        {
            await a.PeerInterrogation(missing);
            throw new Exception("A Tor contact without an onion started WAN discovery.");
        }
        catch (InvalidDataException) { Check(true, "missing onion rejects discovery even with a cached UDP endpoint"); }

        using var redial = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var relay = RelayOnionAsync(socks, b.TorHub!, redial.Token);
        try
        {
            var reconnect = a.EnsureMultiplexerConnectedAsync(stale, cancellationToken: redial.Token);
            var incoming = TorQuicConnectionManager.AcceptAsync(b.TorHub!, cancellationToken: redial.Token).AsTask();
            var first = await Task.WhenAny(incoming, reconnect, relay);
            await first;
            b.StartTorReceiveLoop(await incoming);
            var restored = await reconnect;
            Check(stale.IsAvailableAndResponsive() && stale.TorChannel?.ConnectionId == b.AvailablePeers[aid].TorChannel?.ConnectionId &&
                restored.PhysicalConnection.IsTor && await restored.ProbeLivenessAsync(redial.Token),
                "reconnecting a cached Tor peer authenticates a fresh lane and opens a usable tunnel");
        }
        finally
        {
            redial.Cancel();
            try { await relay; } catch (OperationCanceledException) when (redial.IsCancellationRequested) { }
        }
    }

    private static async Task RelayOnionAsync(TcpListener socks, TorPeerTransportHub destination, CancellationToken token)
    {
        using var client = await socks.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        async Task<byte[]> Read(int count)
        {
            var bytes = new byte[count];
            await stream.ReadExactlyAsync(bytes, token);
            return bytes;
        }
        await Read(3);
        await stream.WriteAsync(new byte[] { 5, 2 }, token);
        await Read((await Read(2))[1]);
        await Read((await Read(1))[0]);
        await stream.WriteAsync(new byte[] { 1, 0 }, token);
        var request = await Read(5);
        string host = System.Text.Encoding.ASCII.GetString(await Read(request[4]));
        int port = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(await Read(2));
        Check(host == destination.OnionAddress && port == destination.VirtualPort, "Tor reconnect dials the expected onion and port");
        using var server = new TcpClient();
        await server.ConnectAsync(destination.OnionService.LocalForwardEndPoint, token);
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, token);
        var forward = server.GetStream();
        await Task.WhenAll(stream.CopyToAsync(forward, token), forward.CopyToAsync(stream, token));
    }

    private static async Task TestWarmTransportAndPermissions(string root)
    {
        await using var a = await Node(Path.Combine(root, "a"));
        await using var b = await Node(Path.Combine(root, "b"), new()
        {
            IdleHeartbeatInterval = () => TimeSpan.FromSeconds(10)
        }, runNostrMailbox: false);
        await b.StartMailboxRelaysAsync(CancellationToken.None);
        Check(!b.Mailbox.IsRunning, "direct transport works with the unused mailbox disabled");
        var receiver = new Receiver(Voice);
        a.RegisterProtocol(new Receiver(Voice));
        b.RegisterProtocol(receiver);
        int petitions = 0;
        bool approve = false;
        b.Manager.HandshakeRequested += (request, _) =>
        {
            Check(request.ProtocolId == Voice, "transport never raises application approval");
            Interlocked.Increment(ref petitions);
            return Task.FromResult(new HandshakeDecision(approve, 0, CancellationToken.None));
        };

        var found = await a.FindVerifiedInvitationAsync(b.GetWanToken(), CancellationToken.None);
        Check(found.SequenceEqual(b.CurrentPeer.CertHash), "invitation resolves the authenticated root");
        await Wait(() => a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var am) && am != null && !am.IsDisposed &&
            b.TryGetPeerMultiplexer(a.CurrentPeer.Id, out var bm) && bm != null && !bm.IsDisposed, "automatic native QUIC without trust");
        a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var mux);
        Check(!a.IsTrustedPeer(b.CurrentPeer.CertHash) && !b.IsTrustedPeer(a.CurrentPeer.CertHash) && petitions == 0,
            "both nodes automatically connect with no trust or application approvals");
        Check(a.ActiveProtocolSessionCount == 0 && b.ActiveProtocolSessionCount == 0, "warm transport opens no application sessions");
        int negotiations = a.IncomingHandshakeSessions.Count + b.IncomingHandshakeSessions.Count;

        await ExpectDenied(() => mux!.OpenVirtualSessionAsync(Voice), "untrusted local caller cannot use the public multiplexer to open applications");
        a.TrustPeer(b.CurrentPeer.CertHash);
        await ExpectDenied(() => mux!.OpenVirtualSessionAsync(Voice), "untrusted remote identity is declined before user approval");
        Check(petitions == 0, "untrusted protocol requests never reach the approval callback");
        b.TrustPeer(a.CurrentPeer.CertHash);
        await ExpectDenied(() => mux!.OpenVirtualSessionAsync(Voice), "trust alone does not grant voice permission");
        Check(petitions == 1, "voice requires its own decision");
        approve = true;
        await using var connection = await mux!.OpenVirtualSessionAsync(Voice);
        await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
        await stream.WriteAsync(new byte[] { 42 });
        await stream.FlushAsync();
        await receiver.Received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var same) && ReferenceEquals(mux, same) &&
            negotiations == a.IncomingHandshakeSessions.Count + b.IncomingHandshakeSessions.Count,
            "authorized application data reuses the warm QUIC connection without another negotiation");
        a.PeerTransport = a.PeerTransport with { IdleTimeout = TimeSpan.FromMilliseconds(500) };
        b.PeerTransport = b.PeerTransport with { IdleTimeout = TimeSpan.FromMinutes(5) };
        await Task.Delay(800);
        Check(!mux.IsDisposed, "active application sessions survive transport idle cleanup");
        a.PeerTransport = a.PeerTransport with { IdleTimeout = TimeSpan.FromMinutes(5) };
        a.UntrustPeer(b.CurrentPeer.CertHash);
        await Wait(() => !mux.HasApplicationSessions, "revoked sessions close", 3);
        Check(!mux.IsDisposed, "revoking trust closes application sessions while retaining the transport");
        a.PeerTransport = a.PeerTransport with { IdleTimeout = TimeSpan.FromMilliseconds(500) };
        await Wait(() => mux.IsDisposed, "idle transport closes", 4);
        await Task.Delay(750);
        Check(!a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var reopened) || reopened == null || reopened.IsDisposed,
            "idle transport stays parked instead of entering a reconnect loop");
        Check(!b.TryGetPeerMultiplexer(a.CurrentPeer.Id, out var remoteReopened) || remoteReopened == null || remoteReopened.IsDisposed,
            "remote idle notification parks the other endpoint even with a different idle timeout");
        await a.StopAsync();
        await b.StopAsync();
        Check(a.ReservedPeerTransportCount == 0 && b.ReservedPeerTransportCount == 0, "stop releases all transport preparation slots");
    }

    private static async Task TestSavedContactRemainsAvailable(string root)
    {
        await using var a = await Node(Path.Combine(root, "saved-a"));
        await using var b = await Node(Path.Combine(root, "saved-b"));
        using var stale = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var target = Utilities.DecodeEndpointToken(b.GetWanToken());
        target.ActiveEndPoint = (IPEndPoint)stale.Client.LocalEndPoint!;
        target.WanCandidates = [new IPEndPoint(IPAddress.Loopback, b.LocalBoundPort)];
        await a.PeerInterrogation(target);
        await Wait(() => a.AvailablePeers.TryGetValue(target.Id, out var peer) && peer.IsSessionReady,
            "a stale active endpoint cannot suppress the other signed WAN candidates", 5);
        await a.PeerInterrogation(b.GetWanToken());
        Check(!a.IsTrustedPeer(b.CurrentPeer.CertHash), "discovered token does not grant trust");
        await Wait(() => a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var m) && m is { IsDisposed: false }, "invitation establishes a bidirectional transport");
        a.TrustPeer(b.CurrentPeer.CertHash); b.TrustPeer(a.CurrentPeer.CertHash);
        Check(a.AvailablePeers.TryGetValue(b.CurrentPeer.Id, out var remote) && a.SavePeer(remote), "save a connected contact");
        a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var mux);
        a.PeerTransport = a.PeerTransport with { IdleTimeout = TimeSpan.FromMilliseconds(250) };
        await Task.Delay(900);
        Check(mux is { IsDisposed: false }, "saved automatic contacts remain available while idle");
        Check(a.PeerStore!.TryGet(b.CurrentPeer.CertHash, out var history) && history!.LastConnectedUtc != null && history.LastKnownIp != null, "saving an already-connected contact records its verified history");
        b.PeerTransport = b.PeerTransport with { IdleTimeout = TimeSpan.FromMilliseconds(250) };
        await Wait(() => mux!.IsDisposed, "remote idle policy closes the old transport", 4);
        b.PeerTransport = b.PeerTransport with { IdleTimeout = TimeSpan.FromMinutes(5) };
        await Wait(() => a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var reopened) && reopened is { IsDisposed: false } && !ReferenceEquals(reopened, mux), "saved automatic contact reconnects after a remote idle close", 6);
        a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var beforeStop);
        await a.StopWanAsync();
        Check(!a.IsWanStarted && beforeStop is { IsDisposed: true }, "stopping WAN closes its established native transport");
        await Task.Delay(700);
        Check(!a.TryGetPeerMultiplexer(b.CurrentPeer.Id, out var afterStop) || afterStop == null || afterStop.IsDisposed, "saved automatic contact cannot reopen WAN while the service is stopped");
    }

    private static async Task ExpectDenied(Func<Task<QuicConnection>> attempt, string description)
    {
        try { await using var unexpected = await attempt(); }
        catch (InvalidOperationException) { Check(true, description); return; }
        throw new Exception(description);
    }

    private static async Task TestLimitsAndRetry(string root)
    {
        await using var node = await Node(Path.Combine(root, "limits"), new PeerTransportOptions
        {
            AutoConnectDiscoveredPeers = false,
            MaxConnectedPeers = 1,
            MaxConcurrentAttempts = 1,
            AttemptTimeout = TimeSpan.FromMilliseconds(200),
            InitialRetryDelay = TimeSpan.FromMilliseconds(600),
            MaxRetryDelay = TimeSpan.FromSeconds(2)
        });
        long generation = node.LifecycleGeneration;
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        Check(node.TryReservePeerTransport(first, generation) && node.TryReservePeerTransport(first, generation) &&
            !node.TryReservePeerTransport(second, generation), "capacity counts distinct peers and shares glare preparation slots");
        node.ReleasePeerTransport(first, generation);
        Check(!node.TryReservePeerTransport(second, generation), "one completed owner cannot release another owner's slot");
        node.ReleasePeerTransport(first, generation);
        Check(node.TryReservePeerTransport(second, generation), "failed or cancelled preparation frees capacity");
        node.ReleasePeerTransport(second, generation);

        await using var remote = await Node(Path.Combine(root, "unreachable"), new PeerTransportOptions { AutoConnectDiscoveredPeers = false });
        using var blackhole = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await node.ProcessIncomingPacketAsync(remote.GenerateHelloPayload(MessageType.Interrogation, true),
            (IPEndPoint)blackhole.Client.LocalEndPoint!, QP.TransportType.Wan);
        var peer = node.AvailablePeers[remote.CurrentPeer.Id];
        Check(node.TryReservePeerTransport(first, generation), "fixture fills incoming transport capacity");
        Guid incoming = Guid.NewGuid();
        await node.ProcessIncomingPacketAsync(Fixtures.WanHandshake.Request(remote, node, 45002, incoming),
            (IPEndPoint)blackhole.Client.LocalEndPoint!, QP.TransportType.Wan);
        var rejected = await node.IncomingHandshakeSessions[incoming].ResponsePayloadTcs.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Check(rejected[QP.MagicHeader.Length + 1 + 16] == (byte)HandShakeType.Decline && node.ActiveIncomingWorkerCount == 0,
            "authenticated incoming transport is declined at capacity without starting preparation");
        node.ReleasePeerTransport(first, generation);
        await Task.Delay(350);
        Check(peer.LastQuicConnectionAttemptUtc == null, "manual transport mode does not start automatic attempts");
        node.PeerTransport = node.PeerTransport with { AutoConnectDiscoveredPeers = true };
        await Wait(() => peer.LastQuicConnectionError != null, "first timed out attempt", 3);
        var firstAttempt = peer.LastQuicConnectionAttemptUtc;
        await Task.Delay(350);
        Check(peer.LastQuicConnectionAttemptUtc == firstAttempt && node.ReservedPeerTransportCount == 0,
            "failed automatic attempts release their slot and respect retry backoff");
        await Wait(() => peer.LastQuicConnectionAttemptUtc > firstAttempt, "automatic retry", 3);
        Check(!node.IsTrustedPeer(peer), "automatic retries never grant trust");
        await using var other = await Node(Path.Combine(root, "unreachable-2"), new PeerTransportOptions { AutoConnectDiscoveredPeers = false });
        using var otherBlackhole = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await node.ProcessIncomingPacketAsync(other.GenerateHelloPayload(MessageType.Interrogation, true),
            (IPEndPoint)otherBlackhole.Client.LocalEndPoint!, QP.TransportType.Wan);
        node.PeerTransport = node.PeerTransport with { MaxConnectedPeers = 2 };
        var secondPeer = node.AvailablePeers[other.CurrentPeer.Id];
        await Wait(() => secondPeer.LastQuicConnectionAttemptUtc != null, "second automatic peer attempt", 4);
        long observation = Stopwatch.GetTimestamp();
        bool bounded = true;
        while (Stopwatch.GetElapsedTime(observation) < TimeSpan.FromSeconds(2))
        {
            bounded &= node.ReservedPeerTransportCount <= 1;
            await Task.Delay(50);
        }
        Check(bounded, "scheduler respects concurrent attempt limit across multiple identities");
        await node.StopAsync();
        await node.StartAsync();
        Check(!node.TryReservePeerTransport(first, generation), "obsolete lifecycle cannot reserve transport after restart");
        Check(node.ReservedPeerTransportCount == 0, "restart clears preparation state");
    }
}
