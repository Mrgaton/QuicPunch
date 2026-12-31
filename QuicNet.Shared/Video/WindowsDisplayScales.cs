using System.Runtime.InteropServices;

namespace QuicNet.Video;

// Scale of each screen, changed at once as the Settings app does. Windows documents neither request: -3 reads the scale and
// -4 sets it, both counted in steps from the recommended one. If a version drops them the calls fail and nothing is offered.
internal sealed class WindowsDisplayScales : IDisplayScales
{
    private const int SourceName = 1, TargetName = 2, ReadScale = -3, SetScale = -4;
    private const uint ActivePaths = 2;

    public IReadOnlyList<string> Find(string source)
    {
        // Mirrored screens share one source, and with it the scale.
        var found = new Dictionary<(Luid, uint), string>();
        foreach (var path in Paths())
        {
            var name = new SourceDeviceName { Header = new(SourceName, Marshal.SizeOf<SourceDeviceName>(), path.SourceAdapter, path.SourceId) };
            if (source != "desktop" && (DisplayConfigGetDeviceInfo(ref name) != 0 || source != "display:" + name.Name)) continue;
            if (Identify(path) is { } id) found.TryAdd((path.SourceAdapter, path.SourceId), id);
        }
        return [.. found.Values];
    }

    public DisplayScaleState? Read(string id) => Locate(id) is { } path && Scale(path) is { } scale
        ? new(scale.Current - scale.Minimum, scale.Maximum - scale.Minimum) : null;

    public bool Set(string id, int step)
    {
        if (Locate(id) is not { } path || Scale(path) is not { } scale) return false;
        var request = new ScaleRequest { Header = new(SetScale, Marshal.SizeOf<ScaleRequest>(), path.SourceAdapter, path.SourceId), Steps = step + scale.Minimum };
        return request.Steps >= scale.Minimum && request.Steps <= scale.Maximum && DisplayConfigSetDeviceInfo(ref request) == 0;
    }

    private static DisplayPath? Locate(string id)
    {
        foreach (var path in Paths())
            if (string.Equals(Identify(path), id, StringComparison.OrdinalIgnoreCase)) return path;
        return null;
    }

    private static string? Identify(DisplayPath path)
    {
        var target = new TargetDeviceName { Header = new(TargetName, Marshal.SizeOf<TargetDeviceName>(), path.TargetAdapter, path.TargetId) };
        return DisplayConfigGetDeviceInfo(ref target) == 0 && target.DevicePath is { Length: > 0 } id ? id : null;
    }

    private static ScaleReply? Scale(DisplayPath path)
    {
        var reply = new ScaleReply { Header = new(ReadScale, Marshal.SizeOf<ScaleReply>(), path.SourceAdapter, path.SourceId) };
        return DisplayConfigGetDeviceInfo(ref reply) == 0 && reply.Minimum <= reply.Current && reply.Current <= reply.Maximum &&
            reply.Maximum - reply.Minimum < DisplayScaleGuard.Percents.Length ? reply : null;
    }

    private static DisplayPath[] Paths()
    {
        if (!OperatingSystem.IsWindows()) return [];
        // The screens may change between both calls.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(ActivePaths, out uint pathCount, out uint modeCount) != 0) return [];
            var paths = new DisplayPath[pathCount];
            var modes = new DisplayModeInfo[modeCount];
            int result = QueryDisplayConfig(ActivePaths, ref pathCount, paths, ref modeCount, modes, 0);
            if (result == 0) return paths[..(int)pathCount];
            if (result != 122) return []; // ERROR_INSUFFICIENT_BUFFER
        }
        return [];
    }

    [StructLayout(LayoutKind.Sequential)] private record struct Luid(uint Low, int High);
    [StructLayout(LayoutKind.Sequential)] private record struct InfoHeader(int Type, int Size, Luid Adapter, uint Id);
    [StructLayout(LayoutKind.Sequential)] private struct ScaleReply { public InfoHeader Header; public int Minimum, Current, Maximum; }
    [StructLayout(LayoutKind.Sequential)] private struct ScaleRequest { public InfoHeader Header; public int Steps; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceName
    {
        public InfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetDeviceName
    {
        public InfoHeader Header;
        public uint Flags;
        public int OutputTechnology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    // DISPLAYCONFIG_PATH_INFO and DISPLAYCONFIG_MODE_INFO: only what identifies each screen.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct DisplayPath
    {
        [FieldOffset(0)] public Luid SourceAdapter;
        [FieldOffset(8)] public uint SourceId;
        [FieldOffset(20)] public Luid TargetAdapter;
        [FieldOffset(28)] public uint TargetId;
    }
    [StructLayout(LayoutKind.Explicit, Size = 64)] private struct DisplayModeInfo { [FieldOffset(0)] public int Type; }

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths,
        ref uint modeCount, [Out] DisplayModeInfo[] modes, nint topology);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName request);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref ScaleReply request);
    [DllImport("user32.dll")] private static extern int DisplayConfigSetDeviceInfo(ref ScaleRequest request);
}
