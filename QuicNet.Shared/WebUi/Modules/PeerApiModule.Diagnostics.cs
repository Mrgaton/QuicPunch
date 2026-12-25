using System.IO.Hashing;
using System.Net;
using QuicNet.Diagnostics;
using QuicNet.Serialization;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicNet.WebUi.Modules;

// «¿Por qué no conecta?»: reúne lo que el nodo sabe de su red y de un contacto y lo interpreta.
internal sealed partial class PeerApiModule
{
    private async Task<bool> HandleDiagnosticsRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (path == "/api/diagnostics/network" && req.HttpMethod == "POST")
        {
            var problems = await _qcc.RefreshNetworkAccessAsync(_qcc.LifecycleToken).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, NetworkAdvisor.Explain(problems)).ConfigureAwait(false);
            return true;
        }
        if (path != "/api/diagnostics/connection" || req.HttpMethod != "GET") return false;
        byte[] certHash = WebUiContext.ParseCertHash(req.QueryString["certHash"] ?? "");
        await WebUiContext.WriteJsonAsync(resp, DiagnoseContact(certHash)).ConfigureAwait(false);
        return true;
    }

    internal ConnectionReport DiagnoseContact(byte[] certHash)
    {
        _qcc.TryGetPeerByCertHash(certHash, out var peer);
        PeerStore.SavedPeer? saved = null;
        _qcc.PeerStore?.TryGet(certHash, out saved);
        Guid id = peer?.Id ?? new Guid(XxHash128.Hash(certHash));
        VerifiedContact? verified;
        lock (_verified) _verified.TryGetValue(id, out verified);
        var searches = _qcc.ActiveInterrogations.Values
            .Where(search => search.Peer.CertHash.AsSpan().SequenceEqual(certHash)).ToArray();

        bool tor = peer?.UsesTor == true || verified?.isTor == true ||
            saved is { NetworkType: QuicPunch.QuicPunch.NetworkType.Tor } || !string.IsNullOrWhiteSpace(saved?.OnionAddress);
        string? onion = peer?.OnionAddress ?? saved?.OnionAddress;
        int addresses = tor
            ? string.IsNullOrWhiteSpace(onion) ? 0 : 1
            : new[] { peer?.Addresses?.Length ?? 0, saved?.Addresses?.Length ?? 0,
                searches.Select(search => search.Peer.Addresses?.Length ?? 0).DefaultIfEmpty().Max() }.Max();
        var flags = peer?.ConnectionFlags ?? saved?.ConnectionFlags;
        bool connected = _qcc.TryGetPeerMultiplexer(id, out var mux) && mux is { IsDisposed: false };

        var contact = new ContactFacts(
            peer?.Name ?? saved?.Name ?? verified?.name ?? "Contacto", tor, _qcc.IsTrustedPeer(certHash), saved != null,
            _qcc.IsConnectionPaused(id), connected, searches.Length > 0, peer?.QuicEndPoint?.ToString(),
            addresses, flags != null && flags.PortMode != PortMode.Single);

        var mapping = _qcc.NatCoordinator.CurrentMapping;
        string[] publicEndpoints = mapping.HasMapping
            ? [.. mapping.DiscoveredAddresses.Select(address => new IPEndPoint(address, mapping.MostUsedPort).ToString())]
            : [];
        var network = new NetworkFacts(
            _qcc.IsWanStarted, _qcc.IsTorStarted, _qcc.Discovery.WanNostrDiscoveryEnabled,
            _qcc.Discovery.WanNostrDiscovery?.ConnectedRelayCount ?? 0,
            _qcc.IsWanStarted ? _qcc.LocalBoundPort : 0, publicEndpoints,
            mapping.ConnectionFlags.PortMode != PortMode.Single,
            _qcc.GetRouterPortMappingStatus().State switch
            {
                "mapped" => "activa",
                "disabled" => "desactivada",
                "wan-off" => "sin conexión directa",
                "permission-required" => "falta el permiso de red local",
                "checking" => "comprobando",
                _ => "el router no la ofrece"
            }) { Problems = NetworkAdvisor.Explain(_qcc.ReadNetworkAccess()) };

        return ConnectionDiagnostician.Diagnose(network, contact, _qcc.ConnectionTraces.Read(id), DateTime.UtcNow);
    }
}
