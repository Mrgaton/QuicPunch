using System.Net.NetworkInformation;
using System.Text.Json;
using System.Net;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace QuicPunch.Vpn.Routing;

/// <summary>Owns only routes successfully added by this instance; never replaces or deletes someone else's routes.</summary>
public sealed class VpnRouteManager(string adapterName, CancellationToken cancellationToken = default) : IDisposable
{
    // MIB_IPFORWARDROW: all fourteen fields are DWORDs; IPv4 DWORDs retain network byte order in memory.
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRoute
    {
        public uint Destination, Mask, Policy, NextHop, InterfaceIndex, Type, Protocol, Age, NextHopAS;
        public uint Metric1, Metric2, Metric3, Metric4, Metric5;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRouteTableHeader { public uint Count; public NativeRoute First; }
    [DllImport("iphlpapi.dll")] private static extern uint GetBestRoute(uint destination, uint source, out NativeRoute route);
    [DllImport("iphlpapi.dll")] private static extern uint GetIpForwardTable(nint table, ref uint size, [MarshalAs(UnmanagedType.Bool)] bool order);
    internal sealed record PhysicalRoute(uint InterfaceIndex, string InterfaceName, string Gateway, bool Exact);
    internal static PhysicalRoute InspectWindowsRoute(IPAddress address)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        uint destination = BitConverter.ToUInt32(address.GetAddressBytes());
        uint error = GetBestRoute(destination, 0, out var row);
        if (error != 0) throw new Win32Exception((int)error);
        string name = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Supports(NetworkInterfaceComponent.IPv4) &&
            n.GetIPProperties().GetIPv4Properties()?.Index == row.InterfaceIndex)?.Name ?? "";
        return new(row.InterfaceIndex, name, new IPAddress(BitConverter.GetBytes(row.NextHop)).ToString(), row.Mask == uint.MaxValue && row.Destination == destination);
    }

    public static (string Prefix, string Interface)[] ReadSystemPrefixes()
    {
        if (OperatingSystem.IsWindows()) return ReadWindowsPrefixes();
        if (!OperatingSystem.IsLinux()) return [];
        using var routes = JsonDocument.Parse(VpnCommand.Run("ip", "-4", "-j", "route", "show", "table", "all"));
        return routes.RootElement.EnumerateArray().Where(route => !route.TryGetProperty("type", out var type) || type.GetString() == "unicast")
            .Select(route => (Prefix: route.TryGetProperty("dst", out var dst) ? dst.GetString() ?? "" : "",
                Interface: route.TryGetProperty("dev", out var dev) ? dev.GetString() ?? "" : ""))
            .Where(route => route.Prefix is not ("" or "default" or "0.0.0.0/0"))
            .Select(route => (route.Prefix.Contains('/') ? route.Prefix : route.Prefix + "/32", route.Interface)).Distinct().ToArray();
    }

    private static (string Prefix, string Interface)[] ReadWindowsPrefixes()
    {
        const uint insufficientBuffer = 122;
        uint size = 0;
        uint result = GetIpForwardTable(0, ref size, false);
        if (result != insufficientBuffer) throw new Win32Exception((int)result);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (size is < 4 or > 16 * 1024 * 1024) throw new IOException("Unexpected IPv4 route table size.");
            uint allocated = size;
            nint table = Marshal.AllocHGlobal((int)allocated);
            try
            {
                result = GetIpForwardTable(table, ref size, false);
                if (result == insufficientBuffer) continue;
                if (result != 0) throw new Win32Exception((int)result);
                int count = Marshal.ReadInt32(table);
                int rowSize = Marshal.SizeOf<NativeRoute>();
                int firstRow = Marshal.OffsetOf<NativeRouteTableHeader>(nameof(NativeRouteTableHeader.First)).ToInt32();
                if (count < 0 || allocated < firstRow || count > (allocated - firstRow) / rowSize) throw new IOException("Invalid IPv4 route table.");
                var names = NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.Supports(NetworkInterfaceComponent.IPv4))
                    .Select(adapter => (Index: adapter.GetIPProperties().GetIPv4Properties()?.Index, adapter.Name))
                    .Where(adapter => adapter.Index.HasValue).GroupBy(adapter => adapter.Index!.Value)
                    .ToDictionary(adapters => adapters.Key, adapters => adapters.First().Name);
                var prefixes = new HashSet<(string, string)>();
                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<NativeRoute>(table + firstRow + i * rowSize);
                    if (row.Mask == 0 || row.Type == 2) continue;
                    string address = new IPAddress(BitConverter.GetBytes(row.Destination)).ToString();
                    int length = System.Numerics.BitOperations.PopCount(row.Mask);
                    prefixes.Add(($"{address}/{length}", names.GetValueOrDefault((int)row.InterfaceIndex, "")));
                }
                return prefixes.ToArray();
            }
            finally { Marshal.FreeHGlobal(table); }
        }
        throw new IOException("IPv4 routes changed while reading the routing table.");
    }
    private sealed record Route(string Prefix, string Interface, string Gateway);
    private readonly List<Route> _installed = [];
    public void ProtectTransportEndpoints(IEnumerable<string> addresses)
    {
        foreach (string value in addresses.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) continue;
            string ip = address.ToString();
            if (OperatingSystem.IsWindows())
            {
                var physical = InspectWindowsRoute(address);
                if (physical.InterfaceName == adapterName) throw new IOException("Transport endpoint already routes through the VPN.");
                if (physical.Exact) continue;
                var route = new Route(ip + "/32", physical.InterfaceIndex.ToString(), physical.Gateway);
                Run(true, route); _installed.Add(route);
            }
            else
            {
                using var exact = JsonDocument.Parse(VpnCommand.Run("ip", "-4", "-j", "route", "show", "exact", ip + "/32"));
                if (exact.RootElement.GetArrayLength() != 0)
                {
                    if (exact.RootElement.EnumerateArray().Any(r => r.TryGetProperty("dev", out var dev) && dev.GetString() == adapterName))
                        throw new IOException("Transport endpoint already routes through the VPN.");
                    continue;
                }
                using var json = JsonDocument.Parse(VpnCommand.Run("ip", "-4", "-j", "route", "get", ip));
                var row = json.RootElement[0];
                string network = row.GetProperty("dev").GetString()!;
                if (network == adapterName) throw new IOException("Transport endpoint already routes through the VPN.");
                var route = new Route(ip + "/32", network, row.TryGetProperty("gateway", out var gw) ? gw.GetString()! : "0.0.0.0");
                Run(true, route); _installed.Add(route);
            }
        }
    }
    public void Install(IEnumerable<string> prefixes)
    {
        try
        {
            foreach (string prefix in prefixes.SelectMany(p => p == "0.0.0.0/0" ? new[] { "0.0.0.0/1", "128.0.0.0/1" } : new[] { p }).Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var route = new Route(prefix, adapterName, "0.0.0.0");
                Run(true, route);
                _installed.Add(route);
            }
        }
        catch { Dispose(); throw; }
    }
    private void Run(bool add, Route route)
    {
        string executable;
        string[] arguments;
        if (OperatingSystem.IsWindows())
        {
            executable = "netsh";
            arguments = ["interface", "ipv4", add ? "add" : "delete", "route", "prefix=" + route.Prefix,
                "interface=" + route.Interface, "nexthop=" + route.Gateway, "store=active"];
        }
        else if (OperatingSystem.IsLinux())
        {
            executable = "ip";
            arguments = ["-4", "route", add ? "add" : "del", route.Prefix, "dev", route.Interface, "proto", "186",
                .. route.Gateway == "0.0.0.0" ? Array.Empty<string>() : ["via", route.Gateway]];
        }
        else throw new PlatformNotSupportedException();
        VpnCommand.Run(executable, arguments);
    }
    public void Dispose()
    {
        foreach (var route in _installed.AsEnumerable().Reverse()) { try { Run(false, route); } catch { } }
        _installed.Clear();
    }
}
