// Qué camino se usa. Vigila el actual, duplica el tráfico en cuanto deja de contestar y pasa a otro que sí contesta.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using QuicPunch.Helpers;

namespace QuicPunch.Multipath;

internal sealed partial class MultipathLink
{
    private const int MaxPaths = 48, MaxStandby = 4;
    private readonly List<NetworkPath> _paths = [];
    private NetworkPath[] _standby = [];
    private NetworkPath _active;
    private IPEndPoint? _activeLocal;
    private long _receivedBytes, _receivedBefore, _nextLoad;
    private volatile bool _loaded, _realtime;
    private long _awaitingSince, _lastTraffic, _suspectSince, _lastLook, _nextPreference, _nextAnnouncement;
    private volatile bool _suspect;
    private int _announcements, _betterChecks, _unconfirmed;

    internal sealed class NetworkPath(Uplink uplink, IPEndPoint remote)
    {
        private readonly (ulong Value, long Sent, int Version)[] _asked = new (ulong, long, int)[8];
        private int _next;
        internal readonly Uplink Uplink = uplink;
        internal readonly IPEndPoint Remote = remote;
        internal readonly SocketAddress Address = uplink.AddressFor(remote);
        /// <summary>It answered at least once: QUIC packets may come from here.</summary>
        internal volatile bool Accepted;
        /// <summary>It answers now: traffic can be sent here.</summary>
        internal volatile bool Usable;
        internal bool RemoteMetered, Waiting;
        /// <summary>Whether each side lets large transfers use this network, and which one of the peer it is.</summary>
        internal bool Shares, RemoteShares;
        internal int RemoteNetwork = -1;
        internal ulong DescribedBy;
        internal long SplitAt, NoGainUntil;
        internal Outgoing? Out;
        internal Incoming? In;
        internal double Rtt, Deviation;
        internal long LastReceived, LastPing, NextPing, UsableSince, BrokenAt;
        internal int Attempts, Unanswered;

        /// <summary>Mobile data is the way out of last resort: it costs money and battery.</summary>
        internal bool Backup => Uplink.Metered || RemoteMetered;
        /// <summary>The longest an answer takes when nothing is wrong, learned as TCP does for its retransmissions.</summary>
        internal int Patience => (int)Math.Clamp(Math.Max(Rtt + 4 * Deviation, Out is { } flow && Environment.TickCount64 - flow.ReportedAt < 2000 ? 1.5 * flow.Rtt : 0) + 30, 60, 1000);

        private double _trouble;
        private long _troubleAt;
        /// <summary>Times it went silent, forgotten by half every ten seconds.</summary>
        internal double Trouble(long now) => _trouble * Math.Pow(.5, (now - _troubleAt) / 10_000d);
        internal void WentSilent(long now) => (_trouble, _troubleAt) = (Math.Min(16, Trouble(now) + 1), now);
        /// <summary>A network that fails again and again is worse than a slower or metered one that does not.</summary>
        internal bool Unstable(long now) => Trouble(now) >= 2.5;
        /// <summary>How long an answer takes counting its bad moments: the lower, the faster and steadier.</summary>
        internal double Delay => Rtt + 2 * Deviation;

        internal void Asked(ulong challenge, int version, long now)
        {
            _asked[_next++ % _asked.Length] = (challenge, Stopwatch.GetTimestamp(), version);
            LastPing = now;
            Waiting = true;
        }

        internal bool TakeChallenge(ulong echo, out double rtt, out int version)
        {
            for (int i = 0; i < _asked.Length; i++)
                if (_asked[i].Value == echo)
                {
                    (rtt, version) = (Stopwatch.GetElapsedTime(_asked[i].Sent).TotalMilliseconds, _asked[i].Version);
                    _asked[i] = default;
                    return true;
                }
            (rtt, version) = (0, 0);
            return false;
        }

        internal void Answered(double rtt, long now)
        {
            Deviation = Rtt == 0 ? rtt / 2 : Deviation * .75 + Math.Abs(rtt - Rtt) * .25;
            Rtt = Rtt == 0 ? rtt : Rtt * .75 + rtt * .25;
            Waiting = false;
            Unanswered = 0;
            LastReceived = now;
        }

        internal void Retry(long now)
        {
            Attempts = 0;
            NextPing = now;
        }
    }

