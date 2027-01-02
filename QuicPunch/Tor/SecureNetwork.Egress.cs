// Modo solo Tor y puerta única de los sockets que salen del equipo.
// Mientras algún nodo tenga desactivadas las conexiones directas, nada se abre ni queda abierto fuera de Tor.
// El control de fuentes de EgressTests rechaza cualquier socket creado sin pasar por aquí.
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace QuicPunch;

/// <summary>Direct traffic was refused because every node of this process only uses Tor.</summary>
public sealed class DirectTrafficBlockedException() : SocketException((int)SocketError.AccessDenied)
{
    public override string Message => "Las conexiones directas están desactivadas: QuicNet solo usa Tor.";
}

public static partial class SecureNetwork
{
    private const string TorNotReady =
        "Las conexiones directas están desactivadas y Tor todavía no está listo. Espera a que conecte o cambia el modo de conexión.";

    private static readonly Dictionary<object, Func<int>> egressOwners = new(ReferenceEqualityComparer.Instance);
    // Todo lo que puede enviar tráfico directo, con la forma de cerrarlo. No mantiene vivo nada.
    private static readonly ConditionalWeakTable<object, Action<object>> directResources = [];
    private static readonly AsyncLocal<bool> releasingRouter = new();
    private static readonly HttpRequestOptionsKey<bool> RouterRelease = new("QuicNet.RouterRelease");

    internal static bool DirectDatagramsAllowed => egress == null;

    /// <summary>Why nothing can leave right now, or null when there is a way out.</summary>
    internal static string? EgressProblem => egress != null && CurrentSocksPort() <= 0 ? TorNotReady : null;

    // socksPort devuelve el puerto SOCKS de Tor, o 0 mientras no esté listo (no se sale por ningún lado).
    internal static void SetEgress(object owner, Func<int>? socksPort)
    {
        bool restricted;
        lock (egressOwners)
        {
            if (socksPort == null) egressOwners.Remove(owner);
            else egressOwners[owner] = socksPort;
            restricted = egressOwners.Count > 0;
            egress = restricted ? CurrentTunnel : null;
        }
        if (restricted) DropDirectConnections();
    }

    /// <summary>Blocks direct traffic while a host prepares its node, which only applies its own mode at the end.</summary>
    internal static IDisposable HoldEgress()
    {
        var hold = new EgressHold();
        SetEgress(hold, static () => 0);
        return hold;
    }

    private sealed class EgressHold : IDisposable
    {
        public void Dispose() => SetEgress(this, null);
    }

    private static int CurrentSocksPort()
    {
        Func<int>[] owners;
        lock (egressOwners) owners = [.. egressOwners.Values];
        return owners.Select(owner => owner()).FirstOrDefault(value => value > 0);
    }

    private static Tunnel? CurrentTunnel() => (hosts, port, token) =>
    {
        int socks = CurrentSocksPort();
        if (socks <= 0) throw new HttpRequestException(TorNotReady);
        return ConnectTorAsync(socks, hosts, port, token);
    };

    internal static void EnsureDirectAllowed()
    {
        if (egress != null) throw new DirectTrafficBlockedException();
    }

    /// <summary>Registers something able to send direct traffic. It is closed at once, or as soon as only Tor is allowed.</summary>
    internal static void GuardDirect<T>(T resource, Action<T> close) where T : class => Guard(resource, close, static () => egress != null);

    // Se registra antes de mirar el modo: un cambio simultáneo lo cierra desde aquí o desde SetEgress.
    private static void Guard<T>(T resource, Action<T> close, Func<bool> blocked) where T : class
    {
        directResources.AddOrUpdate(resource, item => close((T)item));
        if (!blocked()) return;
        directResources.Remove(resource);
        close(resource);
        throw new DirectTrafficBlockedException();
    }

    private static void DropDirectConnections()
    {
        foreach (var (resource, close) in directResources.ToArray())
        {
            directResources.Remove(resource);
            try { close(resource); }
            catch (Exception ex) { QuicPunchLog.Recovered("Direct connection not closed cleanly", ex); }
        }
    }

