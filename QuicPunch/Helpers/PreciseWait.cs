using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QuicPunch.Helpers;

/// <summary>
/// Waits for a signal or a deadline without the 15.6 ms steps of ordinary Windows timers, which are almost a whole frame
/// at 60 FPS. Belongs to one thread. Other systems already wait in steps of a millisecond or less.
/// </summary>
internal sealed class PreciseWait : IDisposable
{
    private sealed class TimerHandle : WaitHandle
    {
        public TimerHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    private readonly TimerHandle? _timer;
    private readonly WaitHandle[] _waits = new WaitHandle[2];

    public PreciseWait()
    {
        if (!OperatingSystem.IsWindows()) return;
        const uint highResolution = 2, modifyAndSynchronize = 0x00100002;
        var handle = CreateWaitableTimerEx(IntPtr.Zero, IntPtr.Zero, highResolution, modifyAndSynchronize);
        if (handle.IsInvalid) handle.Dispose(); // Older than Windows 10 1803.
        else _waits[1] = _timer = new(handle);
    }

    /// <returns>True when <paramref name="signal"/> ended the wait.</returns>
    public bool Wait(WaitHandle signal, double milliseconds)
    {
        if (milliseconds <= 0) return signal.WaitOne(0);
        long due = -Math.Max(1, (long)(milliseconds * TimeSpan.TicksPerMillisecond));
        // Longer waits gain nothing from the precise timer.
        if (_timer == null || milliseconds > 1000 || !SetWaitableTimer(_timer.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            return signal.WaitOne((int)Math.Min(int.MaxValue, Math.Ceiling(milliseconds)));
        _waits[0] = signal;
        return WaitHandle.WaitAny(_waits) == 0;
    }

    public void Dispose() => _timer?.Dispose();

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", ExactSpelling = true, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, IntPtr name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr callback, IntPtr state, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
