using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using QuicPunch;
using QuicPunch.Discovery;
using QuicPunch.Helpers;
using QP = QuicPunch.QuicPunch;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunchTests.Tests;

internal static class WanMobilityTests
{
    public static async Task RunAsync()
    {
        RouteAgreementTests.Run();
        TestExactPairsAndNat64();
        await TestProgressiveStun();
        await TestStunAddressChangeBurst();
        await TestStunObservationWindow();
        await TestIdleStunSampling();
        string root = Path.Combine(Path.GetTempPath(), "qp-wan-mobility-" + Guid.NewGuid().ToString("N"));
        try
        {
            await TestQuicReadySendFailure(root);
            await TestAuthenticatedRouteChange(root);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    private static void TestExactPairsAndNat64()
    {
        using var peer = new PeerInfo
        {
            Addresses = new[] { "93.184.216.31", "93.184.216.32", "93.184.216.33", "93.184.216.34" }
                .Select(IPAddress.Parse).ToArray(),
            PortArray = [49000],
            ConnectionFlags = new() { PortMode = PortMode.Single }
        };
        peer.WanCandidates = peer.Addresses.Select(ip => new IPEndPoint(ip, 49000)).ToArray();
        Check(QuicPunchConnection.BuildProbeTargets(peer, null, 0).ToHashSet().SetEquals(peer.WanCandidates),
            "four IPv4 candidates sharing one port are all tried in the first round");
        peer.PortArray = [15001, 45001, 49000, 62000];
        peer.ConnectionFlags.PortMode = PortMode.Multiple;
        peer.WanCandidates = peer.Addresses.Zip(peer.PortArray, (ip, port) => new IPEndPoint(ip, port)).ToArray();
        Check(QuicPunchConnection.BuildProbeTargets(peer, null, 0).ToHashSet().SetEquals(peer.WanCandidates),
            "four sparse per-IP ports stay four destinations");
        CandidateEndpoint[] data = [new(new IPEndPoint(peer.Addresses[0], 60444), CandidateType.ServerReflexive)];
        Check(QuicPunchConnection.BuildProbeTargets(peer, data, 48100, exactDataFirst: true).SequenceEqual([data[0].EndPoint]),
            "first data rounds use the data socket's exact candidate without guessing the control ports");

        var examples = new (string Prefix, string Mapped)[]
        {
            ("2001:db8::/32", "2001:db8:c000:221::"),
            ("2001:db8:100::/40", "2001:db8:1c0:2:21::"),
            ("2001:db8:122::/48", "2001:db8:122:c000:2:2100::"),
            ("2001:db8:122:300::/56", "2001:db8:122:3c0:0:221::"),
            ("2001:db8:122:344::/64", "2001:db8:122:344:c0:2:2100::"),
            ("2001:db8:122:344::/96", "2001:db8:122:344::192.0.2.33")
        };
        Check(examples.All(example => Nat64Prefix.Embed(IPNetwork.Parse(example.Prefix), IPAddress.Parse("192.0.2.33"))
            .Equals(IPAddress.Parse(example.Mapped))), "NAT64 synthesis matches all six RFC 6052 prefix layouts");
    }

    private static async Task TestProgressiveStun()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var firstServer = (IPEndPoint)first.Client.LocalEndPoint!;
        var secondServer = (IPEndPoint)second.Client.LocalEndPoint!;
        using var coordinator = new NatPinCoordinator([firstServer, secondServer]);
        coordinator.SetUdpClient(socket);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.MappingChanged += (_, map) => { if (map.HasMapping) published.TrySetResult(); };
        var burst = coordinator.ExecuteBurstAsync(deadline.Token);
        byte[] firstRequest = (await first.ReceiveAsync(deadline.Token)).Buffer;
        byte[] secondRequest = (await second.ReceiveAsync(deadline.Token)).Buffer;
        var firstMap = new IPEndPoint(IPAddress.Parse("93.184.216.31"), 49000);
        var secondMap = new IPEndPoint(IPAddress.Parse("93.184.216.32"), 45001);
        coordinator.TryProcessIncoming(StunAnswer(firstRequest, firstMap), firstServer);
        await published.Task.WaitAsync(deadline.Token);
        Check(!burst.IsCompleted && coordinator.CurrentMapping.AggregatedHits.ContainsKey(firstMap),
            "the first validated mapping can be announced during the initial burst");
        coordinator.TryProcessIncoming(StunAnswer(secondRequest, secondMap), secondServer);
        Check((await burst).AggregatedHits.Keys.ToHashSet().SetEquals([firstMap, secondMap]),
            "the completed burst retains both exact IP and port pairs");

        coordinator.SetServerEndpoints([firstServer]);
        Check((await coordinator.ExecuteBurstAsync(deadline.Token)).HistorySamplesCount == 2 && first.Available == 0,
            "asking for the initial burst again on the same path does not send another request");
        var silentRebind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.MappingChanged += (_, map) =>
        {
            if (map.AggregatedHits.ContainsKey(secondMap))
                silentRebind.TrySetResult();
        };
        coordinator.Start(socket, deadline.Token);
        try
        {
            byte[] late = (await first.ReceiveAsync(deadline.Token)).Buffer;
            coordinator.InvalidateNetworkPath();
            Check(!coordinator.TryProcessIncoming(StunAnswer(late, firstMap), firstServer) && !coordinator.CurrentMapping.HasMapping,
                "switching paths clears the history and rejects late replies from the old listener generation");

            byte[] initial = (await first.ReceiveAsync(deadline.Token)).Buffer;
            long sent = Stopwatch.GetTimestamp();
            byte[] periodic = (await first.ReceiveAsync(deadline.Token)).Buffer;
            var interval = Stopwatch.GetElapsedTime(sent);
            Check(interval > TimeSpan.FromMilliseconds(600) && interval < TimeSpan.FromMilliseconds(1550),
                "the first periodic request is sent near 750 ms even if the initial request has not answered");
            Check(coordinator.TryProcessIncoming(StunAnswer(periodic, secondMap), firstServer), "the periodic request is accepted immediately");
            Check(coordinator.TryProcessIncoming(StunAnswer(initial, firstMap), firstServer), "the listener still accepts a late initial response");
            await silentRebind.Task.WaitAsync(deadline.Token);

            using var third = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var fourth = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            coordinator.AddServerEndpoints([secondServer, (IPEndPoint)third.Client.LocalEndPoint!, (IPEndPoint)fourth.Client.LocalEndPoint!]);
            await first.ReceiveAsync(deadline.Token); // First catalog entry in the ongoing rotation.
            long lastKnownProbe = Stopwatch.GetTimestamp();
            await first.ReceiveAsync(deadline.Token); // The fourth periodic probe revisits it.
            var knownInterval = Stopwatch.GetElapsedTime(lastKnownProbe);
            Check(knownInterval > TimeSpan.FromMilliseconds(1100) && knownInterval < TimeSpan.FromMilliseconds(2200),
                "a previously responsive server is revisited without waiting for the silent catalog entries");
        }
        finally { await coordinator.StopAsync(); }
    }

    private static async Task TestStunAddressChangeBurst()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var firstServer = (IPEndPoint)first.Client.LocalEndPoint!;
        var secondServer = (IPEndPoint)second.Client.LocalEndPoint!;
        var original = new IPEndPoint(IPAddress.Parse("93.184.216.31"), 49000);
        var remappedPort = new IPEndPoint(original.Address, 49001);
        var alternate = new IPEndPoint(IPAddress.Parse("93.184.216.32"), 49000);
        var changedAddress = new IPEndPoint(IPAddress.Parse("93.184.216.33"), 49000);
        using var coordinator = new NatPinCoordinator([firstServer]);
        coordinator.Start(socket, deadline.Token);
        try
        {
            var initial = await first.ReceiveAsync(deadline.Token);
            Check(coordinator.TryProcessIncoming(StunAnswer(initial.Buffer, original), firstServer), "the first server establishes a public IP baseline");
            coordinator.AddServerEndpoints([secondServer]);
            var burstServers = new HashSet<EndPoint>();
            coordinator.StunClient!.MappedAddressResolved += (_, result) =>
            {
                if (result.IsBurstSample) burstServers.Add(result.ServerEndpoint);
            };

            var sameAddress = await first.ReceiveAsync(deadline.Token);
            Check(coordinator.TryProcessIncoming(StunAnswer(sameAddress.Buffer, remappedPort), firstServer), "a port-only remap is recorded");
            var otherDestination = await second.ReceiveAsync(deadline.Token);
            Check(coordinator.TryProcessIncoming(StunAnswer(otherDestination.Buffer, alternate), secondServer) && burstServers.Count == 0,
                "the port-only remap leaves the next probe in the regular rotation");

            var changed = await first.ReceiveAsync(deadline.Token);
            while (second.Available > 0) await second.ReceiveAsync(deadline.Token);
            Check(coordinator.TryProcessIncoming(StunAnswer(changed.Buffer, changedAddress), firstServer) && burstServers.Count == 0,
                "a different address from another server does not trigger a burst before a same-server change");

            var burst = await Task.WhenAll(first.ReceiveAsync(deadline.Token).AsTask(), second.ReceiveAsync(deadline.Token).AsTask());
            Check(coordinator.TryProcessIncoming(StunAnswer(burst[0].Buffer, changedAddress), firstServer) &&
                coordinator.TryProcessIncoming(StunAnswer(burst[1].Buffer, alternate), secondServer) &&
                burstServers.SetEquals([firstServer, secondServer]), "the change triggers a new burst across the catalog including the reporting server");
            Check(coordinator.CurrentMapping.AggregatedHits.ContainsKey(remappedPort),
                "a STUN address change retains other recent observations for NAT classification");

            var networkChange = coordinator.RefreshForNetworkChangeAsync(deadline.Token);
            Check(!coordinator.CurrentMapping.HasMapping, "an explicit network change clears the previous path immediately");
            var newPath = await Task.WhenAll(first.ReceiveAsync(deadline.Token).AsTask(), second.ReceiveAsync(deadline.Token).AsTask());
            bool accepted = coordinator.TryProcessIncoming(StunAnswer(newPath[0].Buffer, original), firstServer) &&
                coordinator.TryProcessIncoming(StunAnswer(newPath[1].Buffer, alternate), secondServer);
            await networkChange;
            Check(accepted && coordinator.CurrentMapping.HasMapping,
                "an explicit network change starts another burst even during the STUN refresh cooldown");
        }
        finally { await coordinator.StopAsync(); }
    }

