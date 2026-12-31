// Suma la velocidad de dos redes cuando el tráfico es grande, como un archivo.
// El camino principal se llena primero y solo lo que no cabe sale por otro. El receptor informa de lo que llega por cada uno,
// y con eso se estima cuánto admite. Cada paquete lleva un número para entregarlos en orden: QUIC tomaría por pérdida
// un paquete adelantado, y repartirlos sin ordenar iría más lento que una sola red.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using QuicPunch.Helpers;

namespace QuicPunch.Multipath;

internal sealed partial class MultipathLink
{
    private const int BulkBytes = 250_000; // Per second. Below this a copy on the spare path is worth more than the speed.
    private const int TagLength = 12, MaxPool = 3, Reordered = 2048;
    private const uint TagMark = 0x514E5332, SplitFlag = 0x8000_0000;
    private const double ReportEvery = 10; // Milliseconds.
    private const int LongestHold = 100; // Milliseconds without room in any path before sending anyway.
    private readonly Aes _maskOut, _maskIn;
    private NetworkPath[] _pool = [];
    private string? _poolLogged;
    private uint _sequenceOut;
    private long _lastSplit = -10_000, _splitSince;

    /// <summary>What the receiver got through one path. It travels back over the same one.</summary>
    internal readonly record struct PathReport(uint Highest, uint Count, ulong Bytes, ulong Clock, uint Delay);

    private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
    private static int Ahead(uint a, uint b) => (int)((a - b) << 1) >> 1; // Numbers of 31 bits that start over.

    /// <summary>Packets sent through a path and what is known of its capacity. Under _sentGate.</summary>
    internal sealed class Outgoing
    {
        private const int Kept = 4096, MinWindow = 10 * 1232, MaxWindow = (Kept - 64) * 1232;
        private readonly (long At, long Bytes)[] _log = new (long, long)[Kept];
        private readonly double[] _rates = new double[12];
        private int _rateIndex;
        private uint _next = 1, _reported;
        private long _delivered, _lastAt, _bucketStart;
        private ulong _lastClock, _lastBytes;
        private uint _lastCount, _judged, _arrived;
        private long _calmUntil;
        private double _bucket = double.MaxValue, _previousBucket = double.MaxValue;
        internal long Bytes;
        internal int Window = 32 * 1232;
        internal bool Full;
        internal double Rtt, MinRtt, Rate; // Rate in bytes per millisecond.
        internal long ReportedAt;
        internal long Lost;

        // What was lost at the end of a transfer is never reported.
        internal long InFlight(long ticks) => Milliseconds(ticks - _lastAt) > 1000 ? 0 : Bytes - _delivered;
        internal bool Fits(int length, long ticks) => InFlight(ticks) + length <= Window;
        /// <summary>When a packet sent now would arrive, waiting behind the ones already sent.</summary>
        internal double Arrival(long ticks) => MinRtt / 2 + (Rate > 0 ? InFlight(ticks) / Rate : double.MaxValue / 4);

        internal uint Stamp(int length, long ticks)
        {
            uint number = _next;
            _next = (_next + 1) & ~SplitFlag;
            Bytes += length;
            _lastAt = ticks;
            _log[number % Kept] = (ticks, Bytes);
            return number;
        }

        internal void Report(PathReport report, long ticks, long now)
        {
            int advance = Ahead(report.Highest, _reported);
            if (advance <= 0 || Ahead(_next, report.Highest) is <= 0 or >= Kept) return;
            var entry = _log[report.Highest % Kept];
            double rtt = Math.Max(.1, Milliseconds(ticks - entry.At) - report.Delay / 1000d);
            long arrived = Math.Max(0, entry.Bytes - _delivered);
            (_reported, _delivered) = (report.Highest, entry.Bytes);
            Rtt = rtt;
            Lost = report.Highest - report.Count;
            ReportedAt = now;

            if (now - _bucketStart > 10_000) (_previousBucket, _bucket, _bucketStart) = (_bucket, rtt, now);
            _bucket = Math.Min(_bucket, rtt);
            MinRtt = Math.Min(_bucket, _previousBucket);

            double elapsed = (report.Clock - _lastClock) / 1000d;
            uint received = report.Count - _lastCount;
            if (_lastClock != 0 && elapsed is > 5 and < 500)
            {
                _rates[_rateIndex++ % _rates.Length] = (report.Bytes - _lastBytes) / elapsed;
                Rate = _rates.Max();
            }
            (_lastClock, _lastBytes, _lastCount) = (report.Clock, report.Bytes, report.Count);

            // Packets that start to wait on the way, or to disappear, mean that the path carries all it can.
            (_judged, _arrived) = (_judged + (uint)advance, _arrived + received);
            if (_judged >= 64)
            {
                if (_arrived < _judged * .97) _calmUntil = now + 1000;
                (_judged, _arrived) = (0, 0);
            }
            bool waiting = rtt - MinRtt > 10 + MinRtt * .1;
            if (Full && !waiting && now >= _calmUntil) Window = (int)Math.Min(MaxWindow, Window + arrived);
            else if (Rate > 0) Window = (int)Math.Clamp(Rate * (MinRtt * 1.05 + ReportEvery + 2) + 2 * 1232, MinWindow, MaxWindow);
            Full = false;
        }
    }

