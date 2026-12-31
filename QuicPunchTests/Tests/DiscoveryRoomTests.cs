using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using QuicPunch;
using QuicPunch.Discovery;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

// Rooms: only members discover each other or can read what they publish.
internal static class DiscoveryRoomTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "qp-rooms-" + Guid.NewGuid().ToString("N"));
        try
        {
            SealedBoxes();
            await LanFramesAsync();
            await RelayAsync(root);
            await LanNodesAsync(root);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void SealedBoxes()
    {
        byte[] room = DiscoveryGroup.FromName("sala"u8), other = DiscoveryGroup.FromName("otra"u8);
        string text = new('a', 4000);
        string sealedText = DiscoveryGroup.SealText(room, text, "author");
        Check(DiscoveryGroup.OpenText(room, sealedText, "author", 32768) == text && sealedText.Length < 300,
            "A member reads the compressed announcement");
        byte[] altered = Convert.FromBase64String(sealedText);
        altered[^1] ^= 1;
        Check(DiscoveryGroup.OpenText(other, sealedText, "author", 32768) == null &&
            DiscoveryGroup.OpenText(room, sealedText, "someone else", 32768) == null &&
            DiscoveryGroup.OpenText(room, Convert.ToBase64String(altered), "author", 32768) == null &&
            DiscoveryGroup.OpenText(room, "{\"wan\":1}", "author", 32768) == null &&
            DiscoveryGroup.OpenText(room, sealedText, "author", 100) == null,
            "Another room, another author, altered, clear or oversized content is rejected");
    }

    private static async Task LanFramesAsync()
    {
        byte[] room = DiscoveryGroup.FromName("sala"u8), record = RandomNumberGenerator.GetBytes(6000);
        using var senderSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var receiverSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var senderAt = (IPEndPoint)senderSocket.Client.LocalEndPoint!;
        var receiverAt = (IPEndPoint)receiverSocket.Client.LocalEndPoint!;
        var sender = new ControlExchange { Room = room };
        byte[] offer = sender.Publish(record, (ushort)senderAt.Port);
        Check(offer.Length == 44 && offer[4] == 6 && !offer.AsSpan().SequenceEqual(sender.Publish(record, (ushort)senderAt.Port)),
            "A room beacon is a 44-byte offer that changes every time");
        Check(sender.Publish(record)[4] == 1, "Unicast control records keep the ordinary offer");

        async Task<bool> Answers(ControlExchange receiver, byte[] frame)
        {
            bool answered = false;
            await receiver.ProcessAsync(receiverSocket, frame, senderAt, true, x => { answered = true; return x; }, default);
            return answered;
        }
        byte[] open = new ControlExchange().Publish(record, (ushort)senderAt.Port);
        Check(!await Answers(new ControlExchange(), offer) &&
            !await Answers(new ControlExchange { Room = DiscoveryGroup.FromName("otra"u8) }, offer) &&
            !await Answers(new ControlExchange { Room = room }, open),
            "Nodes without the room, or in another one, send nothing back");

        async Task<byte[]?> Fetch(ControlExchange receiver, byte[] beacon)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await receiver.ProcessAsync(receiverSocket, beacon, senderAt, true, x => x, deadline.Token);
            while (true)
            {
                var request = await senderSocket.ReceiveAsync(deadline.Token);
                await sender.ProcessAsync(senderSocket, request.Buffer, receiverAt, false, x => x, deadline.Token);
                if (request.Buffer[4] == 4) break; // Confirm: the data is on its way.
                var reply = await receiverSocket.ReceiveAsync(deadline.Token);
                await receiver.ProcessAsync(receiverSocket, reply.Buffer, senderAt, false, x => x, deadline.Token);
            }
            for (int part = 0; part < 8; part++)
            {
                var data = await receiverSocket.ReceiveAsync(deadline.Token);
                var done = await receiver.ProcessAsync(receiverSocket, data.Buffer, senderAt, false, x => x, deadline.Token);
                if (done.Record != null) return done.Record;
            }
            return null;
        }
        Check((await Fetch(new ControlExchange { Room = room }, sender.Publish(record, (ushort)senderAt.Port)))!
            .AsSpan().SequenceEqual(record), "A member receives the record");

        // An outsider that rewrites the offer to fetch it anyway.
        byte[] forced = sender.Publish(record, (ushort)senderAt.Port);
        forced[4] = 1;
        forced.AsSpan(21, 16).Clear();
        byte[]? seen = await Fetch(new ControlExchange(), forced);
        Check(seen is { Length: 6028 } && seen.AsSpan().IndexOf(record.AsSpan(0, 32)) < 0, "An outsider only gets ciphertext");
    }

    private static async Task RelayAsync(string root)
    {
        await using var relay = new DiscoveryPresenceTests.Relay();
        async Task<QP> Node(string name, string? room)
        {
            var builder = new QuicPunchBuilder().WithAppDataPath(Path.Combine(root, name)).WithPeerName(name)
                .WithUpnp(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false });
            if (room != null) builder.UsePool(room);
            var node = builder.Build();
            node.WanEnabled = false;
            node.Discovery.NostrRelays = [relay.Url];
            await node.StartAsync();
            node.CurrentPeer.Addresses = [IPAddress.Parse("198.51.100.40")];
            node.CurrentPeer.PortArray = [(ushort)(45000 + name.Length)];
            await node.Discovery.SetWanPeerDiscoveryEnabledAsync(true);
            return node;
        }
        await using var a = await Node("alice", "sala-privada");
        await using var b = await Node("bob", "sala-privada");
        await using var c = await Node("publico", null);
        static bool Sees(QP node, QP other) => node.Discovery.DiscoveredPeers.ContainsKey(Convert.ToHexString(other.CurrentPeer.CertHash));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // The relay stores nothing and strangers get no presence reply: publish until the late joiner has heard.
        while (!Sees(a, b) || !Sees(b, a) || !relay.Contents.ContainsKey(c.CertManager.NostrPublicKeyHex))
        {
            foreach (var node in new[] { a, b, c }) await node.Discovery.PublishWanNostrDiscoveryAsync(deadline.Token);
            await Task.Delay(1100, deadline.Token);
        }
        await Task.Delay(500, deadline.Token);
        Check(c.Discovery.DiscoveredPeers.IsEmpty && !Sees(a, c) && !Sees(b, c),
            "Over a relay, the room and the public channel do not see each other");

        string published = relay.Contents[a.CertManager.NostrPublicKeyHex];
        string open = relay.Contents[c.CertManager.NostrPublicKeyHex];
        string clear = DiscoveryGroup.OpenText(a.PoolId, published, a.CertManager.NostrPublicKeyHex, 32768)!;
        Check(Convert.TryFromBase64String(published, new byte[published.Length], out _) && clear.Contains("alice") &&
            open.StartsWith('{') && open.Contains("publico"), "The relay reads public announcements, not room ones");
        Console.WriteLine($"     announcement: {clear.Length} characters clear, {published.Length} sealed for the room");

        async Task Find(QP newcomer)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!Sees(newcomer, a) || !Sees(a, newcomer))
            {
                await a.Discovery.PublishWanNostrDiscoveryAsync(limit.Token);
                await newcomer.Discovery.PublishWanNostrDiscoveryAsync(limit.Token);
                await Task.Delay(1100, limit.Token);
            }
        }
        await c.JoinRoomAsync("sala-privada");
        await Find(c);
        Check(true, "A running node joins the room by name");
        await c.JoinRoomAsync("otra-sala");
        Check(c.Discovery.DiscoveredPeers.IsEmpty, "Leaving a room forgets what was discovered there");
        await c.JoinRoomAsync("sala-privada");
        await Find(c);
        Check(true, "Going back finds its members without waiting for the discovery cooldown");
    }

    private static async Task LanNodesAsync(string root)
    {
        async Task<QP> Node(string name, string? room)
        {
            var node = new QP(appDataPath: Path.Combine(root, "lan-" + name)) { RunNostrMailbox = false,
                EnableUpnp = false, StunServerEndpoints = [], PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            if (room != null) node.PoolId = DiscoveryGroup.Parse(System.Text.Encoding.UTF8.GetBytes(room));
            node.Discovery.NostrRelays = [];
            node.Discovery.IncludeLanLoopback = true;
            // A port each: the automatic beacons reach nobody else and the test delivers them.
            using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                node.Discovery.LanDiscoveryPort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
            await node.StartAsync();
            return node;
        }
        await using var a = await Node("a", "sala-local");
        await using var b = await Node("b", "sala-local");
        await using var c = await Node("c", null);
        await using var d = await Node("d", "otra-sala");

        static Task Hear(QP listener, QP speaker) => listener.ProcessIncomingPacketAsync(
            ((IPeerDiscoveryContext)speaker).GenerateLanBeaconPayload(),
            new IPEndPoint(IPAddress.Loopback, speaker.LocalBoundPort), QP.TransportType.Wan, isLanDiscovery: true);
        static bool Knows(QP node, QP other) => node.AvailablePeers.ContainsKey(other.CurrentPeer.Id);
        static async Task Meet(QP listener, QP speaker)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (!Knows(listener, speaker) || !Knows(speaker, listener))
            {
                await Hear(listener, speaker);
                await Task.Delay(250, deadline.Token);
            }
        }

        await Meet(b, a);
        Check(true, "Two members discover each other on the local network");
        await Hear(c, a);
        await Hear(d, a);
        await Hear(b, c);
        await Hear(b, d);
        await Task.Delay(800);
        Check(!Knows(c, a) && !Knows(a, c) && !Knows(d, a) && !Knows(a, d) && !Knows(b, c) && !Knows(b, d),
            "Public and other-room beacons stay outside, in both directions");

        await d.JoinRoomAsync("sala-local");
        await Meet(d, a);
        Check(true, "A running node can move to another room");

        foreach (string invalid in new[] { " ", "0123456789abcdef0123456789abcdef01234567" })
        {
            try { await d.JoinRoomAsync(invalid); Check(false, "An invalid room name was accepted"); }
            catch (ArgumentException) { }
        }
        d.TrustPeer(a.CurrentPeer.CertHash);
        await d.JoinRoomAsync("sala-nueva");
        await b.JoinRoomAsync("sala-nueva");
        Check(Knows(d, a) && !Knows(b, a), "Changing room drops strangers and keeps contacts");
        using var farewell = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Knows(a, b)) await Task.Delay(50, farewell.Token);
        Check(true, "The stranger left behind is told and forgets the node too");
        await Meet(b, d);
        Check(true, "Both meet again in the new room");
    }
}
