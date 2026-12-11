using System.Runtime.InteropServices;
using System.Text;

namespace QuicNet.VirtualDisk;

internal static class WindowsDiskVolume
{
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeName(string mountPoint, StringBuilder volumeName, uint capacity);

    internal static string? Identify(string drive)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var buffer = new StringBuilder(50);
        return GetVolumeName(drive, buffer, (uint)buffer.Capacity) ? buffer.ToString() : null;
    }

    internal static string? Resolve(string originalPath, string volume)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string originalDrive = Path.GetPathRoot(originalPath)!;
        if (string.Equals(Identify(originalDrive), volume, StringComparison.OrdinalIgnoreCase)) return originalPath;

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!string.Equals(Identify(drive.Name), volume, StringComparison.OrdinalIgnoreCase)) continue;
            return Path.Combine(drive.Name, originalPath[originalDrive.Length..]);
        }
        return null;
    }
}
