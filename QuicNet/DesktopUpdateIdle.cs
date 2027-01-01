using System.Runtime.InteropServices;
using QuicNet.Linux;

namespace QuicNet;

internal static class DesktopUpdateIdle
{
    internal static async Task ObserveStunActivityAsync(QuicPunch.QuicPunch node, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!node.IsWanStarted) continue;
                var idle = GetIdleTime();
                node.NatCoordinator.SetDeviceIdleTime(idle >= TimeSpan.FromSeconds(30) ? idle : null);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal static TimeSpan? GetIdleTime()
    {
        if (OperatingSystem.IsWindows()) return DesktopAppPlatform.GetWindowsIdleTime();
        if (!OperatingSystem.IsLinux()) return null;

        // XWayland only sees X11 inputs and cannot determine inactivity on a Wayland desktop.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
            Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland")
            return WaylandDesktop.IdleTime() ??
                ReadSessionBus("org.gnome.Mutter.IdleMonitor", "/org/gnome/Mutter/IdleMonitor/Core", "org.gnome.Mutter.IdleMonitor", "GetIdletime") ??
                // KDE's implementation returns its lock timer in milliseconds.
                ReadSessionBus("org.kde.screensaver", "/ScreenSaver", "org.freedesktop.ScreenSaver", "GetActiveTime");

        return string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ? null : GetX11IdleTime();
    }

    private static TimeSpan? ReadSessionBus(string service, string path, string type, string method) =>
        SessionBus.Shared?.Call(service, path, type, method) is [{ Number: >= 0 and <= uint.MaxValue } elapsed] ? TimeSpan.FromMilliseconds(elapsed.Number) : null;

    private static TimeSpan? GetX11IdleTime()
    {
        try
        {
            nint display = XOpenDisplay(0);
            if (display == 0) return null;
            try
            {
                if (XScreenSaverQueryExtension(display, out _, out _) == 0) return null;
                return XScreenSaverQueryInfo(display, XDefaultRootWindow(display), out var info) != 0
                    ? TimeSpan.FromMilliseconds((uint)info.Idle) : null;
            }
            finally { XCloseDisplay(display); }
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenSaverInfo
    {
        public nuint Window;
        public int State, Kind;
        public nuint TilOrSince, Idle, EventMask;
    }

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint displayName);
    [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libXss.so.1")] private static extern int XScreenSaverQueryExtension(nint display, out int events, out int errors);
    [DllImport("libXss.so.1")] private static extern int XScreenSaverQueryInfo(nint display, nuint window, out ScreenSaverInfo info);
}
