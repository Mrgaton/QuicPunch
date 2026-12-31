using QuicPunch.Discovery.PortMapping;

namespace QuicNet.Networking;

// appRule is the rule that applies to this program: Allow, Block, None, or empty when it cannot be determined.
public sealed record HostFirewallProfile(string name, string enabled, string defaultInboundAction, string allowInboundRules, string appRule = "")
{
    public bool blocksApp => enabled == "True" && (allowInboundRules == "False" || appRule == "Block" ||
        (appRule == "None" && defaultInboundAction != "Allow"));
}
internal sealed record DirectNetworkStatus(bool lanListening, int lanPort, string? mappingProtocol, bool canCheckFirewall,
    RouterPortMappingStatus routerPorts, bool largeTransfersOverMobileData);
