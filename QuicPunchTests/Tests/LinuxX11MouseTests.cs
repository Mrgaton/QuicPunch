// Mouse of the remote control against a real X server. It moves the pointer of that server, so it only runs when it is
// asked for: under Xvfb, or in the X server that WSL keeps apart from Windows.
using System.Runtime.InteropServices;
using QuicNet.Video;

namespace QuicPunchTests.Tests;

internal static class LinuxX11MouseTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    internal static void Run()
    {
        if (X11RemoteInput.CaptureArea("desktop") is not { } desktop) throw new Exception("There is no X server with XTest in DISPLAY.");
        // 1080p at 60 and 144 Hz, and an interlaced mode, as xrandr prints them. WSL and Xvfb may not give a clock.
        Check((X11VirtualScreen.Rate(148_500_000, 2200, 1125, 0), X11VirtualScreen.Rate(346_500_000, 2080, 1157, 0), X11VirtualScreen.Rate(74_250_000, 2200, 1125, 0x10), X11VirtualScreen.Rate(0, 0, 0, 0))
            == (60, 144, 60, 0), "The clock of a mode gives its refresh rate");
        var monitors = X11RemoteInput.Displays();
        Check(monitors.Count > 0 && monitors.All(item => item.RefreshRate is >= 0 and < 1000), "Monitors: " + string.Join(", ", monitors.Select(item => $"{item.Name} {item.RefreshRate} Hz")));
        // Half of the desktop is shared: nothing may be reached in the other one.
        var area = new RemoteInputArea(desktop.Width / 2, 0, desktop.Width / 2, desktop.Height);
        nint display = XOpenDisplay(0);
        const long Buttons = 1 << 2 | 1 << 3;
        if (XGrabPointer(display, XDefaultRootWindow(display), 0, (uint)Buttons, 1, 1, 0, 0, 0) != 0) throw new Exception("The test could not listen to the buttons.");
        try
        {
            using var input = new X11RemoteInput();
            Check(input.Mouse == RemoteMouse.Captured, "X11 offers the whole mouse");
            input.Apply(area, new("move", .5, .5));
            var start = input.Pointer!.Value;
            input.Apply(area, new("move", relative: true, dx: 30, dy: -20));
            Check(input.Pointer == (start.X + 30, start.Y - 20), $"A captured mouse moves by steps: {start} {input.Pointer}");
            input.Apply(area, new("move", relative: true, dx: -4000));
            Check(input.Pointer!.Value.X == area.X, "Its steps do not leave what is shared: " + input.Pointer);

            foreach (string kind in new[] { "down", "up" }) for (int button = 0; button < 5; button++) input.Apply(area, new(kind, button: button, relative: true));
            input.Apply(area, new("scroll", .5, .5, delta: 240));
            input.Apply(area, new("scroll", .5, .5, delta: -60));
            input.Apply(area, new("scroll", .5, .5, delta: -60));
            input.Apply(area, new("scroll", .5, .5, delta: -120, horizontal: true));
            input.Apply(area, new("scroll", .5, .5, delta: 120, horizontal: true));
            string events = Read(display);
            Check(events == "+1 +2 +3 +8 +9 -1 -2 -3 -8 -9 +5 -5 +5 -5 +4 -4 +6 -6 +7 -7", "Five buttons, both wheels and parts of a step: " + events);
            input.Apply(area, new("down", .5, .5, 3));
            input.Release();
            Check(Read(display) == "+8 -8", "Ending the control releases the side buttons");
        }
        finally { XCloseDisplay(display); }
    }

    private static string Read(nint display)
    {
        Thread.Sleep(50);
        XSync(display, 0);
        var found = new List<string>();
        var data = new byte[192];
        while (XPending(display) > 0)
        {
            XNextEvent(display, data);
            int type = BitConverter.ToInt32(data), button = BitConverter.ToInt32(data, 84);
            if (type is 4 or 5) found.Add((type == 4 ? "+" : "-") + button);
        }
        return string.Join(' ', found);
    }

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] private static extern int XGrabPointer(nint display, nuint window, int owner, uint mask, int pointer, int keyboard, nuint confine, nuint cursor, nuint time);
    [DllImport("libX11.so.6")] private static extern int XSync(nint display, int discard);
    [DllImport("libX11.so.6")] private static extern int XPending(nint display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(nint display, [Out] byte[] data);
}
