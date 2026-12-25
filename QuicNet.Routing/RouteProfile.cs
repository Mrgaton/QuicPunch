// La política de una aplicación: qué túnel usa y las excepciones por destino.
using System.Net;
using System.Net.Sockets;

namespace QuicNet.Routing;

/// <summary>
/// Sends the destinations that match to another tunnel. <paramref name="Destination"/> is "*", a host name,
/// "*.example.com" (the domain and its subdomains), an address or a network such as "10.0.0.0/8". Networks only
/// match applications that connect by address: names are never resolved here, because that would leak them.
/// </summary>
public sealed record RouteRule(string Destination, string Tunnel, int Port = 0)
{
    public bool Matches(string host, int port)
    {
        if (Port != 0 && Port != port) return false;
        if (Destination == "*") return true;
        host = host.TrimEnd('.');
        if (Destination.StartsWith("*.", StringComparison.Ordinal))
            return host.EndsWith(Destination[1..], StringComparison.OrdinalIgnoreCase) || host.Equals(Destination[2..], StringComparison.OrdinalIgnoreCase);
        if (!IPAddress.TryParse(host, out var address)) return host.Equals(Destination.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (Destination.Contains('/')) return IPNetwork.TryParse(Destination, out var network) && network.Contains(address);
        return IPAddress.TryParse(Destination, out var single) && single.Equals(address);
    }
}

public sealed record RouteProfile
{
    /// <summary>Built-in target of a rule: leave from this device.</summary>
    public const string Direct = "direct";

    /// <summary>Built-in target of a rule: refuse.</summary>
    public const string Block = "block";

    public required string Name { get; init; }

    /// <summary>The tunnel of every destination that no rule matches.</summary>
    public required string Tunnel { get; init; }

    /// <summary>The first rule that matches wins.</summary>
    public IReadOnlyList<RouteRule> Rules { get; init; } = [];

    /// <summary>
    /// What happens when the tunnel fails. False, the default, fails the connection. True lets it leave directly,
    /// which exposes it to the local network.
    /// </summary>
    public bool AllowDirectFallback { get; init; }

    public string Select(string host, int port)
    {
        // Nunca se sale hacia este mismo equipo: ni bucles ni acceso a servicios locales a través de la pasarela.
        if (IsThisDevice(host)) return Block;
        foreach (var rule in Rules)
            if (rule.Matches(host, port)) return rule.Tunnel;
        return Tunnel;
    }

    /// <summary>Loopback, unspecified, link-local, multicast or "localhost": never a destination of a tunnel.</summary>
    public static bool IsThisDevice(string host)
    {
        host = host.TrimEnd('.');
        if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out var address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return address.IsIPv6LinkLocal || address.IsIPv6Multicast;
        byte first = address.GetAddressBytes()[0];
        return first is 0 or >= 224 || first == 169 && address.GetAddressBytes()[1] == 254;
    }
}
