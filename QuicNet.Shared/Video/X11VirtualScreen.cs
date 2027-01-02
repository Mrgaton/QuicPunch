using System.Globalization;
using System.Runtime.InteropServices;

namespace QuicNet.Video;

// The same screen in an X11 desktop, where no driver is needed: the server draws a desktop of any size and shrinks it to
// fit the main monitor, as "xrandr --scale-from" does. The other monitors are off meanwhile. The changes only live in the
// X server, which has no saved arrangement to go back to, so the snapshot carries everything.
internal sealed class X11VirtualScreen : IVirtualScreenDriver
{
    private const int One = 1 << 16; // XFixed
    private static readonly object Gate = new();
    private static bool _failed;

    public string? Status
    {
        get
        {
            if (!X11RemoteInput.IsSession) return null;
            try
            {
                return Use((display, root, resources) =>
                {
                    if (Active(display, resources).FirstOrDefault() is not { } crtc) return null;
                    // Virtual X servers reject any scaling. Asking for the one it already has changes nothing.
                    XRRSetCrtcTransform(display, crtc.Id, crtc.Transform, crtc.Filter, 0, 0);
                    XSync(display, 0);
                    return _failed ? null : "ready";
                });
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException) { return null; }
        }
    }

    private sealed record Crtc(nuint Id, int X, int Y, nuint Mode, ushort Rotation, nuint[] Outputs, int[] Transform, string Filter);
    private readonly record struct Size(int Width, int Height, int MmWidth, int MmHeight);

    public string Snapshot() => Use((display, _, resources) =>
    {
        int screen = XDefaultScreen(display);
        return Format(new(XDisplayWidth(display, screen), XDisplayHeight(display, screen), XDisplayWidthMM(display, screen), XDisplayHeightMM(display, screen)),
            Active(display, resources));
    });

    public string Show(ScreenShape shape) => Use((display, root, resources) =>
    {
        var active = Active(display, resources);
        nuint primary = XRRGetOutputPrimary(display, root);
        var main = active.FirstOrDefault(crtc => crtc.Outputs.Contains(primary)) ?? active.FirstOrDefault()
            ?? throw new InvalidOperationException("No hay ningún monitor encendido en ese equipo.");
        var mode = Modes(resources).First(item => item.Id == main.Mode);
        // A monitor on its side swaps its measures before the picture is scaled.
        bool turned = (main.Rotation & 0b1010) != 0;
        double width = turned ? mode.Height : mode.Width, height = turned ? mode.Width : mode.Height;
        int[] transform = [(int)Math.Round(shape.Width / width * One), 0, 0, 0, (int)Math.Round(shape.Height / height * One), 0, 0, 0, One];
        Arrange(display, root, resources, new(shape.Width, shape.Height, (int)(shape.Width * 25.4 / 96), (int)(shape.Height * 25.4 / 96)),
            [main with { X = 0, Y = 0, Transform = transform, Filter = "bilinear" }]);
        return "desktop";
    });

    public void Restore(string snapshot)
    {
        var (size, crtcs) = Parse(snapshot);
        Use((display, root, resources) =>
        {
            Arrange(display, root, resources, size, crtcs);
            return true;
        });
    }

    /// <summary>Pictures per second of each output that is on. XRandR only gives a clock and the size of the whole signal.</summary>
    internal static Dictionary<nuint, int> RefreshRates()
    {
        try
        {
            return Use((display, _, resources) =>
            {
                var modes = Modes(resources).ToDictionary(mode => mode.Id, mode => Rate(mode.DotClock, mode.HTotal, mode.VTotal, mode.Flags));
                return Active(display, resources).SelectMany(crtc => crtc.Outputs.Select(output => (output, rate: modes.GetValueOrDefault(crtc.Mode))))
                    .DistinctBy(item => item.output).ToDictionary(item => item.output, item => item.rate);
            });
        }
        catch (InvalidOperationException) { return []; }
    }

    internal static int Rate(nuint clock, uint width, uint height, nuint flags)
    {
        const nuint Interlaced = 0x10, DoubleScan = 0x20;
        if (width == 0 || height == 0) return 0;
        double rate = clock / ((double)width * height) * ((flags & Interlaced) != 0 ? 2 : 1) / ((flags & DoubleScan) != 0 ? 2 : 1);
        return rate is > 1 and < 1000 ? (int)Math.Round(rate) : 0;
    }