    internal IPEndPoint RemoteEndPoint => Volatile.Read(ref _active).Remote;
    internal IPEndPoint? LocalEndPoint => Volatile.Read(ref _activeLocal);
    internal string ActiveUplink => Volatile.Read(ref _active).Uplink.Id;
    /// <summary>Paths that answer now, the one in use included.</summary>
    internal (string Uplink, IPEndPoint Remote, bool Metered, double RttMs, bool Active)[] UsablePaths
    {
        get { lock (_gate) return [.. _paths.Where(path => path.Usable).Select(path => (path.Uplink.Id, path.Remote, path.Backup, path.Rtt, path == _active))]; }
    }

    private NetworkPath? AddPath(Uplink uplink, IPEndPoint remote, bool verified)
    {
        if (_paths.FirstOrDefault(path => path.Uplink == uplink && path.Remote.Equals(remote)) is { } known) return known;
        if (_paths.Count >= MaxPaths && !DropStale()) return null;
        if (!uplink.CanReach(remote)) return null;
        var path = new NetworkPath(uplink, remote) { Accepted = verified, Usable = verified };
        long now = Environment.TickCount64;
        path.LastReceived = path.UsableSince = verified ? now : 0;
        path.NextPing = now;
        _paths.Add(path);
        uplink.Paths = [.. uplink.Paths, path];
        RefreshStandby();
        return path;
    }

    private bool DropStale()
    {
        var stale = _paths.Where(path => !path.Accepted && path != _active).OrderByDescending(path => path.Attempts).FirstOrDefault();
        if (stale == null) return false;
        RemovePath(stale);
        return true;
    }

    private void RemovePath(NetworkPath path)
    {
        _paths.Remove(path);
        path.Uplink.Paths = [.. path.Uplink.Paths.Where(item => item != path)];
        if (_pool.Contains(path)) Volatile.Write(ref _pool, [.. _pool.Where(item => item != path)]);
        RefreshStandby();
    }

    private void RefreshStandby() => Volatile.Write(ref _standby,
        [.. _paths.Where(path => path.Usable && path != _active).OrderBy(path => path.Unstable(Environment.TickCount64)).ThenBy(path => path.Backup).ThenBy(path => path.Delay).Take(MaxStandby)]);

    private void BecomeUsable(NetworkPath path, long now)
    {
        path.Accepted = path.Usable = true;
        path.UsableSince = now;
        path.Attempts = 0;
        path.BrokenAt = 0;
        RefreshStandby();
        MobilityLog.Record("path-ready", 0, (long)path.Rtt, Kind(path), path.Backup);
        QuicPunchLog.Info($"[PATHS] {path.Uplink.Id} -> {path.Remote} answers in {path.Rtt:F0} ms{(path.Backup ? ", mobile data" : "")}.");
    }

    private void LosePath(NetworkPath path, long now)
    {
        if (path.Usable)
        {
            MobilityLog.Record("path-lost", 0, detail: Kind(path), metered: path.Backup);
            QuicPunchLog.Info($"[PATHS] {path.Uplink.Id} -> {path.Remote} stopped answering.");
        }
        path.Usable = false;
        if (_pool.Contains(path)) Volatile.Write(ref _pool, [.. _pool.Where(item => item != path)]);
        path.Waiting = false;
        path.Attempts = 0;
        path.NextPing = now + 500;
        RefreshStandby();
    }

    private static string Kind(NetworkPath path) => (path.Uplink.Primary ? "main" : "extra") + "-" + path.Remote.AddressFamily;

    private NetworkPath? Best(Func<NetworkPath, bool> condition) => _paths.Where(path => path.Usable && condition(path))
        .OrderBy(path => path.Unstable(Environment.TickCount64)).ThenBy(path => path.Backup).ThenBy(path => path.Delay).FirstOrDefault();

    /// <summary>The system refused to send: this way out no longer exists, so there is nothing to wait for.</summary>
    private NetworkPath? LeaveBrokenPath(NetworkPath broken)
    {
        lock (_gate)
        {
            if (_active != broken) return _active;
            long now = Environment.TickCount64;
            var next = Best(path => path != broken && path.BrokenAt == 0);
            LosePath(broken, now);
            if (next == null) return null;
            Switch(next, "gone", now);
            Reinject(broken, next, now);
            return next;
        }
    }