    /// <summary>What arrives through a path. Under _reorderGate.</summary>
    internal sealed class Incoming
    {
        internal uint Highest, HighestSequence, Count, Reported;
        internal ulong Bytes;
        internal long HighestAt, ReportedAt, LastAt;
        internal bool Seen;
    }

    /// <summary>Bytes that left through each path while sharing the load. For tests and diagnostics.</summary>
    internal (string Uplink, bool Active, long Bytes, double Rate, double MinRtt, long Lost)[] Shares
    {
        get { lock (_gate) lock (_sentGate) return [.. _paths.Where(path => path.Out != null).Select(path => (path.Uplink.Id, path == _active, path.Out!.Bytes, path.Out.Rate, path.Out.MinRtt, path.Out.Lost))]; }
    }

    // Under _gate. Paths over other networks that can take what does not fit in the main one.
    private void RefreshPool(long now)
    {
        if (!_host.Aggregate || !_activated || _suspect || !_active.Usable || _active.RemoteNetwork < 0 || now - Volatile.Read(ref _lastTraffic) > 2000)
        {
            if (_pool.Length > 0) Volatile.Write(ref _pool, []);
            return;
        }
        DropSilent(now);
        double usual = Quickest(_active);
        List<NetworkPath> pool = [];
        foreach (var path in _paths.Where(path => path != _active && path.Usable && path.RemoteNetwork >= 0 && path.BrokenAt == 0 && !path.Waiting &&
            path.Shares && path.RemoteShares && path.Rtt > 0 && path.Trouble(now) < 1.2 && now >= path.NoGainUntil).OrderBy(path => Overlap(path, _active)).ThenBy(path => path.Delay))
        {
            if (pool.Count >= MaxPool - 1) break;
            // With several networks on both sides, a path whose two ends are already busy adds nothing.
            var busy = pool.Append(_active);
            if (busy.Any(other => other.Uplink == path.Uplink) && busy.Any(other => other.RemoteNetwork == path.RemoteNetwork)) continue;
            // Every packet waits for the slowest path. With very different delays QUIC would send less, not more;
            // and in a call that wait would be heard.
            double delay = Quickest(path);
            if (delay > 3 * usual + 30 || _realtime && delay - usual > 20) continue;
            if (_splitSince != 0 && now - _splitSince > 3000 && path.Out is { Rate: > 0 } flow && _active.Out is { } main && flow.Rate < main.Rate * .08)
            {
                path.NoGainUntil = now + 60_000;
                continue;
            }
            pool.Add(path);
        }
        if (pool.SequenceEqual(_pool)) return;
        string names = string.Join(", ", pool.Select(path => path.Uplink.Id + " -> " + path.Remote));
        if (names.Length > 0 && names != _poolLogged) QuicPunchLog.Info($"[PATHS] Large transfers can also use {_poolLogged = names}.");
        lock (_sentGate) foreach (var path in pool.Append(_active)) path.Out ??= new Outgoing();
        Volatile.Write(ref _pool, [.. pool]);

        static int Overlap(NetworkPath a, NetworkPath b) => (a.Uplink == b.Uplink ? 1 : 0) + (a.RemoteNetwork == b.RemoteNetwork ? 1 : 0);
        static double Quickest(NetworkPath path) => path.Out is { MinRtt: > 0 } flow ? Math.Min(flow.MinRtt, path.Rtt) : path.Rtt;
    }

    // Reports arrive many times per second: without them, what this path carried goes again through the main one.
    private void DropSilent(long now)
    {
        foreach (var path in _pool)
        {
            bool silent;
            lock (_sentGate) silent = path.Out!.InFlight(Stopwatch.GetTimestamp()) > 0 && now - path.LastReceived > 2 * path.Patience && now - path.SplitAt < 1000 && path.SplitAt > path.LastReceived;
            if (!silent && path.BrokenAt == 0) continue;
            path.WentSilent(now);
            Ping(path, now);
            Volatile.Write(ref _pool, [.. _pool.Where(other => other != path)]);
            Reinject(path, _active, now);
        }
    }

