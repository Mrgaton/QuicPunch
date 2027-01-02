using System.Globalization;

namespace QuicNet.Vpn;

/// <summary>Qué puede abrir otro equipo en este. Solo hay reglas de permitir, así que el orden no importa.</summary>
internal sealed class VpnAccessRules
{
    private const int MaximumRules = 64;
    internal const byte Icmp = 1, Tcp = 6, Udp = 17;
    public static readonly VpnAccessRules All = new(true, []);
    public static readonly VpnAccessRules None = new(false, []);
    private readonly (byte Protocol, ushort First, ushort Last)[] _rules;

    public bool IsAll { get; }

    private VpnAccessRules(bool all, (byte, ushort, ushort)[] rules) { IsAll = all; _rules = rules; }

    public static VpnAccessRules Parse(string? text)
    {
        string[] entries = (text ?? "").ToLowerInvariant().Split([',', ' ', '\r', '\n', '\t', ';'], StringSplitOptions.RemoveEmptyEntries);
        if (entries is ["all"]) return All;
        if (entries is ["none"]) return None;
        if (entries.Length is 0 or > MaximumRules)
            throw new InvalidDataException($"Indica «all», «none» o hasta {MaximumRules} reglas como icmp, tcp/22 o udp/27000-27050.");
        return new(false, entries.Select(ParseRule).Distinct().OrderBy(rule => rule.Protocol).ThenBy(rule => rule.First).ThenBy(rule => rule.Last).ToArray());
    }

    private static (byte Protocol, ushort First, ushort Last) ParseRule(string entry)
    {
        string[] parts = entry.Split('/');
        byte protocol = parts[0] switch
        {
            "icmp" => Icmp, "tcp" => Tcp, "udp" => Udp,
            _ => throw new InvalidDataException($"«{entry}» no es una regla válida. Usa icmp, tcp/22 o udp/27000-27050.")
        };
        if (parts.Length == 1) return (protocol, 0, ushort.MaxValue);
        string[] range = parts.Length == 2 && protocol != Icmp ? parts[1].Split('-') : [];
        if (range.Length is not (1 or 2) || !Port(range[0], out ushort first) || !Port(range[^1], out ushort last) || last < first)
            throw new InvalidDataException($"«{entry}» no tiene un puerto o un intervalo válido, del 1 al 65535.");
        return (protocol, first, last);

        static bool Port(string value, out ushort port) =>
            ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port != 0;
    }

    public bool Allows(byte protocol, ushort port)
    {
        if (IsAll) return true;
        foreach (var rule in _rules)
            if (rule.Protocol == protocol && port >= rule.First && port <= rule.Last) return true;
        return false;
    }

    public override string ToString() => IsAll ? "all" : _rules.Length == 0 ? "none" : string.Join(", ", _rules.Select(rule =>
    {
        string protocol = rule.Protocol switch { Icmp => "icmp", Tcp => "tcp", _ => "udp" };
        return rule is { First: 0, Last: ushort.MaxValue } ? protocol : rule.First == rule.Last ? $"{protocol}/{rule.First}" : $"{protocol}/{rule.First}-{rule.Last}";
    }));
}
