// Los sockets de cada conexión a internet, sus direcciones públicas y las del otro extremo.
using System.Net;
using System.Net.Sockets;
using QuicPunch.Helpers;

namespace QuicPunch.Multipath;

internal sealed partial class MultipathLink
{
    internal const string PrimaryId = "main";
    private const int MaxExtraUplinks = 3;
    private readonly List<Uplink> _uplinks;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private Candidate[] _candidates = [], _peerCandidates = [];
    private volatile bool _activated;
    private string? _defaultUplink;

    internal sealed class Uplink(string id, UdpClient client, bool primary) : IDisposable
    {
        internal readonly string Id = id;
        internal readonly bool Primary = primary;
        internal readonly Socket Socket = client.Client;
        internal readonly UdpClient Client = client;
        internal readonly HashSet<IPEndPoint> Reflexive = [];
        internal volatile bool Closed;
        /// <summary>Tells the peer which paths leave through the same network.</summary>
        internal int Number;
        internal volatile bool Metered;
        internal IReadOnlyList<IPAddress> Addresses = [];
        internal IPEndPoint? Mapped;
        internal Func<IPEndPoint, IPEndPoint>? Translate;
        internal SimpleStunClient? Stun;
        internal NetworkPath[] Paths = [];
        internal IPAddress FirstRemote => Paths.Length > 0 ? Paths[0].Remote.Address : IPAddress.None;
        internal int Port => ((IPEndPoint)Socket.LocalEndPoint!).Port;

        internal bool CanReach(IPEndPoint remote) => Socket.AddressFamily == AddressFamily.InterNetworkV6 ||
            remote.AddressFamily == AddressFamily.InterNetwork;

        internal SocketAddress AddressFor(IPEndPoint remote) =>
            (Socket.AddressFamily == AddressFamily.InterNetworkV6 && remote.AddressFamily == AddressFamily.InterNetwork
                ? new IPEndPoint(remote.Address.MapToIPv6(), remote.Port) : remote).Serialize();

        private SocketAddress? _lastSource;
        private NetworkPath? _lastPath;

        /// <summary>Only the receive loop of this uplink calls it.</summary>
        internal NetworkPath? Find(SocketAddress source)
        {
            var paths = Volatile.Read(ref Paths);
            if (_lastSource != null && _lastSource.Equals(source) && Array.IndexOf(paths, _lastPath) >= 0) return _lastPath;
            var remote = EndpointOf(source);
            _lastPath = Array.Find(paths, path => path.Remote.Port == remote.Port && path.Remote.Address.Equals(remote.Address));
            _lastSource = _lastPath == null ? null : Copy(source);
            return _lastPath;
        }

        private static SocketAddress Copy(SocketAddress source)
        {
            var copy = new SocketAddress(source.Family, source.Size);
            source.Buffer.Span[..source.Size].CopyTo(copy.Buffer.Span);
            return copy;
        }

        public void Dispose()
        {
            Closed = true;
            Client.Dispose();
        }
    }

    private void StartUplink(Uplink uplink)
    {
        SizeBuffers(uplink.Socket);
        uplink.Stun = new SimpleStunClient(uplink.Client, _host.StunServers()) { TrackEndpointHits = false };
        uplink.Stun.MappedAddressResolved += (_, result) =>
        {
            lock (_gate)
                if (!uplink.Closed && uplink.Reflexive.Count < 4 && uplink.Reflexive.Add(EndpointAddressCodec.Normalize(result.MappedEndPoint))) PublishCandidates();
        };
        _pumps.Add(Task.Run(() => PumpInAsync(uplink)));
    }

    /// <summary>The connection is authenticated: open the other uplinks and look for more paths.</summary>
    internal void Activate()
    {
        if (_activated) return;
        _activated = true;
        Refresh();
    }

    /// <summary>The networks of this device changed.</summary>
    internal void Refresh() => _ = Task.Run(async () =>
    {
        try { await RefreshAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex) { QuicPunchLog.Info($"[PATHS] Uplinks not refreshed: {ex.Message}"); }
    });

