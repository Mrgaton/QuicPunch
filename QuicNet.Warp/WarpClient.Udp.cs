// UDP por WARP: un túnel IP compartido por todos los sockets virtuales, repartido por puerto.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace QuicNet.Warp;

public sealed partial class WarpClient
{
    // La dirección que WARP asigna dentro del túnel a todos los dispositivos particulares.
    private static readonly IPAddress DefaultSource = IPAddress.Parse("172.16.0.2");

    private readonly ConcurrentDictionary<int, WarpUdp> udpSockets = new();
    private readonly SemaphoreSlim tunneling = new(1, 1);
    private Http2Tunnel? tunnel;

    /// <summary>Opens a UDP socket that leaves through WARP. It does not need QUIC, only TCP 443.</summary>
    public async Task<WarpUdp> OpenUdpAsync(CancellationToken token = default)
    {
        using var limit = Limit(token);
        try { await GetTunnelAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("WARP did not answer in time.");
        }
        while (true)
        {
            int port = Random.Shared.Next(49152, 65536);
            var socket = new WarpUdp(this, port);
            if (udpSockets.TryAdd(port, socket)) return socket;
        }
    }

    /// <summary>Opens a local port that relays to <paramref name="remote"/> through WARP.</summary>
    public async Task<WarpUdpForwarder> ForwardUdpAsync(IPEndPoint remote, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(remote);
        return new WarpUdpForwarder(await OpenUdpAsync(token).ConfigureAwait(false), remote);
    }

    /// <summary>
    /// An IP tunnel of its own, for whoever captures whole packets. Do not use it together with <see cref="OpenUdpAsync"/>
    /// of the same device: the replies of one address can only go to one of them.
    /// </summary>
    internal async Task<Http2Tunnel> OpenIpAsync(Action<ReadOnlySpan<byte>> receive, CancellationToken token)
    {
        using var limit = Limit(token);
        Exception? failure = null;
        foreach (var server in options.TunnelEndpoints ?? [.. UsableAddresses().Select(address => new IPEndPoint(address, 443))])
        {
            try { return await Http2Tunnel.ConnectAsync(server, identity.CreateTunnelOptions(), receive, limit.Token).ConfigureAwait(false); }
            catch (IOException ex) { failure = ex; }
        }
        throw new IOException("No WARP server opened the IP tunnel.", failure);
    }

    internal async ValueTask SendUdpAsync(WarpUdp socket, ReadOnlyMemory<byte> data, IPEndPoint destination, CancellationToken token)
    {
        var address = Source(destination.AddressFamily);
        byte[] packet = IpPackets.BuildUdp(new IPEndPoint(address, socket.Port), destination, data.Span);
        using var limit = Limit(token);
        try
        {
            var open = await GetTunnelAsync(limit.Token).ConfigureAwait(false);
            await open.SendAsync(packet, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("WARP did not answer in time.");
        }
    }

    internal void Release(int port) => udpSockets.TryRemove(port, out _);

    private IPAddress Source(AddressFamily family)
    {
        foreach (string value in interfaceAddresses)
            if (IPAddress.TryParse(value, out var address) && address.AddressFamily == family) return address;
        return family == AddressFamily.InterNetwork
            ? DefaultSource
            : throw new SocketException((int)SocketError.AddressFamilyNotSupported);
    }

    // Un túnel caído se rehace con el siguiente envío; con él cambia la dirección pública que ven los demás.
    private async Task<Http2Tunnel> GetTunnelAsync(CancellationToken token)
    {
        if (tunnel is { IsOpen: true } current) return current;
        await tunneling.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (tunnel is { IsOpen: true } open) return open;
            Exception? failure = null;
            foreach (var server in options.TunnelEndpoints ?? [.. UsableAddresses().Select(address => new IPEndPoint(address, 443))])
            {
                try { return tunnel = await Http2Tunnel.ConnectAsync(server, identity.CreateTunnelOptions(), Dispatch, token).ConfigureAwait(false); }
                catch (IOException ex) { failure = ex; }
            }
            throw new IOException("No WARP server opened the IP tunnel.", failure);
        }
        finally { tunneling.Release(); }
    }

    private void Dispatch(ReadOnlySpan<byte> packet)
    {
        if (IpPackets.TryReadUdp(packet, out var source, out int port, out var payload) && udpSockets.TryGetValue(port, out var socket))
            socket.Deliver(new WarpDatagram(payload.ToArray(), source));
    }

    private async Task CloseTunnelAsync()
    {
        foreach (var socket in udpSockets.Values) await socket.DisposeAsync().ConfigureAwait(false);
        await tunneling.WaitAsync().ConfigureAwait(false);
        try
        {
            if (tunnel is { } open) await open.DisposeAsync().ConfigureAwait(false);
            tunnel = null;
        }
        finally { tunneling.Release(); }
    }
}
