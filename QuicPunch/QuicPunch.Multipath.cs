// Varias conexiones a internet a la vez: qué redes ofrece este equipo y qué conexiones las están usando.
using System.Net;
using QuicPunch.Multipath;
using QuicPunch.Security;

namespace QuicPunch;

public partial class QuicPunch
{
    /// <summary>The networks of this device. Android supplies them; a desktop system reads its interfaces.</summary>
    public Func<IReadOnlyList<NetworkUplink>> NetworkUplinks { get; init; } = NetworkUplink.FromSystem;
    /// <summary>A phone changes network all the time, so it gains from several paths even while it only has one.</summary>
    public bool ExpectsNetworkChanges { get; init; } = OperatingSystem.IsAndroid();
    /// <summary>True when a connection starts to use several networks, false when none does. Keeping mobile data awake costs battery.</summary>
    public event Action<bool>? UplinksNeeded;

    private int _linksInUse;
    internal bool NeedsUplinks => Volatile.Read(ref _linksInUse) > 0;

    internal PathSupport LocalPathSupport()
    {
        if (!PeerTransport.EnableMultipath || _vpn) return PathSupport.None;
        if (ExpectsNetworkChanges) return PathSupport.Wanted;
        try { return NetworkUplinks().Count > 1 ? PathSupport.Wanted : PathSupport.Supported; }
        catch (Exception swallowed) { QuicPunchLog.Recovered("Networks of this device not listed", swallowed); return PathSupport.Supported; }
    }

    internal MultipathHost PathHost() => new(() => _vpn ? [] : NetworkUplinks(), () => StunServerEndpoints, MapPathAsync, TranslateWanTarget,
        () => PeerTransport.IdleHeartbeatInterval is not { } idle || idle() == TimeSpan.Zero || !_activeProtocolSessions.IsEmpty,
        PeerTransport.MirrorLightTraffic, PeerTransport.AggregateNetworks, () => PeerTransport.AggregateMobileData,
        () => _activeProtocolSessions.Keys.Any(key => ProtocolHandlers.TryGetValue(key.ProtocolId, out var handler) &&
            handler.StreamPriority == (ushort)Helpers.QuicStreamPriority.Critical));

    private async Task<IPEndPoint?> MapPathAsync(int port, CancellationToken token) =>
        await MapTunnelAsync(port, token).ConfigureAwait(false) is { Success: true, ExternalIp: not null, ExternalPort: > 0 and <= 65535 } mapped
            ? new IPEndPoint(mapped.ExternalIp, mapped.ExternalPort) : null;

    /// <summary>A network of this device appeared, disappeared or changed without being the main one.</summary>
    public void RefreshUplinks()
    {
        foreach (var mux in _peerMultiplexers.Values)
            if (!mux.IsDisposed) mux.PhysicalConnection.BridgeTransport?.Paths?.Refresh();
    }

    /// <summary>Allows or stops large transfers over the mobile data of this device, also in the connections already open.</summary>
    public void SetAggregateMobileData(bool allowed)
    {
        if (PeerTransport.AggregateMobileData == allowed) return;
        PeerTransport = PeerTransport with { AggregateMobileData = allowed };
        foreach (var mux in _peerMultiplexers.Values)
            if (!mux.IsDisposed) mux.PhysicalConnection.BridgeTransport?.Paths?.SharingChanged();
    }

    private void TrackLink(Multiplexer.QuicPeerMultiplexer mux)
    {
        if (mux.PhysicalConnection.BridgeTransport?.Paths == null) return;
        if (Interlocked.Increment(ref _linksInUse) == 1) Announce(true);
        _ = mux.Completion.ContinueWith(_ => { if (Interlocked.Decrement(ref _linksInUse) == 0) Announce(false); },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        void Announce(bool needed)
        {
            try { UplinksNeeded?.Invoke(needed); } catch (Exception ex) { QuicPunchLog.Info($"[PATHS] Uplink observer failed: {ex.Message}"); }
        }
    }
}
