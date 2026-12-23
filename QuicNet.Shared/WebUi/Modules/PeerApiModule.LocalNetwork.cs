using System.Net.NetworkInformation;

namespace QuicNet.WebUi.Modules;

// Names of this device's networks, so a local invitation reads "Wi-Fi" instead of only an address.
internal sealed partial class PeerApiModule
{
    private static Dictionary<string, string> LocalNetworkNames()
    {
        var names = new Dictionary<string, string>();
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var address in network.GetIPProperties().UnicastAddresses)
                    names.TryAdd(address.Address.ToString(), network.Name);
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }
        return names;
    }
}