    /// <summary>Only the outgoing loop calls it.</summary>
    private NetworkPath Choose(NetworkPath active, int length, long now, out uint sequence)
    {
        var pool = Volatile.Read(ref _pool);
        sequence = 0;
        bool split = pool.Length > 0 && Math.Max(_previousBytes, _secondBytes) > BulkBytes && !_suspect;
        // Numbers go on for a moment, so nothing overtakes what is still on the way through the other path.
        if (!split && now - _lastSplit > 1000) { _splitSince = 0; return active; }
        if (length is < 21 or > 1400) return active;
        sequence = ++_sequenceOut;
        if (!split) return active;
        lock (_sentGate)
        {
            long ticks = Stopwatch.GetTimestamp();
            var main = active.Out;
            if (main == null || main.Fits(length, ticks)) return active;
            main.Full = true;
            NetworkPath? chosen = null;
            foreach (var path in pool)
            {
                if (path == active || path.BrokenAt != 0) continue;
                if (path.Out!.Fits(length, ticks)) { chosen = path; break; }
                path.Out.Full = true;
            }
            if (chosen == null)
            {
                chosen = active;
                foreach (var path in pool)
                    if (path != active && path.BrokenAt == 0 && path.Out!.Arrival(ticks) < chosen.Out!.Arrival(ticks)) chosen = path;
            }
            if (chosen == active) return active;
            _lastSplit = now;
            if (_splitSince == 0) _splitSince = now;
            chosen.SplitAt = now;
            return chosen;
        }
    }

    /// <summary>The same QUIC packet, with its number behind when the load is shared.</summary>
    private bool Send(NetworkPath path, ReadOnlySpan<byte> packet, uint sequence, long now)
    {
        if (sequence == 0) return TrySend(path, packet, now);
        Span<byte> tagged = stackalloc byte[packet.Length + TagLength], mask = stackalloc byte[16];
        packet.CopyTo(tagged);
        var tag = tagged[packet.Length..];
        lock (_sentGate)
        {
            path.Out ??= new Outgoing();
            uint number = path.Out.Stamp(tagged.Length, Stopwatch.GetTimestamp());
            if (now - _lastSplit < 250) number |= SplitFlag;
            _maskOut.EncryptEcb(packet[^16..], mask, PaddingMode.None);
            BinaryPrimitives.WriteUInt32BigEndian(tag, TagMark);
            BinaryPrimitives.WriteUInt32BigEndian(tag[4..], sequence);
            BinaryPrimitives.WriteUInt32BigEndian(tag[8..], number);
        }
        for (int i = 0; i < TagLength; i++) tag[i] ^= mask[i];
        return TrySend(path, tagged, now);
    }

    private void OnReport(NetworkPath path, PathReport report)
    {
        lock (_sentGate) path.Out?.Report(report, Stopwatch.GetTimestamp(), Environment.TickCount64);
        Drain();
    }

    // What no path has room for waits here. Pushing more than the networks carry fills their queues and they drop it,
    // and the buffer of the system is too small on Linux and Android.
    private const int MaxQueue = 2048;
    private readonly object _forwardGate = new();
    private readonly Queue<(byte[] Data, int Length)> _queue = new();
    private readonly Stack<byte[]> _spare = new();
    private long _lastForward;
    private int _queued;

    // The loop that reads from MsQuic never waits for the one that sends: that buffer is small as well.
    private void Accept(ReadOnlySpan<byte> packet)
    {
        if (Volatile.Read(ref _queued) == 0 && Monitor.TryEnter(_forwardGate))
        {
            try
            {
                if (Volatile.Read(ref _pool).Length == 0 || HasRoom(packet.Length + TagLength))
                {
                    _lastForward = Environment.TickCount64;
                    Forward(packet);
                    return;
                }
            }
            finally { Monitor.Exit(_forwardGate); }
        }
        lock (_queue)
        {
            if (_queue.Count >= MaxQueue) return; // QUIC notices and slows down.
            if (!_spare.TryPop(out var data) || data.Length < packet.Length) data = new byte[Math.Max(1400, packet.Length)];
            packet.CopyTo(data);
            _queue.Enqueue((data, packet.Length));
            Volatile.Write(ref _queued, _queue.Count);
        }
        Drain(4);
    }

