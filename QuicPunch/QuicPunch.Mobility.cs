using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using QuicPunch.Helpers;
using Mux = QuicPunch.Multiplexer.QuicPeerMultiplexer;

namespace QuicPunch;

public enum PathNotice { Available, Preferred, Degraded, Lost }

public sealed partial class MobilityEvent
{
    public Guid trace { get; init; }
    public string state { get; init; } = "";
    public long generation { get; init; }
    public long? elapsedMs { get; init; }
    public bool? metered { get; init; }
    public string? detail { get; init; }
}
public sealed record MobilityStatus(MobilityEvent[] recent,long? p50Ms,long? p95Ms,
    ulong? activeBytes,ulong? peakBytes,ulong? allocated,ulong? reused,ulong? writerWaits,
    ulong? rejected,ulong? copiedBytes,long expiredDatagrams,long overflowDatagrams,
    int authenticated,QuicSettingResult[] settings);

internal static class MobilityLog
{
    private static readonly Queue<MobilityEvent> History=new();
    internal static void Record(string state,long generation,long? elapsed=null,string? detail=null,bool? metered=null,Guid trace=default)
    {
        lock (History)
        {
            if (History.Count>=64) History.Dequeue();
            History.Enqueue(new MobilityEvent { trace=trace==Guid.Empty ? Guid.NewGuid() : trace,state=state,
                generation=generation,elapsedMs=elapsed,detail=detail,metered=metered });
        }
    }

    internal static MobilityStatus Snapshot(int authenticated,QuicSettingResult[] settings)
    {
        MobilityEvent[] history;
        lock (History) history=History.ToArray();
        long[] samples=history.Where(e=>e.elapsedMs.HasValue && e.state is "migration" or "replacement")
            .Select(e=>e.elapsedMs!.Value).Order().ToArray();
        long? Percentile(double p)=>samples.Length==0 ? null : samples[(int)Math.Ceiling(p*samples.Length)-1];
        ulong[] stats=new ulong[8];
        bool read=false;
        if (authenticated>0) read=MsQuicBridgeNative.MemoryStats(stats,8)!=0;
        ulong? Value(int i)=>read ? stats[i] : null;
        return new(history,Percentile(.50),Percentile(.95),Value(0),Value(1),Value(3),Value(4),Value(5),Value(6),Value(7),
            Interlocked.Read(ref MsQuicBridgeDatagramChannel.ExpiredDatagrams),
            Interlocked.Read(ref MsQuicBridgeDatagramChannel.OverflowDatagrams),authenticated,settings);
    }
}

public partial class QuicPunch
{
    private long _notice;
    private volatile bool _metered, _vpn;
    private bool CanUseCurrentPath => !_vpn && (!_metered || PeerTransport.AllowMeteredMobility);
    public MobilityStatus GetMobilityStatus()
    {
        var active=_peerMultiplexers.Values.Where(m=>!m.IsDisposed && m.PhysicalConnection.Authorization is { Scope:1 }).ToArray();
        return MobilityLog.Snapshot(active.Length,active.FirstOrDefault()?.PhysicalConnection.BridgeTransport?.LastSettings.ToArray() ?? []);
    }

    public void SetMobilePathPolicy(bool metered,bool vpn)
    {
        _metered=metered;
        _vpn=vpn;
    }

    public async Task ReportPathAsync(PathNotice notice,bool metered,bool vpn,CancellationToken token=default)
    {
        if (!IsWanStarted || !IsStarted) return;
        long change=Interlocked.Increment(ref _notice);
        _metered=metered; _vpn=vpn;
        await Task.Delay(180,token).ConfigureAwait(false);
        if (change!=Volatile.Read(ref _notice) || !IsWanStarted) return;
        MobilityLog.Record("network",change,detail:notice.ToString(),metered:metered);
        if (notice==PathNotice.Available) return;
        await NotifyNetworkChangedAsync(token).ConfigureAwait(false);
    }

    private static IPAddress? SelectSource(IPEndPoint remote)
    {
        if (IPAddress.IsLoopback(remote.Address) || remote.Address.IsIPv6LinkLocal) return null;
        return SecureNetwork.LocalAddressToward(remote) is { } source && !IsTunnel(source) ? source : null;
    }

    // Desktop hosts get no VPN flag from the system. Following a default route into a tunnel
    // would leak the peer's traffic into it, or nest it inside our own virtual network.
    private static bool IsTunnel(IPAddress address) => NetworkInterface.GetAllNetworkInterfaces()
        .FirstOrDefault(n=>n.GetIPProperties().UnicastAddresses.Any(entry=>entry.Address.Equals(address))) is {} adapter && IsTunnelAdapter(adapter);
    internal static bool IsTunnelAdapter(NetworkInterface adapter) =>
        (adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or PropVirtual ||
         OperatingSystem.IsLinux() && (File.Exists($"/sys/class/net/{adapter.Name}/tun_flags") ||
            Directory.Exists($"/sys/class/net/{adapter.Name}/wireguard")));
    private const NetworkInterfaceType PropVirtual=(NetworkInterfaceType)53; // Wintun and WireGuard on Windows.

