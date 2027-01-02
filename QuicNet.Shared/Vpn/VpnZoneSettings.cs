using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuicNet.Serialization;

namespace QuicNet.Vpn;

/// <summary>Cómo trata este equipo a un miembro concreto. Nada de esto viaja firmado ni lo decide el propietario.</summary>
internal sealed record VpnPeerSettings
{
    public string Identity { get; init; } = "";
    public bool Blocked { get; init; }
    /// <summary>Después de esta hora el equipo queda fuera. Si la red es nuestra, además se le retira de ella.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? Until { get; init; }
    /// <summary>Nulo hereda lo de la red.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Allow { get; init; }
    /// <summary>Bits por segundo; 0 es sin límite.</summary>
    public long UploadLimit { get; init; }
    public long DownloadLimit { get; init; }
    /// <summary>Nulo lo calcula la conexión.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Mtu { get; init; }
    /// <summary>Redes de fuera de la VPN que se envían por este equipo.</summary>
    public string[] Routes { get; init; } = [];
    /// <summary>Las de <see cref="Routes"/> que ese equipo ya aceptó alguna vez. Solo estas se instalan en el sistema.</summary>
    public string[] Agreed { get; init; } = [];
    /// <summary>Redes que se le comparten. Nulo hereda lo de la red; vacío, ninguna.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Forward { get; init; }
    /// <summary>Redes reales desde las que puede conectarse. Vacío, desde cualquiera.</summary>
    public string[] From { get; init; } = [];

    internal bool IsDefault => !Blocked && Until == null && Allow == null && UploadLimit == 0 && DownloadLimit == 0 && Mtu == null &&
        Forward == null && Routes.Length == 0 && From.Length == 0;
    internal bool IsOpen(DateTimeOffset now) => !Blocked && (Until is not { } until || until > now);
}

/// <summary>Decisiones locales sobre una red. Ser miembro no instala rutas ni convierte este equipo en salida.</summary>
internal sealed record VpnZoneSettings
{
    internal const int MaximumRoutes = 32;
    internal const long MinimumLimit = 64_000, MaximumLimit = 100_000_000_000;
    internal static readonly VpnZoneSettings Default = new();

    public string Allow { get; init; } = "all";
    public long UploadLimit { get; init; }
    public long DownloadLimit { get; init; }
    /// <summary>Redes de este lado que se comparten con los miembros.</summary>
    public string[] Forward { get; init; } = [];
    public VpnPeerSettings[] Peers { get; init; } = [];

    internal VpnPeerSettings Peer(string identity) =>
        Peers.FirstOrDefault(peer => VpnZone.SameIdentity(peer.Identity, identity)) ?? new() { Identity = identity };

    internal VpnZoneSettings With(VpnPeerSettings peer) =>
        this with { Peers = [.. Peers.Where(item => !VpnZone.SameIdentity(item.Identity, peer.Identity)), peer] };

    internal string[] OfferedTo(string identity) => Peer(identity).Forward ?? Forward;
    internal string[] Offered => [.. Forward.Concat(Peers.SelectMany(peer => peer.Forward ?? [])).Distinct().Order()];
    internal string[] Installed => [.. Peers.SelectMany(peer => peer.Routes.Intersect(peer.Agreed)).Distinct().Order()];
    internal IEnumerable<Ipv4Prefix> AllRoutes => Peers.SelectMany(peer => peer.Routes).Select(Ipv4Prefix.Parse);

    internal bool Same(VpnZoneSettings other) => ReferenceEquals(this, other) ||
        JsonSerializer.Serialize(this, SharedJsonContext.Default.VpnZoneSettings) == JsonSerializer.Serialize(other, SharedJsonContext.Default.VpnZoneSettings);

    /// <summary>Lo mismo que <see cref="Normalize"/>, pero si el propietario ha cambiado la subred descarta las redes que ya no caben.</summary>
    internal VpnZoneSettings Fit(VpnZone zone, string local = "")
    {
        try { return Normalize(zone, local); }
        catch (InvalidDataException)
        { return (this with { Forward = [], Peers = [.. (Peers ?? []).Select(peer => peer with { Routes = [], Agreed = [], Forward = null })] }).Normalize(zone, local); }
    }

