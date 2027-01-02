// The lock screen, the sign-in and the Windows confirmations, seen from a process with the rights to use them.
using System.ComponentModel;
using System.Runtime.InteropServices;
using QuicNet.Video;

namespace QuicNet;

/// <summary>The desktop that has the keyboard and the mouse. Threads capture and write only in the one they belong to.</summary>
internal static class InputDesktop
{
    [ThreadStatic] private static nint _entered;

    /// <returns>Its name, or null when this process may not use it.</returns>
    internal static string? Enter()
    {
        nint desktop = OpenInputDesktop(0, false, 0x10000000); // GENERIC_ALL
        if (desktop == 0) return null;
        if (!SetThreadDesktop(desktop)) { CloseDesktop(desktop); return null; }
        if (_entered != 0) CloseDesktop(_entered);
        _entered = desktop;
        return Name(desktop);
    }

    internal static string? Current
    {
        get
        {
            nint desktop = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
            if (desktop == 0) return null;
            try { return Name(desktop); }
            finally { CloseDesktop(desktop); }
        }
    }

    private static string? Name(nint desktop)
    {
        var buffer = new char[128];
        return GetUserObjectInformation(desktop, 2, buffer, buffer.Length * 2, out int bytes) ? new string(buffer, 0, Math.Max(0, bytes / 2 - 1)) : null;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(nint handle, int index, [Out] char[] value, int size, out int needed);
}

/// <param name="ordinary">Only for the tests: also works while the computer is not locked.</param>
internal sealed class WindowsSecureDesktop(bool ordinary = false) : ISecureDesktop
{
    private long _nudged;

    public bool Finished => !ordinary && InputDesktop.Current == "Default" && !Locked;

    public void Enter()
    {
        InputDesktop.Enter();
        // Windows turns the monitors of a locked computer off after a minute, whoever is looking.
        if (_nudged != 0 && !ordinary && Environment.TickCount64 - _nudged > 30_000)
        {
            _nudged = Environment.TickCount64;
            WindowsRemoteInput.Nudge();
        }
    }

    public void Wake(CancellationToken ct)
    {
        SetThreadExecutionState(0x80000003); // ES_CONTINUOUS, ES_SYSTEM_REQUIRED, ES_DISPLAY_REQUIRED
        _nudged = Environment.TickCount64;
        if (!ordinary) DisplayWake.WakeAsync(ct).GetAwaiter().GetResult();
    }

    public RemoteInputArea Area(string source) => WindowsRemoteInput.CaptureArea(source) ?? throw new IOException("El monitor que se compartía ya no está disponible.");

    private static WindowsScreenReader.Region[] Regions(string source)
    {
        var displays = ScreenCaptureInventory.Displays().Where(display => source == "desktop" || source == "display:" + display.Id)
            .OrderByDescending(display => display.Primary).ToArray();
        if (displays.Length is 0 or > 16) throw new IOException("El monitor que se compartía ya no está disponible.");
        return displays.Select(display => new WindowsScreenReader.Region(
            ScreenCaptureInventory.DxgiOutputIndex(display) ?? throw new IOException("La tarjeta gráfica no ofrece este monitor."),
            display.X, display.Y, display.Width, display.Height)).ToArray();
    }

    private static (int Width, int Height) Size(WindowsScreenReader.Region[] regions, ScreenEncoderOptions options) =>
        WindowsScreenReader.Fit(regions.Max(r => r.X + r.Width) - regions.Min(r => r.X), regions.Max(r => r.Y + r.Height) - regions.Min(r => r.Y), options);

    public (int Width, int Height) Size(ScreenEncoderOptions options) => Size(Regions(options.Source), options);

    public IAdjustableScreenReader Open(ScreenEncoderOptions options, string encoder)
    {
        var regions = Regions(options.Source);
        var (width, height) = Size(regions, options);
        if (width < 128 || height < 128) throw new IOException("El monitor es demasiado pequeño.");
        return new WindowsScreenReader(options, regions, width, height, 1, encoder: encoder, entering: () => InputDesktop.Enter());
    }

    public IRemoteInputDevice CreateInput() => new WindowsRemoteInput { AnyForeground = true };
    public IDisposable ShowNotice(string contact) => new SecureDesktopNotice(contact);

    private static unsafe bool Locked
    {
        get
        {
            const int SessionInfoEx = 25, FlagsOffset = 16;
            if (!WTSQuerySessionInformation(0, -1, SessionInfoEx, out nint data, out int size)) return true;
            try { return size < FlagsOffset + 4 || *(int*)(data + FlagsOffset) != 1; } // WTS_SESSIONSTATE_UNLOCK
            finally { WTSFreeMemory(data); }
        }
    }

    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(nint server, int session, int information, out nint data, out int size);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint data);
}

/// <summary>A line over everything else: whoever is in front of the locked computer has to know that somebody is using it.</summary>
internal sealed class SecureDesktopNotice : IDisposable
{
    private readonly CancellationTokenSource _closing = new();

    internal SecureDesktopNotice(string contact)
    {
        string text = $"{contact} está usando este equipo con QuicNet.   Ctrl + Alt + F12 para cortar.";
        var watcher = new Thread(() =>
        {
            // A thread with a window cannot change of desktop, so each desktop has its own.
            while (!_closing.IsCancellationRequested)
            {
                var thread = new Thread(() => Show(text)) { IsBackground = true };
                thread.Start();
                thread.Join();
                _closing.Token.WaitHandle.WaitOne(200);
            }
        }) { IsBackground = true, Name = "Aviso en el equipo bloqueado" };
        watcher.Start();
    }

    private void Show(string text)
    {
        SetThreadDpiAwarenessContext(-4);
        if (InputDesktop.Enter() is not { } desktop) return;
        int screen = GetSystemMetrics(0), dpi = (int)GetDpiForSystem(), width = Math.Min(screen, 640 * dpi / 96), height = 34 * dpi / 96;
        // Above the rest, out of the keyboard and transparent to the mouse.
        nint window = CreateWindowEx(0x080800A8, "STATIC", text, 0x90000201, (screen - width) / 2, 0, width, height, 0, 0, 0, 0);
        if (window == 0) return;
        nint font = CreateFont(-15 * dpi / 96, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        SetLayeredWindowAttributes(window, 0, 235, 2);
        SendMessage(window, 0x0030, font, 1);
        try
        {
            for (int tick = 0; !_closing.Token.WaitHandle.WaitOne(50); tick++)
            {
                while (PeekMessage(out var message, 0, 0, 0, 1)) DispatchMessage(ref message);
                if (tick % 5 != 0) continue;
                if (InputDesktop.Current != desktop) return;
                SetWindowPos(window, -1, 0, 0, 0, 0, 0x13); // Stay on top without moving, resizing or taking the keyboard.
            }
        }
        finally { DestroyWindow(window); DeleteObject(font); }
    }

    public void Dispose() => _closing.Cancel();

    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nint First, Second; public uint Time; public int X, Y; public uint Private; }
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint extended, string type, string text, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, uint message, nint first, nint second);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("gdi32.dll", EntryPoint = "CreateFontW", CharSet = CharSet.Unicode)]
    private static extern nint CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint handle);
}
