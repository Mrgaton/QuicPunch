// The same on an X11 desktop, the only one of Linux with the screen made for a contact. The server also says which device
// each event comes from, and what a contact sends goes through its XTEST devices.
using System.Runtime.InteropServices;
using QuicPunch;

namespace QuicNet.Video;

internal sealed class X11LocalPresence : IDisposable
{
    private const int RawKeyPress = 13, RawButtonPress = 15, RawMotion = 17, RawTouchBegin = 22, GenericEvent = 35, AllMasterDevices = 1;
    private readonly Action _used;
    private volatile bool _stopped;

    private X11LocalPresence(Action used) => _used = used;

    internal static IDisposable? Watch(Action used)
    {
        if (!X11RemoteInput.IsSession || nint.Size != 8) return null;
        var presence = new X11LocalPresence(used);
        new Thread(presence.Run) { IsBackground = true, Name = "Local input" }.Start();
        return presence;
    }

    /// <summary>The devices of programs, with the number the server gives them.</summary>
    internal static bool IsVirtual(string device) => device.Contains("XTEST", StringComparison.Ordinal);

    private void Run()
    {
        nint display = 0;
        try
        {
            display = XOpenDisplay(0);
            int major = 2, minor = 2;
            if (display == 0 || XQueryExtension(display, "XInputExtension", out int extension, out _, out _) == 0 || XIQueryVersion(display, ref major, ref minor) != 0)
                throw new InvalidOperationException("the server has no XInput 2");
            byte[] mask = new byte[3];
            foreach (int type in new[] { RawKeyPress, RawButtonPress, RawMotion, RawTouchBegin }) mask[type >> 3] |= (byte)(1 << (type & 7));
            var pinned = GCHandle.Alloc(mask, GCHandleType.Pinned);
            try
            {
                var selection = new EventMask { Device = AllMasterDevices, Length = mask.Length, Mask = pinned.AddrOfPinnedObject() };
                XISelectEvents(display, XDefaultRootWindow(display), ref selection, 1);
            }
            finally { pinned.Free(); }
            XFlush(display);

            var meter = new LocalPresenceMeter();
            var devices = new Dictionary<int, bool>();
            var wait = new PollEntry { File = XConnectionNumber(display), Events = 1 };
            var message = new byte[192]; // XEvent
            while (!_stopped)
            {
                if (XPending(display) == 0) { poll(ref wait, 1, 200); continue; }
                XNextEvent(display, message);
                if (BitConverter.ToInt32(message, 0) != GenericEvent || BitConverter.ToInt32(message, 32) != extension) continue;
                if (XGetEventData(display, message) == 0) continue;
                try
                {
                    int type = BitConverter.ToInt32(message, 36);
                    nint data = (nint)BitConverter.ToInt64(message, 48);
                    int source = Marshal.ReadInt32(data, 52);
                    // A device that has just been plugged in is not in the list yet.
                    if (!devices.TryGetValue(source, out bool isVirtual))
                    {
                        ReadDevices(display, devices);
                        devices.TryGetValue(source, out isVirtual);
                    }
                    if (isVirtual) continue;
                    if (type != RawMotion || meter.Moved(Distance(data), Environment.TickCount64)) _used();
                }
                finally { XFreeEventData(display, message); }
            }
        }
        catch (Exception ex) { QuicPunchLog.Info("[VIRTUAL SCREEN] The local input cannot be watched: " + ex.Message); }
        finally { if (display != 0) XCloseDisplay(display); }
    }

    // How far the event moved, without the acceleration of the desktop. Only the first two axes are the pointer; the rest are wheels.
    private static int Distance(nint data)
    {
        int length = Marshal.ReadInt32(data, 64);
        nint mask = Marshal.ReadIntPtr(data, 72), values = Marshal.ReadIntPtr(data, 88);
        if (length == 0 || mask == 0 || values == 0) return 0;
        int axes = Marshal.ReadByte(mask) & 3;
        double distance = 0;
        for (int i = 0; i < int.PopCount(axes); i++) distance += Math.Abs(BitConverter.Int64BitsToDouble(Marshal.ReadInt64(values, i * 8)));
        // A tablet reports where it is, not how far it went.
        return double.IsFinite(distance) ? (int)Math.Min(distance, 60) : 0;
    }

    private static void ReadDevices(nint display, Dictionary<int, bool> devices)
    {
        nint list = XIQueryDevice(display, 0, out int count);
        if (list == 0) return;
        for (int i = 0; i < count; i++)
            devices[Marshal.ReadInt32(list, i * 40)] = IsVirtual(Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(list, i * 40 + 8)) ?? "");
        XIFreeDeviceInfo(list);
    }

    public void Dispose() => _stopped = true;

    [StructLayout(LayoutKind.Sequential)] private struct EventMask { public int Device, Length; public nint Mask; }
    [StructLayout(LayoutKind.Sequential)] private struct PollEntry { public int File; public short Events, Returned; }

    [DllImport("libc.so.6")] private static extern int poll(ref PollEntry entries, nuint count, int milliseconds);
    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern int XConnectionNumber(nint display);
    [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] private static extern int XFlush(nint display);
    [DllImport("libX11.so.6")] private static extern int XPending(nint display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(nint display, [Out] byte[] message);
    [DllImport("libX11.so.6")] private static extern int XGetEventData(nint display, [In, Out] byte[] message);
    [DllImport("libX11.so.6")] private static extern void XFreeEventData(nint display, [In, Out] byte[] message);
    [DllImport("libX11.so.6")] private static extern int XQueryExtension(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, out int opcode, out int events, out int errors);
    [DllImport("libXi.so.6")] private static extern int XIQueryVersion(nint display, ref int major, ref int minor);
    [DllImport("libXi.so.6")] private static extern int XISelectEvents(nint display, nuint window, ref EventMask masks, int count);
    [DllImport("libXi.so.6")] private static extern nint XIQueryDevice(nint display, int device, out int count);
    [DllImport("libXi.so.6")] private static extern void XIFreeDeviceInfo(nint devices);
}