    private void Switch(NetworkPath next, string reason, long now)
    {
        var previous = _active;
        if (previous == next) return;
        long waited = Volatile.Read(ref _awaitingSince) is > 0 and var since ? now - since : 0;
        Volatile.Write(ref _active, next);
        Volatile.Write(ref _activeLocal, LocalOf(next));
        Volatile.Write(ref _awaitingSince, 0);
        _suspect = false;
        _betterChecks = 0;
        _announcements = 4; // The peer must learn it even if some of these are lost.
        _nextAnnouncement = now;
        RefreshStandby();
        Volatile.Write(ref _pool, []);
        MobilityLog.Record("path-switch", 0, waited, reason, next.Backup);
        QuicPunchLog.Info($"[PATHS] {previous.Uplink.Id} -> {previous.Remote} replaced by {next.Uplink.Id} -> {next.Remote} ({reason}, {waited} ms).");
        var remote = next.Remote;
        _ = Task.Run(() => { try { RemoteChanged?.Invoke(remote); } catch (Exception ex) { QuicPunchLog.Info(ex.GetType().Name); } });
        if (_sleeping) Wake();
    }

    private void FollowPeer(NetworkPath path, long now)
    {
        if (path == _active) return;
        // The listener decides which path is better and the client follows, so both end up on the same one.
        if (!_server || _suspect || !_active.Usable || _active.BrokenAt != 0) { Switch(path, "peer", now); return; }
        // The client left this path: find out now whether it still answers.
        if (Volatile.Read(ref _awaitingSince) == 0) Volatile.Write(ref _awaitingSince, now);
        Ping(_active, now);
    }

