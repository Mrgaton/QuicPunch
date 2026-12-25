using System;

namespace QuicPunch.Diagnostics;

// Anyone can send garbage to an open port. It is counted, and reported at most once a minute without a stack trace.
internal static class MalformedPacketLog
{
    private const long IntervalMilliseconds = 60_000;
    private static readonly object Gate = new();
    private static long _nextReport;
    private static int _pending;

    internal static bool IsMalformed(Exception ex) => ex is System.IO.InvalidDataException or System.IO.EndOfStreamException or
        ArgumentException or FormatException or OverflowException or System.Security.Cryptography.CryptographicException;

    internal static void Report(string where, Exception ex)
    {
        int count;
        lock (Gate)
        {
            _pending++;
            if (Environment.TickCount64 < _nextReport) return;
            _nextReport = Environment.TickCount64 + IntervalMilliseconds;
            count = _pending;
            _pending = 0;
        }
        QuicPunchLog.Info($"[NETWORK] {count} malformed packet(s) ignored. Last one: {where}, {ex.GetType().Name}: {ex.Message}");
    }
}
