using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;
using Node = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

/// <summary>
/// Real migrations over UDP: the client's socket changes its local address while a stream and
/// datagrams are in use. Without arguments it uses two addresses of this host. The Linux laboratory
/// passes "server old new [closed]" and also removes the old address, as when leaving a Wi-Fi network.
/// </summary>
internal static class QuicMigrationTests
{
    internal static async Task RunAsync(string[] args)
    {
        IPAddress[] lab = args.Select(arg => IPAddress.TryParse(arg, out var ip) ? ip : null).OfType<IPAddress>().ToArray();
        bool closed = args.Contains("closed");
        if (lab.Length == 3)
        {
            await MoveAsync(lab[0], lab[1], lab[2], removeOld: true, closed);
            return;
        }
        var local = LocalAddresses();
        var pair = local.SelectMany(server => local.Select(source => (server, source)))
            .FirstOrDefault(pair => !pair.server.Equals(pair.source) &&
                CanReach(pair.source, pair.server) && CanReach(pair.server, pair.source));
        if (pair.server == null)
        {
            Console.WriteLine("SKIP: a real migration needs two mutually reachable addresses on this host; use scripts/test-quic-migration.sh.");
            return;
        }
        await MoveAsync(pair.server, pair.server, pair.source, removeOld: false, closed: false);
    }

