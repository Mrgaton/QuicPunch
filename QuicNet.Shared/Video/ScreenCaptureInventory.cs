using System.Runtime.InteropServices;

namespace QuicNet.Video;

internal sealed record CaptureDisplay(string Id, string Name, int Width, int Height, int RefreshRate, int X, int Y, bool Primary = false);
internal sealed record CaptureWindow(long Handle, string Title, int Width, int Height);

// Read the active modes, not the list of modes a display could potentially use.
internal static class ScreenCaptureInventory
{
    public static int GraphicsAdapterCount()
    {
        var adapters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (OperatingSystem.IsWindows())
        {
            for (uint index = 0; index < 32; index++)
            {
                var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(null, index, ref device, 0)) break;
                // Several monitors on one adapter must not count as several GPUs.
                if ((device.Flags & 8) == 0 && device.DeviceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(device.DeviceKey))
                    adapters.Add(device.DeviceKey);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (string card in Directory.EnumerateDirectories("/sys/class/drm", "card*"))
                    if (int.TryParse(Path.GetFileName(card).AsSpan(4), out _) && Directory.ResolveLinkTarget(Path.Combine(card, "device"), true) is { } device)
                        adapters.Add(device.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return adapters.Count;
    }
    public static IReadOnlyList<CaptureDisplay> Displays()
    {
        if (X11RemoteInput.IsSession) return X11RemoteInput.Displays();
        var displays = new List<CaptureDisplay>();
        if (!OperatingSystem.IsWindows()) return displays;
        for (uint index = 0; index < 32; index++)
        {
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, index, ref device, 0)) break;
            if ((device.Flags & 1) == 0 || (device.Flags & 8) != 0) continue;
            var mode = new DisplayMode { Size = 220 };
            if (!EnumDisplaySettings(device.Name, -1, ref mode) || mode.Width <= 0 || mode.Height <= 0) continue;
            displays.Add(new(device.Name, device.Description, mode.Width, mode.Height,
                mode.Frequency > 1 ? mode.Frequency : 0, mode.X, mode.Y, (device.Flags & 4) != 0));
        }
        return displays;
    }

    /// <summary>The rate of the monitor that holds most of a window, or 0 when Windows does not say.</summary>
    internal static int RefreshRateAt(nint window)
    {
        var info = new MonitorName { Size = Marshal.SizeOf<MonitorName>() };
        var mode = new DisplayMode { Size = 220 };
        return GetMonitorInfo(MonitorFromWindow(window, 2), ref info) && EnumDisplaySettings(info.Device, -1, ref mode) && mode.Frequency > 1 ? mode.Frequency : 0;
    }

    // FFmpeg's ddagrab enumerates outputs on the default D3D11 adapter. Match
    // the selected Win32 display by device name and bounds, not by list order.
    internal static unsafe int? DxgiOutputIndex(CaptureDisplay display)
    {
        if (!OperatingSystem.IsWindows()) return null;
        Guid factoryId = new("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        if (CreateDXGIFactory1(in factoryId, out nint factory) < 0) return null;
        nint adapter = 0;
        nint previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            // EnumAdapters, EnumOutputs and GetDesc are the first methods of
            // their respective interfaces after the seven IDXGIObject slots.
            var enumAdapters = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)factory)[7];
            if (enumAdapters(factory, 0, &adapter) < 0) return null;
            var enumOutputs = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)adapter)[7];
            for (uint index = 0; ; index++)
            {
                nint output;
                if (enumOutputs(adapter, index, &output) < 0) return null;
                try
                {
                    var getDesc = (delegate* unmanaged[Stdcall]<nint, DxgiOutputDescription*, int>)(*(nint**)output)[7];
                    DxgiOutputDescription description;
                    if (getDesc(output, &description) >= 0 && description.AttachedToDesktop != 0 && description.Rotation == 1 &&
                        string.Equals(new string(description.DeviceName), display.Id, StringComparison.OrdinalIgnoreCase) &&
                        description.Bounds.Left == display.X && description.Bounds.Top == display.Y &&
                        description.Bounds.Right == display.X + display.Width && description.Bounds.Bottom == display.Y + display.Height)
                        return (int)index;
                }
                finally { Marshal.Release(output); }
            }
        }
        finally
        {
            if (adapter != 0) Marshal.Release(adapter);
            Marshal.Release(factory);
            if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    public static (int Width, int Height) WindowSize(IntPtr window)
    {
        if (!OperatingSystem.IsWindows()) return (0, 0);
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            return GetClientRect(window, out var rect)
                ? (Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top)) : (0, 0);
        }
        finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
    }

    public static IReadOnlyList<CaptureWindow> Windows()
    {
        var result = new List<CaptureWindow>();
        if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()) return X11Windows.List();
        if (!OperatingSystem.IsWindows()) return result;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            int length = GetWindowTextLength(hwnd);
            if (length < 1 || length > 4096) return true;
            var title = new System.Text.StringBuilder(length + 1);
            GetWindowText(hwnd, title, title.Capacity);
            var size = WindowSize(hwnd);
            if (size.Width > 0 && size.Height > 0)
                result.Add(new(hwnd.ToInt64(), title.ToString(), size.Width, size.Height));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")] private static extern int GetWindowTextLength(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, System.Text.StringBuilder title, int count);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint fallback);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorName info);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorName
    {
        public int Size;
        private readonly int _left, _top, _right, _bottom, _workLeft, _workTop, _workRight, _workBottom;
        private readonly uint _flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    // DEVMODEW's display union and active mode fields; no driver-private data.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(76)] public int X;
        [FieldOffset(80)] public int Y;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
        [FieldOffset(184)] public int Frequency;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiOutputDescription
    {
        public fixed char DeviceName[32];
        public Rect Bounds;
        public int AttachedToDesktop;
        public int Rotation;
        public nint Monitor;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid interfaceId, out nint factory);

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice result, uint flags);
    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string device, int mode, ref DisplayMode result);
    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out Rect rect);
}
