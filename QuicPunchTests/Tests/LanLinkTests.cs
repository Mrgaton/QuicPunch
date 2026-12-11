using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using QuicPunch;
using Node = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class LanLinkTests
{
    private static readonly Guid EchoId = new("a7281594-f785-4f3a-a44b-c4df38ab66f1");

    internal static async Task RunAsync(string[] args)
    {
        if (args.Length < 4 || args[2] is not ("a" or "b") || args[3] is not ("ipv4" or "ipv6"))
            throw new ArgumentException("Expected an isolated test directory, role a/b, and ipv4/ipv6.");
        string root = args[1];
        string role = args[2];
        bool ipv6 = args[3] == "ipv6";
        Fixtures.LoopbackOnlyNetwork.Configure();
        if (args.Contains("skew") && role == "b")
        {
            // Each namespace runs an independent process. Keep TLS and the OS clock
            // intact while advancing the clock used by the signed control protocol.
            typeof(QuicPunch.Helpers.PreciseTime).GetField("_offset", System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)!.SetValue(null, TimeSpan.FromMinutes(20));
        }
        Node.LogHandler = Console.WriteLine;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        CancellationToken token = deadline.Token;
        await using var node = new Node(appDataPath: Path.Combine(root, role), listeningPort: role == "a" ? 41892 : 52713)
        {
            EnableUpnp = false,
            PeerTransport = new() { AutoConnectDiscoveredPeers = false }
        };
        var echo = new Echo();
        node.RegisterProtocol(echo);
        await node.StartAsync(token);
        Check(node.Discovery.IsLanDiscoveryListening, "LAN discovery listener did not start.");
        string ownIdentity = Path.Combine(root, $"identity-{role}");
        string remoteIdentity = Path.Combine(root, role == "a" ? "identity-b" : "identity-a");
        bool unicastOnly = args.Contains("unicast");
        var invitation = unicastOnly ? node.GetLocalInvitationCodes().Single().Code : "";
        File.WriteAllLines(ownIdentity + ".tmp", [Convert.ToHexString(node.CurrentPeer.CertHash), invitation]);
        File.Move(ownIdentity + ".tmp", ownIdentity);
        while (!File.Exists(remoteIdentity)) await Task.Delay(30, token);
        string[] identity = File.ReadAllLines(remoteIdentity);
        byte[] expectedHash = Convert.FromHexString(identity[0]);
        long started = Stopwatch.GetTimestamp();

        if (unicastOnly)
        {
            Check(!node.TryGetPeerByCertHash(expectedHash, out _), "Filtered test must start without a discovered peer.");
            if (role == "a") await node.FindPeerFromInvitationAsync(identity[1], token);
        }
        PeerInfo? peer = null;
        while (peer?.ActiveEndPoint == null)
        {
            if (!unicastOnly) await node.SendLocalLanDiscoveryAsync();
            await Task.Delay(40, token);
            node.TryGetPeerByCertHash(expectedHash, out peer);
        }
        IPEndPoint control = peer.ActiveEndPoint;
        Check(ipv6 ? control.Address is { IsIPv6LinkLocal: true, ScopeId: > 0 }
                  : control.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(control.Address),
            $"Wrong control route: {control}.");
        if (args.Contains("skew"))
        {
            var proof = peer.LocalLinkClock;
            Check(proof?.Endpoint.Equals(control) == true, "A skewed peer must prove the scoped LAN endpoint.");
            long localTicks = QuicPunch.Helpers.PreciseTime.GetCorrectTime().Ticks;
            long outgoingTicks = node.GetControlTimestamp(Node.TransportType.Wan, peer, control);
            Check(Math.Abs(outgoingTicks - localTicks) > TimeSpan.FromMinutes(19).Ticks, "Signed control messages must use the proved clock.");
            Check(Math.Abs(node.GetControlTimestamp(Node.TransportType.Wan, peer, new IPEndPoint(control.Address, control.Port + 1)) - localTicks) <
                TimeSpan.FromSeconds(1).Ticks, "The clock proof must not be reused for another endpoint.");
        }
        Check(!node.IsTrustedPeer(expectedHash), "Local discovery or invitation must not grant application trust.");
        node.TrustPeer(expectedHash);

        string ready = Path.Combine(root, "receiver-ready");
        if (role == "b")
        {
            File.WriteAllText(ready, "");
            await echo.Received.Task.WaitAsync(token);
            while (!File.Exists(Path.Combine(root, "roundtrip"))) await Task.Delay(30, token);
        }
        else
        {
            while (!File.Exists(ready)) await Task.Delay(30, token);
            var mux = await node.EnsureMultiplexerConnectedAsync(peer, cancellationToken: token);
            await using var connection = await mux.OpenVirtualSessionAsync(EchoId, token);
            await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
            await stream.WriteAsync(new byte[] { 42 }, token);
            await stream.FlushAsync(token);
            byte[] reply = new byte[1];
            await stream.ReadExactlyAsync(reply, token);
            Check(reply[0] == 43, "Incorrect echo from the authenticated peer.");
            File.WriteAllText(Path.Combine(root, "roundtrip"), "");
        }
        if (ipv6)
            Check(peer.QuicEndPoint?.Address is { IsIPv6LinkLocal: true, ScopeId: > 0 },
                $"QUIC lost its link-local scope: {peer.QuicEndPoint}.");
        Console.WriteLine($"LAN {role}: control={control}, QUIC={peer.QuicEndPoint}, elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class Echo : Node.IProtocolHandler
    {
        public Guid ProtocolId => EchoId;
        public string ProtocolName => "LAN link test";
        public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool? IncomingSessionPolicy(PeerInfo peer) => true;

        public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
        {
            byte[] value = new byte[1];
            await stream.ReadExactlyAsync(value, ct);
            Check(value[0] == 42, "Incorrect application payload.");
            await stream.WriteAsync(new byte[] { 43 }, ct);
            await stream.FlushAsync(ct);
            Received.TrySetResult();
        }

        public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
    }
}