    private static IPAddress[] LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses).Select(entry => entry.Address)
        .Where(ip => !IPAddress.IsLoopback(ip) && !ip.IsIPv6LinkLocal && !ip.ToString().StartsWith("169.254.", StringComparison.Ordinal))
        .ToArray();

    // A route is not enough: with a virtual adapter in between, the system may accept a packet and never deliver it.
    // MsQuic answers through the interface that received the packet. On Linux that answer goes out to the network,
    // and never comes back, when the source belongs to another interface of this same host.
    private static bool CanReach(IPAddress source, IPAddress server)
    {
        if (source.AddressFamily != server.AddressFamily) return false;
        try
        {
            using var receiver = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 300 };
            using var probe = new Socket(source.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 300 };
            receiver.Bind(new IPEndPoint(server, 0));
            probe.Bind(new IPEndPoint(source, 0));
            bool v4 = server.AddressFamily == AddressFamily.InterNetwork;
            if (OperatingSystem.IsLinux())
                receiver.SetSocketOption(v4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6, SocketOptionName.PacketInformation, true);
            probe.SendTo(new byte[1200], receiver.LocalEndPoint!);
            if (!OperatingSystem.IsLinux()) return receiver.Receive(new byte[1500]) == 1200;

            var flags = SocketFlags.None;
            EndPoint from = new IPEndPoint(v4 ? IPAddress.Any : IPAddress.IPv6Any, 0);
            if (receiver.ReceiveMessageFrom(new byte[1500], 0, 1500, ref flags, ref from, out var arrival) != 1200) return false;
            byte[] index = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(index, arrival.Interface);
            receiver.SetRawSocketOption(v4 ? 0 : 41, v4 ? 50 : 76, index); // IP_UNICAST_IF, IPV6_UNICAST_IF.
            receiver.SendTo(new byte[1200], from);
            return probe.Receive(new byte[1500]) == 1200;
        }
        catch (SocketException) { return false; }
    }

    private static async Task MoveAsync(IPAddress serverAddress, IPAddress oldAddress, IPAddress newAddress, bool removeOld, bool closed)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var serverIdentity = PqIdentity.Ephemeral();
        using var clientIdentity = PqIdentity.Ephemeral();
        ushort port;
        using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Any, 0))) port = (ushort)((IPEndPoint)reservation.Client.LocalEndPoint!).Port;

        // The same agreement that the handshake would sign when the server's router granted a public port.
        Guid attempt = Guid.NewGuid();
        byte[] serverId = PqIdentity.DeviceId(serverIdentity.Certificate), clientId = PqIdentity.DeviceId(clientIdentity.Certificate);
        var serverOffer = new RouteOffer(port, 3, 0, true, 0, 0, 1, Guid.NewGuid(), Guid.Empty, 0, false, true);
        var clientOffer = serverOffer with { Port = 40001, Lease = false, Candidate = Guid.NewGuid() };
        PeerAuthentication Agreed(RouteOffer mine, RouteOffer theirs, byte[] me, byte[] them) =>
            new(attempt, null, [], null, Agreement: RouteAgreement.Resolve(attempt, mine, theirs, me, them));
        // The socket opened for the new address must keep masking with the same key.
        byte[] mask = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        await using var serverTransport = MsQuicBridgeTransport.Create(serverIdentity, clientIdentity.Pin,
            authentication: Agreed(serverOffer, clientOffer, serverId, clientId), mask: mask);
        var remote = new IPEndPoint(serverAddress, port);
        await using var clientTransport = MsQuicBridgeTransport.Create(clientIdentity, serverIdentity.Pin, remote,
            authentication: Agreed(clientOffer, serverOffer, clientId, serverId), mask: mask);
        serverTransport.Listen(port);
        clientTransport.Connect(remote, 0);
        await Task.WhenAll(serverTransport.WaitConnectedAsync(token), clientTransport.WaitConnectedAsync(token));
        await using var server = QuicConnection.FromTransport(serverTransport);
        await using var client = QuicConnection.FromTransport(clientTransport);
        // Opened before the multiplexers, whose accept loops take every later stream.
        await using var outgoing = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, token);
        await outgoing.WriteAsync(new byte[] { 0 }, token);
        await using var incoming = await server.AcceptInboundStreamAsync(token);
        Check(await incoming.ReadAsync(new byte[1], token) == 1, "a stream is open before the change");
        await using var serverMux = Mux(server, clientIdentity, isServer: true);
        await using var clientMux = Mux(client, serverIdentity, isServer: false);
        await Task.WhenAll(serverMux.StartAsync(), clientMux.StartAsync());
        Check(client.Authorization is { IsServer: false, MigrationAllowed: true, ServerReachable: true } &&
            server.Authorization is { IsServer: true, ServerReachable: true }, "both ends authenticate that the server has an open port");
        Check(clientMux.LocalEndPoint is IPEndPoint before && before.Address.Equals(oldAddress) &&
            await clientMux.CheckPathAsync(TimeSpan.FromSeconds(3), token), $"connected from {oldAddress}");
        Check(!clientTransport.MoveClient(IPAddress.Loopback, 1) && !serverTransport.MoveClient(newAddress, 1),
            "loopback and the server side never migrate");

        if (closed) await ShellAsync($"nft add table ip lab; nft 'add chain ip lab input {{ type filter hook input priority 0; }}'; " +
            $"nft add rule ip lab input ip saddr {newAddress} udp dport {port} drop", token);

        uint idsBefore = DestinationIds(client);

        if (removeOld) await ShellAsync($"ip addr del {oldAddress}/32 dev lo; ip route change local {serverAddress} dev lo table local src {newAddress}", token);
        long started = Stopwatch.GetTimestamp();
        bool moved = await Node.TryMoveAsync(clientMux, newAddress, 2, TimeSpan.FromMinutes(1), token);
        double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (closed)
        {
            Check(!moved && elapsed < 4500, $"a server behind a closed NAT is given up after {elapsed:F0} ms instead of hanging");
            return;
        }
        Check(moved, $"the client moves from {oldAddress} to {newAddress} in {elapsed:F1} ms");
        Check(DestinationIds(client) > idsBefore, "the connection ID is replaced for the new address (RFC 9000 9.5)");

        byte[] sent = new byte[2 * 1024 * 1024 + 7], received = new byte[sent.Length];
        Random.Shared.NextBytes(sent);
        var writing = outgoing.WriteAsync(sent, token).AsTask();
        await incoming.ReadExactlyAsync(received, token);
        await writing;
        Check(sent.AsSpan().SequenceEqual(received), "the stream opened before the change delivers 2 MiB intact");
        Check(server.RemoteEndPoint is IPEndPoint seen && seen.Address.Equals(newAddress) &&
            clientMux.LocalEndPoint is IPEndPoint now && now.Address.Equals(newAddress), "both ends use the new address");
        Check(await serverMux.CheckPathAsync(TimeSpan.FromSeconds(3), token) && !clientMux.IsDisposed && !serverMux.IsDisposed,
            "the server answers over the new path on the same connection");
        Check(!clientTransport.MoveClient(oldAddress, 2), "a repeated network generation does not move it again");
    }

    private static uint DestinationIds(QuicConnection connection) =>
        connection.BridgeTransport!.TryGetNative<QuicStatisticsV2>(MsQuicTuner.QuicParamConnStatisticsV2, out var statistics)
            ? statistics.DestCidUpdateCount : throw new Exception("No QUIC statistics");

    private static QuicPeerMultiplexer Mux(QuicConnection connection, PqIdentity remote, bool isServer)
    {
        var peer = new PeerInfo { ActiveTransport = Node.TransportType.Wan };
        peer.SetDevice(remote.Certificate, remote.Pin, 1);
        return new QuicPeerMultiplexer(connection, peer, isServer, _ => null, _ => true);
    }

    private static async Task ShellAsync(string script, CancellationToken token)
    {
        using var process = Process.Start(new ProcessStartInfo("bash", ["-ec", script]))!;
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0) throw new Exception("Laboratory command failed: " + script);
    }

    private static void Check(bool value, string description)
    {
        if (!value) throw new Exception(description);
        Console.WriteLine("PASS: " + description);
    }
}
