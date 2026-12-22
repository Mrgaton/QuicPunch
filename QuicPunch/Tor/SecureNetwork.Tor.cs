using System.Net;

namespace QuicPunch;

public static partial class SecureNetwork
{
    internal static SocketsHttpHandler CreateRelayHandler(IWebProxy? proxy)
    {
        if (proxy == null) return CreateHandler();
        return CreateHandler(uri =>
        {
            var route = proxy.GetProxy(uri);
            if (route is not { Scheme: "socks5", Host: "127.0.0.1" } || proxy.IsBypassed(uri) ||
                proxy.Credentials != null)
                throw new HttpRequestException("Expected QuicNet's local Tor proxy.");

            // Both the resolver and the destination must use this proxy.
            return async (host, port, token) =>
                await TorManager.ConnectSocksAsync(route.Port, host, port, null, token).ConfigureAwait(false);
        }, redirect: false);
    }
}
