using System.Runtime.InteropServices;
using QuicNet.Video;

namespace QuicPunchTests.Tests;

internal static class NativeWindowCaptureTests
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A dedicated test window: never capture a user's window or desktop. It is on screen because Windows
        // discards what is drawn outside the monitors, but it is transparent and ignores the mouse.
        using var stop = new ManualResetEventSlim();
        var ready = new TaskCompletionSource<IntPtr>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            IntPtr hwnd = IntPtr.Zero;
            try
            {
                SetThreadDpiAwarenessContext(new IntPtr(-4));
                hwnd = CreateWindowEx(0x080800A0, "STATIC", "QuicNet synthetic capture verification",
                    0x80000000, 0, 0, 640, 360, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                SetLayeredWindowAttributes(hwnd, 0, 1, 2);
                ShowWindow(hwnd, 4); // Without activating it.
                ready.TrySetResult(hwnd);
                while (!stop.Wait(10))
                    while (PeekMessage(out var message, IntPtr.Zero, 0, 0, 1))
                    { TranslateMessage(ref message); DispatchMessage(ref message); }
            }
            catch (Exception ex) { ready.TrySetException(ex); }
            finally { if (hwnd != IntPtr.Zero) DestroyWindow(hwnd); released.TrySetResult(); }
        }) { IsBackground = true, Name = "Synthetic capture window" };
        thread.Start();
        try
        {
            var hwnd = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string source = $"hwnd:{hwnd.ToInt64()}";
            var window = FfmpegScreenEncoder.Sources().Single(s => s.Id == source);
            if (window.Kind != "window" || window.Width != 640 || window.Height != 360)
                throw new Exception($"Native picker lost the synthetic window or its client bounds: {window.Kind} {window.Width}x{window.Height}.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            // Left half red, right half blue, so scaling, position and channel order are all visible.
            UpdateWindow(hwnd); // The first repaint must not erase the colors.
            nint context = GetDC(hwnd), red = CreateSolidBrush(0x0000FF), blue = CreateSolidBrush(0xFF0000);
            var left = new Area { Right = 320, Bottom = 360 }; var right = new Area { Left = 320, Right = 640, Bottom = 360 };
            FillRect(context, ref left, red); FillRect(context, ref right, blue);
            DeleteObject(red); DeleteObject(blue); ReleaseDC(hwnd, context);
            await FfmpegScreenEncoder.PreviewAsync(source, timeout.Token);
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var (image, type) = await FfmpegScreenEncoder.PreviewAsync(source, timeout.Token);
            var direct = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            int Value(int offset) => BitConverter.ToInt32(image, offset);
            if (type != "image/bmp" || image[0] != 'B' || image[1] != 'M' || Value(2) != image.Length || Value(18) != 480 || Value(22) != 270)
                throw new Exception($"The direct preview is not a 480x270 BMP: {type}, {image.Length} bytes.");
            foreach (var (x, color) in new[] { (60, 0xFF0000), (420, 0x0000FF) })
            {
                int pixel = Value(10) + 135 * 1440 + x * 3;
                if ((image[pixel] | image[pixel + 1] << 8 | image[pixel + 2] << 16) != color) throw new Exception($"The direct preview shows {image[pixel + 2]:X2}{image[pixel + 1]:X2}{image[pixel]:X2} at x={x}, not {color:X6}.");
            }
            started = System.Diagnostics.Stopwatch.GetTimestamp();
            byte[] preview = await FfmpegScreenEncoder.PreviewWithProcessAsync(source, timeout.Token);
            Console.WriteLine($"[WINDOW] Preview: {direct.TotalMilliseconds:F1} ms directly, {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms with an ffmpeg process.");
            if (preview.Length < 4 || preview[0] != 0xff || preview[1] != 0xd8)
                throw new Exception("Native window preview did not produce JPEG.");
            using var encoder = new FfmpegScreenEncoder();
            var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var profile = await encoder.StartAsync(new() { Source = source, Encoder = "libx264", Width = 640, Height = 360, Fps = 15 },
                _ => Task.FromResult(true), (_, _) => { frame.TrySetResult(); return Task.CompletedTask; }, timeout.Token);
            await frame.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (profile.Width != 640 || profile.Height != 360)
                throw new Exception("Native window capture changed the client rectangle.");
            await encoder.StopAsync();
            stop.Set(); await released.Task.WaitAsync(TimeSpan.FromSeconds(3));
            try { FfmpegScreenEncoder.CaptureArguments(new() {Source = source}, "libx264"); throw new Exception("Closed window was accepted."); }
            catch (ArgumentException) { }
            Console.WriteLine("[WINDOW] Real HWND inventory, JPEG preview, FFmpeg capture and closed-window rejection passed.");
        }
        finally { stop.Set(); await released.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)] private struct Area { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool UpdateWindow(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint color, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint context);
    [DllImport("user32.dll")] private static extern int FillRect(nint context, ref Area area, nint brush);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public IntPtr Window; public uint Id; public UIntPtr WParam; public IntPtr LParam; public uint Time; public int X, Y; public uint Private; }
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")] private static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(ref Message message);
}
