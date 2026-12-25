// Ruta de salida elegida por la aplicación para sus propias conexiones HTTPS y WebSocket, DoH incluido.
namespace QuicPunch;

public static partial class SecureNetwork
{
    /// <summary>
    /// Sends the HTTPS and WebSocket connections of this process (discovery, updates, downloads) through
    /// <paramref name="connect"/>, or directly again with null. TLS stays end to end with each server. It does not
    /// move QUIC, STUN nor hole punching, and the Tor-only mode takes precedence. Connections already open keep
    /// their path until they close.
    /// </summary>
    public static void UseRoute(Func<string, int, CancellationToken, ValueTask<Stream>>? connect) =>
        outbound = connect == null ? null : (hosts, port, token) => ConnectRouteAsync(connect, hosts, port, token);

    private static async ValueTask<Stream> ConnectRouteAsync(
        Func<string, int, CancellationToken, ValueTask<Stream>> connect, string[] hosts, int port, CancellationToken token)
    {
        // Las direcciones ya resueltas se prueban en orden; si todas fallan no hay salida directa de rescate.
        for (int i = 0; ; i++)
        {
            try { return await connect(hosts[i], port, token).ConfigureAwait(false); }
            catch (Exception ex) when (i + 1 < hosts.Length && ex is IOException or System.Net.Sockets.SocketException) { }
        }
    }
}