    /// <summary>The only way to create a UDP socket. <paramref name="loopback"/> is for sockets that never leave this device.</summary>
    internal static UdpClient OpenUdp(AddressFamily family, bool loopback = false)
    {
        if (!loopback) EnsureDirectAllowed();
        var client = new UdpClient(family);
        if (!loopback) GuardDirect(client.Client, static socket => socket.Dispose());
        return client;
    }

    internal static UdpClient OpenUdp(IPEndPoint local)
    {
        var client = OpenUdp(local.AddressFamily, IPAddress.IsLoopback(local.Address));
        try { client.Client.Bind(local); return client; }
        catch { client.Dispose(); throw; }
    }

    // La implementación de la llamada de SecureNetwork.cs, justo antes de conectar por TCP.
    static partial void OnDirectConnection(Socket socket, IPAddress[] addresses)
    {
        if (Array.TrueForAll(addresses, IPAddress.IsLoopback)) return;
        Guard(socket, static item => item.Dispose(), static () => egress != null);
    }

    /// <summary>
    /// The download of Tor itself is the only traffic that may ignore the Tor-only mode, and only once the user has accepted it.
    /// The exception belongs to this handler: it reaches torproject.org and nothing else, and ends when the handler is disposed.
    /// </summary>
    internal static SocketsHttpHandler CreateTorDownloadHandler() => CreateHandler(static uri =>
        uri.IdnHost.EndsWith(".torproject.org", StringComparison.OrdinalIgnoreCase) ? DownloadTunnel
            : throw new HttpRequestException("Tor is only downloaded from torproject.org."), redirect: true);

    // Como túnel, también lleva su propia consulta DNS cifrada, sin tocar los clientes ni la caché de los demás.
    private static readonly Tunnel DownloadTunnel = static async (hosts, port, token) =>
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(Array.ConvertAll(hosts, IPAddress.Parse), port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    };

    // Al pasar a solo Tor hay que retirar del router los puertos ya abiertos: un aviso breve que no sale de la red local.
    private static bool RouterBlocked => egress != null && !releasingRouter.Value;

    internal static async Task ReleaseRouterAsync(Func<Task> release)
    {
        releasingRouter.Value = true; // Solo vale dentro de este método asíncrono.
        await release().ConfigureAwait(false);
    }

    internal static UdpClient OpenRouterUdp(IPEndPoint gateway)
    {
        var client = new UdpClient(gateway.AddressFamily);
        try
        {
            Guard(client.Client, static socket => socket.Dispose(), static () => RouterBlocked);
            client.Connect(gateway);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    internal static void MarkRouterRequest(HttpRequestMessage request) => request.Options.Set(RouterRelease, releasingRouter.Value);

    /// <summary>Plain HTTP to the control address of the router, always an IP literal.</summary>
    internal static SocketsHttpHandler CreateRouterHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectCallback = static async (context, token) =>
        {
            if (!IPAddress.TryParse(context.DnsEndPoint.Host, out var address))
                throw new HttpRequestException("The router must be addressed by IP.");
            bool releasing = context.InitialRequestMessage.Options.TryGetValue(RouterRelease, out bool marked) && marked;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (!IPAddress.IsLoopback(address))
                    Guard(socket, static item => item.Dispose(), () => egress != null && !releasing);
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    /// <summary>The local address the system would use toward <paramref name="remote"/>, or null when there is no route,
    /// as on a local network without Internet. A connected UDP socket sends nothing by itself.</summary>
    internal static IPAddress? LocalAddressToward(IPEndPoint remote)
    {
        if (RouterBlocked && !IPAddress.IsLoopback(remote.Address)) return null;
        try
        {
            using var probe = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(remote);
            return (probe.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.NetworkUnreachable or SocketError.HostUnreachable
            or SocketError.NetworkDown or SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported) { return null; }
    }
}