    /// <summary>
    /// Only the client can migrate, and its new address is unknown to the server's NAT: the
    /// server must hold a public port mapping and be addressed through it, not over the LAN.
    /// The mapping is IPv4: it proves nothing about the firewall in front of an IPv6 address.
    /// </summary>
    internal static bool ServerAcceptsNewPath(AuthorizedPeer auth,IPEndPoint remote) =>
        auth is { IsServer:false,MigrationAllowed:true,ServerReachable:true } &&
        (remote.AddressFamily==AddressFamily.InterNetwork || remote.Address.IsIPv4MappedToIPv6) &&
        !SimpleStunClient.IsBogonOrLocalhost(remote.Address);

    internal static async Task<bool> TryMoveAsync(Mux mux,IPAddress target,long generation,TimeSpan window,CancellationToken token)
    {
        if (mux.PhysicalConnection.BridgeTransport is not { Paths:null } bridge) return false;
        double rtt=mux.TryGetTelemetry(out var stats) ? stats.RttMs : 250;
        if (!bridge.MoveClient(target,generation)) return false;
        var budget=TimeSpan.FromMilliseconds(Math.Min(window.TotalMilliseconds,Math.Clamp(6*rtt,750,4000)));
        return await mux.CheckPathAsync(budget,token).ConfigureAwait(false) &&
            mux.LocalEndPoint is IPEndPoint actual && actual.Address.Equals(target);
    }

    private static bool IsAssigned(IPAddress address) => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n=>n.OperationalStatus==OperationalStatus.Up)
        .Any(n=>n.GetIPProperties().UnicastAddresses.Any(entry=>entry.Address.Equals(address)));

    private async Task ReactToRouteAsync(Mux mux,long generation,CancellationToken token)
    {
        // With several paths the connection does not depend on any address: only the paths change.
        if (mux.PhysicalConnection.BridgeTransport?.Paths is {} paths) { paths.Refresh(); return; }
        Guid trace=Guid.NewGuid();
        long started=Environment.TickCount64;
        bool Current()=>!token.IsCancellationRequested && generation==Volatile.Read(ref _networkGeneration) &&
            !_vpn && MayMove(mux);
        try
        {
            if (!PeerTransport.EnableActiveMigration && !PeerTransport.EnableParallelReplacement) return;
            if (!Current() || mux.PhysicalConnection.Authorization is not {} auth ||
                mux.LocalEndPoint is not IPEndPoint old || mux.RemoteEndPoint is not IPEndPoint remote) return;
            var target=SelectSource(remote);
            if (target==null || old.Address.Equals(target)) return;
            bool overlap=IsAssigned(old.Address);
            bool movable=PeerTransport.EnableActiveMigration && ServerAcceptsNewPath(auth,remote);
            async Task<bool> MovedAsync()
            {
                if (!movable || !Current() ||
                    !await TryMoveAsync(mux,target,generation,PeerTransport.SessionRecoveryWindow,token).ConfigureAwait(false) ||
                    !Current() || !target.Equals(SelectSource(remote))) return false;
                MobilityLog.Record("migration",generation,Environment.TickCount64-started,trace:trace);
                return true;
            }
            MobilityLog.Record("changing",generation,detail:overlap ? "overlap" : "lost",metered:_metered,trace:trace);
            if (!overlap)
            {
                // The old address is gone, so the old path cannot answer: move or reconnect at once.
                if (await MovedAsync().ConfigureAwait(false)) return;
                if (!Current()) return;
                MobilityLog.Record("recovering",generation,detail:movable ? "move-failed" : "not-movable",trace:trace);
                await mux.DisposeAsync().ConfigureAwait(false);
                return;
            }
            if (PeerTransport.EnableParallelReplacement && Current())
                await PrepareReplacementAsync(mux,token).ConfigureAwait(false);
            else if (Current() && !await mux.CheckPathAsync(TimeSpan.FromSeconds(2),token).ConfigureAwait(false) && Current())
            {
                // The old address is still there but leads nowhere, as with a Wi-Fi that lost its internet.
                if (await MovedAsync().ConfigureAwait(false) || !Current()) return;
                MobilityLog.Record("recovering",generation,trace:trace);
                await mux.DisposeAsync().ConfigureAwait(false);
            }
            else if (Current()) MobilityLog.Record("retained",generation,trace:trace);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { MobilityLog.Record("path-unverified",generation,detail:ex.GetType().Name,trace:trace); }
    }
}
