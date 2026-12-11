namespace QuicNet.Vpn;

// Local consent. A signed membership alone cannot install routes or make this device an exit.
internal sealed record VpnZoneRouting(string? Gateway, string[] Routes, bool Forward)
{
    public static VpnZoneRouting? Parse(VpnZone zone, string local, string? gateway, string? text, bool forward)
    {
        if (text is { Length: > 4096 }) throw new InvalidDataException("La lista de rutas es demasiado larga.");
        string[] entries = (text ?? "").Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length > 32) throw new InvalidDataException("Puedes configurar hasta 32 rutas.");
        if (!forward && string.IsNullOrWhiteSpace(gateway) && entries.Length == 0) return null;
        if (forward == !string.IsNullOrWhiteSpace(gateway) || entries.Length == 0)
            throw new InvalidDataException("Elige una salida o comparte rutas desde este equipo e indica sus destinos.");
        if (!forward && (!VpnZone.IsIdentity(gateway) || VpnZone.SameIdentity(gateway!, local) ||
            !zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, gateway!))))
            throw new InvalidDataException("La salida debe ser otro dispositivo de la zona.");
        var network = zone.Validate();
        var routes = entries.Select(Ipv4Prefix.Parse).Distinct().OrderBy(route => route.Network).ThenBy(route => route.Length).ToArray();
        if (routes.Any(route => route.Length != 0 && VpnZone.Overlaps(route, network)))
            throw new InvalidDataException("Las rutas adicionales deben quedar fuera de la subred de la zona.");
        if (routes.Any(route => route.Length == 0) && routes.Length != 1)
            throw new InvalidDataException("Usa 0.0.0.0/0 por sí sola para una salida IPv4 completa.");
        return new(forward ? null : gateway!.ToUpperInvariant(), routes.Select(route => route.ToString()).ToArray(), forward);
    }

    public bool Matches(VpnZoneRouting? other) => other != null && Gateway == other.Gateway && Forward == other.Forward && Routes.SequenceEqual(other.Routes);
}
