using System.Net;

namespace QuicPunch;

public static partial class SecureNetwork
{
    internal static SocketsHttpHandler CreateRelayHandler(IWebProxy? proxy, string? isolation = null)
    {
        if (proxy == null) return CreateHandler();
        return CreateHandler(uri =>
        {
            var route = proxy.GetProxy(uri);
            if (route is not { Scheme: "socks5", Host: "127.0.0.1" } || proxy.IsBypassed(uri) ||
                proxy.Credentials != null)
                throw new HttpRequestException("Expected QuicNet's local Tor proxy.");

            // Both the resolver and the destination must use this proxy.
            return (hosts, port, token) => ConnectTorAsync(route.Port, hosts, port, token, isolation);
        }, redirect: false);
    }

    internal static async ValueTask<Stream> ConnectTorAsync(int socksPort, string[] hosts, int port, CancellationToken token, string? isolation = null)
    {
        for (int i = 0; i < hosts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var (connection, replyCode) = await TorManager.TryConnectSocksAsync(socksPort, hosts[i], port, isolation, token)
                    .ConfigureAwait(false);
                if (connection != null) return connection;
                if (i == hosts.Length - 1)
                {
                    var error = TorManager.CreateSocksException(replyCode);
                    throw new HttpRequestException(HttpRequestError.ConnectionError, error.Message, error);
                }
            }
            catch (IOException ex) when (i < hosts.Length - 1)
            {
                System.Diagnostics.Trace.TraceWarning($"[TOR] Tunnel to a resolved address failed ({ex.GetType().Name}).");
            }
        }
        throw new HttpRequestException(HttpRequestError.ConnectionError, "No addresses for Tor connection.");
    }
}
