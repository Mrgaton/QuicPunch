using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;
using QuicPunch.Security;

namespace QuicPunchTests.Tests;

// Búsqueda de puertos por turnos contra NAT simulados y enmascarado de las cabeceras QUIC.
// RunLabAsync es cada uno de los dos nodos de scripts/test-nat-lab.sh, con el NAT real de Linux.
internal static class NatSearchTests
{
    private static readonly IPAddress HardAddress = IPAddress.Parse("93.184.216.34"), EasyAddress = IPAddress.Parse("93.184.216.35");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }

    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        TestRoles();
        await TestOpeningAsync();
        TestAnnouncement();
        await TestMaskAsync();
        await TestSearchAsync(hardOpensFirst: true);
        await TestSearchAsync(hardOpensFirst: false);
    }

    private static void TestRoles()
    {
        byte[] low = new byte[48], high = Enumerable.Repeat((byte)9, 48).ToArray();
        var attempt = Guid.NewGuid();
        foreach (var (mine, theirs) in new (byte Mine, byte Theirs)[] { (0, 0), (0, 3), (3, 0), (4, 4) })
        {
            var left = new RouteOffer(40000, 1, 0, false, mine, 0, 1, Guid.NewGuid(), Guid.Empty, 0, false, true);
            var right = left with { Stability = theirs, Candidate = Guid.NewGuid() };
            var a = RouteAgreement.Resolve(attempt, left, right, low, high);
            var b = RouteAgreement.Resolve(attempt, right, left, high, low);
            Check(a.OpensPathsFirst != b.OpensPathsFirst && (mine == theirs || a.OpensPathsFirst == mine < theirs),
                $"both sides choose opposite search roles and the less stable one opens sockets first ({mine}/{theirs})");
        }
    }

    // What the carrier and the router of the peer do with these packets is in scripts/test-nat-lab.sh (cut, knock).
    private static async Task TestOpeningAsync()
    {
        foreach (var (address, crosses) in new[] { ("93.184.216.34", true), ("::ffff:93.184.216.34", true), ("192.168.1.10", false),
                     ("10.0.0.1", false), ("127.0.0.1", false), ("2606:4700::1111", false), ("fe80::1", false) })
            if (QuicPunchConnection.CrossesNats(new IPEndPoint(IPAddress.Parse(address), 41000)) != crosses)
                throw new Exception($"{address} should {(crosses ? "" : "not ")}open in two steps.");
        Check(true, "only public IPv4 paths open in two steps; local ones and IPv6 do not wait");

        foreach (bool dual in new[] { false, true })
        {
            if (dual && !Socket.OSSupportsIPv6) continue;
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var sender = new UdpClient(dual ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
            if (dual) sender.Client.DualMode = true;
            sender.Client.Bind(new IPEndPoint(dual ? IPAddress.IPv6Any : IPAddress.Any, 0));
            int Hops() => (int)sender.Client.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.IpTimeToLive)!;
            int usual = Hops();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            bool sent = await QuicPunchConnection.OpenOwnNatAsync(sender, [(IPEndPoint)receiver.Client.LocalEndPoint!], [1, 2, 3], deadline.Token);
            for (int i = 0; i < QuicPunchConnection.SalvoSize; i++) await receiver.ReceiveAsync(deadline.Token);
            Check(sent && usual > 32 && Hops() == usual,
                $"the short salvo leaves whole and the socket keeps its usual reach afterwards ({(dual ? "dual stack" : "IPv4")}, TTL {usual})");
        }
    }

    private static void TestAnnouncement()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32), other = RandomNumberGenerator.GetBytes(32);
        var with = ConnectivityProbe.NewChallenge(secret, masks: true);
        Check(ConnectivityProbe.AnnouncesMask(with, secret) && !ConnectivityProbe.AnnouncesMask(with, other) &&
            !ConnectivityProbe.AnnouncesMask(ConnectivityProbe.NewChallenge(secret, masks: false), secret) &&
            !ConnectivityProbe.AnnouncesMask(Guid.NewGuid(), secret) && ConnectivityProbe.NewChallenge(secret, masks: true) != with,
            "a probe announces masking only to the peer that shares the secret of the attempt");
    }

    // A relay between client and server sees what an observer on the network sees.
    private static async Task TestMaskAsync()
    {
        Check(MsQuicBridgeTransport.MaskSupported, "the native libraries of this platform can mask QUIC");
        byte[] key = RandomNumberGenerator.GetBytes(32), wrong = RandomNumberGenerator.GetBytes(32);
        var plain = await ExchangeAsync(null, null, TimeSpan.FromSeconds(10));
        Check(plain.Connected && plain.Seen.Any(IsQuicInitial), "without a mask the relay recognises QUIC Initial packets");
        string hello = string.Concat(plain.Seen.Where(IsQuicInitial).Select(OpenInitial));
        Check(hello.Contains("quicnet/2") && !hello.Contains("192.0.2.1") && !hello.Contains("cloudflare"),
            "anyone can decrypt a plain Initial, and it carries no server name");
        var masked = await ExchangeAsync(key, key, TimeSpan.FromSeconds(10));
        Check(masked.Connected && masked.Seen.Count > 100 && !masked.Seen.Any(IsQuicInitial),
            $"with a mask, stream data crosses intact and none of {masked.Seen.Count} datagrams looks like a QUIC Initial");
        // Plain packets repeat the connection ID of their destination after the first byte.
        static double Repeated(List<byte[]> packets) =>
            packets.GroupBy(p => BitConverter.ToUInt32(p, 1)).Max(group => group.Count()) / (double)packets.Count;
        Check(Repeated(plain.Seen) > 0.3 && Repeated(masked.Seen) < 0.02,
            $"packets no longer repeat a connection ID ({Repeated(plain.Seen):P0} -> {Repeated(masked.Seen):P1})");
        Check(Math.Abs(plain.Seen.Max(p => p.Length) - masked.Seen.Max(p => p.Length)) <= 64, "masking does not enlarge datagrams");
        Check(!(await ExchangeAsync(key, wrong, TimeSpan.FromSeconds(2))).Connected &&
            !(await ExchangeAsync(key, null, TimeSpan.FromSeconds(2))).Connected, "a different or missing key does not connect");
    }

    private static bool IsQuicInitial(byte[] packet) =>
        packet.Length > 5 && (packet[0] & 0xF0) == 0xC0 && packet.AsSpan(1, 4).SequenceEqual(new byte[] { 0, 0, 0, 1 });

    // What an inspection box does (RFC 9001 5.2): the keys come from the connection ID in the packet itself.
    private static string OpenInitial(byte[] packet)
    {
        int id = packet[5], token = 7 + id + packet[6 + id];
        byte[] Expand(byte[] secret, string label, int length)
        {
            byte[] name = Encoding.ASCII.GetBytes("tls13 " + label);
            return HKDF.Expand(HashAlgorithmName.SHA256, secret, length, [0, (byte)length, (byte)name.Length, .. name, 0]);
        }
        byte[] initial = HKDF.Extract(HashAlgorithmName.SHA256, packet[6..(6 + id)], Convert.FromHexString("38762CF7F55934B34D179AE6A4C80CADCCBB7F0A"));
        byte[] client = Expand(initial, "client in", 32), iv = Expand(client, "quic iv", 12);
        int Number(ref int at)
        {
            int size = 1 << (packet[at] >> 6), value = packet[at] & 0x3F;
            for (int i = 1; i < size; i++) value = value << 8 | packet[at + i];
            at += size;
            return value;
        }
        try
        {
            int skipped = Number(ref token);
            token += skipped;
            int length = Number(ref token), start = token;
            using var protection = Aes.Create();
            protection.Key = Expand(client, "quic hp", 16);
            byte[] mask = protection.EncryptEcb(packet.AsSpan(start + 4, 16), PaddingMode.None), header = packet[..(start + 4)];
            header[0] ^= (byte)(mask[0] & 0x0F);
            int digits = (header[0] & 3) + 1;
            for (int i = 0; i < digits; i++) { header[start + i] ^= mask[i + 1]; iv[12 - digits + i] ^= header[start + i]; }
            byte[] text = new byte[length - digits - 16];
            using var aead = new AesGcm(Expand(client, "quic key", 16), 16);
            aead.Decrypt(iv, packet.AsSpan(start + digits, text.Length), packet.AsSpan(start + length - 16, 16), text, header.AsSpan(0, start + digits));
            return Encoding.Latin1.GetString(text);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or OverflowException or IndexOutOfRangeException) { return ""; } // Sent by the server.
    }

    private static async Task<(bool Connected, List<byte[]> Seen)> ExchangeAsync(byte[]? serverKey, byte[]? clientKey, TimeSpan limit)
    {
        using var deadline = new CancellationTokenSource(limit);
        using var serverIdentity = PqIdentity.Ephemeral();
        using var clientIdentity = PqIdentity.Ephemeral();
        ushort port;
        using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Any, 0))) port = (ushort)((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        var server = new IPEndPoint(IPAddress.Loopback, port);
        var seen = new List<byte[]>();
        using var stop = new CancellationTokenSource();
        using var relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        global::QuicPunch.QuicPunch.ConfigureUdpSocket(relay);
        var relaying = Task.Run(async () =>
        {
            IPEndPoint? client = null;
            try
            {
                while (true)
                {
                    var packet = await relay.ReceiveAsync(stop.Token);
                    seen.Add(packet.Buffer);
                    if (!packet.RemoteEndPoint.Equals(server)) client = packet.RemoteEndPoint;
                    await relay.SendAsync(packet.Buffer, packet.RemoteEndPoint.Equals(server) ? client! : server, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
        var front = (IPEndPoint)relay.Client.LocalEndPoint!;
        try
        {
            await using var listener = MsQuicBridgeTransport.Create(serverIdentity, clientIdentity.Pin, mask: serverKey);
            await using var connector = MsQuicBridgeTransport.Create(clientIdentity, serverIdentity.Pin, front, mask: clientKey);
            listener.Listen(port);
            connector.Connect(front, 0);
            await Task.WhenAll(listener.WaitConnectedAsync(deadline.Token), connector.WaitConnectedAsync(deadline.Token));
            await using var outgoing = await connector.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, deadline.Token);
            byte[] sent = RandomNumberGenerator.GetBytes(512 * 1024), received = new byte[sent.Length];
            var writing = outgoing.Stream.WriteAsync(sent, deadline.Token).AsTask();
            await using var incoming = await listener.AcceptInboundStreamAsync(deadline.Token);
            await incoming.Stream.ReadExactlyAsync(received, deadline.Token);
            await writing;
            return (sent.AsSpan().SequenceEqual(received), seen);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException) { return (false, seen); }
        finally { stop.Cancel(); await relaying; }
    }

    // The difficult side announces a stable port, because its control socket has one, but its NAT gives every
    // destination another data port. The other side has a normal port-restricted NAT.
    private static async Task TestSearchAsync(bool hardOpensFirst)
    {
        // Finding a pair is a matter of chance: about 98 % in each useful turn.
        for (int attempt = 1; ; attempt++)
        {
            using var hard = Peer(HardAddress); using var easy = Peer(EasyAddress);
            using var hardSocket = Bound(); using var easySocket = Bound();
            using var network = new NatNetwork(Port(easySocket));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            byte[] secret = RandomNumberGenerator.GetBytes(32);
            var guid = Guid.NewGuid();
            var watch = Stopwatch.StartNew();
            var hardSide = QuicPunchConnection.OpenPortCore(hard, hardSocket, easy, [new(new(EasyAddress, NatNetwork.EasyPort), CandidateType.ServerReflexive)],
                NatNetwork.EasyPort, guid, deadline.Token, secret, target => network.Route(target, fromHard: true), opensPathsFirst: hardOpensFirst);
            var easySide = QuicPunchConnection.OpenPortCore(easy, easySocket, hard, [new(new(HardAddress, 40000), CandidateType.ServerReflexive)],
                40000, guid, deadline.Token, secret, target => network.Route(target, fromHard: false), opensPathsFirst: !hardOpensFirst);
            var results = await Task.WhenAll(hardSide, easySide);
            try
            {
                if (!results.All(result => result.Success) && attempt < 3) { Console.WriteLine($"Attempt {attempt} found no pair; repeating."); continue; }
                Check(results.All(result => result.Success), $"a data port that changes with each destination is found in {watch.Elapsed.TotalSeconds:F1} s " +
                    $"although the peer looked stable (it opens sockets {(hardOpensFirst ? "in the first turn" : "in the second turn")})");
                Check(network.HardLocalPort(results[1].remoteEndpoint!) == Port(results[0].client!) && Port(results[1].client!) == Port(easySocket),
                    "both sides keep the two ends of the same path");
                Check(network.MaximumLocalPorts <= QuicPunchConnection.MaxBirthdaySockets * 2 + 1, "the number of extra sockets is bounded");
                return;
            }
            finally { foreach (var result in results) result.client?.Dispose(); }
        }
    }

    private static PeerInfo Peer(IPAddress address)
    {
        var peer = new PeerInfo { Addresses = [address], ConnectionFlags = new() { PortMode = PortMode.Single } };
        using var identity = PqIdentity.Ephemeral();
        peer.SetDevice(identity.Certificate, identity.Pin, 1);
        return peer;
    }
    private static UdpClient Bound()
    {
        var socket = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        global::QuicPunch.QuicPunch.ConfigureUdpSocket(socket);
        return socket;
    }
    private static int Port(UdpClient socket) => ((IPEndPoint)socket.Client.LocalEndPoint!).Port;

    // Two NATs in one UDP socket. The public port of a destination travels inside a loopback address
    // (127.10.high.low towards the easy side, 127.20.high.low towards the hard one), so real sockets are used on both ends.
    private sealed class NatNetwork : IDisposable
    {
        internal const int EasyPort = 50000;
        private readonly int _easyLocal;
        private readonly Socket _front = Open(IPAddress.Any, 0);
        private readonly int _port;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<(int Local, int Remote), int> _hard = new();
        private readonly ConcurrentDictionary<int, (int Local, int Remote)> _hardPublic = new();
        private readonly ConcurrentDictionary<int, bool> _easySentTo = new(), _locals = new();
        private readonly ConcurrentDictionary<IPAddress, Socket> _sources = new();

        internal NatNetwork(int easyLocal)
        {
            _easyLocal = easyLocal;
            _port = ((IPEndPoint)_front.LocalEndPoint!).Port;
            _ = ReceiveAsync(_front, null);
        }
        internal int MaximumLocalPorts => _locals.Count;
        internal IPEndPoint Route(IPEndPoint target, bool fromHard) => new(Address(fromHard ? 10 : 20, target.Port), _port);
        internal int HardLocalPort(IPEndPoint seenByEasy) => _hardPublic[PublicPort(seenByEasy.Address)].Local;

        private static IPAddress Address(int side, int port) => new([127, (byte)side, (byte)(port >> 8), (byte)port]);
        private static int PublicPort(IPAddress address) { var b = address.GetAddressBytes(); return b[2] << 8 | b[3]; }
        private static Socket Open(IPAddress address, int port)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (OperatingSystem.IsWindows()) socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.ReceiveBufferSize = 4 * 1024 * 1024;
            socket.Bind(new IPEndPoint(address, port));
            return socket;
        }

        private async Task ReceiveAsync(Socket socket, IPAddress? bound)
        {
            byte[] buffer = new byte[2048];
            try
            {
                while (true)
                {
                    var packet = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                    var destination = bound ?? packet.PacketInformation.Address;
                    int local = ((IPEndPoint)packet.RemoteEndPoint).Port, remote = PublicPort(destination);
                    if (destination.GetAddressBytes()[1] == 10)
                    {
                        // From the hard side: another public port for every local port and destination.
                        _locals[local] = true;
                        int mapped = _hard.GetOrAdd((local, remote), pair =>
                        {
                            int port;
                            do port = Random.Shared.Next(1024, 65536); while (!_hardPublic.TryAdd(port, pair));
                            return port;
                        });
                        if (remote == EasyPort && _easySentTo.ContainsKey(mapped)) Deliver(Address(20, mapped), _easyLocal, buffer.AsSpan(0, packet.ReceivedBytes));
                    }
                    else if (local == _easyLocal)
                    {
                        _easySentTo[remote] = true;
                        if (_hardPublic.TryGetValue(remote, out var owner) && owner.Remote == EasyPort)
                            Deliver(Address(10, EasyPort), owner.Local, buffer.AsSpan(0, packet.ReceivedBytes));
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        private void Deliver(IPAddress source, int port, ReadOnlySpan<byte> data) => _sources.GetOrAdd(source, address =>
        {
            var socket = Open(address, _port);
            _ = ReceiveAsync(socket, address);
            return socket;
        }).SendTo(data, new IPEndPoint(IPAddress.Loopback, port));

        public void Dispose()
        {
            _stop.Cancel();
            _front.Dispose();
            foreach (var socket in _sources.Values) socket.Dispose();
        }
    }

    // <shared folder> <server|client> <public address> <peer public address> <port> <public port to announce> [ms that this side starts late]
    internal static async Task RunLabAsync(string[] args)
    {
        args = args[1..];
        string folder = args[0], role = args[1], other = role == "server" ? "client" : "server";
        ushort port = ushort.Parse(args[4]);
        using var identity = Identity();
        await PublishAsync(role, [Convert.ToBase64String(identity.Certificate), Convert.ToHexString(identity.Pin), args[5]]);
        string[] theirs = await ReadAsync(other);
        using var own = new PeerInfo { Name = role, Addresses = [IPAddress.Parse(args[2])], ConnectionFlags = new() { PortMode = PortMode.Single } };
        own.SetDevice(identity.Certificate, identity.Pin, 1);
        using var remote = new PeerInfo { Name = other, Addresses = [IPAddress.Parse(args[3])], ConnectionFlags = new() { PortMode = PortMode.Single } };
        remote.SetDevice(Convert.FromBase64String(theirs[0]), Convert.FromHexString(theirs[1]), 1);
        ushort announced = ushort.Parse(theirs[2]);
        if (args.Length > 6 && int.TryParse(args[6], out int late)) await Task.Delay(late);
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        global::QuicPunch.QuicPunch.ConfigureUdpSocket(socket);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var watch = Stopwatch.StartNew();
        byte[] secret = SHA256.HashData(Encoding.UTF8.GetBytes(folder));
        var (connection, stream) = await QuicPunchConnection.InitQuicConnectionCore(null, own, socket, remote,
            [new(new(remote.Addresses[0], announced), CandidateType.ServerReflexive)], announced, new Guid(secret.AsSpan(0, 16)), identity, deadline.Token, secret);
        Check(connection != null, $"{role}: connected through both NATs in {watch.Elapsed.TotalSeconds:F1} s");
        byte[] data = new byte[256 * 1024];
        if (role == "client") { await stream.WriteAsync(data, deadline.Token); await stream.ReadExactlyAsync(data.AsMemory(0, 1), deadline.Token); }
        else { await stream.ReadExactlyAsync(data, deadline.Token); await stream.WriteAsync(data.AsMemory(0, 1), deadline.Token); await Task.Delay(300); }
        Check(true, $"{role}: 256 KiB crossed the connection");
        await stream.DisposeAsync();
        await connection!.DisposeAsync();

        // The larger pin is the server and the client opens the extra sockets first.
        PqIdentity Identity()
        {
            while (true)
            {
                var candidate = PqIdentity.Ephemeral();
                if (candidate.Pin[0] >= 128 == (role == "server")) return candidate;
                candidate.Dispose();
            }
        }
        async Task PublishAsync(string name, string[] lines)
        {
            await File.WriteAllLinesAsync(Path.Combine(folder, name + ".tmp"), lines);
            File.Move(Path.Combine(folder, name + ".tmp"), Path.Combine(folder, name));
        }
        async Task<string[]> ReadAsync(string name)
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(Path.Combine(folder, name))) await Task.Delay(20, wait.Token);
            return await File.ReadAllLinesAsync(Path.Combine(folder, name));
        }
    }
}
