using System.Runtime.InteropServices;

namespace QuicNet.Video;

// Turns the monitor of the virtual display driver on and off. Windows keeps its own arrangement of the monitors on disk and
// ours is applied without saving it, so going back is asking for the saved one: nothing is lost if QuicNet or Windows stop.
internal sealed class WindowsVirtualScreen : IVirtualScreenDriver
{
    private const uint AllPaths = 1, ActivePaths = 2, PathActive = 1, NoMode = 0xffffffff;
    private const uint Apply = 0x80, UseSupplied = 0x20, AllowChanges = 0x400, SaveToDatabase = 0x200, SavedArrangement = 0xf, Extend = 4;

    public string? Status => !OperatingSystem.IsWindows() || !Environment.UserInteractive ? null
        : Find() != null ? "ready" : WindowsVirtualScreenDriver.Available ? "missing" : null;

    public string Snapshot() => "";

    public Task<VirtualDeviceInstallResult> InstallAsync() => WindowsVirtualScreenDriver.InstallAsync();

    public string Show(ScreenShape shape)
    {
        if (Find() is not { } path) throw new InvalidOperationException("Windows no encuentra la pantalla virtual.");
        var offered = Offered(path);
        var wanted = shape.Closest(offered.Count > 0 ? offered : ScreenShape.Catalogue) ?? throw new InvalidOperationException("La pantalla virtual no admite esa forma.");
        path.Flags = PathActive;
        path.SourceMode = 0;
        path.TargetMode = NoMode;
        (path.Rotation, path.Scaling, path.RefreshNumerator, path.RefreshDenominator, path.ScanLines) = (1, 1, 60, 1, 1);
        var mode = new Mode { Type = 1, Id = path.SourceId, Adapter = path.SourceAdapter, Width = (uint)wanted.Width, Height = (uint)wanted.Height, PixelFormat = 4 };
        int result = SetDisplayConfig(1, [path], 1, [mode], Apply | UseSupplied | AllowChanges);
        if (result != 0) throw new InvalidOperationException($"Windows no ha podido activar la pantalla virtual (error {result}).");
        for (int attempt = 0; attempt < 40; attempt++)
        {
            // Windows announces the new screen a little after accepting it.
            if (ScreenCaptureInventory.Displays() is [var display] && display.Width == wanted.Width && display.Height == wanted.Height)
                return "display:" + display.Id;
            Thread.Sleep(50);
        }
        throw new InvalidOperationException("Windows no ha dado a la pantalla virtual la forma pedida.");
    }

    public void Restore(string snapshot)
    {
        int result = SetDisplayConfig(0, null, 0, null, Apply | SavedArrangement);
        // Another monitor may have been connected or turned off meanwhile, and Windows has nothing saved for the ones that are
        // there now. Any monitor is better than none, so all of them are turned on.
        if (result != 0 || !Query(ActivePaths).Paths.Any(path => !IsVirtual(path)))
        {
            int extended = SetDisplayConfig(0, null, 0, null, Apply | Extend);
            if (result != 0 && extended != 0) throw new InvalidOperationException($"Windows no ha podido recuperar los monitores (error {result}).");
        }
        Detach();
    }

    /// <summary>A new monitor extends the desktop by itself. This one must only be on when somebody uses it.</summary>
    internal static void Detach()
    {
        var (paths, modes) = Query(ActivePaths);
        var real = paths.Where(path => !IsVirtual(path)).ToArray();
        // Without another monitor, for example in a computer without any, it is the only screen there is.
        if (real.Length == 0 || real.Length == paths.Length) return;
        SetDisplayConfig((uint)real.Length, real, (uint)modes.Length, modes, Apply | UseSupplied | AllowChanges | SaveToDatabase);
    }

    // The same driver may come from another program, with other sizes.
    private static HashSet<ScreenShape> Offered(DisplayPath path)
    {
        var shapes = new HashSet<ScreenShape>();
        var source = new SourceName { Type = 1, Size = Marshal.SizeOf<SourceName>(), Adapter = path.SourceAdapter, Id = path.SourceId };
        if (DisplayConfigGetDeviceInfo(ref source) != 0) return shapes;
        var mode = new DeviceMode { Size = (ushort)Marshal.SizeOf<DeviceMode>() };
        for (uint index = 0; index < 4096 && EnumDisplaySettingsEx(source.Name, index, ref mode, 0); index++)
            shapes.Add(new((int)mode.Width, (int)mode.Height));
        return shapes;
    }

    private static DisplayPath? Find()
    {
        foreach (var path in Query(AllPaths).Paths)
            if (path.TargetAvailable != 0 && IsVirtual(path)) return path;
        return null;
    }

    private static bool IsVirtual(DisplayPath path)
    {
        var target = new TargetName { Type = 2, Size = Marshal.SizeOf<TargetName>(), Adapter = path.TargetAdapter, Id = path.TargetId };
        return DisplayConfigGetDeviceInfo(ref target) == 0 && target.DevicePath.StartsWith(@"\\?\DISPLAY#MTT", StringComparison.OrdinalIgnoreCase);
    }

    private static (DisplayPath[] Paths, Mode[] Modes) Query(uint kind)
    {
        if (!OperatingSystem.IsWindows()) return ([], []);
        // The screens may change between both calls.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(kind, out uint pathCount, out uint modeCount) != 0) break;
            var paths = new DisplayPath[pathCount];
            var modes = new Mode[modeCount];
            int result = QueryDisplayConfig(kind, ref pathCount, paths, ref modeCount, modes, 0);
            if (result == 0) return (paths[..(int)pathCount], modes[..(int)modeCount]);
            if (result != 122) break; // ERROR_INSUFFICIENT_BUFFER
        }
        return ([], []);
    }

    [StructLayout(LayoutKind.Sequential)] private record struct Luid(uint Low, int High);

    // DISPLAYCONFIG_PATH_INFO
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayPath
    {
        public Luid SourceAdapter;
        public uint SourceId, SourceMode, SourceStatus;
        public Luid TargetAdapter;
        public uint TargetId, TargetMode;
        public int Technology, Rotation, Scaling;
        public uint RefreshNumerator, RefreshDenominator;
        public int ScanLines, TargetAvailable;
        public uint TargetStatus, Flags;
    }

    // DISPLAYCONFIG_MODE_INFO with the fields of a source mode. The rest are only carried back to Windows.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct Mode
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid Adapter;
        [FieldOffset(16)] public uint Width;
        [FieldOffset(20)] public uint Height;
        [FieldOffset(24)] public int PixelFormat;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
        [FieldOffset(36)] public int Rest0;
        [FieldOffset(40)] public long Rest1;
        [FieldOffset(48)] public long Rest2;
        [FieldOffset(56)] public long Rest3;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public int Type, Size;
        public Luid Adapter;
        public uint Id, Flags;
        public int Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public int Type, Size;
        public Luid Adapter;
        public uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    // DEVMODEW, with only the fields that matter here.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DeviceMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(172)] public uint Width;
        [FieldOffset(176)] public uint Height;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DisplayConfigGetDeviceInfo(ref SourceName request);
    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsExW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsEx(string device, uint index, ref DeviceMode mode, uint flags);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths,
        ref uint modeCount, [Out] Mode[] modes, nint topology);
    [DllImport("user32.dll")] private static extern int SetDisplayConfig(uint pathCount, [In] DisplayPath[]? paths, uint modeCount, [In] Mode[]? modes, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DisplayConfigGetDeviceInfo(ref TargetName request);
}
