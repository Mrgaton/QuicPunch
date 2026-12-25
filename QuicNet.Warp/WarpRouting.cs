// Desvía por WARP el tráfico del programa: se pone como proxy por defecto de .NET, sin tocar el proxy del sistema.
// El servidor SOCKS5 que lo atiende está en WarpRouting.Proxy.cs.
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace QuicNet.Warp;

public sealed class WarpRoutingOptions
{
    /// <summary>
    /// Connect directly when WARP cannot be reached, so the program keeps working where it is blocked. A destination
    /// that WARP itself refuses is never retried directly.
    /// </summary>
    public bool FallbackToDirect { get; init; }

    /// <summary>Hosts that must not use WARP, besides this device and the local network.</summary>
    public Func<string, bool>? Direct { get; init; }
}

/// <summary>
/// While installed, every <see cref="HttpClient"/> and <see cref="System.Net.WebSockets.ClientWebSocket"/> of the
/// process that keeps the default proxy goes through WARP, including those of other libraries.
/// </summary>
/// <remarks>
/// It cannot capture handlers with <c>UseProxy = false</c> or their own proxy, plain sockets, UDP, QUIC, native
/// libraries or other processes. Those have to use <see cref="WarpClient.ConnectAsync"/> or <see cref="ProxyUri"/>.
/// </remarks>
public sealed partial class WarpRouting : IAsyncDisposable
{
    private static readonly Lock Installing = new();
    private static WarpRouting? current;

    private readonly WarpClient warp;
    private readonly WarpRoutingOptions options;
    private readonly IWebProxy previous;
    private volatile bool active = true;

    private WarpRouting(WarpClient warp, WarpRoutingOptions options)
    {
        this.warp = warp;
        this.options = options;
        previous = HttpClient.DefaultProxy;
        // Cualquier programa del equipo llega a 127.0.0.1: sin contraseña podría usar el dispositivo de otro.
        Credential = new NetworkCredential("warp", Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ProxyUri = new Uri($"socks5://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
    }

    /// <summary>SOCKS5 address on this device, for components that take their proxy as a setting.</summary>
    public Uri ProxyUri { get; }

    /// <summary>User and password of <see cref="ProxyUri"/>, new on each run.</summary>
    public NetworkCredential Credential { get; }

    /// <summary>
    /// Starts routing. Install it before the first request: a handler reads the default proxy when it is first used.
    /// The client stays owned by the caller and must outlive the routing.
    /// </summary>
    public static WarpRouting Install(WarpClient warp, WarpRoutingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(warp);
        lock (Installing)
        {
            if (current != null) throw new InvalidOperationException("WARP routing is already installed.");
            var routing = new WarpRouting(warp, options ?? new WarpRoutingOptions());
            HttpClient.DefaultProxy = new Route(routing);
            _ = routing.AcceptAsync();
            return current = routing;
        }
    }

    internal bool StaysDirect(string host)
    {
        if (options.Direct?.Invoke(host) == true) return true;
        if (IPAddress.TryParse(host, out var address)) return IsLocal(address);
        host = host.TrimEnd('.');
        // Un nombre sin punto, .local o .localhost es de esta red; un .onion no lo puede abrir WARP.
        return !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".onion", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast;
        byte[] bytes = address.GetAddressBytes();
        // Privadas, de enlace local, de operador (100.64/10) y multidifusión.
        return bytes[0] is 10 or >= 224 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168) ||
               (bytes[0] == 169 && bytes[1] == 254) || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }

    public ValueTask DisposeAsync()
    {
        lock (Installing)
        {
            if (!active) return ValueTask.CompletedTask;
            active = false;
            HttpClient.DefaultProxy = previous;
            current = null;
        }
        stop.Cancel();
        listener.Stop();
        return ValueTask.CompletedTask;
    }

    // Los manejadores que ya la leyeron siguen preguntando aquí: al quitarla vuelven al proxy que hubiera antes.
    private sealed class Route(WarpRouting routing) : IWebProxy
    {
        public ICredentials? Credentials
        {
            get => routing.active ? routing.Credential : routing.previous.Credentials;
            set { }
        }

        public Uri? GetProxy(Uri destination) => routing.active ? routing.ProxyUri : routing.previous.GetProxy(destination);

        public bool IsBypassed(Uri host) => routing.active ? routing.StaysDirect(host.IdnHost) : routing.previous.IsBypassed(host);
    }
}
