// Consumo de las redes privadas: contadores por equipo, totales guardados entre reinicios y lo que lee la interfaz.
using System.Collections.Concurrent;
using System.Text.Json;
using QuicNet.Serialization;

namespace QuicNet.Vpn;

internal sealed record StoredVpnUsage(Guid Zone, string Identity, long Sent, long Received, DateTimeOffset Since);

/// <param name="Rtt">Milisegundos, o nulo si no se conoce.</param>
/// <param name="Negotiated">El otro equipo anuncia sus condiciones. Una versión anterior no lo hace y no puede acordar redes.</param>
/// <param name="Offers">Redes que comparte con este equipo.</param>
/// <param name="Uses">Redes de este equipo que quiere usar.</param>
/// <param name="Access">Lo que deja abrir en él.</param>
internal sealed record VpnPeerStats(string Identity, bool Connected, DateTimeOffset? ConnectedSince, DateTimeOffset? LastSeen,
    long Sent, long Received, long TotalSent, long TotalReceived, DateTimeOffset? Since, long SendRate, long ReceiveRate,
    long BlockedPackets, long LimitedPackets, long UnagreedPackets, int Mtu, int LocalMtu, int RemoteMtu, double? Rtt, string? Endpoint,
    bool Negotiated, string[] Offers, string[] Uses, string? Access, long RemoteLimit);

/// <param name="SendHistory">Bytes por segundo, una muestra por segundo, de la más antigua a la actual.</param>
internal sealed record VpnZoneStats(Guid Id, int Connected, long Sent, long Received, long TotalSent, long TotalReceived, DateTimeOffset? Since,
    long SendRate, long ReceiveRate, long[] SendHistory, long[] ReceiveHistory, VpnPeerStats[] Peers);
internal sealed record VpnStatsView(VpnZoneStats[] Zones);

/// <summary>Bytes de paquetes IP entregados, sin las cabeceras del transporte. Lo actualizan a la vez la captura y la recepción.</summary>
internal sealed class VpnPeerUsage
{
    internal long Sent, Received, SessionSent, SessionReceived, Blocked, Limited, Unagreed;
    private long _lastSeen, _since;
    internal DateTimeOffset Since { get => new(Interlocked.Read(ref _since), TimeSpan.Zero); set => Interlocked.Exchange(ref _since, value.UtcTicks); }
    internal DateTimeOffset? LastSeen => Interlocked.Read(ref _lastSeen) is > 0 and var ticks ? new(ticks, TimeSpan.Zero) : null;

    internal void CountSent(int bytes) { Interlocked.Add(ref Sent, bytes); Interlocked.Add(ref SessionSent, bytes); }
    internal void CountReceived(int bytes)
    {
        Interlocked.Add(ref Received, bytes);
        Interlocked.Add(ref SessionReceived, bytes);
        Interlocked.Exchange(ref _lastSeen, DateTime.UtcNow.Ticks);
    }
}

/// <summary>Los totales son una comodidad: si el archivo falta o está dañado se empieza de cero, sin impedir que la VPN funcione.</summary>
internal sealed class VpnUsageStore
{
    private const int MaximumFileSize = 4 * 1024 * 1024;
    private readonly string _path;
    private readonly ConcurrentDictionary<(Guid Zone, string Identity), VpnPeerUsage> _peers = new();
    private readonly object _saving = new();
    private long _savedTotal;

    public VpnUsageStore(string path)
    {
        _path = Path.GetFullPath(path);
        try
        {
            if (!File.Exists(_path) || new FileInfo(_path).Length > MaximumFileSize) return;
            foreach (var entry in JsonSerializer.Deserialize(File.ReadAllBytes(_path), SharedJsonContext.Default.StoredVpnUsageArray) ?? [])
                if (entry is { Sent: >= 0, Received: >= 0 } && VpnZone.IsIdentity(entry.Identity))
                    _peers[(entry.Zone, entry.Identity.ToUpperInvariant())] = new() { Sent = entry.Sent, Received = entry.Received, Since = entry.Since };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        _savedTotal = Total();
    }

    internal VpnPeerUsage Peer(Guid zone, string identity) =>
        _peers.GetOrAdd((zone, identity.ToUpperInvariant()), static _ => new() { Since = DateTimeOffset.UtcNow });

    internal IEnumerable<VpnPeerUsage> Zone(Guid zone) => _peers.Where(entry => entry.Key.Zone == zone).Select(entry => entry.Value);

    /// <param name="identity">Nulo, todos los de la red.</param>
    internal void Reset(Guid zone, string? identity)
    {
        foreach (var (key, usage) in _peers)
        {
            if (key.Zone != zone || identity != null && !VpnZone.SameIdentity(key.Identity, identity)) continue;
            Interlocked.Exchange(ref usage.Sent, 0); Interlocked.Exchange(ref usage.Received, 0);
            Interlocked.Exchange(ref usage.SessionSent, 0); Interlocked.Exchange(ref usage.SessionReceived, 0);
            Interlocked.Exchange(ref usage.Blocked, 0); Interlocked.Exchange(ref usage.Limited, 0); Interlocked.Exchange(ref usage.Unagreed, 0);
            usage.Since = DateTimeOffset.UtcNow;
        }
        Save(force: true);
    }

    internal void Save(bool force = false)
    {
        lock (_saving)
        {
            long total = Total();
            if (!force && total == _savedTotal) return;
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var entries = _peers.Where(entry => entry.Value.Sent + entry.Value.Received > 0)
                    .Select(entry => new StoredVpnUsage(entry.Key.Zone, entry.Key.Identity, entry.Value.Sent, entry.Value.Received, entry.Value.Since)).ToArray();
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(entries, SharedJsonContext.Default.StoredVpnUsageArray));
                File.Move(temporary, _path, overwrite: true);
                _savedTotal = total;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine($"[VPN] No se pudo guardar el consumo: {ex.Message}"); }
            finally { try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
    }

    private long Total() => _peers.Values.Sum(usage => Interlocked.Read(ref usage.Sent) + Interlocked.Read(ref usage.Received));
}
