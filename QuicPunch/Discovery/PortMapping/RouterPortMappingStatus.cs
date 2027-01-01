using System.Text.Json.Serialization;

namespace QuicPunch.Discovery.PortMapping;

public enum RouterPortMappingMode
{
    Automatic,
    Pcp,
    NatPmp,
    Upnp,
    Disabled
}

public sealed record RouterPortMappingAttempt(
    [property: JsonPropertyName("protocol")] string Protocol,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp,
    [property: JsonPropertyName("detail")] string? Detail = null);

public sealed record RouterPortLease(
    [property: JsonPropertyName("purpose")] string Purpose,
    [property: JsonPropertyName("protocol")] string Protocol,
    [property: JsonPropertyName("internalPort")] int InternalPort,
    [property: JsonPropertyName("externalPort")] int ExternalPort,
    [property: JsonPropertyName("externalAddress")] string? ExternalAddress,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset? ExpiresAt);

public sealed record RouterPortMappingStatus(
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("listenerPort")] int? ListenerPort,
    [property: JsonPropertyName("leases")] RouterPortLease[] Leases,
    [property: JsonPropertyName("attempts")] RouterPortMappingAttempt[] Attempts);
