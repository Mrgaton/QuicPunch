// Un cambio en una red no hace publicar en la otra: dos anuncios seguidos relacionarían la identidad WAN con la de Tor.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using QuicPunch;
using QuicPunch.Discovery;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static partial class DiscoveryPresenceTests
{
    private static async Task SeparateNetworksAsync(string root)
    {
        await using var relay = new Relay();
        await using var socks = new ForwardingSocks();
        await using var node = new QP(appDataPath: Path.Combine(root, "networks")) { RunNostrMailbox = false, EnableUpnp = false,
            StunServerEndpoints = [], PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
        node.Discovery.NostrRelays = [relay.Url];
        using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            node.Discovery.LanDiscoveryPort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        await node.StartAsync();
        await node.Discovery.SetWanPeerDiscoveryEnabledAsync(true);

        // El canal de Tor de verdad, con un proxy local en lugar de Tor.
        var tor = new NostrDiscovery(null, () => "tor", scope: "tor", proxy: new WebProxy($"socks5://127.0.0.1:{socks.Port}"));
        typeof(PeerDiscoveryManager).GetProperty(nameof(PeerDiscoveryManager.TorNostrDiscovery))!.SetValue(node.Discovery, tor);
        await tor.StartAsync([relay.Url]);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        int Count(string author) => relay.Published.GetValueOrDefault(author);
        string wan = node.CertManager.NostrPublicKeyHex;
        while (Count(wan) == 0 || Count(tor.PublicKeyHex) == 0) await Task.Delay(20, deadline.Token);
        await Task.Delay(1500, deadline.Token);

        int wanBefore = Count(wan), torBefore = Count(tor.PublicKeyHex);
        int port;
        using (var free = new UdpClient(0)) port = ((IPEndPoint)free.Client.LocalEndPoint!).Port;
        if (!node.RebindListenerPort((ushort)port)) throw new Exception("The test could not change the port.");
        while (Count(wan) == wanBefore) await Task.Delay(20, deadline.Token);
        await Task.Delay(4000, deadline.Token);
        if (Count(tor.PublicKeyHex) != torBefore) throw new Exception("A change of the direct connection made the Tor identity publish too.");

        wanBefore = Count(wan);
        await node.Discovery.PublishTorNostrDiscoveryAsync(deadline.Token);
        while (Count(tor.PublicKeyHex) == torBefore) await Task.Delay(20, deadline.Token);
        await Task.Delay(1500, deadline.Token);
        if (Count(wan) != wanBefore) throw new Exception("Publishing on Tor made the direct identity publish too.");
        Console.WriteLine("PASS changing the direct port publishes only the WAN identity, and Tor publishes alone");
    }

    // SOCKS5 sin autenticación que conecta con el destino pedido.
    private sealed class ForwardingSocks : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        internal int Port { get; }

        internal ForwardingSocks()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)); }
            catch (OperationCanceledException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            using (var target = new TcpClient())
            {
                try
                {
                    var near = client.GetStream();
                    var head = new byte[8];
                    await near.ReadExactlyAsync(head.AsMemory(0, 3), _stop.Token);
                    await near.WriteAsync(new byte[] { 5, 0 }, _stop.Token);
                    await near.ReadExactlyAsync(head.AsMemory(0, 5), _stop.Token);
                    var rest = new byte[head[4] + 2];
                    await near.ReadExactlyAsync(rest, _stop.Token);
                    await target.ConnectAsync(Encoding.ASCII.GetString(rest, 0, head[4]), BinaryPrimitives.ReadUInt16BigEndian(rest.AsSpan(head[4])), _stop.Token);
                    await near.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, _stop.Token);
                    var far = target.GetStream();
                    Task[] copies = [near.CopyToAsync(far, _stop.Token), far.CopyToAsync(near, _stop.Token)];
                    await Task.WhenAny(copies);
                    client.Close();
                    target.Close();
                    await Task.WhenAll(copies);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop;
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