    private async Task RefreshAsync()
    {
        if (!_activated) return;
        await _refreshGate.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            var available = _host.Uplinks();
            var preferred = available.FirstOrDefault(uplink => uplink.Default);
            List<Uplink> opened = [];
            lock (_gate)
            {
                if (_stop.IsCancellationRequested) return;
                var primary = _uplinks[0];
                long now = Environment.TickCount64;
                bool moved = _defaultUplink != null && _defaultUplink != (preferred?.Id ?? "");
                _defaultUplink = preferred?.Id ?? "";
                primary.Metered = preferred?.Metered == true;
                primary.Addresses = preferred?.Addresses ?? [];
                foreach (var gone in _uplinks.Where(uplink => !uplink.Primary && !available.Any(item => item.Id == uplink.Id)).ToArray()) Close(gone, now);
                foreach (var item in available)
                {
                    if (_uplinks.FirstOrDefault(uplink => uplink.Id == item.Id) is { } known)
                    {
                        known.Metered = item.Metered;
                        known.Addresses = item.Addresses;
                    }
                    else if (!item.Default && item.Bind != null && _uplinks.Count <= MaxExtraUplinks && Open(item) is { } uplink)
                    {
                        uplink.Number = _nextUplink++ % 15 + 1;
                        _uplinks.Add(uplink);
                        StartUplink(uplink);
                        opened.Add(uplink);
                    }
                }
                if (moved)
                {
                    // The main socket now leaves through another network: its public address is no longer the same.
                    primary.Reflexive.Clear();
                    primary.Mapped = null;
                    opened.Add(primary);
                    Suspect(now);
                }
                else if (!_stunned) opened.Add(primary);
                _stunned = true;
                foreach (var path in _paths) if (!path.Usable) path.Retry(now);
                Volatile.Write(ref _activeLocal, LocalOf(_active));
                PublishCandidates();
                PairCandidates();
                Wake();
            }
            _ = DiscoverAsync(opened);
        }
        finally { _refreshGate.Release(); }
    }
    private bool _stunned;
    private int _nextUplink;

    private static Uplink? Open(NetworkUplink item)
    {
        UdpClient? client = null;
        try
        {
            client = EndpointAddressCodec.CreateUdpClient();
            global::QuicPunch.QuicPunch.ConfigureUdpSocket(client);
            item.Bind!(client.Client);
            client.Client.Bind(new IPEndPoint(EndpointAddressCodec.BindAddress(client), 0));
            Func<IPEndPoint, IPEndPoint>? translate = IPNetwork.TryParse(item.Nat64Prefix, out var prefix) && Nat64Prefix.IsSupported(prefix)
                ? target => target.AddressFamily == AddressFamily.InterNetwork && !SimpleStunClient.IsBogonOrLocalhost(target.Address)
                    ? new IPEndPoint(Nat64Prefix.Embed(prefix, target.Address), target.Port) : target
                : null;
            return new Uplink(item.Id, client, primary: false) { Metered = item.Metered, Addresses = item.Addresses, Translate = translate };
        }
        catch (Exception ex)
        {
            client?.Dispose();
            QuicPunchLog.Info($"[PATHS] {item.Id} cannot carry a second path: {ex.Message}");
            return null;
        }
    }

    private void Close(Uplink uplink, long now)
    {
        QuicPunchLog.Info($"[PATHS] {uplink.Id} is gone.");
        uplink.Dispose();
        _uplinks.Remove(uplink);
        if (_active.Uplink == uplink)
        {
            // Without another path that answers, the main socket is the only one that can still leave.
            var next = Best(path => path.Uplink != uplink) ?? _paths.FirstOrDefault(path => path.Uplink != uplink && path.Accepted);
            if (next != null) Switch(next, "gone", now);
        }
        foreach (var path in _paths.Where(path => path.Uplink == uplink && path != _active).ToArray()) RemovePath(path);
    }

    private async Task DiscoverAsync(List<Uplink> uplinks)
    {
        if (uplinks.Count == 0) return;
        try
        {
            var mapping = uplinks.FirstOrDefault(uplink => uplink.Primary) is { } primary && _host.MapPort != null ? MapAsync(primary) : Task.CompletedTask;
            for (int round = 0; round < 3; round++)
            {
                foreach (var uplink in uplinks)
                    if (!uplink.Closed && uplink.Reflexive.Count == 0)
                    {
                        var servers = _host.StunServers().OrderBy(_ => Random.Shared.Next()).Take(6).Select(server => uplink.Translate?.Invoke(server) ?? server).ToArray();
                        await uplink.Stun!.SendRequest(_stop.Token, targets: servers).ConfigureAwait(false);
                    }
                await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
            }
            await mapping.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex) { QuicPunchLog.Info($"[PATHS] Public addresses not found: {ex.Message}"); }

        async Task MapAsync(Uplink primary)
        {
            // After a network change the router mappings are rebuilt first.
            for (int i = 0; i < 3 && primary.Mapped == null; i++)
            {
                if (await _host.MapPort!(primary.Port, _stop.Token).ConfigureAwait(false) is { } mapped)
                    lock (_gate) { primary.Mapped = EndpointAddressCodec.Normalize(mapped); PublishCandidates(); }
                else await Task.Delay(3000, _stop.Token).ConfigureAwait(false);
            }
        }
    }

    // Under _gate. Public addresses first: they are the ones that work from another network.
    private void PublishCandidates()
    {
        if (!_activated) return;
        var next = new List<Candidate>();
        foreach (var uplink in _uplinks)
        {
            int port = uplink.Port;
            if (uplink.Mapped != null) next.Add(new(uplink.Mapped, uplink.Metered));
            next.AddRange(uplink.Reflexive.Select(endpoint => new Candidate(endpoint, uplink.Metered)));
            // Behind mobile data the private addresses belong to the operator and lead nowhere.
            next.AddRange(uplink.Addresses.Select(EndpointAddressCodec.Normalize).Distinct()
                .Where(address => !uplink.Metered || IPAddress.IsLoopback(address) || !OwnedByOperator(address))
                .Take(4).Select(address => new Candidate(new IPEndPoint(address, port), uplink.Metered)));
        }
        Candidate[] result = [.. next.DistinctBy(candidate => candidate.EndPoint).Take(MaxCandidates)];
        if (result.SequenceEqual(_candidates)) return;
        _candidates = result;
        _announcedVersion++;
        _nextAnnouncement = _unconfirmed = 0;
        if (_sleeping) Wake();
    }

    private static bool OwnedByOperator(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? address.IsIPv6UniqueLocal
        : Utilities.IsPrivateLanAddress(address) || address.GetAddressBytes() is [100, >= 64 and < 128, ..] or [192, 0, 0, _];

    private void LearnCandidates(Candidate[] candidates, long now)
    {
        if (candidates.Length == 0 || candidates.SequenceEqual(_peerCandidates)) return;
        _peerCandidates = candidates;
        foreach (var path in _paths.Where(path => !path.Accepted && path != _active && now - path.LastReceived > 5000 &&
            !candidates.Any(candidate => (path.Uplink.Translate?.Invoke(candidate.EndPoint) ?? candidate.EndPoint).Equals(path.Remote))).ToArray())
            RemovePath(path);
        PairCandidates();
    }

    private void PairCandidates()
    {
        if (!_activated) return;
        foreach (var uplink in _uplinks)
            foreach (var candidate in _peerCandidates)
            {
                bool local = Utilities.IsPrivateLanAddress(candidate.EndPoint.Address);
                if (local && uplink.Metered) continue;
                if (AddPath(uplink, uplink.Translate?.Invoke(candidate.EndPoint) ?? candidate.EndPoint, verified: false) is { } path)
                    path.RemoteMetered = candidate.Metered;
            }
    }

    internal bool OwnsPort(int port)
    {
        lock (_gate) return !_stop.IsCancellationRequested && _uplinks[0].Port == port;
    }

    private static IPEndPoint? LocalOf(NetworkPath path)
    {
        try
        {
            var address = path.Uplink.Primary ? SecureNetwork.LocalAddressToward(path.Remote)
                : path.Uplink.Addresses.FirstOrDefault(item => item.AddressFamily == path.Remote.AddressFamily) ?? path.Uplink.Addresses.FirstOrDefault();
            return address == null ? null : new IPEndPoint(EndpointAddressCodec.Normalize(address), path.Uplink.Port);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return null; }
    }
}
