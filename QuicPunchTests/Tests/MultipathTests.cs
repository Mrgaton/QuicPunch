// Una conexión por varias redes a la vez: cortes sin aviso, redes que desaparecen, vuelta a la mejor y versiones que no lo admiten.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Multipath;
using QuicPunch.Security;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class MultipathTests
{
    private const string Main = MultipathLink.PrimaryId, Lte = "lte";

    public static async Task RunAsync(string[] args)
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        if (Array.IndexOf(args, "--lab") is >= 0 and var lab) { await RunLabAsync(args[lab + 1], args[lab + 2]); return; }
        if (args.Contains("--throughput")) { await MeasureAsync(); return; }
        if (args.Contains("--load")) { await TestSharedLoadAsync(); await TestBothSidesAsync(); return; }
        TestAnnouncement();
        foreach (bool phoneListens in new[] { false, true })
        {
            await TestSilentCutAsync(phoneListens);
            await TestIdleCutAsync(phoneListens);
            await TestLightCutAsync(phoneListens);
        }
        await TestUnstableAsync();
        await TestSharedLoadAsync();
        await TestBothSidesAsync();
        await TestNetworkGoneAsync();
        await TestAddressChangeAsync();
        await TestEverythingLostAsync();
        await TestForgedPacketsAsync();
        await TestNodesAsync(both: true);
        await TestNodesAsync(both: false);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }

    private static void TestAnnouncement()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32), other = RandomNumberGenerator.GetBytes(32);
        foreach (var support in Enum.GetValues<PathSupport>())
            foreach (bool masks in new[] { false, true })
            {
                var challenge = ConnectivityProbe.NewChallenge(secret, masks, support);
                Check(ConnectivityProbe.AnnouncedPaths(challenge, secret) == support && ConnectivityProbe.AnnouncedPaths(challenge, other) == PathSupport.None &&
                    ConnectivityProbe.AnnouncesMask(challenge, secret) == masks, $"a probe announces {support} without changing what earlier versions read (masked: {masks})");
            }
        bool Uses(PathSupport own, PathSupport peer) => new ProbeCapabilities(own) { PeerPaths = peer }.UsesPaths;
        Check(!Uses(PathSupport.Supported, PathSupport.Supported) && Uses(PathSupport.Supported, PathSupport.Wanted) && Uses(PathSupport.Wanted, PathSupport.Supported) &&
            !Uses(PathSupport.Wanted, PathSupport.None) && !Uses(PathSupport.None, PathSupport.Wanted), "several paths are used when both can and one of them gains from it");
    }

    private sealed class Side(string name, params NetworkUplink[] uplinks)
    {
        internal volatile NetworkUplink[] Uplinks = uplinks;
        internal MultipathLink Link = null!;
        internal QuicConnection Connection = null!;
        internal readonly string Name = name;
        internal volatile bool ShareMobileData;
        internal MultipathHost Host => new(() => Uplinks, () => [], AggregateMobileData: () => ShareMobileData);
    }

    private static NetworkUplink Net(string id, bool metered = false, bool isDefault = false) =>
        new(id, [IPAddress.Loopback], metered, isDefault, _ => { });

    private sealed class Pair : IAsyncDisposable
    {
        internal readonly Side Phone = new("phone", Net("wifi", isDefault: true), Net(Lte, metered: true));
        internal readonly Side Computer = new("computer", Net("cable", isDefault: true));
        internal QuicConnection Listener = null!, Client = null!;
        internal byte[] Secret = RandomNumberGenerator.GetBytes(32);
        private readonly PqIdentity _a = PqIdentity.Ephemeral(), _b = PqIdentity.Ephemeral();

        internal static async Task<Pair> CreateAsync(bool phoneListens, CancellationToken token, bool activate = true, bool share = false)
        {
            var pair = new Pair();
            pair.Phone.ShareMobileData = share;
            var (server, client) = phoneListens ? (pair.Phone, pair.Computer) : (pair.Computer, pair.Phone);
            UdpClient Socket()
            {
                var socket = EndpointAddressCodec.CreateUdpClient();
                QP.ConfigureUdpSocket(socket);
                socket.Client.Bind(new IPEndPoint(EndpointAddressCodec.BindAddress(socket), 0));
                return socket;
            }
            UdpClient s = Socket(), c = Socket();
            IPEndPoint At(UdpClient socket) => new(IPAddress.Loopback, ((IPEndPoint)socket.Client.LocalEndPoint!).Port);
            var (serverAt, clientAt) = (At(s), At(c));
            server.Link = new MultipathLink(s, clientAt, null, pair.Secret, server: true, server.Host);
            client.Link = new MultipathLink(c, serverAt, null, pair.Secret, server: false, client.Host);
            var native = MsQuicBridgeTransport.Create(pair._a, pair._b.Pin, paths: server.Link);
            server.Link.OpenLocal();
            native.ListenLocal();
            await server.Link.AttachAsync(native, token);
            var remote = MsQuicBridgeTransport.Create(pair._b, pair._a.Pin, serverAt, paths: client.Link);
            remote.Connect(client.Link.OpenLocal(), 0);
            await client.Link.AttachAsync(remote, token);
            await Task.WhenAll(native.WaitConnectedAsync(token), remote.WaitConnectedAsync(token));
            native.OwnsPaths = remote.OwnsPaths = true;
            pair.Listener = server.Connection = QuicConnection.FromTransport(native);
            pair.Client = client.Connection = QuicConnection.FromTransport(remote);
            if (activate)
            {
                pair.Phone.Link.Activate();
                pair.Computer.Link.Activate();
                await Until(() => pair.Phone.Link.UsablePaths.Any(path => path.Uplink == Lte) && pair.Computer.Link.UsablePaths.Any(path => path.Metered),
                    "both sides verify the path over mobile data", token);
            }
            return pair;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Listener.DisposeAsync();
            _a.Dispose();
            _b.Dispose();
        }
    }

    private static async Task Until(Func<bool> condition, string message, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        try { while (!condition()) await Task.Delay(10, token); }
        catch (OperationCanceledException) { throw new Exception("Never happened: " + message); }
        Console.WriteLine($"PASS: {message} ({watch.ElapsedMilliseconds} ms)");
    }

    // Numbered blocks in both directions. Nothing may be lost, repeated or stopped for long.
    private sealed class Traffic
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task[] _tasks;
        internal long LongestGap, Blocks;

        private readonly int _size, _pause;

        /// <param name="light">Like a call: 200 bytes every 20 ms. Otherwise 1.6 MB per second.</param>
        /// <param name="heavy">As much as the network takes, up to 4 MB per second or more.</param>
        internal Traffic(QuicConnection client, QuicConnection server, CancellationToken token, bool light = false, bool heavy = false)
        {
            (_size, _pause) = light ? (200, 20) : heavy ? (65536, 1) : (8192, 5);
            _tasks = Start(client, server, token).Result;
        }

        private async Task<Task[]> Start(QuicConnection client, QuicConnection server, CancellationToken token)
        {
            var outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token).ConfigureAwait(false);
            await outbound.WriteAsync(new byte[_size], token).ConfigureAwait(false);
            var inbound = await server.AcceptInboundStreamAsync(token).ConfigureAwait(false);
            return [Write(outbound, 1), Write(inbound, 0), Read(inbound, token), Read(outbound, token)];
        }

        private async Task Write(QuicStream stream, long number)
        {
            byte[] block = new byte[_size];
            while (!_stop.IsCancellationRequested)
            {
                BinaryPrimitives.WriteInt64LittleEndian(block, number++);
                await stream.WriteAsync(block).ConfigureAwait(false);
                await Task.Delay(_pause).ConfigureAwait(false);
            }
            BinaryPrimitives.WriteInt64LittleEndian(block, -number);
            await stream.WriteAsync(block).ConfigureAwait(false);
        }

        private async Task Read(QuicStream stream, CancellationToken token)
        {
            byte[] block = new byte[_size];
            long last = Environment.TickCount64;
            for (long expected = 0; ; expected++)
            {
                await stream.ReadExactlyAsync(block, token).ConfigureAwait(false);
                long now = Environment.TickCount64, gap = now - last, number = BinaryPrimitives.ReadInt64LittleEndian(block);
                last = now;
                lock (_stop) LongestGap = Math.Max(LongestGap, gap);
                Interlocked.Increment(ref Blocks);
                if (number == -expected && expected != 0) return;
                if (number != expected) throw new Exception($"Block {number} instead of {expected}.");
            }
        }

        internal long TakeGap() { lock (_stop) { long gap = LongestGap; LongestGap = 0; return gap; } }
        internal async Task FinishAsync()
        {
            _stop.Cancel();
            await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
    }

    private static async Task TestSilentCutAsync(bool phoneListens)
    {
        string role = phoneListens ? "the phone listens" : "the phone connects";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var pair = await Pair.CreateAsync(phoneListens, deadline.Token);
        var (phone, computer) = (pair.Phone.Link, pair.Computer.Link);
        Check(phone.ActiveUplink == Main && phone.LocalEndPoint!.Port != 0 && !pair.Phone.Connection.RemoteEndPoint!.Equals(null) &&
            ((IPEndPoint)pair.Phone.Connection.RemoteEndPoint).Port == computer.LocalEndPoint!.Port,
            $"Wi-Fi carries the traffic while it works and the connection reports the real addresses ({role})");
        var traffic = new Traffic(pair.Client, pair.Listener, deadline.Token);
        await Task.Delay(700, deadline.Token);
        traffic.TakeGap();
        var before = computer.RemoteEndPoint;
        phone.Blackout = uplink => uplink == Main;
        await Until(() => phone.ActiveUplink == Lte && !computer.RemoteEndPoint.Equals(before), $"both sides leave a Wi-Fi that dies without any error ({role})", deadline.Token);
        await Task.Delay(1500, deadline.Token);
        long gap = traffic.TakeGap();
        Check(gap < 400, $"a large transfer stops for {gap} ms, less than the 400 ms allowed ({role})");
        phone.Blackout = null;
        await Until(() => phone.ActiveUplink == Main && computer.RemoteEndPoint.Equals(before), $"the traffic returns to Wi-Fi once it answers again ({role})", deadline.Token);
        await Task.Delay(500, deadline.Token);
        gap = traffic.TakeGap();
        Check(gap < 500, $"returning does not interrupt anything ({gap} ms, {role})");
        long blocks = traffic.Blocks;
        await traffic.FinishAsync();
        Check(blocks > 200 && !pair.Client.IsTransportClosed && !pair.Listener.IsTransportClosed, $"{blocks} blocks arrive complete and in order over the same connection ({role})");
    }

    private static async Task TestIdleCutAsync(bool phoneListens)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var pair = await Pair.CreateAsync(phoneListens, deadline.Token);
        await Task.Delay(1000, deadline.Token);
        pair.Phone.Link.Blackout = uplink => uplink == Main;
        await Task.Delay(300, deadline.Token);
        var watch = Stopwatch.StartNew();
        var sender = pair.Computer.Connection;
        var receiver = pair.Phone.Connection;
        await using var stream = await sender.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, deadline.Token);
        await stream.WriteAsync(new byte[] { 42 }, deadline.Token);
        await using var arrived = await receiver.AcceptInboundStreamAsync(deadline.Token);
        byte[] one = new byte[1];
        await arrived.ReadExactlyAsync(one, deadline.Token);
        Check(one[0] == 42 && watch.ElapsedMilliseconds < 1500, $"the first message after a silent cut takes {watch.ElapsedMilliseconds} ms (phone listens: {phoneListens})");
    }

    private static async Task TestLightCutAsync(bool phoneListens)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var pair = await Pair.CreateAsync(phoneListens, deadline.Token);
        var traffic = new Traffic(pair.Client, pair.Listener, deadline.Token, light: true);
        await Task.Delay(1500, deadline.Token);
        long usual = traffic.TakeGap();
        pair.Phone.Link.Blackout = uplink => uplink == Main;
        await Task.Delay(1500, deadline.Token);
        long gap = traffic.TakeGap();
        await traffic.FinishAsync();
        Check(gap < 100, $"a call does not notice the cut: {gap} ms between packets, {usual} ms before it (phone listens: {phoneListens})");
    }

    // A large transfer fills Wi-Fi and what does not fit goes over mobile data, only if its owner allows it. Either can fail meanwhile.
    private static async Task TestSharedLoadAsync()
    {
        foreach (bool share in new[] { false, true })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(80));
            await using var pair = await Pair.CreateAsync(false, deadline.Token, share: share);
            var phone = pair.Phone.Link;
            string? cut = null;
            // Each network lets through a number of packets per second, in both directions together.
            var buckets = new Dictionary<string, (double Tokens, long At)>();
            int mobilePackets = 0;
            phone.Blackout = uplink =>
            {
                if (uplink == Volatile.Read(ref cut)) return true;
                lock (buckets)
                {
                    if (uplink == Lte) mobilePackets++;
                    long now = Stopwatch.GetTimestamp();
                    double rate = uplink == Main ? 2000 : 1500;
                    var (tokens, at) = buckets.GetValueOrDefault(uplink, (100, now));
                    tokens = Math.Min(100, tokens + (now - at) * rate / Stopwatch.Frequency);
                    buckets[uplink] = (tokens >= 1 ? tokens - 1 : tokens, now);
                    return tokens < 1;
                }
            };
            await using var outbound = await pair.Client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, deadline.Token);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var write = Task.Run(async () =>
            {
                byte[] block = new byte[1 << 14];
                for (int number = 0; !stop.IsCancellationRequested; number++)
                {
                    block.AsSpan().Fill((byte)number);
                    await outbound.WriteAsync(block, deadline.Token);
                }
                outbound.CompleteWrites();
            });
            long received = 0, longest = 0;
            await using var inbound = await pair.Listener.AcceptInboundStreamAsync(deadline.Token);
            var read = Task.Run(async () =>
            {
                byte[] block = new byte[1 << 14];
                long last = Environment.TickCount64;
                for (int number = 0; ; number++)
                {
                    int length = await inbound.ReadAtLeastAsync(block, block.Length, throwOnEndOfStream: false, deadline.Token);
                    if (length == 0) return;
                    if (length != block.Length || block.AsSpan().ContainsAnyExcept((byte)number)) throw new Exception($"Block {number} is not what was sent.");
                    Interlocked.Add(ref received, length);
                    long now = Environment.TickCount64;
                    Interlocked.Exchange(ref longest, Math.Max(Interlocked.Read(ref longest), now - last));
                    last = now;
                }
            });
            await Task.Delay(5000, deadline.Token);
            int mobile = Volatile.Read(ref mobilePackets);
            Check((share ? mobile > 1000 : mobile < 600) && phone.ActiveUplink == Main, share ? $"a large upload also uses mobile data when its owner allows it ({mobile} packets, {received / 1e6:F1} MB in total)"
                : $"a large upload does not spend mobile data by default ({mobile} packets, {received / 1e6:F1} MB in total)");
            if (share)
            {
                foreach (string network in new[] { Lte, Main })
                {
                    Interlocked.Exchange(ref longest, 0);
                    Volatile.Write(ref cut, network);
                    await Task.Delay(2500, deadline.Token);
                    Check(Interlocked.Read(ref longest) < 700 && !read.IsFaulted, $"losing {(network == Main ? "Wi-Fi" : "mobile data")} in the middle stops the upload for {longest} ms");
                    Volatile.Write(ref cut, null);
                    await Task.Delay(4000, deadline.Token);
                }
            }
            stop.Cancel();
            await write;
            await read;
            Check(received > 1 << 20 && !pair.Client.IsTransportClosed, $"{received / 1e6:F0} MB arrive complete and in order");
        }
    }

    // Two phones: each has Wi-Fi and mobile data. Permission can change during the transfer, and both can lose a network.
    private static async Task TestBothSidesAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var pair = await Pair.CreateAsync(false, deadline.Token);
        pair.Computer.Uplinks = [Net("cable", isDefault: true), Net("lte2", metered: true)];
        pair.Computer.Link.Refresh();
        await Until(() => pair.Phone.Link.UsablePaths.Length == 4 && pair.Computer.Link.UsablePaths.Length == 4, "two devices with two networks each verify the four combinations", deadline.Token);
        string? cut = null;
        int phoneMobile = 0, computerMobile = 0;
        // Wi-Fi is full at 1500 packets per second.
        double tokens = 100;
        long at = Stopwatch.GetTimestamp();
        var gate = new object();
        pair.Phone.Link.Blackout = uplink =>
        {
            if (uplink == Volatile.Read(ref cut)) return true;
            if (uplink == Lte) { Interlocked.Increment(ref phoneMobile); return false; }
            lock (gate)
            {
                long now = Stopwatch.GetTimestamp();
                tokens = Math.Min(100, tokens + (now - at) * 1500d / Stopwatch.Frequency);
                at = now;
                if (tokens < 1) return true;
                tokens--;
                return false;
            }
        };
        pair.Computer.Link.Blackout = uplink => { if (uplink == "lte2") Interlocked.Increment(ref computerMobile); return false; };
        var traffic = new Traffic(pair.Client, pair.Listener, deadline.Token, heavy: true);
        await Task.Delay(3000, deadline.Token);
        int before = Volatile.Read(ref phoneMobile);
        Check(before < 600, $"with permission from nobody the load stays on Wi-Fi ({before} packets over mobile data)");
        void Allow(bool allowed)
        {
            pair.Phone.ShareMobileData = pair.Computer.ShareMobileData = allowed;
            pair.Phone.Link.SharingChanged();
            pair.Computer.Link.SharingChanged();
        }
        Allow(true);
        await Task.Delay(3000, deadline.Token);
        int during = Volatile.Read(ref phoneMobile) - before;
        Check(during > 1000, $"allowing it takes effect on the open connection ({during} packets)");
        Allow(false);
        await Task.Delay(500, deadline.Token);
        int mark = Volatile.Read(ref phoneMobile);
        await Task.Delay(2500, deadline.Token);
        int after = Volatile.Read(ref phoneMobile) - mark;
        Check(after < 600, $"and so does withdrawing it ({after} packets)");
        traffic.TakeGap();
        Volatile.Write(ref cut, Main);
        await Until(() => pair.Phone.Link.ActiveUplink == Lte, "without Wi-Fi the spare mobile data takes everything", deadline.Token);
        await Task.Delay(1000, deadline.Token);
        long gap = traffic.TakeGap();
        Check(gap < 700, $"the transfer stops for {gap} ms");
        await traffic.FinishAsync();
        Check(!pair.Client.IsTransportClosed, "and the connection is the same");
    }

    // At the edge of the coverage: Wi-Fi answers most of the time, but it goes silent every moment.
    private static async Task TestUnstableAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        await using var pair = await Pair.CreateAsync(false, deadline.Token);
        var traffic = new Traffic(pair.Client, pair.Listener, deadline.Token);
        long start = Environment.TickCount64;
        pair.Phone.Link.Blackout = uplink => uplink == Main && (Environment.TickCount64 - start) % 1000 > 800;
        await Until(() => pair.Phone.Link.ActiveUplink == Lte, "a Wi-Fi that keeps failing gives way to mobile data", deadline.Token);
        await Task.Delay(3000, deadline.Token);
        Check(pair.Phone.Link.ActiveUplink == Lte, "and the connection does not jump back while it is still failing");
        pair.Phone.Link.Blackout = null;
        await Until(() => pair.Phone.Link.ActiveUplink == Main, "a Wi-Fi that stays calm is used again", deadline.Token);
        await traffic.FinishAsync();
    }

    private static async Task TestNetworkGoneAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var pair = await Pair.CreateAsync(false, deadline.Token);
        var traffic = new Traffic(pair.Client, pair.Listener, deadline.Token);
        await Task.Delay(300, deadline.Token);
        // Wi-Fi off: Android reports mobile data as the main network, and the main socket now leaves through it.
        pair.Phone.Link.Blackout = uplink => uplink == Main;
        pair.Phone.Uplinks = [Net(Lte, metered: true, isDefault: true)];
        traffic.TakeGap();
        pair.Phone.Link.Refresh();
        await Until(() => pair.Phone.Link.ActiveUplink == Lte, "a reported loss of Wi-Fi moves the traffic at once", deadline.Token);
        await Task.Delay(700, deadline.Token);
        long gap = traffic.TakeGap();
        Check(gap < 800, $"the reported loss costs {gap} ms");
        // Mobile data goes away while Wi-Fi is back.
        pair.Phone.Link.Blackout = null;
        pair.Phone.Uplinks = [Net("wifi", isDefault: true)];
        pair.Phone.Link.Refresh();
        await Until(() => pair.Phone.Link.ActiveUplink == Main && pair.Phone.Link.UsablePaths.All(path => path.Uplink != Lte), "the socket of a network that is gone is closed", deadline.Token);
        // And back again: the same connection gets a new spare path.
        pair.Phone.Uplinks = [Net("wifi", isDefault: true), Net(Lte, metered: true)];
        pair.Phone.Link.Refresh();
        await Until(() => pair.Phone.Link.UsablePaths.Any(path => path.Uplink == Lte), "a network that returns becomes a spare path again", deadline.Token);
        await traffic.FinishAsync();
        Check(!pair.Client.IsTransportClosed, "the connection survives the three changes");
    }

    // The NAT of the phone gives its only network another port: the computer sees the same peer at a new address.
    private static async Task TestAddressChangeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var pair = await Pair.CreateAsync(false, deadline.Token);
        var traffic = new Traffic(pair.Client, pair.Listener, deadline.Token);
        await Task.Delay(300, deadline.Token);
        pair.Computer.Uplinks = [Net("wifi", isDefault: true), Net("cable")];
        traffic.TakeGap();
        pair.Computer.Link.Refresh();
        await Until(() => pair.Phone.Link.UsablePaths.Length >= 3, "a computer that gets a second network offers it too", deadline.Token);
        pair.Computer.Link.Blackout = uplink => uplink == Main;
        await Until(() => pair.Computer.Link.ActiveUplink == "cable" && pair.Phone.Link.RemoteEndPoint.Port == pair.Computer.Link.LocalEndPoint!.Port,
            "the computer can also lose its main network", deadline.Token);
        await Task.Delay(500, deadline.Token);
        long gap = traffic.TakeGap();
        Check(gap < 1500, $"the streams stop for {gap} ms when the computer changes network");
        await traffic.FinishAsync();
    }

    // A lift or a tunnel: nothing works for a while and then only one of the networks returns.
    private static async Task TestEverythingLostAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var pair = await Pair.CreateAsync(false, deadline.Token);
        var traffic = new Traffic(pair.Client, pair.Listener, deadline.Token);
        await Task.Delay(300, deadline.Token);
        pair.Phone.Link.Blackout = _ => true;
        await Task.Delay(6000, deadline.Token);
        pair.Phone.Link.Blackout = uplink => uplink == Main;
        long blocks = Interlocked.Read(ref traffic.Blocks);
        await Until(() => Interlocked.Read(ref traffic.Blocks) > blocks + 20, "after six seconds without any network the same streams go on over the one that returned", deadline.Token);
        pair.Phone.Link.Blackout = null;
        await traffic.FinishAsync();
        Check(!pair.Client.IsTransportClosed, "a total loss of a few seconds does not close the connection");
    }

    private static async Task TestForgedPacketsAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var pair = await Pair.CreateAsync(false, deadline.Token);
        using var stranger = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var target = new IPEndPoint(IPAddress.Loopback, pair.Computer.Link.LocalEndPoint!.Port);
        int paths = pair.Computer.Link.UsablePaths.Length;
        for (int i = 0; i < 200; i++)
            await stranger.SendAsync(RandomNumberGenerator.GetBytes(i % 2 == 0 ? MultipathLink.ControlSize : 1200), target, deadline.Token);
        await Task.Delay(500, deadline.Token);
        Check(stranger.Available == 0 && pair.Computer.Link.UsablePaths.Length == paths && pair.Client.TryGetTelemetry(out var stats) && stats.RecvDecryptionFailures == 0,
            "a stranger gets no answer and its packets never reach QUIC");
    }

    private static async Task<QP> Node(bool paths, params NetworkUplink[] uplinks)
    {
        var node = new QP(appDataPath: Path.Combine(Path.GetTempPath(), "qp-paths-" + Guid.NewGuid().ToString("N")), listeningPort: 0)
        {
            NetworkUplinks = () => uplinks,
            WanEnabled = true, EnableUpnp = false, StunServerEndpoints = [],
            PeerTransport = new() { AutoConnectDiscoveredPeers = false, EnableMultipath = paths }
        };
        node.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
        node.Discovery.LanDiscoveryPort = 0;
        await node.StartAsync();
        await node.Mailbox.StopAsync();
        node.CurrentPeer.Addresses = [IPAddress.Loopback];
        node.CurrentPeer.PortArray = [(ushort)node.LocalBoundPort];
        return node;
    }

    private static async Task TestNodesAsync(bool both)
    {
        await using var phone = await Node(true, Net("wifi", isDefault: true), Net(Lte, metered: true));
        await using var computer = await Node(both, Net("cable", isDefault: true));
        bool? needed = null;
        phone.UplinksNeeded += value => needed = value;
        PeerInfo Contact(QP receiver, QP sender, char key)
        {
            receiver.TrustPeer(sender.CurrentPeer.CertHash);
            sender.CurrentPeer.NostrPubKey = new string(key, 64);
            receiver.PeerStore!.AddOrUpdate(sender.CurrentPeer, autoConnect: false, save: true, nostrPubKey: sender.CurrentPeer.NostrPubKey);
            return receiver.ResolveOrCreatePeerByNostrPubKey(sender.CurrentPeer.NostrPubKey, "Contact");
        }
        var target = Contact(phone, computer, 'a');
        var back = Contact(computer, phone, 'b');
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var muxes = await Task.WhenAll(phone.EnsureMultiplexerConnectedAsync(target, cancellationToken: deadline.Token),
            computer.EnsureMultiplexerConnectedAsync(back, cancellationToken: deadline.Token));
        var link = muxes[0].PhysicalConnection.BridgeTransport!.Paths;
        if (!both)
        {
            Check(link == null && needed == null && muxes[1].PhysicalConnection.BridgeTransport!.Paths == null && await muxes[0].ProbeLivenessAsync(deadline.Token),
                "a peer without this function connects as before, over one path");
            return;
        }
        Check(link != null && needed == true && muxes[1].PhysicalConnection.BridgeTransport!.Paths != null, "two contacts negotiate several paths and the phone asks for its other network");
        await Until(() => link!.UsablePaths.Any(path => path.Uplink == Lte), "the contacts verify the second path by themselves", deadline.Token);
        link!.Blackout = uplink => uplink == Main;
        await phone.NotifyNetworkChangedAsync(deadline.Token);
        bool alive = await muxes[0].ProbeLivenessAsync(deadline.Token) && await muxes[1].ProbeLivenessAsync(deadline.Token);
        await Until(() => link.ActiveUplink == Lte && muxes[1].RemoteEndPoint is IPEndPoint seen && link.LocalEndPoint!.Port == seen.Port,
            "the computer reports the new address of the phone", deadline.Token);
        Check(alive &&
            phone.TryGetPeerMultiplexer(target.Id, out var current) && ReferenceEquals(current, muxes[0]), "losing Wi-Fi keeps the same connection between the contacts");
        await muxes[0].DisposeAsync();
        await Until(() => needed == false && muxes[1].IsDisposed, "closing the connection releases the other network on both sides", deadline.Token);
    }

    // One of the two nodes of scripts/test-multipath.sh, which cuts the networks when the phone says so.
    private static async Task RunLabAsync(string root, string role)
    {
        bool phone = role == "phone";
        // A large upload with the second network and without it, over links whose speed the script limits.
        string? transfer = Environment.GetEnvironmentVariable("QP_LAB_TRANSFER");
        QP.LogHandler = Console.WriteLine;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await using var node = new QP(appDataPath: Path.Combine(root, role + "-data"), listeningPort: 0)
        {
            EnableUpnp = false, ExpectsNetworkChanges = phone,
            // The kernel lists both as cables; Android says which one is mobile data.
            NetworkUplinks = () => [.. NetworkUplink.FromSystem().Select(uplink => uplink with { Metered = uplink.Addresses.Contains(IPAddress.Parse("93.184.217.20")) })],
            PeerTransport = new() { AutoConnectDiscoveredPeers = false, AggregateMobileData = transfer == "both" }
        };
        var echo = new Echo();
        node.RegisterProtocol(echo);
        await node.StartAsync(token);
        File.WriteAllText(Path.Combine(root, role + ".tmp"), Convert.ToHexString(node.CurrentPeer.CertHash));
        File.Move(Path.Combine(root, role + ".tmp"), Path.Combine(root, role));
        string other = Path.Combine(root, phone ? "computer" : "phone");
        while (!File.Exists(other)) await Task.Delay(30, token);
        byte[] pin = Convert.FromHexString(File.ReadAllText(other));
        node.TrustPeer(pin);
        // A call that arrives before the other side trusts this one is declined.
        File.WriteAllText(Path.Combine(root, role + "-trusts"), "");
        while (!File.Exists(other + "-trusts")) await Task.Delay(30, token);
        PeerInfo? peer = null;
        while (peer?.ActiveEndPoint == null)
        {
            await node.SendLocalLanDiscoveryAsync();
            await Task.Delay(50, token);
            node.TryGetPeerByCertHash(pin, out peer);
        }
        if (!phone)
        {
            await echo.Finished.Task.WaitAsync(token);
            Check(echo.Sessions == 1, "the computer kept a single session from beginning to end");
            return;
        }

        var mux = await node.EnsureMultiplexerConnectedAsync(peer, cancellationToken: token);
        var link = mux.PhysicalConnection.BridgeTransport!.Paths ?? throw new Exception("The contacts did not agree on several paths.");
        await using var session = await mux.OpenVirtualSessionAsync(Echo.Id, token);
        await using var stream = await session.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        if (transfer != null) { await TransferAsync(mux.PhysicalConnection, link, stream, token); return; }
        long slowest = 0;
        int count = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var traffic = Task.Run(async () =>
        {
            byte[] block = new byte[1024], reply = new byte[1024];
            for (int number = 1; ; number++)
            {
                bool last = stop.IsCancellationRequested;
                BinaryPrimitives.WriteInt32LittleEndian(block, last ? -1 : number);
                long started = Environment.TickCount64;
                await stream.WriteAsync(block, token);
                await stream.FlushAsync(token);
                await stream.ReadExactlyAsync(reply, token);
                if (!reply.AsSpan().SequenceEqual(block)) throw new Exception("The echo is not what was sent.");
                if (last) return;
                count = number;
                slowest = Math.Max(Interlocked.Read(ref slowest), Environment.TickCount64 - started);
                await Task.Delay(10, token);
            }
        });
        IPAddress Local() => link.LocalEndPoint!.Address;
        var mobile = IPAddress.Parse("93.184.217.20");
        bool OnWifi() => !Local().Equals(mobile); // Its IPv4 address or the local IPv6 one, whichever answered first.
        await Until(() => link.UsablePaths.Any(path => path.Uplink != Main) && OnWifi(), "the phone reaches the computer through both interfaces", token);
        await Task.Delay(2500, token);
        Interlocked.Exchange(ref slowest, 0);
        async Task Reached(string file, Func<bool> condition, string message, long limit)
        {
            await Until(condition, message, token);
            await Task.Delay(1500, token);
            long worst = Interlocked.Exchange(ref slowest, 0);
            Check(worst < limit && !traffic.IsFaulted, $"the slowest answer took {worst} ms, less than {limit} ms");
            File.WriteAllText(Path.Combine(root, file), "");
        }
        File.WriteAllText(Path.Combine(root, "ready"), "");
        await Reached("silent-cut", () => Local().Equals(mobile), "Wi-Fi stops carrying packets and the connection goes on over mobile data", 1500);
        await Reached("wifi-again", OnWifi, "Wi-Fi works again and the connection returns to it", 1500);
        await Reached("interface-down", () => Local().Equals(mobile), "the Wi-Fi interface goes down and the connection goes on over mobile data", 1500);
        stop.Cancel();
        await traffic;
        Check(!mux.IsDisposed && count > 200, $"{count} answers over the same connection");
    }

    private static async Task TransferAsync(QuicConnection connection, MultipathLink link, Stream stream, CancellationToken token)
    {
        await Until(() => link.UsablePaths.Any(path => path.Uplink != Main), "the phone reaches the computer through both interfaces", token);
        byte[] block = new byte[1 << 16], reply = new byte[1024];
        BinaryPrimitives.WriteInt32LittleEndian(block, -2);
        await stream.WriteAsync(block.AsMemory(0, 1024), token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var writing = Task.Run(async () => { while (!stop.IsCancellationRequested) await stream.WriteAsync(block, stop.Token); });
        var watch = Stopwatch.StartNew();
        double last = 0;
        for (int second = 5; second <= 30; second += 5)
        {
            await Task.Delay(TimeSpan.FromSeconds(second) - watch.Elapsed, token);
            var sent = link.Shares;
            double total = sent.Sum(path => path.Bytes) * 8 / 1e6;
            Console.WriteLine($"PASS: second {second}: " + string.Join(", ", sent.Select(path => $"{path.Uplink} {path.Bytes * 8 / 1e6:F0} Mb, estimate {path.Rate * 8 / 1000:F1} Mb/s, {path.MinRtt:F0} ms, {path.Lost} lost")) + $"; last five {(total - last) / 5:F1} Mb/s");
            last = total;
            if (connection.TryGetTelemetry(out var t)) Console.WriteLine($"PASS: quic {second}: {t.SendTotalPackets} sent, {t.SendSuspectedLostPackets} lost, {t.SendSpuriousLostPackets} of them not really, {t.RttMs:F0} ms, window {t.SendCongestionWindow}");
        }
        // The other side stops by itself and says how much it received.
        try { await stream.ReadExactlyAsync(reply, token); } catch (IOException) { }
        stop.Cancel();
        try { await writing; } catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    private sealed class Echo : QP.IProtocolHandler
    {
        internal static readonly Guid Id = new("0b4d1ab6-7f0e-49fd-8c5a-6e1c0b0c9a51");
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Sessions;
        public Guid ProtocolId => Id;
        public string ProtocolName => "Multipath test";
        public bool? IncomingSessionPolicy(PeerInfo peer) => true;
        public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

        public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
        {
            Interlocked.Increment(ref Sessions);
            byte[] block = new byte[1024];
            for (int number = 0; number >= 0;)
            {
                await stream.ReadExactlyAsync(block, ct);
                number = BinaryPrimitives.ReadInt32LittleEndian(block);
                if (number == -2) { await ReceiveAsync(stream, ct); break; }
                await stream.WriteAsync(block, ct);
                await stream.FlushAsync(ct);
            }
            await Task.Delay(500, CancellationToken.None); // The last answer is still on its way.
            Finished.TrySetResult();
        }

        private static async Task ReceiveAsync(Stream stream, CancellationToken ct)
        {
            byte[] block = new byte[1 << 16];
            var watch = Stopwatch.StartNew();
            long received = 0, half = 0;
            try
            {
                for (int read; (read = await stream.ReadAsync(block, ct)) > 0;)
                {
                    received += read;
                    if (half == 0 && watch.Elapsed.TotalSeconds > 5) half = received;
                    if (watch.Elapsed.TotalSeconds > 34) break;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            await stream.WriteAsync(block.AsMemory(0, 1024), CancellationToken.None);
            Console.WriteLine($"PASS: received {received * 8 / 1e6 / watch.Elapsed.TotalSeconds:F1} Mb/s, {(received - half) * 8 / 1e6 / (watch.Elapsed.TotalSeconds - 5):F1} after the first five seconds");
        }
    }

    private static async Task MeasureAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using (var plain = await Fixtures.NativeBridgePair.CreateAsync(deadline.Token)) await Measure("single path", plain.Client, plain.Server);
        await using (var pair = await Pair.CreateAsync(false, deadline.Token)) await Measure("several paths", pair.Client, pair.Listener);

        async Task Measure(string name, QuicConnection client, QuicConnection server)
        {
            for (int round = 0; round < 3; round++)
            {
                await using var outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, deadline.Token);
                const long total = 1L << 30;
                var cpu = Process.GetCurrentProcess().TotalProcessorTime;
                var watch = Stopwatch.StartNew();
                var write = Task.Run(async () =>
                {
                    byte[] block = new byte[1 << 20];
                    for (long sent = 0; sent < total; sent += block.Length) await outbound.WriteAsync(block, deadline.Token);
                    outbound.CompleteWrites();
                });
                await using var inbound = await server.AcceptInboundStreamAsync(deadline.Token);
                byte[] buffer = new byte[1 << 20];
                long received = 0;
                for (int read; (read = await inbound.ReadAsync(buffer, deadline.Token)) > 0;) received += read;
                await write;
                double seconds = watch.Elapsed.TotalSeconds;
                Console.WriteLine($"{name}: {received * 8 / seconds / 1e6:F0} Mb/s, {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds / seconds:F1} cores");
            }
        }
    }
}