    // Never under _gate.
    private void Drain(int limit = int.MaxValue)
    {
        while (Volatile.Read(ref _queued) > 0 && limit > 0 && Monitor.TryEnter(_forwardGate))
        {
            try
            {
                (byte[] Data, int Length) next;
                while (true)
                {
                    lock (_queue) if (!_queue.TryPeek(out next)) return;
                    if (limit-- <= 0 || !HasRoom(next.Length + TagLength) && Environment.TickCount64 - _lastForward <= LongestHold) return;
                    _lastForward = Environment.TickCount64;
                    Forward(next.Data.AsSpan(0, next.Length));
                    lock (_queue)
                    {
                        _queue.Dequeue();
                        Volatile.Write(ref _queued, _queue.Count);
                        if (_spare.Count < 256) _spare.Push(next.Data);
                    }
                }
            }
            finally { Monitor.Exit(_forwardGate); }
        }
    }

    private bool HasRoom(int length)
    {
        if (_suspect || Volatile.Read(ref _pool).Length == 0) return true;
        lock (_sentGate)
        {
            long ticks = Stopwatch.GetTimestamp();
            bool room = Fits(Volatile.Read(ref _active));
            foreach (var path in Volatile.Read(ref _pool)) room |= Fits(path);
            return room;

            bool Fits(NetworkPath path)
            {
                if (path.Out == null || path.Out.Fits(length, ticks)) return true;
                path.Out.Full = true;
                return false;
            }
        }
    }

    // ---- The receiving side.

    private struct Held
    {
        internal byte[]? Data;
        internal int Length;
        internal long At;
        internal bool Used;
    }

    private readonly object _reorderGate = new();
    private readonly List<NetworkPath> _incoming = [];
    private Held[]? _held;
    private Timer? _releaseTimer;
    private uint _expected = 1;
    private int _heldCount, _burst;
    private long _burstAt;
    private bool _timerSet, _receivingSplit;

    /// <summary>Hands a packet to MsQuic, after the ones that were sent before it.</summary>
    private void Deliver(NetworkPath path, ReadOnlySpan<byte> packet)
    {
        PathReport? report = null;
        lock (_reorderGate)
        {
            if (!TryUntag(packet, out uint sequence, out uint number))
            {
                while (_heldCount > 0) ReleaseNext();
                Hand(packet);
                return;
            }
            long ticks = Stopwatch.GetTimestamp();
            var flow = path.In ??= new Incoming();
            if (!_incoming.Contains(path)) _incoming.Add(path);
            _receivingSplit = (number & SplitFlag) != 0;
            number &= ~SplitFlag;
            flow.Count++;
            flow.Bytes += (ulong)packet.Length;
            flow.LastAt = ticks;
            if (!flow.Seen || Ahead(number, flow.Highest) > 0) (flow.Highest, flow.HighestAt) = (number, ticks);
            if (!flow.Seen || (int)(sequence - flow.HighestSequence) > 0) flow.HighestSequence = sequence;
            flow.Seen = true;
            Order(sequence, packet[..^TagLength], ticks);
            if (Milliseconds(ticks - flow.ReportedAt) >= ReportEvery) report = TakeReport(flow, ticks);
            SetTimer();
        }
        if (report is { } ready) TrySend(path, SealReport(ready), Environment.TickCount64);
    }

    private void Order(uint sequence, ReadOnlySpan<byte> packet, long ticks)
    {
        int ahead = (int)(sequence - _expected);
        // Late, or the second copy of a packet: QUIC knows what to do with it.
        if (ahead < 0) { Hand(packet); return; }
        if (ahead >= Reordered) ReleaseUntil(sequence - Reordered + 1);
        if (sequence == _expected)
        {
            Hand(packet);
            _expected++;
        }
        else
        {
            _held ??= new Held[Reordered];
            ref var slot = ref _held[sequence % Reordered];
            if (slot.Used) return;
            if (slot.Data == null || slot.Data.Length < packet.Length) slot.Data = new byte[Math.Max(1400, packet.Length)];
            packet.CopyTo(slot.Data);
            (slot.Length, slot.At, slot.Used) = (packet.Length, ticks, true);
            _heldCount++;
        }
        ReleaseReady(ticks);
    }

    private void ReleaseReady(long ticks)
    {
        while (_heldCount > 0)
        {
            ref var slot = ref _held![_expected % Reordered];
            if (slot.Used)
            {
                HandHeld(ref slot);
                _expected++;
                continue;
            }
            uint next = _expected;
            while (!_held[next % Reordered].Used) next++;
            // Each path keeps its own order, so once all of them went past the missing packet it is lost. Otherwise there is a limit.
            if (!AllPast(ticks) && Milliseconds(ticks - _held[next % Reordered].At) < LongestWait()) return;
            _expected = next;
        }
    }

