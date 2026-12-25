namespace QuicPunch.Diagnostics;

// Qué impide conectar en la red actual. Decide solo con las pruebas que recibe; no consulta la red.

internal enum NetworkObstacle
{
    Offline, CaptivePortal, Clock, TlsInspection, ServersReplaced,
    Proxy, ProxyAuthentication, ProxyDenied, DnsBlocked, HttpsBlocked, NoInternet, UdpBlocked
}

/// <param name="Detail">Portal, issuer or proxy address. It comes from the network: show it as text, never trust it.</param>
internal sealed record NetworkProblem(NetworkObstacle Kind, string? Detail = null);

/// <param name="Status">HTTP status of the CONNECT request, or 0 if the proxy did not answer.</param>
internal sealed record ProxyAnswer(string Address, int Status, string[] Schemes);

internal sealed record NetworkEvidence
{
    public bool LinkUp { get; init; } = true;
    /// <summary>An encrypted DNS server or a discovery server was reached with a valid certificate.</summary>
    public bool TrustedHttps { get; init; }
    public bool PlainWeb { get; init; }
    public bool OtherHttps { get; init; }
    public string? Portal { get; init; }
    public string? InspectionIssuer { get; init; }
    public bool ServersReplaced { get; init; }
    public bool ClockWrong { get; init; }
    public ProxyAnswer? Proxy { get; init; }
    public bool UdpAnswered { get; init; }
    public bool UdpTested { get; init; }
}

internal static class NetworkAccess
{
    /// <summary>Problems in the order in which they must be solved; empty when nothing is proven.</summary>
    internal static NetworkProblem[] Evaluate(NetworkEvidence seen)
    {
        if (!seen.LinkUp) return [new(NetworkObstacle.Offline)];
        List<NetworkProblem> found = [];

        if (!seen.TrustedHttps)
        {
            if (seen.Portal != null) return [new(NetworkObstacle.CaptivePortal, seen.Portal)];
            if (seen.ClockWrong) found.Add(new(NetworkObstacle.Clock));
            if (seen.InspectionIssuer != null) found.Add(new(NetworkObstacle.TlsInspection, seen.InspectionIssuer));
            else if (seen.ServersReplaced) found.Add(new(NetworkObstacle.ServersReplaced));

            if (found.Count == 0)
                found.Add(seen.Proxy is { } proxy
                    ? new(proxy.Status switch
                    {
                        407 => NetworkObstacle.ProxyAuthentication,
                        403 => NetworkObstacle.ProxyDenied,
                        _ => NetworkObstacle.Proxy
                    }, proxy.Schemes.Length > 0 ? $"{proxy.Address} ({string.Join(", ", proxy.Schemes)})" : proxy.Address)
                    : new(seen.OtherHttps ? NetworkObstacle.DnsBlocked
                        : seen.PlainWeb || seen.UdpAnswered ? NetworkObstacle.HttpsBlocked : NetworkObstacle.NoInternet));
        }

        // El silencio de UDP solo significa bloqueo si se preguntó de verdad y hay salida por otro lado.
        bool reachable = seen.TrustedHttps || seen.OtherHttps || seen.PlainWeb || seen.ClockWrong ||
            seen.InspectionIssuer != null || seen.Proxy is { Status: > 0 };
        if (!seen.UdpAnswered && seen.UdpTested && reachable) found.Add(new(NetworkObstacle.UdpBlocked));
        return [.. found];
    }
}
