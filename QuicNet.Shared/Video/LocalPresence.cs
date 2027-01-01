using System.Runtime.InteropServices;
using QuicPunch;

namespace QuicNet.Video;

/// <summary>Decides when what arrives from the keyboard and the mouse of this computer is a person who wants to use it.</summary>
internal sealed class LocalPresenceMeter
{
    // A bump on the desk moves the mouse a little. Whoever finds the monitors off shakes it.
    private const int Travel = 600;
    private const long WindowMs = 1000;
    private long _since = long.MinValue / 2;
    private int _travel;

    /// <summary>True for any key or button, and for a clear movement.</summary>
    internal bool Moved(int distance, long now)
    {
        if (now - _since > WindowMs) (_since, _travel) = (now, 0);
        return (_travel += Math.Min(distance, Travel)) >= Travel;
    }
}

/// <summary>
/// Listens to the devices connected to this computer, never to what a contact sends: Windows says which device each event
/// comes from, and an event made by a program has none. It only looks at whether there is input, not at what is typed, and
/// adds no delay to it. Nothing arrives from the lock screen or from an administrator confirmation.
/// </summary>
internal sealed class WindowsLocalPresence : IDisposable
{
    private const uint Sink = 0x100, RawInputMessage = 0xFF, Quit = 0x12;
    private const int HeaderSize = 24;
    private readonly Action _used;
    private readonly TaskCompletionSource<uint> _thread = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    private WindowsLocalPresence(Action used) => _used = used;

    /// <param name="used">Called for each sign of somebody, from a thread of its own. It has to return at once.</param>
    internal static IDisposable? Watch(Action used)
    {
        if (OperatingSystem.IsLinux()) return X11LocalPresence.Watch(used);
        // The layout of the events is the 64-bit one, the only one that is published.
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive || nint.Size != 8) return null;
        var presence = new WindowsLocalPresence(used);
        new Thread(presence.Run) { IsBackground = true, Name = "Local input" }.Start();
        return presence;
    }

    private void Run()
    {
        nint window = 0;
        try
        {
            // A window that is never shown, just to have where to receive them.
            window = CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0);
            // Mouse, keyboard, and the fingers and pens of the devices that do not behave as a mouse.
            var devices = new[] { (1, 2), (1, 6), (13, 2), (13, 4), (13, 5) }
                .Select(item => new Device { Page = (ushort)item.Item1, Usage = (ushort)item.Item2, Flags = Sink, Window = window }).ToArray();
            if (window == 0 || !RegisterRawInputDevices(devices, (uint)devices.Length, Marshal.SizeOf<Device>()))
                throw new InvalidOperationException($"error {Marshal.GetLastPInvokeError()}");
            _thread.TrySetResult(GetCurrentThreadId());
            var meter = new LocalPresenceMeter();
            var buffer = new byte[1024];
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                if (message.Id == RawInputMessage && Used(message.LParam, buffer, meter)) _used();
                DispatchMessage(ref message);
            }
        }
        catch (Exception ex) { QuicPunchLog.Info("[VIRTUAL SCREEN] The local input cannot be watched: " + ex.Message); }
        finally
        {
            _thread.TrySetResult(0);
            if (window != 0) DestroyWindow(window);
        }
    }

    private static bool Used(nint handle, byte[] buffer, LocalPresenceMeter meter)
    {
        uint size = (uint)buffer.Length;
        uint read = GetRawInputData(handle, 0x10000003, buffer, ref size, HeaderSize);
        // Larger than the buffer is a report of a digitizer: only its presence matters, but not whose it is.
        if (read is 0 or uint.MaxValue || read < HeaderSize || BitConverter.ToInt64(buffer, 8) == 0) return false;
        var data = buffer.AsSpan(HeaderSize, (int)read - HeaderSize);
        switch (BitConverter.ToUInt32(buffer, 0))
        {
            case 0 when data.Length >= 20: // RAWMOUSE
                if (BitConverter.ToUInt16(data[4..]) != 0) return true;
                int x = BitConverter.ToInt32(data[12..]), y = BitConverter.ToInt32(data[16..]);
                // A device with absolute positions, such as a tablet, does not say how far it went.
                int distance = (data[0] & 1) != 0 ? 60 : (int)Math.Min(int.MaxValue, Math.Abs((long)x) + Math.Abs((long)y));
                return distance != 0 && meter.Moved(distance, Environment.TickCount64);
            case 1 when data.Length >= 4: // RAWKEYBOARD
                return (data[2] & 1) == 0; // Going down
            case 2: // RAWHID: a finger or a pen sends many while it stays
                return meter.Moved(60, Environment.TickCount64);
            default: return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ = _thread.Task.ContinueWith(thread => { if (thread.Result != 0) PostThreadMessage(thread.Result, Quit, 0, 0); }, TaskScheduler.Default);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Device { public ushort Page, Usage; public uint Flags; public nint Window; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nint WParam, LParam; public uint Time; public int X, Y; public uint Private; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern nint CreateWindowEx(uint extended, string type, string? name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices([In] Device[] devices, uint count, int size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(nint input, uint command, [Out] byte[] data, ref uint size, int header);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint thread, uint message, nint wParam, nint lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