    private bool AllPast(long ticks)
    {
        int recent = 0;
        foreach (var path in _incoming)
        {
            if (Milliseconds(ticks - path.In!.LastAt) > 200) continue;
            if ((int)(path.In.HighestSequence - _expected) <= 0) return false;
            recent++;
        }
        return recent >= (_receivingSplit ? 2 : 1);
    }

    private double LongestWait()
    {
        double shortest = double.MaxValue, longest = 0;
        foreach (var path in _incoming)
        {
            shortest = Math.Min(shortest, path.Rtt);
            longest = Math.Max(longest, path.Rtt + 4 * path.Deviation);
        }
        return Math.Clamp(longest - shortest + 15, 25, 120);
    }

    private void ReleaseUntil(uint limit)
    {
        while (_heldCount > 0 && (int)(limit - _expected) > 0) ReleaseNext();
        if ((int)(limit - _expected) > 0) _expected = limit;
    }

    private void ReleaseNext()
    {
        ref var slot = ref _held![_expected++ % Reordered];
        if (slot.Used) HandHeld(ref slot);
    }

    private void HandHeld(ref Held slot)
    {
        slot.Used = false;
        _heldCount--;
        // Everything that waited comes out at once, and the buffer of MsQuic only takes some 90 packets on Linux and Android.
        if (++_burst > 40 && !OperatingSystem.IsWindows())
        {
            while (Stopwatch.GetElapsedTime(_burstAt).TotalMicroseconds < 200) Thread.SpinWait(20);
            (_burst, _burstAt) = (0, Stopwatch.GetTimestamp());
        }
        Hand(slot.Data.AsSpan(0, slot.Length));
    }

    private void Hand(ReadOnlySpan<byte> packet)
    {
        try { Volatile.Read(ref _local)?.Client?.Send(packet, System.Net.Sockets.SocketFlags.None); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException) { } // The loopback side is closing.
    }

    private bool TryUntag(ReadOnlySpan<byte> packet, out uint sequence, out uint number)
    {
        (sequence, number) = (0, 0);
        if (packet.Length < 21 + TagLength) return false;
        Span<byte> mask = stackalloc byte[16];
        _maskIn.EncryptEcb(packet[^(16 + TagLength)..^TagLength], mask, PaddingMode.None);
        var tag = packet[^TagLength..];
        if ((BinaryPrimitives.ReadUInt32BigEndian(tag) ^ BinaryPrimitives.ReadUInt32BigEndian(mask)) != TagMark) return false;
        sequence = BinaryPrimitives.ReadUInt32BigEndian(tag[4..]) ^ BinaryPrimitives.ReadUInt32BigEndian(mask[4..]);
        number = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]) ^ BinaryPrimitives.ReadUInt32BigEndian(mask[8..]);
        return true;
    }

    private static PathReport TakeReport(Incoming flow, long ticks)
    {
        flow.ReportedAt = ticks;
        flow.Reported = flow.Count;
        return new PathReport(flow.Highest, flow.Count, flow.Bytes, (ulong)(flow.LastAt * 1_000_000d / Stopwatch.Frequency), (uint)(Milliseconds(ticks - flow.HighestAt) * 1000));
    }

    private void SetTimer()
    {
        if (_timerSet || _heldCount == 0 && !_incoming.Any(path => path.In!.Reported != path.In.Count)) return;
        _timerSet = true;
        _releaseTimer ??= new Timer(static link => ((MultipathLink)link!).OnReleaseTimer(), this, Timeout.Infinite, Timeout.Infinite);
        _releaseTimer.Change(15, Timeout.Infinite);
    }

    private void OnReleaseTimer()
    {
        List<(NetworkPath Path, PathReport Report)> reports = [];
        lock (_reorderGate)
        {
            _timerSet = false;
            if (_stop.IsCancellationRequested) return;
            long ticks = Stopwatch.GetTimestamp();
            ReleaseReady(ticks);
            foreach (var path in _incoming)
                if (path.In!.Reported != path.In.Count && Milliseconds(ticks - path.In.ReportedAt) >= ReportEvery) reports.Add((path, TakeReport(path.In, ticks)));
            _incoming.RemoveAll(path => Milliseconds(ticks - path.In!.LastAt) > 10_000);
            SetTimer();
        }
        try { foreach (var (path, report) in reports) TrySend(path, SealReport(report), Environment.TickCount64); }
        catch (ObjectDisposedException) { } // Closing.
    }
}
