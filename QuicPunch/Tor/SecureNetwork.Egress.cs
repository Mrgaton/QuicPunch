// Modo solo Tor: mientras un nodo lo pida, ninguna petición de la aplicación sale directamente.
namespace QuicPunch;

public static partial class SecureNetwork
{
    private static readonly Dictionary<object, Func<int>> egressOwners = new(ReferenceEqualityComparer.Instance);

    internal static bool DirectDatagramsAllowed => egress == null;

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

    private static Tunnel? CurrentTunnel()
    {
        Func<int>[] owners;
        lock (egressOwners)
        {
            if (egressOwners.Count == 0) return null;
            owners = [.. egressOwners.Values];
        }
        return async (host, port, token) =>
        {
            int socks = owners.Select(owner => owner()).FirstOrDefault(value => value > 0);
            if (socks <= 0)
                throw new HttpRequestException("Las conexiones directas están desactivadas y Tor todavía no está listo.");
            return await TorManager.ConnectSocksAsync(socks, host, port, null, token).ConfigureAwait(false);
        };
    }
}
