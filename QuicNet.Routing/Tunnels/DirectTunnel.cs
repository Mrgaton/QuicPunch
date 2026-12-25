// Salida directa desde este equipo: para las reglas que excluyen un destino y como extremo de un nodo de salida.
using System.Net;
using System.Net.Sockets;

namespace QuicNet.Routing;

public sealed class DirectTunnel : IAppTunnel
{
    /// <summary>Asked before every connection; false refuses it. QuicNet uses it for its Tor-only mode.</summary>
    public Func<bool>? Allowed { get; init; }

    /// <summary>Receives every socket that leaves, so the host can close it later.</summary>
    public Action<Socket>? Opened { get; init; }

    /// <summary>Filters the resolved addresses, so a name cannot point to a forbidden one.</summary>
    public Func<IPAddress, bool>? Destination { get; init; }

    public string Name { get; init; } = RouteProfile.Direct;
    public bool EncryptsTransport => false;

    public async ValueTask<TunnelConnection> ConnectAsync(string host, int port, CancellationToken token)
    {
        IPAddress[] addresses = await ResolveAsync(host, token).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            Opened?.Invoke(socket);
            await socket.ConnectAsync(addresses, port, token).ConfigureAwait(false);
            return new TunnelConnection(new NetworkStream(socket, ownsSocket: true), () => socket.Shutdown(SocketShutdown.Send));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Whether an address is on the public Internet: not this device, a private network nor a reserved range.</summary>
    public static bool IsInternet(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (RouteProfile.IsThisDevice(address.ToString())) return false;
        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 10 or 127 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] is 0 or 168 ||
                     b[0] == 100 && b[1] is >= 64 and < 128 || b[0] == 198 && b[1] is 18 or 19);
        // ::/8 (incluye ::1 y las IPv4 embebidas), NAT64, direcciones locales y antiguas «site local».
        return !(b[0] == 0 || b[0] == 0x64 && b[1] == 0xff || (b[0] & 0xfe) == 0xfc || address.IsIPv6SiteLocal);
    }

    public ValueTask<ITunnelDatagrams?> OpenDatagramsAsync(CancellationToken token)
    {
        Refuse();
        return new(new Datagrams(this));
    }

    private void Refuse()
    {
        if (Allowed?.Invoke() == false) throw new TunnelRefusedException("Direct connections are disabled.");
    }

    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        Refuse();
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        if (Destination != null) addresses = [.. addresses.Where(Destination)];
        return addresses.Length > 0 ? addresses : throw new TunnelRefusedException($"{host} has no address that may be reached.");
    }

    private sealed class Datagrams : ITunnelDatagrams
    {
        private readonly DirectTunnel owner;
        private readonly Socket socket = new(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
        private readonly byte[] buffer = new byte[65535];

        internal Datagrams(DirectTunnel owner)
        {
            this.owner = owner;
            socket.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            if (OperatingSystem.IsWindows()) socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            owner.Opened?.Invoke(socket);
        }

        public async ValueTask SendAsync(ReadOnlyMemory<byte> data, IPEndPoint destination, CancellationToken token)
        {
            owner.Refuse();
            if (owner.Destination?.Invoke(destination.Address) == false) throw new TunnelRefusedException($"{destination} may not be reached.");
            var mapped = destination.AddressFamily == AddressFamily.InterNetwork
                ? new IPEndPoint(destination.Address.MapToIPv6(), destination.Port) : destination;
            await socket.SendToAsync(data, mapped, token).ConfigureAwait(false);
        }

        public async ValueTask<TunnelDatagram> ReceiveAsync(CancellationToken token)
        {
            var read = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.IPv6Any, 0), token).ConfigureAwait(false);
            var source = (IPEndPoint)read.RemoteEndPoint;
            if (source.Address.IsIPv4MappedToIPv6) source = new IPEndPoint(source.Address.MapToIPv4(), source.Port);
            return new(buffer.AsSpan(0, read.ReceivedBytes).ToArray(), source);
        }

        public ValueTask DisposeAsync()
        {
            socket.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
