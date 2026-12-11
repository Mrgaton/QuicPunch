using QuicPunch.Discovery.PortMapping;

namespace QuicNet.Networking;

public sealed record HostFirewallProfile(string name, string enabled, string defaultInboundAction, string allowInboundRules);
internal sealed record DirectNetworkStatus(bool lanListening, int lanPort, string? mappingProtocol, bool canCheckFirewall,
    RouterPortMappingStatus routerPorts);
