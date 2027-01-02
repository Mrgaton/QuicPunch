using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using QuicPunch.Vpn;
using QuicPunch.Vpn.Broker;
using QuicPunch.Vpn.Routing;
using QuicNet.Protocols;

namespace QuicNet.Vpn;

internal delegate void CapturedPacket(VpnZoneTunnel tunnel, byte[] buffer, int length, in Ipv4Packet packet);

internal sealed class VpnZoneTunnel : IDisposable
{
    private readonly IVpnAdapter _adapter;
    private readonly IVpnSession _session;
    private readonly VpnForwardingManager? _forwarding;
    private readonly VpnRouteManager? _routes;
    private readonly Ipv4Prefix[] _offered;
    private readonly string[] _installed;
    private readonly ConcurrentDictionary<string, VpnPeerGate> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly VpnRateBucket _upload = new(TimeSpan.FromMilliseconds(50));
    private readonly VpnRateBucket _download = new(TimeSpan.FromMilliseconds(250));
    private readonly Ipv4Prefix _subnet;
    private readonly Func<uint, bool>? _allowForwarded;
    private readonly string[] _bypass;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private Task? _reader;
    private readonly uint _directedBroadcast;
    private readonly bool _discovery;
    private VpnZoneSnapshot _settings;
    private VpnPolicy _policy;

    public Guid Id => _settings.Zone.Id;
    public VpnZoneSnapshot Settings => Volatile.Read(ref _settings);
    public bool IsActive => !_stop.IsCancellationRequested && _session.IsHealthy && Volatile.Read(ref _reader) is { IsCompleted: false };
    public VpnPolicy Policy => Volatile.Read(ref _policy);