    /// <summary>Comprueba los valores y los deja en su forma canónica. De quien ya no es miembro solo conserva el bloqueo.</summary>
    internal VpnZoneSettings Normalize(VpnZone zone, string local)
    {
        var subnet = zone.Validate();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var peers = (Peers ?? []).Where(peer => peer != null && !VpnZone.SameIdentity(peer.Identity ?? "", local) &&
            (zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, peer.Identity ?? "")) || peer.Blocked && VpnZone.IsIdentity(peer.Identity))).Select(peer =>
        {
            if (!seen.Add(peer.Identity)) throw new InvalidDataException("Un equipo aparece dos veces en la configuración.");
            if (!zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, peer.Identity)))
                return new VpnPeerSettings { Identity = peer.Identity.ToUpperInvariant(), Blocked = true };
            if (peer.Mtu is { } mtu) VpnZoneStore.ValidateMtu(mtu);
            string[] routes = Networks(peer.Routes, subnet);
            return peer with
            {
                Identity = peer.Identity.ToUpperInvariant(),
                Allow = string.IsNullOrWhiteSpace(peer.Allow) ? null : VpnAccessRules.Parse(peer.Allow).ToString(),
                UploadLimit = Limit(peer.UploadLimit), DownloadLimit = Limit(peer.DownloadLimit),
                Routes = routes, Agreed = [.. (peer.Agreed ?? []).Intersect(routes)],
                Forward = peer.Forward == null ? null : Networks(peer.Forward, subnet),
                From = [.. (peer.From ?? []).Select(ParseRealNetwork).Distinct()]
            };
        }).Where(peer => !peer.IsDefault).OrderBy(peer => peer.Identity, StringComparer.Ordinal).ToArray();

        var result = this with
        {
            Allow = VpnAccessRules.Parse(Allow).ToString(), UploadLimit = Limit(UploadLimit), DownloadLimit = Limit(DownloadLimit),
            Forward = Networks(Forward, subnet), Peers = peers
        };
        var used = peers.SelectMany(peer => peer.Routes).ToArray();
        if (used.Length > MaximumRoutes || result.Offered.Length > MaximumRoutes)
            throw new InvalidDataException($"Puedes configurar hasta {MaximumRoutes} redes.");
        if (used.Distinct().Count() != used.Length)
            throw new InvalidDataException("Dos equipos no pueden llevar la misma red: el tráfico no sabría por cuál salir.");
        if (used.Length > 0 && result.Offered.Length > 0)
            throw new InvalidDataException("En una misma VPN este equipo puede usar redes de otros o compartir las suyas, pero no ambas cosas.");
        return result;
    }

    internal static string[] Split(string? text) => (text ?? "").Split([',', ' ', '\r', '\n', '\t', ';'], StringSplitOptions.RemoveEmptyEntries);

    internal static Ipv4Prefix ParseNetwork(string text)
    {
        try { return Ipv4Prefix.Parse(text.Contains('/') ? text : text + "/32"); }
        catch (InvalidDataException) { throw new InvalidDataException($"«{text}» no es una red IPv4. Ejemplo: 192.168.50.0/24."); }
    }

    private static string[] Networks(string[]? values, Ipv4Prefix subnet)
    {
        var networks = (values ?? []).Select(ParseNetwork).Distinct().OrderBy(route => route.Network).ThenBy(route => route.Length).ToArray();
        if (networks.Any(route => route.Length != 0 && VpnZone.Overlaps(route, subnet)))
            throw new InvalidDataException($"Las redes adicionales deben quedar fuera de {subnet}, que ya es la de la VPN.");
        return [.. networks.Select(route => route.ToString())];
    }

    internal static string ParseRealNetwork(string text)
    {
        string[] parts = text.Trim().Split('/');
        if (parts.Length <= 2 && IPAddress.TryParse(parts[0], out var address) && address.ScopeIdOrZero() == 0)
        {
            byte[] bytes = address.GetAddressBytes();
            int length = bytes.Length * 8;
            if (parts.Length == 1 || int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out length) && length <= bytes.Length * 8)
            {
                for (int bit = length; bit < bytes.Length * 8; bit++) bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
                return $"{new IPAddress(bytes)}/{length}";
            }
        }
        throw new InvalidDataException($"«{text}» no es una dirección ni una red. Ejemplos: 203.0.113.7 o 2001:db8::/32.");
    }

    private static long Limit(long value) => value is 0 or (>= MinimumLimit and <= MaximumLimit) ? value
        : throw new InvalidDataException("El límite de velocidad debe estar entre 64 kbit/s y 100 Gbit/s, o ser 0 para no limitar.");

    internal static string FormatLimit(long value) => value switch
    {
        0 => "0",
        _ when value % 1_000_000_000 == 0 => value / 1_000_000_000 + "G",
        _ when value % 1_000_000 == 0 => value / 1_000_000 + "M",
        _ when value % 1000 == 0 => value / 1000 + "K",
        _ => value.ToString(CultureInfo.InvariantCulture)
    };

    internal static long ParseLimit(string text)
    {
        string value = text.Trim().ToUpperInvariant();
        decimal unit = value.Length == 0 ? 0 : value[^1] switch { 'K' => 1000, 'M' => 1_000_000, 'G' => 1_000_000_000, _ => 1 };
        if (unit > 1) value = value[..^1].TrimEnd();
        if (unit == 0 || !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number) || number > 1_000_000_000_000)
            throw new InvalidDataException($"«{text}» no es una velocidad. Ejemplos en bits por segundo: 500K, 20M o 1G.");
        return Limit((long)Math.Min(number * unit, long.MaxValue / 2));
    }
}

file static class AddressExtensions
{
    internal static long ScopeIdOrZero(this IPAddress address) => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? address.ScopeId : 0;
}

/// <summary>Forma anterior de guardar las rutas: una sola salida por red. Solo se lee, para convertirla.</summary>
internal sealed record VpnZoneRouting(string? Gateway, string[] Routes, bool Forward)
{
    // Ya estaban en uso: se dan por aceptadas para que al actualizar el tráfico no salga un momento por fuera.
    internal VpnZoneSettings Convert() => Forward ? new() { Forward = Routes } : Gateway == null ? new() :
        new() { Peers = [new() { Identity = Gateway, Routes = Routes, Agreed = Routes }] };
}
