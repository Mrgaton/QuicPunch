using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using QuicPunch.Helpers;

namespace QuicNet.Video;

// The virtual display driver (MIT, native/virtual-screen) travels inside QuicNet and is installed once, after the person at
// this computer asks for it. Only that step needs an administrator: the sizes are prepared then, and turning the screen on
// and off later is an ordinary change of display settings.
internal static class WindowsVirtualScreenDriver
{
    internal const string Install = "install", Remove = "remove";
    private const string HardwareId = @"Root\MttVDD", SettingsKey = @"SOFTWARE\MikeTheTech\VirtualDisplayDriver";
    private const string Resource = "QuicNet.VirtualScreen.", Marker = "quicnet.txt";
    private const int Cancelled = 1223;
    private static readonly string[] Files = ["MttVDD.inf", "MttVDD.cat", "MttVDD.dll", "LICENSE.txt"];
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Guid _displayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

    // Windows calls this driver by its folder, so it stays where only an administrator can change it.
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "QuicNet", "virtual-screen");

    /// <summary>Whether this build carries the driver and this Windows can take it.</summary>
    internal static bool Available => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && RuntimeInformation.OSArchitecture == Architecture.X64 &&
        typeof(WindowsVirtualScreenDriver).Assembly.GetManifestResourceInfo(Resource + Files[0]) != null;
    /// <summary>False when another program installed the same driver: its settings are not ours to change or remove.</summary>
    internal static bool Owned => File.Exists(Path.Combine(Folder, Marker));

    internal static Task<VirtualDeviceInstallResult> InstallAsync() => RunElevatedAsync(Install);
    internal static Task<VirtualDeviceInstallResult> RemoveAsync() => RunElevatedAsync(Remove);

    private static async Task<VirtualDeviceInstallResult> RunElevatedAsync(string action)
    {
        bool installing = action == Install;
        if (!OperatingSystem.IsWindows() || installing && !Available) return new(false, "La pantalla virtual necesita Windows 10 u 11 de 64 bits.");
        if (Environment.ProcessPath is not { } executable) return new(false, "No se encuentra el ejecutable de QuicNet.");
        if (!await Gate.WaitAsync(0).ConfigureAwait(false)) return new(false, "Ya hay una instalación en curso.");
        try
        {
            if (!installing) VirtualScreen.Shared.Hide();
            var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, AppDomain.CurrentDomain.FriendlyName + ".dll"));
            start.ArgumentList.Add(VirtualScreen.Command);
            start.ArgumentList.Add(action);
            QuicNet.Hosting.ForegroundPrompt.Prepare();
            using var process = Process.Start(start);
            if (process == null) return new(false, "Windows no pudo iniciar la instalación.");
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode is not (0 or 3010))
                return new(false, installing ? $"Windows no ha instalado la pantalla virtual (código 0x{process.ExitCode:X8})."
                    : $"Windows no ha quitado la pantalla virtual (código 0x{process.ExitCode:X8}).");
            if (!installing) return new(true, "Pantalla virtual desinstalada.");
            for (int attempt = 0; attempt < 40; attempt++)
            {
                if (new WindowsVirtualScreen().Status == "ready")
                {
                    // Windows extends the desktop to a new monitor a moment after finding it.
                    for (int check = 0; check < 6; check++)
                    {
                        await Task.Delay(500).ConfigureAwait(false);
                        WindowsVirtualScreen.Detach();
                    }
                    return new(true, "Pantalla virtual instalada.");
                }
                await Task.Delay(250).ConfigureAwait(false);
            }
            return new(false, "El controlador está instalado, pero la pantalla no aparece. Reinicia Windows y vuelve a comprobarlo.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == Cancelled) { return new(false, "Se canceló la autorización de Windows."); }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException) { return new(false, error.Message); }
        finally { Gate.Release(); }
    }

    /// <summary>Runs as administrator and returns what Windows answered.</summary>
    [SupportedOSPlatform("windows")]
    internal static int InstallElevated()
    {
        if (!OperatingSystem.IsWindows() || !Available || !Environment.IsPrivilegedProcess) return 5;
        try
        {
            // The same driver from another program already gives a virtual monitor, with its own sizes.
            bool exists = Devices(_ => { }) > 0;
            if (exists && !Owned) return 0;
            WriteFiles();
            using (var key = Registry.LocalMachine.CreateSubKey(SettingsKey)) key.SetValue("VDDPATH", Folder);
            if (!exists) CreateDevice();
            if (!UpdateDriverForPlugAndPlayDevices(0, HardwareId, Path.Combine(Folder, Files[0]), 1, out bool restart))
            {
                int error = Marshal.GetLastPInvokeError();
                if (!exists) RemoveElevated();
                return error == 0 ? 1 : error;
            }
            return restart ? 3010 : 0;
        }
        catch (Win32Exception error) { RemoveElevated(); return error.NativeErrorCode; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return error.HResult; }
    }

    internal static int RemoveElevated()
    {
        if (!OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess) return 5;
        if (!Owned) return 0;
        bool restart = false;
        int failure = 0;
        Devices(device =>
        {
            if (DiUninstallDevice(0, device.Set, ref device.Info, 0, out bool needed)) restart |= needed;
            else failure = Marshal.GetLastPInvokeError();
        });
        if (failure != 0) return failure;
        // Removes the copy that Windows keeps of the package. Something else may still need it, and that is not a failure.
        DiUninstallDriver(0, Path.Combine(Folder, Files[0]), 0, out _);
        using (var key = Registry.LocalMachine.OpenSubKey(SettingsKey, writable: true))
            if (string.Equals(key?.GetValue("VDDPATH") as string, Folder, StringComparison.OrdinalIgnoreCase)) key!.DeleteValue("VDDPATH");
        try { Directory.Delete(Folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return error.HResult; }
        return restart ? 3010 : 0;
    }

    [SupportedOSPlatform("windows")]
    private static void WriteFiles()
    {
        // Files left by an ordinary user before the first installation must not be used.
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var (who, rights) in new[] { (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl),
            (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl), (WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute),
            (WellKnownSidType.LocalServiceSid, FileSystemRights.ReadAndExecute) })
            security.AddAccessRule(new(new SecurityIdentifier(who, null), rights, all, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(Path.GetDirectoryName(Folder)!);
        security.CreateDirectory(Folder);
        foreach (string file in Files)
        {
            using var input = typeof(WindowsVirtualScreenDriver).Assembly.GetManifestResourceStream(Resource + file) ?? throw new IOException(file);
            using var output = File.Create(Path.Combine(Folder, file));
            input.CopyTo(output);
        }
        File.WriteAllText(Path.Combine(Folder, "vdd_settings.xml"), Settings(ScreenShape.Catalogue));
        File.WriteAllText(Path.Combine(Folder, Marker), "Instalado por QuicNet.");
    }

    internal static string Settings(IEnumerable<ScreenShape> shapes)
    {
        var text = new StringBuilder("<?xml version='1.0' encoding='utf-8'?>\n<vdd_settings>\n  <monitors><count>1</count></monitors>\n" +
            "  <gpu><friendlyname>default</friendlyname></gpu>\n  <resolutions>\n");
        foreach (var shape in shapes)
            text.Append(CultureInfo.InvariantCulture, $"    <resolution><width>{shape.Width}</width><height>{shape.Height}</height><refresh_rate>60</refresh_rate></resolution>\n");
        return text.Append("  </resolutions>\n  <logging><SendLogsThroughPipe>false</SendLogsThroughPipe><logging>false</logging><debuglogging>false</debuglogging></logging>\n" +
            "  <cursor><HardwareCursor>true</HardwareCursor><CursorMaxX>128</CursorMaxX><CursorMaxY>128</CursorMaxY>" +
            "<AlphaCursorSupport>true</AlphaCursorSupport><XorCursorSupportLevel>2</XorCursorSupportLevel></cursor>\n</vdd_settings>\n").ToString();
    }

    private static void CreateDevice()
    {
        nint set = SetupDiCreateDeviceInfoList(ref _displayClass, 0);
        if (set == -1) throw new Win32Exception();
        try
        {
            var info = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            byte[] id = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            if (!SetupDiCreateDeviceInfo(set, "Display", ref _displayClass, null, 0, 1, ref info) ||
                !SetupDiSetDeviceRegistryProperty(set, ref info, 1, id, id.Length) ||
                !SetupDiCallClassInstaller(0x19, set, ref info)) throw new Win32Exception(); // DIF_REGISTERDEVICE
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private sealed class Device { internal nint Set; internal DeviceInfo Info; }

    private static int Devices(Action<Device> visit)
    {
        nint set = SetupDiGetClassDevs(ref _displayClass, null, 0, 0);
        if (set == -1) throw new Win32Exception();
        int found = 0;
        try
        {
            for (int index = 0; ; index++)
            {
                var device = new Device { Set = set, Info = new() { Size = Marshal.SizeOf<DeviceInfo>() } };
                if (!SetupDiEnumDeviceInfo(set, index, ref device.Info)) return found;
                var id = new byte[1024];
                if (!SetupDiGetDeviceRegistryProperty(set, ref device.Info, 1, out _, id, id.Length, out int length)) continue;
                if (!Encoding.Unicode.GetString(id, 0, length).Split('\0').Contains(HardwareId, StringComparer.OrdinalIgnoreCase)) continue;
                found++;
                visit(device);
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { public int Size; public Guid Class; public int Instance; public nint Reserved; }

    [DllImport("setupapi.dll", SetLastError = true)] private static extern nint SetupDiCreateDeviceInfoList(ref Guid type, nint parent);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiCreateDeviceInfoW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCreateDeviceInfo(nint set, string name, ref Guid type, string? description, nint parent, int flags, ref DeviceInfo info);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiSetDeviceRegistryPropertyW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetDeviceRegistryProperty(nint set, ref DeviceInfo info, int property, byte[] value, int size);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryProperty(nint set, ref DeviceInfo info, int property, out int type, [Out] byte[] value, int size, out int length);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstaller(int function, nint set, ref DeviceInfo info);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetupDiGetClassDevs(ref Guid type, string? enumerator, nint parent, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(nint set, int index, ref DeviceInfo info);
    [DllImport("setupapi.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("newdev.dll", EntryPoint = "UpdateDriverForPlugAndPlayDevicesW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevices(nint parent, string id, string inf, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool restart);
    [DllImport("newdev.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DiUninstallDevice(nint parent, nint set, ref DeviceInfo info, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool restart);
    [DllImport("newdev.dll", EntryPoint = "DiUninstallDriverW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DiUninstallDriver(nint parent, string inf, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool restart);
}
