using System.Buffers;
using System.Net;
using QuicPunch.Vpn;
using QuicPunch.Vpn.Broker;
using QuicPunch.Vpn.Routing;
using QuicNet.Protocols;

namespace QuicNet.Vpn;

internal sealed class VpnZoneTunnel : IDisposable
{
    private readonly IVpnAdapter _adapter;
    private readonly IVpnSession _session;
    private readonly VpnForwardingManager? _forwarding;
    private readonly VpnRouteManager? _routes;
    private readonly Ipv4Prefix[] _offered;
    private readonly Func<uint, bool>? _allowForwarded;
    private readonly string[] _bypass;
    private readonly CancellationTokenSource _stop = new();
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
        _settings = settings;
        _adapter = adapter;
        _policy = Compile(settings, local);
        _bypass = bypass ?? [];
        _allowForwarded = allowForwarded;
        _offered = settings.Routing is { Forward: true } offer ? offer.Routes.Select(Ipv4Prefix.Parse).ToArray() : [];
        var prefix = settings.Zone.Validate();
        _directedBroadcast = prefix.Network | ~prefix.Mask;
        _discovery = settings.Zone.Kind == VpnZoneKind.Games;
        string address = Ipv4Prefix.Format(_policy.LocalAddress);
        try
        {
            string[] routes = settings.Routing is { Forward: false } consumer ? consumer.Routes : [];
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

    public void StartCapture(Action<VpnZoneTunnel, byte[], int> send)
    {
        if (_reader != null) throw new InvalidOperationException("La captura de esta zona ya está iniciada.");
        Volatile.Write(ref _reader, Task.Run(() => Capture(send)));
    }

    public bool CanApply(VpnZoneSnapshot next, string local, string[] bypass)
    {
        var current = Settings;
        return current.Zone.Subnet == next.Zone.Subnet && current.Zone.Kind == next.Zone.Kind && current.Mtu == next.Mtu &&
            (current.Routing == null ? next.Routing == null : current.Routing.Matches(next.Routing)) && _bypass.SequenceEqual(bypass) &&
            Policy.LocalAddress == next.Zone.Compile(local).LocalAddress;
    }

    public void Apply(VpnZoneSnapshot next, string local)
    {
        Volatile.Write(ref _policy, Compile(next, local));
        Volatile.Write(ref _settings, next);
    }

    internal static VpnPolicy Compile(VpnZoneSnapshot settings, string local)
    {
        var direct = settings.Zone.Compile(local);
        if (settings.Routing is not { Forward: false, Gateway: { } gateway } routing || direct.Peer(gateway) is not { } nextHop) return direct;
        string address = Ipv4Prefix.Format(nextHop.Address);
        var neighbor = new VpnPeerPolicy(new VpnPeerConfiguration
        {
            CertHash = gateway, VirtualAddress = address, Routes = routing.Routes, AllowedSources = routing.Routes,
            AllowBroadcast = nextHop.Broadcast, AccessibleDestinations = [Ipv4Prefix.Format(direct.LocalAddress) + "/32"]
        }, address, direct.LocalAddress, simple: false);
        return new(direct.LocalAddress, direct.Peers.Where(peer => peer.Identity != gateway).Append(neighbor));
    }

    public void ReportRemoteMtu(ReadOnlySpan<byte> data, uint source, int mtu)
    {
        if (VirtualLanHandler.CreateMtuFeedback(data, source, mtu) is not { } feedback) return;
        try { _session.SendPacket(feedback); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    public void SetMtu(int mtu)
    {
        _adapter.SetMtu(mtu);
        Volatile.Write(ref _settings, Settings with { Mtu = mtu });
    }

    public bool IsDiscovery(uint destination) => destination == _directedBroadcast || destination == uint.MaxValue || destination >> 28 == 0xE;

    public void Receive(string identity, ReadOnlySpan<byte> data)
    {
        if (!IsActive || data.Length > Settings.Mtu || !Ipv4Packet.TryRead(data, out var packet)) return;
        var policy = Policy;
        bool discovery = IsDiscovery(packet.Destination);
        bool forwarded = !discovery && CanForward(packet.Destination);
        bool externalSource = policy.Peer(identity)?.Address != packet.Source;
        if (policy.AcceptSource(identity, packet.Source) && (!externalSource || _allowForwarded?.Invoke(packet.Source) == true) &&
            (policy.AcceptDestination(identity, packet.Destination, discovery) || forwarded))
        {
            try { _session.SendPacket(data); }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
        }
    }

    private bool CanForward(uint address) => _offered.Any(route => route.Contains(address)) && _allowForwarded?.Invoke(address) == true;

    private void Capture(Action<VpnZoneTunnel, byte[], int> send)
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
                send(this, buffer, length);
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
