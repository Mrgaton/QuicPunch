using System.Net;

namespace QuicPunch.Helpers;

public sealed partial class PeerStore
{
    /// <summary>Only call after an authenticated transport is established, never for an announcement or ping.</summary>
    public bool RecordConnection(byte[] certificate, IPAddress? address, DateTime? utcNow = null) =>
        RecordHistory(certificate, address, false, utcNow ?? DateTime.UtcNow);

    /// <summary>Activity is counted in one-minute windows, so messages cannot create a disk-write storm.</summary>
    public bool RecordUsage(byte[] certificate, DateTime? utcNow = null) =>
        RecordHistory(certificate, null, true, utcNow ?? DateTime.UtcNow);

    /// <summary>Authenticated Hello/heartbeat activity, persisted at most once per minute. Announcements and outgoing sends do not count.</summary>
    public bool RecordAuthenticatedActivity(byte[] certificate, DateTime? utcNow = null)
    {
        ThrowIfDisposed();
        SavedPeer updated;
        lock (_sync)
        {
            if (!_peers.TryGetValue(Key(certificate), out var peer)) return false;
            DateTime now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
            DateTime previous = peer.LastAuthenticatedActivityUtc ?? peer.LastConnectedUtc ?? DateTime.MinValue;
            if (now - previous < TimeSpan.FromMinutes(1)) return false;
            updated = peer with { LastAuthenticatedActivityUtc = now };
            _peers[updated.Key] = updated;
            UpdateCacheLocked();
        }
        SaveSoon();
        Safe(() => PeerModified?.Invoke(updated.Copy(), false));
        return true;
    }

    // "Last seen" and similar change every minute with nothing else to save. They wait for the next real change, for this
    // timer or for the store to close: a crash loses a few minutes of history, never a contact, a permission or a route.
    private static readonly TimeSpan HistoryDelay = TimeSpan.FromMinutes(5);
    private Timer? _historyTimer;
    private int _unsavedHistory;

    private void SaveSoon()
    {
        if (Interlocked.Exchange(ref _unsavedHistory, 1) != 0) return;
        lock (_sync)
        {
            _historyTimer ??= new Timer(_ => FlushHistory());
            _historyTimer.Change(HistoryDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void FlushHistory()
    {
        if (_disposed || Volatile.Read(ref _unsavedHistory) == 0 || !Directory.Exists(_dir)) return;
        try { Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidDataException or ObjectDisposedException) { }
    }

    private static SavedPeer KeepNewerHistory(SavedPeer loaded, SavedPeer current) => loaded with
    {
        LastAuthenticatedActivityUtc = Later(loaded.LastAuthenticatedActivityUtc, current.LastAuthenticatedActivityUtc),
        LastUsedUtc = Later(loaded.LastUsedUtc, current.LastUsedUtc),
        UsageCount = Math.Max(loaded.UsageCount, current.UsageCount),
        WanRouteRevision = Math.Max(loaded.WanRouteRevision, current.WanRouteRevision)
    };

    private static DateTime? Later(DateTime? a, DateTime? b) => a == null || b > a ? b : a;

    private bool RecordHistory(byte[] certificate, IPAddress? address, bool usage, DateTime now)
    {
        ThrowIfDisposed();
        SavedPeer updated;
        lock (_sync)
        {
            if (!_peers.TryGetValue(Key(certificate), out var peer)) return false;
            now = now.ToUniversalTime();
            if (usage && peer.LastUsedUtc is { } lastUsed && now - lastUsed < TimeSpan.FromMinutes(1)) return false;
            if (!usage && peer.LastConnectedUtc is { } connected && now < connected) return false;
            bool tor = peer.NetworkType == QuicPunch.NetworkType.Tor || !string.IsNullOrWhiteSpace(peer.OnionAddress);
            updated = usage
                ? peer with { LastUsedUtc = now, UsageCount = peer.UsageCount == long.MaxValue ? long.MaxValue : peer.UsageCount + 1 }
                : peer with { LastConnectedUtc = now,
                    LastAuthenticatedActivityUtc = peer.LastAuthenticatedActivityUtc > now ? peer.LastAuthenticatedActivityUtc : now,
                    LastKnownIp = tor ? null : !peer.LockEndpoints && address is not null && EndpointAddressCodec.CanAdvertise(address) ? address.ToString() : peer.LastKnownIp };
            _peers[updated.Key] = updated;
            UpdateCacheLocked();
        }
        if (usage) SaveSoon(); else Save();
        Safe(() => PeerModified?.Invoke(updated.Copy(), false));
        return true;
    }
}
