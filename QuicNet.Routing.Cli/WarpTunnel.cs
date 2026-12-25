// Cloudflare WARP como túnel: TCP y UDP para la pasarela, y paquetes enteros para el aislamiento de Linux.
using System.Net;
using QuicNet.Warp;

namespace QuicNet.Routing.Cli;

internal sealed class WarpTunnel(WarpClient warp, WarpAccount account) : IAppTunnel, IPacketTunnel
{
    public string Name => "warp";
    public bool EncryptsTransport => true;
    public int Mtu => 1280;

    public IReadOnlyList<IPAddress> Addresses { get; } =
        account.Addresses.Length > 0 ? [.. account.Addresses.Select(IPAddress.Parse)] : [IPAddress.Parse("172.16.0.2")];

    public async ValueTask<TunnelConnection> ConnectAsync(string host, int port, CancellationToken token)
    {
        try
        {
            var stream = await warp.ConnectAsync(host, port, token).ConfigureAwait(false);
            return new TunnelConnection(stream, () => (stream as IHalfClose)?.CompleteWrites());
        }
        catch (WarpConnectException ex) { throw new TunnelRefusedException(ex.Message); }
    }

    public async ValueTask<ITunnelDatagrams?> OpenDatagramsAsync(CancellationToken token) =>
        new Datagrams(await warp.OpenUdpAsync(token).ConfigureAwait(false));

    public async Task<IPacketLink> OpenAsync(Action<ReadOnlyMemory<byte>> receive, CancellationToken token)
    {
        var tunnel = await warp.OpenIpAsync(packet => receive(packet.ToArray()), token).ConfigureAwait(false);
        return new Link(tunnel);
    }

    private sealed class Link(Http2Tunnel tunnel) : IPacketLink
    {
        public bool IsOpen => tunnel.IsOpen;
        public ValueTask SendAsync(ReadOnlyMemory<byte> packet, CancellationToken token) => tunnel.SendAsync(packet, token);
        public ValueTask DisposeAsync() => tunnel.DisposeAsync();
    }

    private sealed class Datagrams(WarpUdp socket) : ITunnelDatagrams
    {
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, IPEndPoint destination, CancellationToken token) =>
            socket.SendAsync(data, destination, token);

        public async ValueTask<TunnelDatagram> ReceiveAsync(CancellationToken token)
        {
            var datagram = await socket.ReceiveAsync(token).ConfigureAwait(false);
            return new(datagram.Data, datagram.Source);
        }

        public ValueTask DisposeAsync() => socket.DisposeAsync();
    }
}