    private static async Task TestStunObservationWindow()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var servers = Enumerable.Range(0, 42).Select(_ => new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))).ToArray();
        var endpoints = servers.Select(server => (IPEndPoint)server.Client.LocalEndPoint!).ToArray();
        var clock = new ObservationClock();
        using var coordinator = new NatPinCoordinator(endpoints, clock);
        coordinator.SetUdpClient(socket);
        var initialMap = new IPEndPoint(IPAddress.Parse("93.184.216.31"), 49000);
        var rollingMap = new IPEndPoint(IPAddress.Parse("93.184.216.32"), 49001);
        var oldestRollingMap = new IPEndPoint(IPAddress.Parse("93.184.216.33"), 49002);

        try
        {
            using var seedDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var receives = servers.Select((server, index) => ReceiveSeedAsync(server, endpoints[index], seedDeadline.Token)).ToList();
            var burst = coordinator.ExecuteBurstAsync(deadline.Token);
            for (int i = 0; i < 40; i++)
            {
                var received = await Task.WhenAny(receives);
                receives.Remove(received);
                await received;
            }
            // The burst snapshot only covers the initial collection window.
            // Count all 40 processed replies, including those scheduled after it closed.
            await burst;
            Check(coordinator.CurrentMapping.AggregatedHits.GetValueOrDefault(initialMap) == 40 && receives.All(task => !task.IsCompleted),
                "the bootstrap sends exactly 40 requests when the catalog is larger");
            await seedDeadline.CancelAsync();
            try { await Task.WhenAll(receives); }
            catch (OperationCanceledException) when (seedDeadline.IsCancellationRequested) { }

            clock.Now = TimeSpan.FromSeconds(20);
            var sampleServer = endpoints[0];
            for (int i = 0; i < 41; i++)
            {
                await coordinator.StunClient!.SendRequest(deadline.Token, [sampleServer], isBurstSample: false);
                var sample = await servers[0].ReceiveAsync(deadline.Token);
                var mapped = i == 0 ? oldestRollingMap : rollingMap;
                if (!coordinator.TryProcessIncoming(StunAnswer(sample.Buffer, mapped), sampleServer))
                    throw new InvalidOperationException("Rolling STUN response was rejected.");
            }

            var warm = coordinator.CurrentMapping;
            Check(warm.HistorySamplesCount == 80 && warm.AggregatedHits.GetValueOrDefault(initialMap) == 40 &&
                warm.AggregatedHits.GetValueOrDefault(rollingMap) == 40 && !warm.AggregatedHits.ContainsKey(oldestRollingMap),
                "the capped rolling FIFO evicts its oldest sample without evicting bootstrap samples");

            clock.Now = TimeSpan.FromSeconds(40);
            var aged = new TaskCompletionSource<NatMappingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.MappingChanged += (_, mapping) =>
            {
                if (mapping.HistorySamplesCount == 40) aged.TrySetResult(mapping);
            };
            coordinator.Start(socket, deadline.Token);
            var current = await aged.Task.WaitAsync(deadline.Token);
            Check(current.AggregatedHits.Count == 1 && current.AggregatedHits.GetValueOrDefault(rollingMap) == 40 &&
                current.ConnectionFlags.PortMode == PortMode.Single && current.MostUsedPort == rollingMap.Port,
                "the live NAT classification drops the initial cohort after 40 seconds without needing a reply");

            clock.Now = TimeSpan.FromSeconds(60);
            var empty = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.MappingChanged += (_, mapping) => { if (!mapping.HasMapping) empty.TrySetResult(); };
            if (coordinator.CurrentMapping.HasMapping) await empty.Task.WaitAsync(deadline.Token);
            Check(coordinator.GetStunHitsSnapshot().Count == 0, "rolling samples also expire after 40 seconds with no responses");
        }
        finally
        {
            await coordinator.StopAsync();
            foreach (var server in servers) server.Dispose();
        }

        async Task ReceiveSeedAsync(UdpClient server, IPEndPoint endpoint, CancellationToken token)
        {
            var seed = await server.ReceiveAsync(token);
            if (!coordinator.TryProcessIncoming(StunAnswer(seed.Buffer, initialMap), endpoint))
                throw new InvalidOperationException("Initial STUN response was rejected.");
        }
    }

    private static async Task TestIdleStunSampling()
    {
        (TimeSpan? Idle, double Seconds)[] intervals =
        [
            (null, 0.75), (TimeSpan.Zero, 1.5), (TimeSpan.FromSeconds(59), 1.5),
            (TimeSpan.FromMinutes(1), 5), (TimeSpan.FromMinutes(3), 15),
            (TimeSpan.FromMinutes(5), 30), (TimeSpan.FromMinutes(10), 90), (TimeSpan.FromHours(1), 90)
        ];
        Check(intervals.All(sample => NatPinCoordinator.SamplingIntervalForIdleTime(sample.Idle) == TimeSpan.FromSeconds(sample.Seconds)),
            "the STUN idle schedule rises from 750 ms to a 90-second ceiling");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)server.Client.LocalEndPoint!;
        var secondEndpoint = (IPEndPoint)second.Client.LocalEndPoint!;
        var mapped = new IPEndPoint(IPAddress.Parse("93.184.216.31"), 49000);
        var clock = new ObservationClock();
        using var coordinator = new NatPinCoordinator([endpoint, secondEndpoint], clock);
        var burstPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.MappingChanged += (_, mapping) =>
        {
            if (mapping.AggregatedHits.Count == 2) burstPublished.TrySetResult();
        };
        coordinator.SetDeviceIdleTime(TimeSpan.FromMinutes(10));
        coordinator.Start(listener, deadline.Token);
        try
        {
            var initial = await server.ReceiveAsync(deadline.Token);
            Check(coordinator.TryProcessIncoming(StunAnswer(initial.Buffer, mapped), endpoint), "entering deep idle still allows the initial burst");
            var secondInitial = await second.ReceiveAsync(deadline.Token);
            var secondMapped = new IPEndPoint(mapped.Address, mapped.Port + 1);
            Check(coordinator.TryProcessIncoming(StunAnswer(secondInitial.Buffer, secondMapped), secondEndpoint), "the idle listener accepts another burst response");
            await burstPublished.Task.WaitAsync(TimeSpan.FromSeconds(2), deadline.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
            Check(server.Available == 0 && second.Available == 0, "burst results publish promptly without sending another probe at the active interval");

            clock.Now = TimeSpan.FromSeconds(94);
            Check(coordinator.ComputeAggregatedMapping().HasMapping, "a confirmed deep-idle mapping stays valid through the next probe and response window");
            clock.Now = TimeSpan.FromSeconds(95);
            Check(!coordinator.ComputeAggregatedMapping().HasMapping, "a missed deep-idle probe cannot keep the old mapping indefinitely");

            coordinator.SetServerEndpoints([endpoint]);
            coordinator.SetDeviceIdleTime(null);
            var resumed = await server.ReceiveAsync(deadline.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(2), deadline.Token);
            Check(coordinator.TryProcessIncoming(StunAnswer(resumed.Buffer, mapped), endpoint), "returning to active sampling interrupts the 90-second wait");
        }
        finally { await coordinator.StopAsync(); }
    }

    private sealed class ObservationClock : TimeProvider
    {
        private long _ticks;
        internal TimeSpan Now { set => Interlocked.Exchange(ref _ticks, value.Ticks); }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    }

    private static byte[] StunAnswer(byte[] request, IPEndPoint mapped)
    {
        byte[] response = new byte[32];
        request.CopyTo(response, 0);
        BinaryPrimitives.WriteUInt16BigEndian(response, 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), 12);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(20), 0x0020);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(22), 8);
        response[25] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(26), (ushort)(mapped.Port ^ 0x2112));
        byte[] address = mapped.Address.GetAddressBytes();
        for (int i = 0; i < 4; i++) response[28 + i] = (byte)(address[i] ^ response[4 + i]);
        return response;
    }

    private static async Task TestQuicReadySendFailure(string root)
    {
        if (!Socket.OSSupportsIPv6) return;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var server = CreateNode(Path.Combine(root, "ready-server"));
        await using var client = CreateNode(Path.Combine(root, "ready-client"));
        server.WanEnabled = false;
        await server.StartAsync(deadline.Token);
        using var control = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        server.udp = control;
        using var alternate = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        var alternateEndPoint = (IPEndPoint)alternate.Client.LocalEndPoint!;
        using var peer = new PeerInfo
        {
            SessionNonce = client.CurrentPeer.ControlNonce(),
            ActiveEndPoint = new IPEndPoint(IPAddress.Loopback, alternateEndPoint.Port),
            WanCandidates = [alternateEndPoint]
        };
        peer.SetDevice(client.CertManager.ExportPublicDevice(), client.CurrentPeer.CertHash, 1);
        peer.InitSession(server);
        Check(!control.Client.DualMode && QuicPunchConnection.BuildProbeTargets(peer, null, 0)
            .SequenceEqual([peer.ActiveEndPoint, alternateEndPoint]), "unusable IPv4 route precedes the reachable IPv6 alternate");
        try
        {
            await server.SendResponseAsync([0], peer.ActiveEndPoint!, QP.TransportType.Wan);
            throw new InvalidOperationException("The unusable route must cause a socket send failure.");
        }
        catch (SocketException) { }

        await server.SendQuicReadyAsync(peer, Guid.NewGuid(), 43000, QP.TransportType.Wan, deadline.Token);
        var datagram = await alternate.ReceiveAsync(deadline.Token);
        Check(datagram.Buffer.Length == 44 && ControlExchange.IsFrame(datagram.Buffer) && datagram.Buffer[4] == 1,
            "a QUIC_READY send failure leaves the next candidate eligible");

        // With no reachable control destination, the client can still dial the data endpoint.
        peer.WanCandidates = [];
        using var dataSocket = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        var dataEndPoint = (IPEndPoint)dataSocket.Client.LocalEndPoint!;
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accept = QuicPunchConnection.TryRunServer(dataEndPoint.Port, server.CertManager.Device, peer.CertHash,
            dataSocket, deadline.Token, async () =>
            {
                await server.SendQuicReadyAsync(peer, Guid.NewGuid(), (ushort)dataEndPoint.Port, QP.TransportType.Wan, deadline.Token);
                listening.SetResult();
            });
        await await Task.WhenAny(listening.Task, accept).WaitAsync(deadline.Token);
        var connected = await QuicPunchConnection.TryRunClient(dataEndPoint, client.CertManager.Device,
            server.CurrentPeer.CertHash, 0, null, deadline.Token);
        var accepted = await accept;
        await using var clientConnection = connected.Connection;
        await using var serverConnection = accepted.Connection;
        await using var clientStream = connected.Stream;
        await using var serverStream = accepted.Stream;
        Check(clientStream != null && serverStream != null,
            "the QUIC listener accepts an authenticated connection when every QUIC_READY send fails");
    }

    private static async Task TestAuthenticatedRouteChange(string root)
    {
        await using var desktop = CreateNode(Path.Combine(root, "desktop"));
        await using var phone = CreateNode(Path.Combine(root, "phone"));
        using var oldRoute = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var oldEndPoint = (IPEndPoint)oldRoute.Client.LocalEndPoint!;
        await Task.WhenAll(desktop.StartAsync(deadline.Token), phone.StartAsync(deadline.Token));
        await Task.WhenAll(desktop.Mailbox.StopAsync(), phone.Mailbox.StopAsync());
        desktop.TrustPeer(phone.CurrentPeer.CertHash);
        phone.TrustPeer(desktop.CurrentPeer.CertHash);

        phone.CurrentPeer.Addresses = [IPAddress.Loopback];
        phone.CurrentPeer.PortArray = [(ushort)oldEndPoint.Port];
        phone.CurrentPeer.PreferredPort = (ushort)oldEndPoint.Port;
        desktop.CurrentPeer.Addresses = [IPAddress.Loopback];
        desktop.CurrentPeer.PortArray = [(ushort)desktop.LocalBoundPort];
        desktop.CurrentPeer.PreferredPort = (ushort)desktop.LocalBoundPort;
        await desktop.ProcessIncomingPacketAsync(phone.GenerateHelloPayload(MessageType.Interrogation, true),
            oldEndPoint, QP.TransportType.Wan);
        var contact = desktop.AvailablePeers[phone.CurrentPeer.Id];
        desktop.PeerStore!.AddOrUpdate(contact, autoConnect: true, save: true, nostrPubKey: phone.CertManager.NostrPublicKeyHex);
        desktop.Discovery.WanNostrDiscoveryEnabled = true;
        var connecting = desktop.EnsureMultiplexerConnectedAsync(contact, cancellationToken: deadline.Token);
        // Reassemble the authenticated request on the old control path, but
        // deliberately do not answer it. A QNX2 offer alone could be a Hello.
        var exchange = new ControlExchange();
        while (true)
        {
            var packet = await oldRoute.ReceiveAsync(deadline.Token);
            var (record, _) = await exchange.ProcessAsync(oldRoute, packet.Buffer, packet.RemoteEndPoint,
                false, static address => address, deadline.Token);
            if (record != null && record.AsSpan().StartsWith(QP.MagicHeader) &&
                record[QP.MagicHeader.Length] == (byte)MessageType.Handshake) break;
        }
        Check(Equals(contact.ActiveEndPoint, oldEndPoint) && !connecting.IsCompleted, "negotiation starts against the silent old control path");

        phone.CurrentPeer.PortArray = [(ushort)phone.LocalBoundPort];
        phone.CurrentPeer.PreferredPort = (ushort)phone.LocalBoundPort;
        phone.InvalidateTokenCache();
        string announcement = phone.Discovery.GetWanNostrDiscoveryPayload()!;
        long announced = Stopwatch.GetTimestamp();
        desktop.Discovery.OnWanNostrEventDiscovered(phone.CertManager.NostrPublicKeyHex, announcement);
        while (contact.ActiveEndPoint?.Port != phone.LocalBoundPort)
            await Task.Delay(5, deadline.Token);
        Check(Stopwatch.GetElapsedTime(announced) < TimeSpan.FromMilliseconds(500),
            "a signed update verifies the new route within 500 ms without waiting for the old handshake");

        var mux = await connecting.WaitAsync(TimeSpan.FromSeconds(8), deadline.Token);
        Check(!mux.IsDisposed && ReferenceEquals(mux.Peer, contact), "the original connection task finishes over the new authenticated path");
        desktop.Discovery.OnWanNostrEventDiscovered(phone.CertManager.NostrPublicKeyHex, announcement);
        Check(!desktop.ActiveInterrogations.Values.Any(attempt => attempt.VerifyRoute && attempt.Peer.Id == contact.Id),
            "a repeated announcement does not restart an already validated route check");
    }

    private static QP CreateNode(string path)
    {
        var node = new QP(appDataPath: path, listeningPort: 0)
        {
            EnableUpnp = false,
            StunServerEndpoints = [new IPEndPoint(IPAddress.Loopback, 9)],
            PeerTransport = new() { AutoConnectDiscoveredPeers = false }
        };
        node.Discovery.LanDiscoveryPort = 0;
        node.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
        node.ReputationFilter?.Dispose();
        node.ReputationFilter = null;
        return node;
    }
}
