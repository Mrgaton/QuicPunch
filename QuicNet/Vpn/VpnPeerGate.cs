// Lo que este equipo aplica a un miembro de una red: si entra, qué puede abrir y a qué velocidad.
using System.Net;

namespace QuicNet.Vpn;

internal sealed class VpnPeerGate
{
    private VpnPeerSettings _settings;
    private IPNetwork[] _from;
    private Ipv4Prefix[] _offers;
    private long _remoteLimit;

    public VpnFlowFilter Filter { get; }
    public VpnShaper Upload { get; }
    public VpnRateBucket Download { get; } = new(TimeSpan.FromMilliseconds(250));
    public VpnPeerSettings Settings => Volatile.Read(ref _settings);
    public Ipv4Prefix[] Offers => Volatile.Read(ref _offers);

    public VpnPeerGate(VpnZoneSettings zone, string identity, VpnRateBucket zoneUpload, CancellationToken stop)
    {
        _settings = zone.Peer(identity);
        Filter = new(Rules(zone, _settings));
        Upload = new(zoneUpload, stop);
        (_from, _offers) = ([], []);
        Apply(zone, identity);
    }

    private static VpnAccessRules Rules(VpnZoneSettings zone, VpnPeerSettings peer) => VpnAccessRules.Parse(peer.Allow ?? zone.Allow);

    public void Apply(VpnZoneSettings zone, string identity)
    {
        var settings = zone.Peer(identity);
        Filter.Rules = Rules(zone, settings);
        Volatile.Write(ref _from, [.. settings.From.Select(IPNetwork.Parse)]);
        Volatile.Write(ref _offers, [.. zone.OfferedTo(identity).Select(Ipv4Prefix.Parse)]);
        Volatile.Write(ref _settings, settings);
        Download.Limit = settings.DownloadLimit;
        Upload.Peer.Limit = VpnRateBucket.Strictest(settings.UploadLimit, Interlocked.Read(ref _remoteLimit));
    }

    /// <summary>Lo que el otro equipo pide recibir se respeta aquí: descartarlo allí gastaría la conexión para nada.</summary>
    public void SetRemoteLimit(long limit)
    {
        if (Interlocked.Exchange(ref _remoteLimit, limit) != limit)
            Upload.Peer.Limit = VpnRateBucket.Strictest(Settings.UploadLimit, limit);
    }

    public bool IsOpen(EndPoint? endpoint)
    {
        if (!Settings.IsOpen(DateTimeOffset.UtcNow)) return false;
        var from = Volatile.Read(ref _from);
        if (from.Length == 0) return true;
        if (endpoint is not IPEndPoint { Address: var address }) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        else if (address.ScopeId0() != 0) address = new IPAddress(address.GetAddressBytes());
        foreach (var network in from) if (network.Contains(address)) return true;
        return false;
    }
}

file static class Scope
{
    internal static long ScopeId0(this IPAddress address) => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? address.ScopeId : 0;
}