    private async Task MaintainAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                int delay;
                lock (_gate)
                {
                    long now = Environment.TickCount64;
                    // Without supervision a cut would go unnoticed, so an unexpected error only skips this turn.
                    try { Tick(now); delay = NextDelay(now); }
                    catch (Exception ex) when (ex is not ObjectDisposedException) { QuicPunchLog.Error("[PATHS] Path check failed", ex); delay = 500; }
                }
                Drain();
                _sleeping = delay > 60;
                await _wake.WaitAsync(delay, _stop.Token).ConfigureAwait(false);
                _sleeping = false;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    }

    private void Tick(long now)
    {
        var active = _active;
        if (active.BrokenAt != 0 && LeaveBrokenPath(active) is { } replaced) active = replaced;
        if (!active.Usable && Best(path => path != active) is { } working) { Switch(working, "gone", now); active = working; }
        long awaiting = Volatile.Read(ref _awaitingSince);
        if (awaiting != 0 && !_suspect)
        {
            // A lone acknowledgement gets no answer either. One question settles it before suspecting.
            long silence = now - awaiting;
            if (silence > 2 * active.Patience && active.LastPing >= awaiting) Suspect(now);
            else if (silence > active.Patience && active.LastPing < awaiting)
            {
                Ping(active, now);
                // The system may already be sending through another network, and then nothing else would look wrong here.
                if (active.Uplink.Primary && !Equals(LocalOf(active), _activeLocal)) LookForNetworks(now);
            }
        }
        if (_suspect)
        {
            if (active.LastReceived > _suspectSince) _suspect = false;
            // Until then everything already goes both ways, so waiting avoids changing because of a brief hiccup.
            else if (now - _suspectSince >= Math.Max(150, 2 * active.Patience) &&
                Best(path => path != active && path.LastReceived > _suspectSince) is { } alternative)
            {
                Switch(alternative, "silent", now);
                LosePath(active, now);
            }
            else if (now - active.LastPing >= (now - _suspectSince < 1000 ? Math.Max(30, active.Rtt / 4) : 500))
            {
                // Several questions: a full network loses some, and it must not look like one that is gone.
                Ping(active, now);
                LookForNetworks(now);
            }
        }
        foreach (var path in _paths.ToArray()) if (path != _active) Maintain(path, now);
        MeasureLoad(now);
        Prefer(now);
        RefreshPool(now);
        // The new choice or new addresses, until the peer confirms them.
        if ((_announcements > 0 || _confirmedVersion < _announcedVersion && _activated) && now >= _nextAnnouncement)
        {
            Ping(_active, now);
            _nextAnnouncement = now + (_announcements > 0 ? 100 : Math.Clamp(3 * (long)_active.Rtt, 300, 2000) * (1 + _unconfirmed++ / 6));
            if (_announcements > 0) _announcements--;
        }
        else if (_activated && now - _active.LastPing >= KeepAlive) Ping(_active, now);
    }

    // The system does not always say that a network is gone, and never before the packets stop.
    private void LookForNetworks(long now)
    {
        if (now - _lastLook < 3000) return;
        _lastLook = now;
        Refresh();
    }

    private void Suspect(long now)
    {
        _suspectSince = now;
        _suspect = true;
        _active.WentSilent(now);
        Volatile.Write(ref _pool, []);
        LookForNetworks(now);
        foreach (var path in _paths)
            if (path == _active || path.Usable) Ping(path, now);
            else path.Retry(now);
        if (_standby.Length > 0 && _standby[0] != _active) Reinject(_active, _standby[0], now);
    }

    // The client asks more often; its question also tells the listener that the path works.
    private int KeepAlive => (_host.Busy?.Invoke() == false ? 25_000 : 15_000) + (_server ? 5_000 : 0);

    private void Maintain(NetworkPath path, long now)
    {
        if (path.Usable)
        {
            if (!_standby.Contains(path)) return; // Enough spare paths already; this one keeps no traffic.
            if (path.Waiting)
            {
                if (now - path.LastPing < Math.Max(500, 3 * path.Rtt)) return;
                if (++path.Unanswered >= 4) { LosePath(path, now); return; }
                Ping(path, now);
            }
            else if (now - Math.Max(path.LastReceived, path.UsableSince) >= KeepAlive) Ping(path, now);
            return;
        }
        if (!_activated || now < path.NextPing) return;
        if (path.Attempts > 40 && !path.Accepted) { if (!path.Uplink.Primary || path.Attempts > 60) return; }
        path.Attempts++;
        path.NextPing = now + (path.Attempts <= 12 ? 250 : path.Attempts <= 24 ? 1000 : path.Backup ? 30_000 : 10_000);
        Ping(path, now);
    }

    private void Prefer(long now)
    {
        if (!_server || _suspect || now < _nextPreference) return;
        _nextPreference = now + 500;
        var active = _active;
        // Going back needs more calm than staying, or a bad Wi-Fi would make the connection jump between both.
        var best = Best(path => path != active && now - path.UsableSince > 2000 && !path.Waiting && path.Trouble(now) < 1.2);
        bool unstable = active.Unstable(now);
        bool better = best != null && (unstable || (best.Backup != active.Backup ? active.Backup
            // A large transfer delays the path it uses by itself: compared with an idle one it would always look worse.
            : !_loaded && active.Rtt > 0 && active.Delay - best.Delay > Math.Max(15, active.Delay * .4)));
        if (!better) _betterChecks = 0;
        else if (++_betterChecks >= 4 || unstable) Switch(best!, unstable ? "unstable" : "better", now);
    }

    private int NextDelay(long now)
    {
        // The first sign of a cut is an answer that does not come, and it has to be noticed soon.
        if (Volatile.Read(ref _awaitingSince) != 0 && !_suspect && _standby.Length > 0 && now - Volatile.Read(ref _lastTraffic) < 1000) return 15;
        if (_suspect || _announcements > 0 || now - Volatile.Read(ref _lastTraffic) < 400 ||
            Volatile.Read(ref _awaitingSince) is > 0 and var since && now - since < 10_000) return 50;
        long next = now + 30_000; // Traffic, control messages and network changes wake it before.
        if (_activated)
        {
            next = Math.Min(next, _active.LastPing + KeepAlive);
            if (_confirmedVersion < _announcedVersion) next = Math.Min(next, _nextAnnouncement);
        }
        foreach (var path in _paths)
            if (path != _active)
                next = Math.Min(next, path.Usable
                    ? !_standby.Contains(path) ? next : path.Waiting ? path.LastPing + (long)Math.Max(500, 3 * path.Rtt) : Math.Max(path.LastReceived, path.UsableSince) + KeepAlive
                    : _activated && (path.Accepted || path.Attempts <= 40) ? path.NextPing : next);
        if (_server && _active.Backup && _standby.Any(path => !path.Backup)) next = Math.Min(next, now + 500);
        return (int)Math.Clamp(next - now, 50, 30_000);
    }
}
