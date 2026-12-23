// Small still images of a monitor or window for the source picker, taken directly from GDI.
// It reads the same pixels as the gdigrab capture, without starting a process for every image.
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

namespace QuicNet.Video;

internal static class WindowsSourcePreview
{
    public const int MaximumWidth = 480, MaximumHeight = 270;
    private const int HeaderBytes = 54;

    /// <returns>A BMP that fits in 480×270, or null when this source cannot be read this way.</returns>
    public static byte[]? Capture(string source)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Physical pixels: a scaled monitor would otherwise be read partially.
        nint previousDpi = SetThreadDpiAwarenessContext(-4);
        try
        {
            if (source.StartsWith("hwnd:", StringComparison.Ordinal))
            {
                if (!nint.TryParse(source.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out nint window)) return null;
                var (width, height) = ScreenCaptureInventory.WindowSize(window);
                return Read(window, 0, 0, width, height);
            }
            var displays = ScreenCaptureInventory.Displays();
            if (source != "desktop") displays = displays.Where(d => "display:" + d.Id == source).ToArray();
            if (displays.Count == 0) return null;
            int left = displays.Min(d => d.X), top = displays.Min(d => d.Y);
            return Read(0, left, top, displays.Max(d => d.X + d.Width) - left, displays.Max(d => d.Y + d.Height) - top);
        }
        finally { if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi); }
    }

    private static byte[]? Read(nint window, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        double scale = Math.Min(1, Math.Min((double)MaximumWidth / width, (double)MaximumHeight / height));
        int targetWidth = Math.Max(1, (int)(width * scale)), targetHeight = Math.Max(1, (int)(height * scale));
        int stride = (targetWidth * 3 + 3) & ~3, pixels = stride * targetHeight;
        nint origin = GetDC(window);
        if (origin == 0) return null;
        nint memory = 0, bitmap = 0, previous = 0;
        try
        {
            var header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(), Width = targetWidth, Height = targetHeight, Planes = 1, BitCount = 24
            };
            memory = CreateCompatibleDC(origin);
            bitmap = CreateDIBSection(origin, in header, 0, out nint bits, 0, 0);
            if (memory == 0 || bitmap == 0) return null;
            previous = SelectObject(memory, bitmap);
            SetStretchBltMode(memory, 4); // HALFTONE: averages pixels, so text stays recognizable.
            SetBrushOrgEx(memory, 0, 0, 0);
            const uint sourceCopy = 0x00CC0020, captureLayered = 0x40000000;
            if (!StretchBlt(memory, 0, 0, targetWidth, targetHeight, origin, x, y, width, height, sourceCopy | captureLayered)) return null;
            GdiFlush();

            byte[] image = new byte[HeaderBytes + pixels];
            image[0] = (byte)'B'; image[1] = (byte)'M';
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(2), image.Length);
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(10), HeaderBytes);
            MemoryMarshal.Write(image.AsSpan(14), in header);
            Marshal.Copy(bits, image, HeaderBytes, pixels);
            return image;
        }
        finally
        {
            if (previous != 0) SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(window, origin);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, ImageSize, HorizontalResolution, VerticalResolution, ColorsUsed, ColorsImportant;
    }

    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint context);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint context);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint context, in BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint context, nint value);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint context, int mode);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetBrushOrgEx(nint context, int x, int y, nint previous);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(nint target, int x, int y, int width, int height, nint source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint operation);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint context);
}