    public VpnZoneTunnel(VpnZoneSnapshot settings, string local, IVpnAdapter adapter,
        string[]? bypass = null, Func<uint, bool>? allowForwarded = null)
    {
        _stopping = _stop.Token;
        _settings = settings;
        _adapter = adapter;
        _policy = Compile(settings, local);
        _bypass = bypass ?? [];
        _allowForwarded = allowForwarded;
        _offered = settings.Settings.Offered.Select(Ipv4Prefix.Parse).ToArray();
        _installed = settings.Settings.Installed;
        var prefix = _subnet = settings.Zone.Validate();
        ApplyLimits(settings.Settings);
        _directedBroadcast = prefix.Network | ~prefix.Mask;
        _discovery = settings.Zone.Kind == VpnZoneKind.Games;
        string address = Ipv4Prefix.Format(_policy.LocalAddress);
        try
        {
            string[] routes = _installed;
            string[] inbound = [address + "/32", .. _offered.Select(route => route.ToString())];
            if (adapter is IVpnRouteAdapter broker)
            {
                broker.SetRoutes(routes);
                broker.SetTransportEndpoints(_bypass);
                broker.SetAccess(inbound, _discovery);
                broker.SetForwarding(_offered.Length > 0);
            }
            else
            {
                _routes = new VpnRouteManager(adapter.Name);
                _routes.ProtectTransportEndpoints(_bypass);
            }
            adapter.SetIpAddress(IPAddress.Parse(address), Ipv4Prefix.Format(prefix.Mask));
            adapter.SetMtu(settings.Mtu);
            if (adapter is not IVpnRouteAdapter)
            {
                _forwarding = new VpnForwardingManager(adapter.Name, _offered.Length > 0, isolated: true);
                _routes!.Install(routes);
            }
            _session = adapter.StartSession();
        }
        catch
        {
            _forwarding?.Dispose();
            _routes?.Dispose();
            adapter.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    public void StartCapture(CapturedPacket send)
    {
        if (_reader != null) throw new InvalidOperationException("La captura de esta zona ya está iniciada.");
        Volatile.Write(ref _reader, Task.Run(() => Capture(send)));
    }

    public bool CanApply(VpnZoneSnapshot next, string local, string[] bypass)
    {
        var current = Settings;
        return current.Zone.Subnet == next.Zone.Subnet && current.Zone.Kind == next.Zone.Kind && current.Mtu == next.Mtu &&
            _installed.SequenceEqual(next.Settings.Installed) && _offered.Select(route => route.ToString()).SequenceEqual(next.Settings.Offered) && _bypass.SequenceEqual(bypass) &&
            Policy.LocalAddress == next.Zone.Compile(local).LocalAddress;
    }

    public void Apply(VpnZoneSnapshot next, string local)
    {
        Volatile.Write(ref _policy, Compile(next, local));
        Volatile.Write(ref _settings, next);
        ApplyLimits(next.Settings);
        foreach (var (identity, gate) in _gates) gate.Apply(next.Settings, identity);
    }

    private void ApplyLimits(VpnZoneSettings settings) => (_upload.Limit, _download.Limit) = (settings.UploadLimit, settings.DownloadLimit);

    public VpnPeerGate Gate(string identity) => _gates.GetOrAdd(identity, static (id, self) => new(self.Settings.Settings, id, self._upload, self._stopping), this);

    internal static VpnPolicy Compile(VpnZoneSnapshot settings, string local)
    {
        var direct = settings.Zone.Compile(local);
        if (!settings.Settings.AllRoutes.Any()) return direct;
        // Un miembro bloqueado sigue en la política: si faltara, quien hace de salida podría usar su dirección.
        return new(direct.LocalAddress, direct.Peers.Select(peer => settings.Settings.Peer(peer.Identity).Routes is not { Length: > 0 } routes ? peer :
            new VpnPeerPolicy(new VpnPeerConfiguration
            {
                CertHash = peer.Identity, VirtualAddress = Ipv4Prefix.Format(peer.Address), Routes = routes, AllowedSources = routes,
                AllowBroadcast = peer.Broadcast, AccessibleDestinations = [Ipv4Prefix.Format(direct.LocalAddress) + "/32"]
            })));
    }

    public void ReportRemoteMtu(ReadOnlySpan<byte> data, uint source, int mtu)
    {
        if (VpnPackets.CreateMtuFeedback(data, source, mtu) is not { } feedback) return;
        try { _session.SendPacket(feedback); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    public bool IsDiscovery(uint destination) => destination == _directedBroadcast || destination == uint.MaxValue || destination >> 28 == 0xE;

    /// <param name="terms">Lo que ha declarado el otro extremo. Nulo si no lo ha hecho: entonces solo se hablan con sus propias IP.</param>
    public void Receive(string identity, ReadOnlySpan<byte> data, VpnTrafficTerms? terms, VpnPeerUsage usage)
    {
        if (!IsActive || data.Length > Settings.Mtu || !Ipv4Packet.TryRead(data, out var packet)) return;
        var policy = Policy;
        var gate = Gate(identity);
        bool discovery = IsDiscovery(packet.Destination);
        bool forwarded = !discovery && packet.Destination != policy.LocalAddress && CanForward(packet.Destination);
        bool externalSource = policy.Peer(identity)?.Address != packet.Source;
        if (!policy.AcceptSource(identity, packet.Source) || externalSource && _allowForwarded?.Invoke(packet.Source) != true ||
            !policy.AcceptDestination(identity, packet.Destination, discovery) && !forwarded) return;
        // Ser quien reenvía, o quien recibe de fuera, exige que los dos extremos lo hayan dicho.
        if (externalSource && terms?.Offer(packet.Source) != true ||
            forwarded && !(terms?.Use(packet.Destination) == true && VpnTrafficTerms.Contains(gate.Offers, packet.Destination)))
        {
            Interlocked.Increment(ref usage.Unagreed);
            return;
        }
        if (!forwarded && !gate.Filter.Inbound(data, packet, Environment.TickCount64)) { Interlocked.Increment(ref usage.Blocked); return; }
        if (!gate.Download.TryTake(data.Length) || !_download.TryTake(data.Length)) { Interlocked.Increment(ref usage.Limited); return; }
        try
        {
            _session.SendPacket(data);
            usage.CountReceived(data.Length);
        }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    /// <summary>Decide si un paquete capturado puede ir a ese equipo, y recuerda el flujo para admitir su respuesta.</summary>
    public bool AllowsOutbound(VpnPeerGate gate, ReadOnlySpan<byte> data, in Ipv4Packet packet, VpnTrafficTerms? terms)
    {
        bool discovery = IsDiscovery(packet.Destination);
        if (packet.Source != Policy.LocalAddress)
            return !discovery && VpnTrafficTerms.Contains(gate.Offers, packet.Source) && terms?.Use(packet.Source) == true;
        if (!discovery && !_subnet.Contains(packet.Destination) && terms?.Offer(packet.Destination) != true) return false;
        gate.Filter.Outbound(data, packet, discovery, Environment.TickCount64);
        return true;
    }

    private bool CanForward(uint address) => _offered.Any(route => route.Contains(address)) && _allowForwarded?.Invoke(address) == true;

    private void Capture(CapturedPacket send)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ushort.MaxValue);
        var token = _stop.Token;
        try
        {
            while (!token.IsCancellationRequested && _session.IsHealthy)
            {
                int length = _session.ReceivePacket(buffer);
                if (length == 0)
                {
                    _session.WaitForPacket(100, token);
                    continue;
                }
                if (length is < 20 || length > Settings.Mtu ||
                    !Ipv4Packet.TryRead(buffer.AsSpan(0, length), out var ip) || (ip.Source != Policy.LocalAddress && !CanForward(ip.Source)) ||
                    (IsDiscovery(ip.Destination) && !_discovery)) continue;
                send(this, buffer, length, ip);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { Console.Error.WriteLine($"[VPN] Captura de zona detenida: {ex.Message}"); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _reader?.GetAwaiter().GetResult(); }
        finally { _session.Dispose(); _forwarding?.Dispose(); _routes?.Dispose(); _adapter.Dispose(); _stop.Dispose(); }
    }
}