    private static void Arrange(nint display, nuint root, nint resources, Size size, IReadOnlyList<Crtc> crtcs)
    {
        XGrabServer(display); // The desktop only sees the final arrangement.
        try
        {
            // The desktop cannot be smaller than what a monitor is showing, so they stop first.
            foreach (var crtc in Active(display, resources)) XRRSetCrtcConfig(display, resources, crtc.Id, 0, 0, 0, 0, 1, null, 0);
            XRRSetScreenSize(display, root, size.Width, size.Height, Math.Max(1, size.MmWidth), Math.Max(1, size.MmHeight));
            foreach (var crtc in crtcs)
            {
                var (transform, filter) = Transform(display, crtc.Id);
                if (!transform.AsSpan().SequenceEqual(crtc.Transform) || filter != crtc.Filter)
                    XRRSetCrtcTransform(display, crtc.Id, crtc.Transform, crtc.Filter, 0, 0);
                if (XRRSetCrtcConfig(display, resources, crtc.Id, 0, crtc.X, crtc.Y, crtc.Mode, crtc.Rotation, crtc.Outputs, crtc.Outputs.Length) != 0) _failed = true;
            }
        }
        finally
        {
            XUngrabServer(display);
            XSync(display, 0);
        }
        if (_failed) throw new InvalidOperationException("El servidor gráfico no ha aceptado la nueva pantalla.");
    }

    private static T Use<T>(Func<nint, nuint, nint, T> action)
    {
        lock (Gate)
        {
            nint display = XOpenDisplay(0);
            if (display == 0) throw new InvalidOperationException("No hay un escritorio X11.");
            nint resources = 0, previous = 0;
            try
            {
                if (XRRQueryVersion(display, out int major, out int minor) == 0 || major < 1 || major == 1 && minor < 3)
                    throw new InvalidOperationException("El servidor gráfico es demasiado antiguo.");
                _failed = false;
                // Without this Xlib ends the whole program at the first request that the server rejects.
                unsafe { previous = XSetErrorHandler((nint)(delegate* unmanaged<nint, nint, int>)&OnError); }
                nuint root = XDefaultRootWindow(display);
                resources = XRRGetScreenResourcesCurrent(display, root);
                if (resources == 0) throw new InvalidOperationException("El servidor gráfico no informa de sus monitores.");
                return action(display, root, resources);
            }
            finally
            {
                if (resources != 0) XRRFreeScreenResources(resources);
                XSync(display, 0);
                if (previous != 0) XSetErrorHandler(previous);
                XCloseDisplay(display);
            }
        }
    }

    [UnmanagedCallersOnly]
    private static int OnError(nint display, nint error) { _failed = true; return 0; }

    private static List<Crtc> Active(nint display, nint resources)
    {
        var info = Marshal.PtrToStructure<Resources>(resources);
        var found = new List<Crtc>();
        for (int index = 0; index < info.CrtcCount; index++)
        {
            nuint id = (nuint)Marshal.ReadIntPtr(info.Crtcs, index * nint.Size);
            nint pointer = XRRGetCrtcInfo(display, resources, id);
            if (pointer == 0) continue;
            try
            {
                var crtc = Marshal.PtrToStructure<CrtcInfo>(pointer);
                if (crtc.Mode == 0 || crtc.OutputCount == 0) continue;
                var outputs = new nuint[crtc.OutputCount];
                for (int output = 0; output < outputs.Length; output++) outputs[output] = (nuint)Marshal.ReadIntPtr(crtc.Outputs, output * nint.Size);
                var (transform, filter) = Transform(display, id);
                found.Add(new(id, crtc.X, crtc.Y, crtc.Mode, crtc.Rotation, outputs, transform, filter));
            }
            finally { XRRFreeCrtcInfo(pointer); }
        }
        return found;
    }

    private static (int[] Values, string Filter) Transform(nint display, nuint crtc)
    {
        int[] values = [One, 0, 0, 0, One, 0, 0, 0, One];
        string filter = "";
        if (XRRGetCrtcTransform(display, crtc, out nint pointer) != 0 && pointer != 0)
        {
            var attributes = Marshal.PtrToStructure<TransformAttributes>(pointer);
            Marshal.Copy(pointer + (int)Marshal.OffsetOf<TransformAttributes>(nameof(TransformAttributes.Current)), values, 0, 9);
            filter = Marshal.PtrToStringUTF8(attributes.CurrentFilter) ?? "";
            XFree(pointer);
        }
        return (values, filter);
    }

    private static IEnumerable<ModeInfo> Modes(nint resources)
    {
        var info = Marshal.PtrToStructure<Resources>(resources);
        for (int index = 0; index < info.ModeCount; index++)
            yield return Marshal.PtrToStructure<ModeInfo>(info.Modes + index * Marshal.SizeOf<ModeInfo>());
    }

