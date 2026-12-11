namespace QuicPunch.Vpn.Routing;

/// <summary>Enables routing only when explicitly requested and authorized by the administrator.</summary>
public sealed class VpnForwardingManager : IDisposable
{
    private readonly string _adapter;
    private static readonly object LinuxForwardingGate = new();
    private static int _linuxUsers;
    private static bool _restoreLinuxForwarding;
    private bool _ownsLinuxForwarding;
    private bool _windows;
    public VpnForwardingManager(string adapter, bool enabled, bool isolated = false)
    {
        _adapter = adapter;
        if (OperatingSystem.IsWindows())
        {
            Run("netsh", ["interface", "ipv4", "set", "interface", adapter, enabled ? "forwarding=enabled" : "forwarding=disabled",
                isolated ? "weakhostreceive=disabled" : "weakhostreceive=enabled", isolated ? "weakhostsend=disabled" : "weakhostsend=enabled"]);
            _windows = true;
        }
        else if (enabled && OperatingSystem.IsLinux())
        {
            lock (LinuxForwardingGate)
            {
                if (_linuxUsers == 0 && File.ReadAllText("/proc/sys/net/ipv4/ip_forward").Trim() != "1")
                {
                    Run("sysctl", ["-w", "net.ipv4.ip_forward=1"]);
                    _restoreLinuxForwarding = true;
                }
                _linuxUsers++;
                _ownsLinuxForwarding = true;
            }
        }
        else if (isolated && OperatingSystem.IsLinux())
            Run("sysctl", ["-w", $"net.ipv4.conf.{adapter}.forwarding=0"]);
    }
    private static void Run(string executable, string[] arguments)
    {
        VpnCommand.Run(executable, arguments);
    }
    public void Dispose()
    {
        if (_windows) { try { Run("netsh", ["interface", "ipv4", "set", "interface", _adapter, "forwarding=disabled", "weakhostreceive=disabled", "weakhostsend=disabled"]); } catch { } _windows = false; }
        lock (LinuxForwardingGate)
        {
            if (!_ownsLinuxForwarding) return;
            _ownsLinuxForwarding = false;
            if (--_linuxUsers != 0 || !_restoreLinuxForwarding) return;
            try { Run("sysctl", ["-w", "net.ipv4.ip_forward=0"]); } catch { }
            finally { _restoreLinuxForwarding = false; }
        }
    }
}
