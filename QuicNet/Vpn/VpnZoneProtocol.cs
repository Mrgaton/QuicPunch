using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using QuicPunch;
using QuicPunch.Vpn;
using QuicPunch.Vpn.Broker;
using QuicPunch.Permissions;

namespace QuicNet.Vpn;

internal sealed partial class VpnZoneProtocol : QuicPunch.QuicPunch.IProtocolHandler, IAsyncDisposable
{
    private const byte DatagramCategory = 10;
    private static readonly System.Diagnostics.Metrics.Meter TrafficMeter = new("QuicNet.Vpn");
    private static readonly System.Diagnostics.Metrics.Counter<long> LocalDrops = TrafficMeter.CreateCounter<long>("quicnet.vpn.local_drops");
    private static void CountDrop(string kind, string reason) =>
        LocalDrops.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("reason", reason));
    private const int ZoneIdLength = SignedVpnZone.ZoneIdLength;
    private const int MaximumFrame = 9000 + ZoneIdLength;
    private const int RevisionHeader = SignedVpnZone.RevisionHeader;
    private const byte ManifestMessage = 1;
    private const byte RevisionMessage = 2;
    private const byte MtuAnnouncement = 0x23;
    private readonly QuicPunch.QuicPunch _node;
    private readonly VpnZoneWorkspace _workspace;
    private readonly Func<Guid, IVpnAdapter> _adapterFactory;
    private readonly Func<bool> _hasAdapterPermission;
    private readonly CancellationTokenSource _stop;
    private readonly Task _worker;
    private readonly ConcurrentDictionary<Guid, VpnZoneTunnel> _tunnels = new();
    private readonly ConcurrentDictionary<Guid, Link> _links = new();
    private readonly ConcurrentDictionary<Guid, (long Revision, long RetryAt, string Error)> _adapterFailures = new();
    private readonly Dictionary<Guid, Task> _attempts = new();
    private readonly Dictionary<Guid, long> _retryAfter = new();
    private VpnZoneSnapshot[] _known = [];
    private Ipv4Prefix[] _protectedZoneNetworks = [];
    private Dictionary<string, DateTimeOffset> _scopedMembers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _discoveryRetry = new(StringComparer.OrdinalIgnoreCase);
    private long _nextRenewalCheck;
    private readonly object _reconcileGate = new();

    public Guid ProtocolId { get; } = new("f527f891-8a43-4718-bbdb-142b63454bb0");
    public string ProtocolName => "VPN zones";
    public bool UsesOwnSessionPermissions => true;
    public bool SupportsMailbox => false;
    public bool SingleSessionPerPeer => true;
    public bool CanStartSession => _node.WanEnabled && !_stop.IsCancellationRequested && Volatile.Read(ref _known).Length > 0;

    public VpnZoneProtocol(QuicPunch.QuicPunch node, VpnZoneWorkspace workspace, CancellationToken token,
        Func<Guid, IVpnAdapter>? adapterFactory = null, Func<bool>? adapterPermission = null)
    {
        _node = node;
        _workspace = workspace;
        _adapterFactory = adapterFactory ?? (id => BrokerVpnAdapter.IsAvailable ? new BrokerVpnAdapter(id) :
            VpnAdapterFactory.Create(VpnAdapterFactory.ZoneAdapterName(id), "QuicNet Zone", id, isolated: true));
        _hasAdapterPermission = adapterPermission ?? (() => BrokerVpnAdapter.IsAvailable ||
            QuicNet.WebUi.Modules.LanApiModule.IsRunningAsAdmin() ||
            (OperatingSystem.IsLinux() && QuicPunch.Vpn.Linux.LinuxVpnAdapter.HasNetworkAdministration));
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _workspace.RuntimeStatus = GetStatus;
        _workspace.ConnectedMembers = id => _tunnels.TryGetValue(id, out var tunnel)
            ? ConnectedLinks(tunnel).Select(link => link.Identity).ToArray() : [];
        _workspace.ReadStats = ReadStats;
        _workspace.RequestAddress = RequestAddressAsync;
        _workspace.HasAdapterPermission = _hasAdapterPermission;
        _node.RegisterProtocol(this);
        _worker = Task.Run(RunAsync);
    }

    private (string State, string? Error) GetStatus(Guid id)
    {
        if (!_node.WanEnabled) return ("waiting", "Activa el modo WAN para usar esta zona.");
        if (_tunnels.TryGetValue(id, out var tunnel) && tunnel.IsActive) return ("active", null);
        if (_adapterFailures.TryGetValue(id, out var error)) return ("error", error.Error);
        return ("waiting", _hasAdapterPermission() ? null : "Se requieren permisos para crear el adaptador virtual.");
    }

    internal bool HasConnectedPeer(Guid id, Guid peerId) => _links.TryGetValue(peerId, out var link) && link.Contains(id) &&
        _tunnels.TryGetValue(id, out var tunnel) && Authorizes(tunnel, link);

    private async Task RunAsync()
    {
        try
        {
            do
            {
                try
                {
                    lock (_reconcileGate) Reconcile();
                    SampleTraffic();
                }
                catch (Exception ex) { Console.Error.WriteLine($"[VPN] Error al actualizar las zonas: {ex.Message}"); }
                await Task.Delay(TimeSpan.FromSeconds(_tunnels.IsEmpty && !Volatile.Read(ref _known).Any(item => item.Enabled) ? 5 : 1), _stop.Token).ConfigureAwait(false);
            } while (true);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            lock (_reconcileGate)
                foreach (var id in _tunnels.Keys) StopTunnel(id);
            _workspace.Usage.Save();
            await Task.WhenAll(_attempts.Values).ConfigureAwait(false);
        }
    }

    private void Reconcile()
    {
        string identity = _workspace.LocalIdentity;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_node.IsStarted && _node.WanEnabled && Environment.TickCount64 >= _nextRenewalCheck)
        {
            _nextRenewalCheck = Environment.TickCount64 + 60000;
            try { _workspace.RenewOwnedZones(now); }
            catch (IOException ex) { Console.Error.WriteLine($"[VPN] No se pudieron renovar las zonas: {ex.Message}"); }
        }
        var known = _workspace.Snapshot();
        Volatile.Write(ref _known, known);
        Volatile.Write(ref _protectedZoneNetworks, [.. known.Where(item => !item.Deleted).Select(item => item.Zone.Validate())] );
        var scoped = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in known.Where(item => item.Zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, identity))))
        {
            foreach (var member in item.Zone.Reachable(identity))
            {
                bool owner = VpnZone.SameIdentity(item.Zone.Owner, member.Identity);
                if (!item.Enabled && !owner && !VpnZone.SameIdentity(item.Zone.Owner, identity)) continue;
                var expiration = owner ? DateTimeOffset.MaxValue : item.Zone.ValidUntil;
                if (expiration > now && expiration > scoped.GetValueOrDefault(member.Identity)) scoped[member.Identity] = expiration;
            }
        }
        Volatile.Write(ref _scopedMembers, scoped);
        var desired = known.Where(item => _node.IsStarted && _node.WanEnabled && item.Enabled &&
            item.Zone.ValidUntil > now && item.Zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, identity))).ToDictionary(item => item.Zone.Id);
        foreach (var id in _tunnels.Keys.Where(id => !desired.ContainsKey(id))) StopTunnel(id);
        foreach (var id in _adapterFailures.Keys.Where(id => !desired.ContainsKey(id))) _adapterFailures.TryRemove(id, out _);

        Ipv4Prefix[]? occupied = [];
        if (desired.Count > 0)
        {
            try { occupied = _workspace.GetOccupiedNetworks(); }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { occupied = null; }
        }

        foreach (var (id, item) in desired)
        {
            try
            {
                if (occupied == null) throw new IOException("No se pudieron comprobar las rutas IPv4 del sistema.");
                var bypass = TransportBypasses(item);
                var bypassPrefixes = bypass.Select(address => new Ipv4Prefix(Ipv4Prefix.Address(address), 32)).ToHashSet();
                _workspace.ValidateActivation(item.Zone, bypassPrefixes.Count == 0 ? occupied : occupied.Where(prefix => !bypassPrefixes.Contains(prefix)).ToArray());
                if (_tunnels.TryGetValue(id, out var current) && current.IsActive &&
                    current.CanApply(item, identity, bypass))
                {
                    if (current.Settings.Zone.Revision != item.Zone.Revision || !current.Settings.Settings.Same(item.Settings)) current.Apply(item, identity);
                    continue;
                }
                StopTunnel(id);
                if (!_hasAdapterPermission() || (_adapterFailures.TryGetValue(id, out var retry) && retry.Revision == item.Zone.Revision &&
                    Environment.TickCount64 < retry.RetryAt)) continue;
                var tunnel = new VpnZoneTunnel(item, identity, _adapterFactory(id), bypass, CanUseExternalAddress);
                _tunnels[id] = tunnel;
                // SendCaptured checks the registered instance even for the first queued packet.
                tunnel.StartCapture(SendCaptured);
                _adapterFailures.TryRemove(id, out _);
            }
            catch (Exception ex)
            {
                StopTunnel(id);
                _adapterFailures[id] = (item.Zone.Revision, Environment.TickCount64 + 10000, ex.Message);
            }
        }

        AgreeRoutes();
        foreach (var id in _attempts.Keys.Where(id => _attempts[id].IsCompleted).ToArray())
        {
            _attempts.Remove(id);
            _retryAfter[id] = Environment.TickCount64 + 2000;
        }
        foreach (var id in _retryAfter.Keys.Where(id => !_node.AvailablePeers.ContainsKey(id)).ToArray()) _retryAfter.Remove(id);
        foreach (var (peerId, link) in _links)
            if (ExplicitlyDenied(link.Peer)) _ = _node.CloseProtocolSessionAsync(peerId, ProtocolId);
        if (!CanStartSession) return;
        DiscoverZoneMembers(scoped, now);
        int opening = _attempts.Keys.Count(id => !_links.ContainsKey(id));
        foreach (var peer in _node.AvailablePeers.Values)
        {
            if (!Eligible(peer) || _links.ContainsKey(peer.Id) || _attempts.ContainsKey(peer.Id) ||
                !peer.IsSessionReady || !peer.IsAvailableAndResponsive() || opening >= 4 ||
                (_retryAfter.TryGetValue(peer.Id, out long endpointRetry) && Environment.TickCount64 < endpointRetry)) continue;
            _attempts.Add(peer.Id, OpenAsync(peer));
            opening++;
        }
    }

    private string[] TransportBypasses(VpnZoneSnapshot item)
    {
        var prefixes = item.Settings.Installed.Select(Ipv4Prefix.Parse).ToArray();
        if (prefixes.Length == 0) return [];
        var endpoints = _node.AvailablePeers.Values.SelectMany(peer =>
                (peer.Addresses ?? []).Concat(new[] { peer.ActiveEndPoint?.Address, peer.QuicEndPoint?.Address }.OfType<IPAddress>()))
            .Concat(_node.GetStunHitsSnapshot().Keys.Select(endpoint => endpoint.Address))
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
            .Select(address => address.ToString()).Distinct().Where(address => prefixes.Any(prefix => prefix.Contains(Ipv4Prefix.Address(address))))
            .Order().Take(257).ToArray();
        if (endpoints.Length > 256) throw new InvalidDataException("Hay demasiadas direcciones de transporte para esta ruta.");
        return endpoints;
    }

    private bool CanUseExternalAddress(uint address) => address >> 24 is not (0 or 127) && address < 0xe0000000 &&
        !Volatile.Read(ref _protectedZoneNetworks).Any(prefix => prefix.Contains(address));

    private void DiscoverZoneMembers(Dictionary<string, DateTimeOffset> scoped, DateTimeOffset now)
    {
        foreach (string stale in _discoveryRetry.Keys.Where(identity => !scoped.ContainsKey(identity)).ToArray()) _discoveryRetry.Remove(stale);
        int started = 0;
        foreach (var (identity, expiration) in scoped)
        {
            if (started >= 4) break;
            if (expiration <= now || _discoveryRetry.GetValueOrDefault(identity) > Environment.TickCount64) continue;
            byte[] hash = Convert.FromHexString(identity);
            if (_node.AccessController.IsExplicitlyDenied(hash) ||
                (_node.TryGetPeerByCertHash(hash, out var peer) && peer is { IsSessionReady: true } && peer.IsAvailableAndResponsive()) ||
                !_node.Discovery.DiscoveredPeers.TryGetValue(identity, out var announcement) || !announcement.IsCertVerified ||
                announcement.IsTor || (announcement.DiscoveryAvailableUntilUtc ?? announcement.LastSeen.AddMinutes(2)) <= now.UtcDateTime ||
                announcement.Token.Length is < 1 or > 8192) continue;
            _discoveryRetry[identity] = Environment.TickCount64 + 35000;
            started++;
            _ = InterrogateMemberAsync(hash, announcement.Token);
        }
    }

    private async Task InterrogateMemberAsync(byte[] identity, string token)
    {
        PeerInfo? candidate = null;
        try
        {
            candidate = QuicPunch.Helpers.Utilities.DecodeEndpointToken(token);
            if (!candidate.TryGetCertificateHash(out var hash) || hash == null || !CryptographicOperations.FixedTimeEquals(identity, hash) ||
                candidate.NetworkType == QuicPunch.QuicPunch.NetworkType.Tor) return;
            var owned = candidate;
            candidate = null;
            await _node.PeerInterrogationDiscovered(owned, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or InvalidOperationException or OperationCanceledException or ArgumentException)
        { }
        finally { candidate?.Dispose(); }
    }

    private async Task OpenAsync(PeerInfo peer)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var mux = await _node.EnsureMultiplexerConnectedAsync(peer, cancellationToken: deadline.Token).ConfigureAwait(false);
            await mux.RefreshRemoteProtocolAvailabilityAsync(ProtocolId).ConfigureAwait(false);
            if (mux.GetRemoteProtocolAvailability(ProtocolId) == true && Eligible(peer))
                await _node.InitQuicConnection(ProtocolId, peer, 0, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Console.Error.WriteLine($"[VPN] No se pudo abrir una sesión de zonas: {ex.Message}"); }
    }

    private void StopTunnel(Guid id)
    {
        if (_tunnels.TryRemove(id, out var tunnel)) tunnel.Dispose();
    }

    private bool Eligible(PeerInfo peer) => GrantsScopedAccess(peer, peer.ActiveTransport) && !ExplicitlyDenied(peer);

    public bool GrantsScopedAccess(PeerInfo peer, QuicPunch.QuicPunch.TransportType transport) =>
        _node.WanEnabled && !_stop.IsCancellationRequested && peer.HasCertificate &&
        transport == QuicPunch.QuicPunch.TransportType.Wan && !peer.ConnectionFlags.IsTor &&
        Volatile.Read(ref _scopedMembers).GetValueOrDefault(Convert.ToHexString(peer.CertHash)) > DateTimeOffset.UtcNow;

    // Denegar las redes privadas a alguien en concreto corta también las que ya compartís. El valor por defecto solo
    // decide sobre invitaciones nuevas: los demás miembros de una red pueden no ser contactos de este equipo.
    private bool ExplicitlyDenied(PeerInfo peer) => _node.AccessController.IsExplicitlyDenied(peer.CertHash) ||
        _node.Permission(peer, PermissionCatalog.Vpn) is { Blocked: true, Source: PermissionSource.Contact or PermissionSource.Temporary or PermissionSource.Profile };

    private IEnumerable<VpnZoneSnapshot> SharedWith(string remote)
    {
        string local = _workspace.LocalIdentity;
        return Volatile.Read(ref _known).Where(item => item.Zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, local)) &&
            item.Zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, remote)) &&
            ((item.Enabled && item.Zone.ValidUntil > DateTimeOffset.UtcNow) || VpnZone.SameIdentity(item.Zone.Owner, local) ||
                VpnZone.SameIdentity(item.Zone.Owner, remote)));
    }

    private static bool Authorizes(VpnZoneTunnel tunnel, Link link) => tunnel.IsActive &&
        tunnel.Settings.Zone.ValidUntil > DateTimeOffset.UtcNow && tunnel.Policy.Peer(link.Identity) != null &&
        tunnel.Gate(link.Identity).IsOpen(link.Connection.RemoteEndPoint);

    public bool? IncomingSessionPolicy(PeerInfo peer) => Eligible(peer);

    public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

    public async Task HandleAsync(QuicPunch.QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
    {
        if (connection.IsTor || !Eligible(peer)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        string identity = Convert.ToHexString(peer.CertHash);
        var link = new Link(connection, identity, peer);
        if (!_links.TryAdd(peer.Id, link)) return;
        byte[] frame = new byte[ushort.MaxValue];
        byte[] header = new byte[2];
        var writer = WriteAsync(link, stream, linked.Token);
        try
        {
            while (!linked.IsCancellationRequested && !writer.IsCompleted)
            {
                var read = stream.ReadExactlyAsync(header, linked.Token).AsTask();
                if (await Task.WhenAny(read, writer).ConfigureAwait(false) == writer)
                {
                    linked.Cancel();
                    try { await read.ConfigureAwait(false); } catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
                    break;
                }
                await read.ConfigureAwait(false);
                int length = BinaryPrimitives.ReadUInt16LittleEndian(header);
                if (length < ZoneIdLength) throw new InvalidDataException("Trama VPN de tamaño inválido.");
                await stream.ReadExactlyAsync(frame.AsMemory(0, length), linked.Token).ConfigureAwait(false);
                var id = new Guid(frame.AsSpan(0, ZoneIdLength));
                if (id == Guid.Empty) ApplyControl(link, frame.AsSpan(ZoneIdLength, length - ZoneIdLength));
                else if (length <= MaximumFrame) Receive(link, id, frame.AsSpan(ZoneIdLength, length - ZoneIdLength), datagram: false);
                else throw new InvalidDataException("Paquete VPN demasiado grande.");
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (EndOfStreamException) { }
        finally
        {
            _links.TryRemove(new KeyValuePair<Guid, Link>(peer.Id, link));
            linked.Cancel();
            try { await writer.ConfigureAwait(false); } catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        }
    }

    private async Task WriteAsync(Link link, Stream stream, CancellationToken token)
    {
        byte[] header = new byte[2];
        byte[]? previousManifest = null;
        var sentRevisions = new Dictionary<Guid, long>();
        var mtuAnnouncements = new Dictionary<Guid, int>();
        var sentTerms = new Dictionary<Guid, byte[]>();
        string local = _workspace.LocalIdentity;
        while (!token.IsCancellationRequested && !_stop.IsCancellationRequested && _node.WanEnabled && !ExplicitlyDenied(link.Peer))
        {
            var shared = SharedWith(link.Identity).ToArray();
            foreach (var item in Volatile.Read(ref _known))
            {
                var zone = item.Zone;
                if (!VpnZone.SameIdentity(zone.Owner, local) || zone.ValidUntil <= DateTimeOffset.UtcNow ||
                    (!sentRevisions.ContainsKey(zone.Id) && !shared.Any(authorized => authorized.Zone.Id == zone.Id)) ||
                    (sentRevisions.TryGetValue(zone.Id, out long sent) && sent == zone.Revision)) continue;
                if (_workspace.GetSignedRevision(zone.Id, zone.Revision) is not { } signed) continue;
                await WriteFrameAsync(stream, header, EncodeRevision(zone.Id, signed), token).ConfigureAwait(false);
                sentRevisions[zone.Id] = zone.Revision;
            }
            // Replacing an adapter for a route change must not advertise a transient withdrawal.
            Guid[] zones;
            lock (_reconcileGate)
                zones = _tunnels.Values.Where(tunnel => Authorizes(tunnel, link)).Select(tunnel => tunnel.Id).Order().ToArray();
            byte[] manifest = new byte[ZoneIdLength + 1 + zones.Length * ZoneIdLength];
            manifest[ZoneIdLength] = ManifestMessage;
            for (int index = 0; index < zones.Length; index++) zones[index].TryWriteBytes(manifest.AsSpan(ZoneIdLength + 1 + index * ZoneIdLength, ZoneIdLength));
            if (previousManifest == null || !manifest.AsSpan().SequenceEqual(previousManifest))
            {
                await WriteFrameAsync(stream, header, manifest, token).ConfigureAwait(false);
                previousManifest = manifest;
            }
            foreach (Guid closed in sentTerms.Keys.Where(id => !zones.Contains(id)).ToArray()) sentTerms.Remove(closed);
            link.PathMtu.Sample(PathCapacity(link), Environment.TickCount64);
            foreach (Guid zoneId in zones)
            {
                if (!_tunnels.TryGetValue(zoneId, out var tunnel)) continue;
                byte[] terms = VpnTrafficTerms.From(tunnel.Settings.Settings, link.Identity).Encode(zoneId);
                if (!sentTerms.TryGetValue(zoneId, out var previousTerms) || !terms.AsSpan().SequenceEqual(previousTerms))
                {
                    await WriteFrameAsync(stream, header, terms, token).ConfigureAwait(false);
                    sentTerms[zoneId] = terms;
                }
                int mtu = LocalMtu(tunnel, link);
                if (mtuAnnouncements.GetValueOrDefault(zoneId) == mtu) continue;
                var frame = new byte[ZoneIdLength + 20];
                zoneId.TryWriteBytes(frame);
                frame[ZoneIdLength] = MtuAnnouncement;
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(ZoneIdLength + 1), (ushort)mtu);
                await WriteFrameAsync(stream, header, frame, token).ConfigureAwait(false);
                mtuAnnouncements[zoneId] = mtu;
            }
            if (shared.Length == 0) return;
            for (int index = 0; index < 32 && link.Pending.Reader.TryRead(out var outgoing); index++)
            {
                if (zones.Contains(new Guid(outgoing.Frame.AsSpan(0, ZoneIdLength))))
                    await WriteFrameAsync(stream, header, outgoing.Frame, token).ConfigureAwait(false);
                else CountDrop(outgoing.Kind, "zone_removed");
            }
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(token);
            tick.CancelAfter(TimeSpan.FromMilliseconds(500));
            try { await link.Pending.Reader.WaitToReadAsync(tick.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
    }

    private void ApplyControl(Link link, ReadOnlySpan<byte> data)
    {
        if (!_node.WanEnabled || ExplicitlyDenied(link.Peer) || data.IsEmpty) return;
        if (data[0] == ManifestMessage) { link.UpdateManifest(data[1..]); return; }
        if (data[0] != RevisionMessage || data.Length < RevisionHeader)
            throw new InvalidDataException("Mensaje de control VPN inválido.");
        Guid id = new(data.Slice(1, ZoneIdLength));
        int payloadSize = BinaryPrimitives.ReadUInt16LittleEndian(data[(1 + ZoneIdLength)..]);
        int certificateSize = BinaryPrimitives.ReadUInt16LittleEndian(data[(RevisionHeader - sizeof(ushort))..]);
        int signatureOffset = RevisionHeader + payloadSize + certificateSize;
        SignedVpnZone.ValidateFrameSize(payloadSize, certificateSize, data.Length - signatureOffset);
        try
        {
            var signed = new SignedVpnZone(data.Slice(RevisionHeader, payloadSize).ToArray(), data[signatureOffset..].ToArray(),
                data.Slice(RevisionHeader + payloadSize, certificateSize).ToArray());
            _workspace.ReceiveRevision(id, link.Identity, signed);
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException or IOException)
        { Console.Error.WriteLine($"[VPN] No se pudo aplicar una revisión de zona: {ex.Message}"); }
    }

    private static byte[] EncodeRevision(Guid id, SignedVpnZone signed)
    {
        SignedVpnZone.ValidateFrameSize(signed.Payload.Length, signed.OwnerCertificate.Length, signed.Signature.Length);
        byte[] frame = new byte[ZoneIdLength + RevisionHeader + signed.Payload.Length + signed.OwnerCertificate.Length + signed.Signature.Length];
        var data = frame.AsSpan(ZoneIdLength);
        data[0] = RevisionMessage;
        id.TryWriteBytes(data[1..]);
        BinaryPrimitives.WriteUInt16LittleEndian(data[(1 + ZoneIdLength)..], (ushort)signed.Payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data[(RevisionHeader - sizeof(ushort))..], (ushort)signed.OwnerCertificate.Length);
        signed.Payload.CopyTo(data[RevisionHeader..]);
        signed.OwnerCertificate.CopyTo(data[(RevisionHeader + signed.Payload.Length)..]);
        signed.Signature.CopyTo(data[^signed.Signature.Length..]);
        return frame;
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] header, byte[] frame, CancellationToken token)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(header, checked((ushort)frame.Length));
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    public void OnFrameReceived(QuicPunch.QuicConnection connection, PeerInfo peer, byte category, ReadOnlyMemory<byte> payload, bool isKeyFrame)
    {
        if (category != DatagramCategory || payload.Length is < (ZoneIdLength + 20) or > MaximumFrame ||
            !_links.TryGetValue(peer.Id, out var link) || !ReferenceEquals(link.Connection, connection)) return;
        Receive(link, new Guid(payload.Span[..ZoneIdLength]), payload.Span[ZoneIdLength..], datagram: true);
    }

    public void OnDatagramReceived(QuicPunch.QuicConnection connection, PeerInfo peer, QuicPunch.Datagrams.QuicDatagramMessage datagram)
    {
        if (datagram.IsFramed) OnFrameReceived(connection, peer, datagram.Category, datagram.Payload, datagram.IsKeyFrame);
    }

    private void Receive(Link link, Guid id, ReadOnlySpan<byte> packet, bool datagram)
    {
        // Solo se mandan al cambiar, así que valen aunque el adaptador de este lado se esté sustituyendo en ese instante.
        if (!datagram && packet is [VpnTrafficTerms.Marker or MtuAnnouncement, ..])
        {
            if (!link.Contains(id)) return;
            if (packet[0] == VpnTrafficTerms.Marker) ReceiveTerms(link, id, packet);
            else if (packet.Length == 20 && BinaryPrimitives.ReadUInt16LittleEndian(packet[1..]) is >= 1200 and <= 9000 and var mtu) link.RemoteMtus[id] = mtu;
            return;
        }
        if (_node.WanEnabled && !_stop.IsCancellationRequested && !ExplicitlyDenied(link.Peer) && link.Contains(id) &&
            _tunnels.TryGetValue(id, out var tunnel) && Authorizes(tunnel, link))
        {
            if (packet is [MtuMarker, ..]) ReceiveMtuProbe(tunnel, link, packet, datagram);
            else if (!datagram && packet is [AddressMarker, ..]) ReceiveAddressMessage(tunnel, link, packet);
            else tunnel.Receive(link.Identity, packet, link.Terms.GetValueOrDefault(id), link.Usage(_workspace, id));
        }
    }

    private void SendCaptured(VpnZoneTunnel tunnel, byte[] buffer, int length, in Ipv4Packet packet)
    {
        if (!_node.WanEnabled || _stop.IsCancellationRequested || tunnel.Settings.Zone.ValidUntil <= DateTimeOffset.UtcNow ||
            !_tunnels.TryGetValue(tunnel.Id, out var active) || !ReferenceEquals(tunnel, active)) return;
        bool discovery = tunnel.IsDiscovery(packet.Destination);
        string? target = discovery ? null : tunnel.Policy.Route(packet.Destination);
        byte[]? frame = null;
        foreach (var link in _links.Values)
        {
            if (!(discovery ? tunnel.Policy.Peer(link.Identity)?.Broadcast == true : target == link.Identity) ||
                !link.Contains(tunnel.Id) || ExplicitlyDenied(link.Peer) || !Authorizes(tunnel, link)) continue;
            var gate = tunnel.Gate(link.Identity);
            var usage = link.Usage(_workspace, tunnel.Id);
            var terms = link.Terms.GetValueOrDefault(tunnel.Id);
            if (!tunnel.AllowsOutbound(gate, buffer.AsSpan(0, length), packet, terms)) { Interlocked.Increment(ref usage.Unagreed); continue; }
            gate.SetRemoteLimit(terms?.ReceiveLimit ?? 0);
            int mtu = Math.Min(LocalMtu(tunnel, link), link.RemoteMtus.GetValueOrDefault(tunnel.Id, 1420));
            if (length <= mtu) Send(link, gate, usage, frame ??= Frame(tunnel.Id, buffer.AsSpan(0, length)), "packet");
            else if (!discovery)
            {
                tunnel.ReportRemoteMtu(buffer.AsSpan(0, length), tunnel.Policy.Peer(link.Identity)!.Address, mtu);
                foreach (var fragment in VpnPackets.FragmentForMtu(buffer.AsSpan(0, length), mtu)) Send(link, gate, usage, Frame(tunnel.Id, fragment), "fragment");
            }
        }
    }

    private static byte[] Frame(Guid zone, ReadOnlySpan<byte> packet)
    {
        var frame = new byte[ZoneIdLength + packet.Length];
        zone.TryWriteBytes(frame);
        packet.CopyTo(frame.AsSpan(ZoneIdLength));
        return frame;
    }

    private static void Send(Link link, VpnPeerGate gate, VpnPeerUsage usage, byte[] frame, string kind)
    {
        if (!gate.Upload.IsNeeded) { Transmit(); return; }
        if (gate.Upload.Enqueue(frame.Length - ZoneIdLength, Transmit)) return;
        Interlocked.Increment(ref usage.Limited);
        CountDrop(kind, "rate_limit");

        void Transmit() { if (SendFrame(link, frame, CanUseDatagrams(link), kind)) usage.CountSent(frame.Length - ZoneIdLength); }
    }

    private static bool CanUseDatagrams(Link link) => link.Connection.IsNativeQuic && link.Connection.DatagramChannel is { IsSendEnabled: true };
    private static bool SendFrame(Link link, byte[] frame, bool datagram, string kind = "control")
    {
        // Un datagrama por paquete siempre que quepa: partirlo duplica la probabilidad de perderlo.
        bool accepted = datagram ? link.Connection.SendFrame(DatagramCategory, frame, maxFragmentSize: int.MaxValue) : link.Pending.Writer.TryWrite((frame, kind));
        if (!accepted) CountDrop(kind, datagram ? "transport_rejected" : "queue_closed");
        return accepted;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _worker.ConfigureAwait(false);
        _workspace.RuntimeStatus = null;
        _workspace.ConnectedMembers = null;
        _workspace.ReadStats = null;
        _workspace.RequestAddress = null;
        lock (_reconcileGate) _stop.Dispose();
    }

    private sealed class Link(QuicPunch.QuicConnection connection, string identity, PeerInfo peer)
    {
        private HashSet<Guid> _remoteZones = [];
        public QuicPunch.QuicConnection Connection { get; } = connection;
        public string Identity { get; } = identity;
        public PeerInfo Peer { get; } = peer;
        public PeerProbeBudget ProbeBudget { get; } = new();
        public ConcurrentDictionary<Guid, int> RemoteMtus { get; } = new();
        public ConcurrentDictionary<Guid, VpnTrafficTerms> Terms { get; } = new();
        public VpnPathMtu PathMtu { get; } = new();
        public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;
        private readonly ConcurrentDictionary<Guid, VpnPeerUsage> _usage = new();
        public VpnPeerUsage Usage(VpnZoneWorkspace workspace, Guid zone) => _usage.TryGetValue(zone, out var known) ? known : _usage[zone] = workspace.Usage.Peer(zone, Identity);
        public long LastAddressRequest;
        public Channel<(byte[] Frame, string Kind)> Pending { get; } =
            Channel.CreateBounded<(byte[] Frame, string Kind)>(new BoundedChannelOptions(128)
            { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite },
            static item => CountDrop(item.Kind, "queue_full"));
        public bool Contains(Guid id) => Volatile.Read(ref _remoteZones).Contains(id);

        public void UpdateManifest(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length % ZoneIdLength != 0 || bytes.Length > 32 * ZoneIdLength)
                throw new InvalidDataException("Lista de zonas remota inválida.");
            var zones = new HashSet<Guid>();
            for (int offset = 0; offset < bytes.Length; offset += ZoneIdLength)
            {
                var id = new Guid(bytes.Slice(offset, ZoneIdLength));
                if (id == Guid.Empty || !zones.Add(id)) throw new InvalidDataException("Identificador de zona remota inválido.");
            }
            Volatile.Write(ref _remoteZones, zones);
            foreach (var id in Terms.Keys) if (!zones.Contains(id)) Terms.TryRemove(id, out _); // Volverá a declararlas si vuelve a la red.
        }
    }
}
