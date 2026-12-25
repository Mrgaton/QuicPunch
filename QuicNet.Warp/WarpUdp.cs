// Un socket UDP cuya salida está en Cloudflare, y un reenviador local para quien solo admite una dirección.
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace QuicNet.Warp;

public readonly record struct WarpDatagram(byte[] Data, IPEndPoint Source);

/// <summary>
/// A UDP socket that leaves through WARP: peers see an address of Cloudflare. Datagrams travel inside a TCP
/// connection, so a lost TCP segment delays the ones behind it; calls suffer this more than a direct path.
/// </summary>
public sealed class WarpUdp : IAsyncDisposable
{
    private readonly WarpClient warp;
    private readonly Channel<WarpDatagram> received = Channel.CreateBounded<WarpDatagram>(
        new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest });

    internal WarpUdp(WarpClient warp, int port)
    {
        this.warp = warp;
        Port = port;
    }

    /// <summary>Source port inside the tunnel. The one that peers see is chosen by Cloudflare: ask a STUN server.</summary>
    public int Port { get; }

    /// <summary>The largest datagram: 1252 bytes to IPv4 and 1232 to IPv6. Nothing is fragmented.</summary>
    public static int MaxPayload(AddressFamily family) => IpPackets.MaxPayload(family);

    public ValueTask SendAsync(ReadOnlyMemory<byte> data, IPEndPoint destination, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Address.IsIPv4MappedToIPv6) destination = new IPEndPoint(destination.Address.MapToIPv4(), destination.Port);
        if (data.Length > MaxPayload(destination.AddressFamily)) throw new SocketException((int)SocketError.MessageSize);
        return warp.SendUdpAsync(this, data, destination, token);
    }

    public ValueTask<WarpDatagram> ReceiveAsync(CancellationToken token = default) => received.Reader.ReadAsync(token);

    internal void Deliver(WarpDatagram datagram) => received.Writer.TryWrite(datagram);

    public ValueTask DisposeAsync()
    {
        received.Writer.TryComplete();
        warp.Release(Port);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A port on 127.0.0.1 that relays to one remote address through WARP. Point a QUIC client, a voice engine or any
/// other UDP component at <see cref="Local"/>. It serves the first local program that writes to it.
/// </summary>
public sealed class WarpUdpForwarder : IAsyncDisposable
{
    private readonly WarpUdp tunnel;
    private readonly IPEndPoint remote;
    private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource stop = new();
    private readonly Task sending, receiving;
    private volatile IPEndPoint? owner;

    internal WarpUdpForwarder(WarpUdp tunnel, IPEndPoint remote)
    {
        this.tunnel = tunnel;
        this.remote = remote;
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        // Windows convierte en error de recepción el aviso de puerto cerrado de un envío anterior.
        if (OperatingSystem.IsWindows()) socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        Local = (IPEndPoint)socket.LocalEndPoint!;
        sending = SendAsync();
        receiving = ReceiveAsync();
    }

    public IPEndPoint Local { get; }

    private async Task SendAsync()
    {
        byte[] buffer = new byte[65536];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var read = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Loopback, 0), stop.Token).ConfigureAwait(false);
                var from = (IPEndPoint)read.RemoteEndPoint;
                owner ??= from;
                if (!from.Equals(owner) || read.ReceivedBytes > WarpUdp.MaxPayload(remote.AddressFamily)) continue;
                // Sin túnel el datagrama se pierde, como en cualquier red; el siguiente lo vuelve a intentar.
                try { await tunnel.SendAsync(buffer.AsMemory(0, read.ReceivedBytes), remote, stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or TimeoutException or SocketException) { }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task ReceiveAsync()
    {
        try
        {
            while (true)
            {
                var datagram = await tunnel.ReceiveAsync(stop.Token).ConfigureAwait(false);
                if (owner is { } target && datagram.Source.Equals(remote))
                    await socket.SendToAsync(datagram.Data, target, stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or ChannelClosedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (stop.IsCancellationRequested) return;
        await stop.CancelAsync().ConfigureAwait(false);
        socket.Dispose();
        await Task.WhenAll(sending, receiving).ConfigureAwait(false);
        await tunnel.DisposeAsync().ConfigureAwait(false);
    }
}
