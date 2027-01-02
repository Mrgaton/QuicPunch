// Turns the monitors on when a contact asks to see the screen and keeps them on while it is being sent: with them off,
// neither Windows nor a Wayland compositor delivers frames to capture. On Android every call does nothing.
using System.Runtime.InteropServices;
using QuicNet.Linux;

namespace QuicNet.Video;

internal static class DisplayWake
{
    // Longer than this without input, the monitors may be off and need a moment to come back.
    private const uint AwayMilliseconds = 30_000;
    private static readonly object Gate = new();
    private static readonly DesktopInhibitor Desktop = new("Compartiendo la pantalla");
    private static nint _request;

    internal static bool Held { get { lock (Gate) return _request != 0 || Desktop.Held; } }

    internal static async Task WakeAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsLinux())
        {
            if (await Task.Run(WaylandDesktop.WakeMonitors, ct).ConfigureAwait(false))
                await Task.Delay(1500, ct).ConfigureAwait(false);
            return;
        }
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return;
        var last = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        bool away = GetLastInputInfo(ref last) && unchecked((uint)Environment.TickCount - last.Time) > AwayMilliseconds;
        // A power request keeps a monitor on but does not turn on one that is already off. Input does.
        WindowsRemoteInput.Nudge();
        if (away) await Task.Delay(1500, ct).ConfigureAwait(false);
    }

    internal static void Hold(bool required)
    {
        _ = Desktop.Hold(required);
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate)
        {
            if (required == (_request != 0)) return;
            if (!required)
            {
                // Closing the handle also withdraws what it asked for.
                CloseHandle(_request);
                _request = 0;
                return;
            }
            var reason = Marshal.StringToHGlobalUni("QuicNet está compartiendo la pantalla");
            try
            {
                var context = new ReasonContext { Flags = 1, Reason = reason }; // POWER_REQUEST_CONTEXT_SIMPLE_STRING
                var request = PowerCreateRequest(ref context);
                if (request is 0 or -1) return;
                PowerSetRequest(request, 0); // PowerRequestDisplayRequired
                PowerSetRequest(request, 1); // PowerRequestSystemRequired
                _request = request;
            }
            finally { Marshal.FreeHGlobal(reason); }
        }
    }

    /// <summary>The lock screen or a Windows confirmation has the input: nothing of the desktop can be captured or handled.</summary>
    internal static bool DesktopLocked
    {
        get
        {
            if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return false;
            var desktop = OpenInputDesktop(0, false, 0x0100); // DESKTOP_SWITCHDESKTOP
            if (desktop == 0) return true;
            // With more permissions it may be opened, but still not captured.
            var name = new char[32];
            bool named = GetUserObjectInformation(desktop, 2, name, name.Length * 2, out int bytes); // UOI_NAME
            CloseDesktop(desktop);
            return named && new string(name, 0, Math.Max(0, bytes / 2 - 1)) is "Winlogon" or "Screen-saver";
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
    // The union of REASON_CONTEXT is as large as its detailed form; only the string is read.
    [StructLayout(LayoutKind.Sequential)] private struct ReasonContext { public uint Version, Flags; public nint Reason, Unused1, Unused2; }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(nint handle, int index, [Out] char[] value, int size, out int needed);
    [DllImport("kernel32.dll")] private static extern nint PowerCreateRequest(ref ReasonContext context);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PowerSetRequest(nint request, int type);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
}
