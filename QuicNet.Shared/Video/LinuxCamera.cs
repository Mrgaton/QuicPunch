// Cameras on Linux: which V4L2 devices deliver video and how FFmpeg opens them.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace QuicNet.Video;

internal static partial class LinuxCamera
{
    private const uint MotionJpeg = 0x47504A4D; // "MJPG"

    internal static NativeCamera[] List(string classes = "/sys/class/video4linux", string devices = "/dev", string udev = "/run/udev/data")
    {
        if (!Directory.Exists(classes)) return [];
        var found = new List<(int Number, string Name)>();
        foreach (string entry in Directory.EnumerateDirectories(classes, "video*"))
        {
            if (!int.TryParse(Path.GetFileName(entry).AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int number)) continue;
            string device = Path.Combine(devices, "video" + number);
            if (File.Exists(device) && Captures(entry, device, udev)) found.Add((number, Read(Path.Combine(entry, "name")) ?? "Cámara " + number));
        }
        // Two equal cameras have the same name.
        return [.. found.OrderBy(camera => camera.Number).Select(camera => new NativeCamera("camera:" + Path.Combine(devices, "video" + camera.Number),
            found.Count(other => other.Name == camera.Name) > 1 ? $"{camera.Name} ({camera.Number})" : camera.Name))];
    }

    // One camera creates several devices and only some deliver pictures; the others carry metadata. udev already asked them.
    private static bool Captures(string entry, string device, string udev)
    {
        if (Read(Path.Combine(entry, "dev")) is { } number && Read(Path.Combine(udev, "c" + number)) is { } known &&
            Regex.Match(known, "^E:ID_V4L_CAPABILITIES=(.*)$", RegexOptions.Multiline) is { Success: true } capabilities)
            return capabilities.Groups[1].Value.Split(':').Contains("capture");
        Span<byte> answer = stackalloc byte[104]; // struct v4l2_capability
        if (!Ask(device, 0x80685600, answer)) return false;
        uint all = MemoryMarshal.Read<uint>(answer[84..]), own = MemoryMarshal.Read<uint>(answer[88..]);
        if ((all & 0x80000000) == 0) own = all; // V4L2_CAP_DEVICE_CAPS: this device, not the whole camera.
        return (own & 0x1001) != 0; // V4L2_CAP_VIDEO_CAPTURE, also the multiplanar kind.
    }

    /// <summary>Compressed pictures: over USB many cameras only reach HD at a normal speed with them.</summary>
    internal static bool HasMotionJpeg(string device)
    {
        Span<byte> format = stackalloc byte[64]; // struct v4l2_fmtdesc
        for (uint index = 0; index < 64; index++)
        {
            format.Clear();
            MemoryMarshal.Write(format, index);
            MemoryMarshal.Write(format[4..], 1u); // V4L2_BUF_TYPE_VIDEO_CAPTURE
            if (!Ask(device, 0xC0405602, format)) return false;
            if (MemoryMarshal.Read<uint>(format[44..]) == MotionJpeg) return true;
        }
        return false;
    }

    /// <summary>The camera moves to the closest size and speed that it has.</summary>
    internal static List<string> InputArguments(string device, ScreenEncoderOptions options, bool motionJpeg)
    {
        if (!DevicePath().IsMatch(device)) throw new ArgumentException("Cámara inválida.");
        var args = new List<string> { "-f", "v4l2" };
        if (motionJpeg) args.AddRange(["-input_format", "mjpeg"]);
        args.AddRange(["-framerate", Math.Min(options.Fps, 60).ToString(CultureInfo.InvariantCulture),
            "-video_size", $"{options.Width}x{options.Height}", "-i", device]);
        return args;
    }

    // FFmpeg would open any other path as if it were a camera.
    [GeneratedRegex(@"^/dev/video\d{1,3}\z")] private static partial Regex DevicePath();

    private static string? Read(string path)
    {
        try { return File.ReadAllText(path).Trim() is { Length: > 0 } text ? text : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static unsafe bool Ask(string device, nuint request, Span<byte> data)
    {
        const int ReadWrite = 2, NonBlocking = 0x800, CloseOnExec = 0x80000;
        int file = open(device, ReadWrite | NonBlocking | CloseOnExec);
        if (file < 0) return false;
        try { fixed (byte* pointer = data) return ioctl(file, request, pointer) == 0; }
        finally { _ = close(file); }
    }

    [LibraryImport("libc.so.6", StringMarshalling = StringMarshalling.Utf8)] private static partial int open(string path, int flags);
    [LibraryImport("libc.so.6")] private static unsafe partial int ioctl(int file, nuint request, byte* data);
    [LibraryImport("libc.so.6")] private static partial int close(int file);
}
