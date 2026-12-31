// Las conexiones a internet de este equipo (Wi‑Fi, cable, datos móviles) que pueden llevar a la vez una misma conexión.
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace QuicPunch;

/// <summary>One way out of this device. The host can supply them; desktop systems list their own interfaces.</summary>
/// <param name="Id">Stable while the network lasts. A different network must have a different id.</param>
/// <param name="Default">The system already sends unbound traffic through this one.</param>
/// <param name="Bind">Ties a socket to this network. Null when the platform cannot do it.</param>
public sealed record NetworkUplink(string Id, IReadOnlyList<IPAddress> Addresses, bool Metered, bool Default,
    Action<Socket>? Bind = null, string? Nat64Prefix = null)
{
    internal static IReadOnlyList<NetworkUplink> FromSystem()
    {
        if (OperatingSystem.IsAndroid()) return [];
        IPAddress?[] preferred = [Source("1.1.1.1"), Source("2606:4700:4700::1111")];
        var found = new List<NetworkUplink>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var properties = adapter.GetIPProperties();
                var addresses = properties.UnicastAddresses.Select(entry => entry.Address).Where(address =>
                    !address.IsIPv6LinkLocal && !IPAddress.IsLoopback(address) && Helpers.Utilities.IsValidPeerAddress(address)).ToArray();
                bool isDefault = addresses.Any(address => preferred.Contains(address));
                // Sending around a VPN that carries the traffic of the system would reveal what it hides.
                if (IsTunnel(adapter)) { if (isDefault) return []; continue; }
                if (IsVirtual(adapter) || addresses.Length == 0 || !properties.GatewayAddresses.Any(HasRoute)) continue;
                found.Add(new NetworkUplink(adapter.Id, addresses,
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2, isDefault, Binder(adapter, properties)));
            }
            catch (NetworkInformationException swallowed) { QuicPunchLog.Recovered("Network interface not read", swallowed); }
        }
        return found;
    }

    private static bool HasRoute(GatewayIPAddressInformation gateway) =>
        !IPAddress.Any.Equals(gateway.Address) && !IPAddress.IPv6Any.Equals(gateway.Address);

    private static IPAddress? Source(string target)
    {
        try { return SecureNetwork.LocalAddressToward(new IPEndPoint(IPAddress.Parse(target), 443)); }
        catch (SocketException) { return null; } // Without that family there is no route.
    }

    private static bool IsTunnel(NetworkInterface adapter) => global::QuicPunch.QuicPunch.IsTunnelAdapter(adapter) ||
        new[] { "tap-", "tap0", "openvpn", "wireguard", "wintun", "vpn" }.Any(word =>
            adapter.Description.Contains(word, StringComparison.OrdinalIgnoreCase) || adapter.Name.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static bool IsVirtual(NetworkInterface adapter)
    {
        string name = adapter.Name, description = adapter.Description;
        return new[] { "docker", "veth", "br-", "virbr", "vboxnet", "vmnet" }.Any(word => name.StartsWith(word, StringComparison.OrdinalIgnoreCase)) ||
            new[] { "virtual", "hyper-v", "docker", "vmware", "virtualbox" }.Any(word => description.Contains(word, StringComparison.OrdinalIgnoreCase)) ||
            name.Contains("wsl", StringComparison.OrdinalIgnoreCase);
    }

    private static Action<Socket>? Binder(NetworkInterface adapter, IPInterfaceProperties properties)
    {
        if (OperatingSystem.IsWindows())
        {
            int index4 = adapter.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties().Index : 0;
            int index6 = adapter.Supports(NetworkInterfaceComponent.IPv6) ? properties.GetIPv6Properties().Index : 0;
            const int unicastInterface = 31; // IP_UNICAST_IF and IPV6_UNICAST_IF.
            return socket =>
            {
                if (index4 != 0) socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)unicastInterface, IPAddress.HostToNetworkOrder(index4));
                if (index6 != 0 && socket.AddressFamily == AddressFamily.InterNetworkV6)
                    socket.SetSocketOption(SocketOptionLevel.IPv6, (SocketOptionName)unicastInterface, index6);
            };
        }
        if (OperatingSystem.IsLinux())
        {
            byte[] name = Encoding.ASCII.GetBytes(adapter.Name + "\0");
            return socket => socket.SetRawSocketOption(1, 25, name); // SOL_SOCKET, SO_BINDTODEVICE.
        }
        return null;
    }
}