    // One line: it goes through the pipe of the guard.
    private static string Format(Size size, IEnumerable<Crtc> crtcs) => string.Join('|', crtcs.Select(crtc => string.Join(' ',
        new[] { crtc.Id.ToString(CultureInfo.InvariantCulture), Number(crtc.X), Number(crtc.Y), crtc.Mode.ToString(CultureInfo.InvariantCulture),
            Number(crtc.Rotation), string.Join(',', crtc.Outputs), string.Join(',', crtc.Transform.Select(Number)), crtc.Filter }))
        .Prepend($"{Number(size.Width)} {Number(size.Height)} {Number(size.MmWidth)} {Number(size.MmHeight)}"));
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static (Size Size, List<Crtc> Crtcs) Parse(string snapshot)
    {
        var parts = snapshot.Split('|');
        int[] size = Numbers(parts[0], ' ');
        return (new(size[0], size[1], size[2], size[3]), [.. parts.Skip(1).Select(part =>
        {
            var fields = part.Split(' ', 8);
            return new Crtc(nuint.Parse(fields[0], CultureInfo.InvariantCulture), int.Parse(fields[1], CultureInfo.InvariantCulture),
                int.Parse(fields[2], CultureInfo.InvariantCulture), nuint.Parse(fields[3], CultureInfo.InvariantCulture),
                ushort.Parse(fields[4], CultureInfo.InvariantCulture), Array.ConvertAll(fields[5].Split(','), id => nuint.Parse(id, CultureInfo.InvariantCulture)),
                Numbers(fields[6], ','), fields[7]);
        })]);
    }

    private static int[] Numbers(string text, char separator) => Array.ConvertAll(text.Split(separator), value => int.Parse(value, CultureInfo.InvariantCulture));

    /// <summary>The snapshot after being read and written again, for the tests.</summary>
    internal static string Normalize(string snapshot) { var (size, crtcs) = Parse(snapshot); return Format(size, crtcs); }

    [StructLayout(LayoutKind.Sequential)]
    private struct Resources
    {
        public nuint Time, ConfigTime;
        public int CrtcCount;
        public nint Crtcs;
        public int OutputCount;
        public nint Outputs;
        public int ModeCount;
        public nint Modes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModeInfo
    {
        public nuint Id;
        public uint Width, Height;
        public nuint DotClock;
        public uint HSyncStart, HSyncEnd, HTotal, HSkew, VSyncStart, VSyncEnd, VTotal;
        public nint Name;
        public uint NameLength;
        public nuint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CrtcInfo
    {
        public nuint Time;
        public int X, Y;
        public uint Width, Height;
        public nuint Mode;
        public ushort Rotation;
        public int OutputCount;
        public nint Outputs;
        public ushort Rotations;
        public int PossibleCount;
        public nint Possible;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Matrix { public int A, B, C, D, E, F, G, H, I; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TransformAttributes
    {
        public Matrix Pending;
        public nint PendingFilter;
        public int PendingCount;
        public nint PendingValues;
        public Matrix Current;
        public nint CurrentFilter;
        public int CurrentCount;
        public nint CurrentValues;
    }

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern int XDefaultScreen(nint display);
    [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] private static extern int XDisplayWidth(nint display, int screen);
    [DllImport("libX11.so.6")] private static extern int XDisplayHeight(nint display, int screen);
    [DllImport("libX11.so.6")] private static extern int XDisplayWidthMM(nint display, int screen);
    [DllImport("libX11.so.6")] private static extern int XDisplayHeightMM(nint display, int screen);
    [DllImport("libX11.so.6")] private static extern int XGrabServer(nint display);
    [DllImport("libX11.so.6")] private static extern int XUngrabServer(nint display);
    [DllImport("libX11.so.6")] private static extern int XSync(nint display, int discard);
    [DllImport("libX11.so.6")] private static extern int XFree(nint data);
    [DllImport("libX11.so.6")] private static extern nint XSetErrorHandler(nint handler);
    [DllImport("libXrandr.so.2")] private static extern int XRRQueryVersion(nint display, out int major, out int minor);
    [DllImport("libXrandr.so.2")] private static extern nint XRRGetScreenResourcesCurrent(nint display, nuint root);
    [DllImport("libXrandr.so.2")] private static extern void XRRFreeScreenResources(nint resources);
    [DllImport("libXrandr.so.2")] private static extern nuint XRRGetOutputPrimary(nint display, nuint root);
    [DllImport("libXrandr.so.2")] private static extern nint XRRGetCrtcInfo(nint display, nint resources, nuint crtc);
    [DllImport("libXrandr.so.2")] private static extern void XRRFreeCrtcInfo(nint info);
    [DllImport("libXrandr.so.2")] private static extern int XRRGetCrtcTransform(nint display, nuint crtc, out nint attributes);
    [DllImport("libXrandr.so.2", CharSet = CharSet.Ansi)] private static extern void XRRSetCrtcTransform(nint display, nuint crtc, [In] int[] transform,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filter, nint values, int count);
    [DllImport("libXrandr.so.2")] private static extern int XRRSetCrtcConfig(nint display, nint resources, nuint crtc, nuint time, int x, int y,
        nuint mode, ushort rotation, [In] nuint[]? outputs, int count);
    [DllImport("libXrandr.so.2")] private static extern void XRRSetScreenSize(nint display, nuint root, int width, int height, int mmWidth, int mmHeight);
}
