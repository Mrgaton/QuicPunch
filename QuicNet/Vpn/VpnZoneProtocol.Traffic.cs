// El acuerdo sobre qué tráfico va por dónde y las mediciones que enseña la interfaz.
using System.Collections.Concurrent;
using System.Diagnostics;

namespace QuicNet.Vpn;

internal sealed partial class VpnZoneProtocol
{
    private const int HistoryLength = 90;
    private readonly ConcurrentDictionary<(Guid Zone, string Identity), (long Sent, long Received, long SendRate, long ReceiveRate)> _rates = new();
    private readonly ConcurrentDictionary<Guid, (long[] Sent, long[] Received)> _history = new();
    private long _sampledAt = Stopwatch.GetTimestamp(), _savedAt = Stopwatch.GetTimestamp();

    private static void ReceiveTerms(Link link, Guid id, ReadOnlySpan<byte> data)
    {
        if (VpnTrafficTerms.Decode(data) is { } terms) link.Terms[id] = terms;
        else link.Terms.TryRemove(id, out _);
    }

    /// <summary>
    /// Una ruta se instala en el sistema la primera vez que el otro equipo la comparte. Después se queda aunque se desconecte o la retire:
    /// quitarla mandaría ese tráfico por fuera de la VPN sin avisar. Mientras no haya acuerdo no sale ningún paquete por ella.
    /// </summary>
    private void AgreeRoutes()
    {
        foreach (var tunnel in _tunnels.Values)
            foreach (var peer in tunnel.Settings.Settings.Peers)
            {
                string[] waiting = [.. peer.Routes.Except(peer.Agreed)];
                if (waiting.Length == 0) continue;
                var terms = _links.Values.FirstOrDefault(link => link.Identity == peer.Identity && link.Contains(tunnel.Id) && Authorizes(tunnel, link))?.Terms.GetValueOrDefault(tunnel.Id);
                if (terms == null) continue;
                string[] accepted = [.. waiting.Where(route => terms.Offers.Any(offer => offer.Contains(Ipv4Prefix.Parse(route))))];
                if (accepted.Length > 0) _workspace.AcceptRoutes(tunnel.Id, peer.Identity, accepted);
            }
    }

    private void SampleTraffic()
    {
        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(_sampledAt, now).TotalSeconds;
        if (seconds < .5) return;
        _sampledAt = now;
        foreach (var id in _history.Keys.Where(id => !_tunnels.ContainsKey(id))) _history.TryRemove(id, out _);
        foreach (var key in _rates.Keys.Where(key => !_tunnels.ContainsKey(key.Zone))) _rates.TryRemove(key, out _);
        foreach (var (id, tunnel) in _tunnels)
        {
            long sent = 0, received = 0;
            foreach (var peer in tunnel.Policy.Peers)
            {
                var usage = _workspace.Usage.Peer(id, peer.Identity);
                var key = (id, peer.Identity);
                var (totalSent, totalReceived) = (Interlocked.Read(ref usage.Sent), Interlocked.Read(ref usage.Received));
                var previous = _rates.TryGetValue(key, out var known) ? known : (totalSent, totalReceived, 0, 0);
                // Al poner el contador a cero el total retrocede: esa muestra no dice nada.
                long up = (long)(Math.Max(0, totalSent - previous.Sent) / seconds), down = (long)(Math.Max(0, totalReceived - previous.Received) / seconds);
                _rates[key] = (totalSent, totalReceived, up, down);
                sent += up;
                received += down;
            }
            var history = _history.TryGetValue(id, out var saved) ? saved : ([], []);
            _history[id] = ([.. history.Item1.TakeLast(HistoryLength - 1), sent], [.. history.Item2.TakeLast(HistoryLength - 1), received]);
        }
        if (Stopwatch.GetElapsedTime(_savedAt, now) < TimeSpan.FromMinutes(1)) return;
        _savedAt = now;
        _workspace.Usage.Save();
    }

    private VpnZoneStats ReadStats(VpnZoneSnapshot item)
    {
        var stored = _workspace.StoredStats(item);
        if (!_tunnels.TryGetValue(item.Zone.Id, out var tunnel)) return stored;
        var links = ConnectedLinks(tunnel);
        var peers = stored.Peers.Select(peer =>
        {
            var link = links.FirstOrDefault(link => VpnZone.SameIdentity(link.Identity, peer.Identity));
            if (link == null) return peer;
            var rate = _rates.GetValueOrDefault((tunnel.Id, link.Identity));
            var terms = link.Terms.GetValueOrDefault(tunnel.Id);
            int local = LocalMtu(tunnel, link), remote = link.RemoteMtus.GetValueOrDefault(tunnel.Id, 1420);
            bool measured = link.Connection.TryGetTelemetry(out var telemetry) && double.IsFinite(telemetry.RttMs) && telemetry.RttMs > 0;
            return peer with
            {
                Connected = true, ConnectedSince = link.Since, SendRate = rate.SendRate, ReceiveRate = rate.ReceiveRate,
                Mtu = Math.Min(local, remote), LocalMtu = local, RemoteMtu = remote, Rtt = measured ? Math.Round(telemetry.RttMs, 1) : null,
                Endpoint = link.Connection.RemoteEndPoint?.ToString(), Negotiated = terms != null,
                Offers = [.. (terms?.Offers ?? []).Select(prefix => prefix.ToString())], Uses = [.. (terms?.Uses ?? []).Select(prefix => prefix.ToString())],
                Access = terms?.Access, RemoteLimit = terms?.ReceiveLimit ?? 0
            };
        }).ToArray();
        var history = _history.TryGetValue(tunnel.Id, out var saved) ? saved : ([], []);
        return _workspace.Summarize(tunnel.Id, peers, history.Item1, history.Item2);
    }
}
