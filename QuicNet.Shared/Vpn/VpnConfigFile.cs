// El archivo .conf de una red privada: lectura estricta, escritura y cambio que conserva los comentarios del usuario.
using System.Globalization;
using System.Text;

namespace QuicNet.Vpn;

/// <summary>Un [Peer]. <see cref="Address"/> es su IP dentro de la VPN; las demás de AllowedIPs están en sus rutas.</summary>
internal sealed record VpnConfigPeer(int Line, string Identity, string Name, string? Address, VpnPeerSettings Settings);

/// <summary>Lo que dice un archivo, sin compararlo todavía con ninguna red.</summary>
internal sealed record VpnConfig
{
    public string? Name { get; init; }
    public VpnZoneKind Kind { get; init; } = VpnZoneKind.Services;
    public string Address { get; init; } = "";
    public string Subnet { get; init; } = "";
    public int Mtu { get; init; } = 1420;
    public VpnZoneSettings Settings { get; init; } = new();
    public Guid? Id { get; init; }
    public string? Owner { get; init; }
    public bool AddressRequests { get; init; }
    public bool Isolated { get; init; }
    public string? Invitation { get; init; }
    public VpnConfigPeer[] Peers { get; init; } = [];
}

internal static class VpnConfigFile
{
    internal const int MaximumLength = 512 * 1024;
    private const string Interface = "Interface", Zone = "Zone", Peer = "Peer";

    // --- Escritura ---

    /// <param name="local">El equipo que va a usar el archivo: es su [Interface] y no aparece como [Peer].</param>
    internal static string Write(VpnZone zone, VpnZoneSettings settings, int mtu, string local, string? invitation = null, string? previous = null)
    {
        var self = zone.Members.FirstOrDefault(member => VpnZone.SameIdentity(member.Identity, local));
        var subnet = zone.Validate();
        List<Section> sections =
        [
            new(Interface, null,
            [
                ("Name", Quote(zone.Name)), ("Type", zone.Kind == VpnZoneKind.Games ? "games" : "services"),
                ("Address", $"{self?.Address ?? Ipv4Prefix.Format(subnet.Network)}/{subnet.Length}"),
                ("MTU", mtu.ToString(CultureInfo.InvariantCulture)), ("Allow", settings.Allow),
                .. Optional("Forward", settings.Forward), .. Limits(settings.UploadLimit, settings.DownloadLimit)
            ]),
            new(Zone, null,
            [
                ("Id", zone.Id.ToString()), ("Owner", zone.Owner), ("AddressRequests", Flag(zone.AllowAddressRequests)), ("Isolated", Flag(zone.Isolated)),
                .. invitation == null ? [] : new[] { ("Invitation", invitation) }
            ])
        ];
        foreach (var member in zone.Members.Where(member => !VpnZone.SameIdentity(member.Identity, local)))
        {
            var peer = settings.Peer(member.Identity);
            List<(string, string)> lines =
            [
                ("Name", Quote(member.Name)), ("Identity", member.Identity),
                ("AllowedIPs", string.Join(", ", peer.Routes.Prepend(member.Address + "/32")))
            ];
            if (peer.Blocked) lines.Add(("Enabled", "false"));
            if (peer.Until is { } until) lines.Add(("Until", until.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)));
            if (peer.Allow is { } allow) lines.Add(("Allow", allow));
            if (peer.Forward is { } forward) lines.Add(("Forward", forward.Length == 0 ? "none" : string.Join(", ", forward)));
            lines.AddRange(Optional("AllowedEndpoints", peer.From));
            lines.AddRange(Limits(peer.UploadLimit, peer.DownloadLimit));
            if (peer.Mtu is { } own) lines.Add(("MTU", own.ToString(CultureInfo.InvariantCulture)));
            sections.Add(new(Peer, member.Identity, lines));
        }
        return previous == null ? Render(sections) : Merge(previous, sections);
    }

    private static string Flag(bool value) => value ? "true" : "false";
    private static (string, string)[] Optional(string key, string[] values) => values.Length == 0 ? [] : [(key, string.Join(", ", values))];
    private static (string, string)[] Limits(long upload, long download) =>
    [
        .. upload == 0 ? [] : new[] { ("UploadLimit", VpnZoneSettings.FormatLimit(upload)) },
        .. download == 0 ? [] : new[] { ("DownloadLimit", VpnZoneSettings.FormatLimit(download)) }
    ];

    private sealed record Section(string Kind, string? Identity, List<(string Key, string Value)> Values);

    private static string Render(IEnumerable<Section> sections) =>
        string.Join("\n", sections.Select(section => $"[{section.Kind}]\n" + string.Concat(section.Values.Select(item => $"{item.Key} = {item.Value}\n"))));

    /// <summary>Cambia solo los valores distintos. Los comentarios, el orden y los espacios que puso el usuario se quedan.</summary>
    private static string Merge(string previous, List<Section> sections)
    {
        var blocks = new List<(string Kind, List<string> Lines)> { ("", []) };
        foreach (string line in previous.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
        {
            string text = Content(line);
            if (text.StartsWith('[') && text.EndsWith(']')) blocks.Add((text[1..^1].Trim(), [line]));
            else blocks[^1].Lines.Add(line);
        }
        var pending = new List<Section>(sections);
        var result = new StringBuilder();
        foreach (string line in blocks[0].Lines) result.Append(line).Append('\n');
        foreach (var (kind, lines) in blocks.Skip(1))
        {
            string? identity = lines.Select(Pair).FirstOrDefault(pair => Is(pair?.Key, "Identity"))?.Value;
            var section = pending.FirstOrDefault(item => Is(item.Kind, kind) && (item.Identity == null || Is(item.Identity, identity)));
            if (section == null) continue;
            pending.Remove(section);
            var values = new List<(string Key, string Value)>(section.Values);
            var kept = new List<string>();
            foreach (string line in lines)
            {
                if (Pair(line) is not { } pair) { kept.Add(line); continue; }
                int index = values.FindIndex(item => Is(item.Key, pair.Key));
                if (index < 0) continue;
                string value = values[index].Value;
                values.RemoveAt(index);
                int comment = Comment(line);
                kept.Add(pair.Value == value ? line : $"{line[..line.IndexOf('=')].TrimEnd()} = {value}{(comment < 0 ? "" : " " + line[comment..])}");
            }
            int end = kept.Count;
            while (end > 1 && string.IsNullOrWhiteSpace(kept[end - 1])) end--;
            kept.InsertRange(end, values.Select(item => $"{item.Key} = {item.Value}"));
            foreach (string line in kept) result.Append(line).Append('\n');
        }
        string merged = result.ToString().TrimEnd('\n') + "\n";
        return pending.Count == 0 ? merged : merged + "\n" + Render(pending);
    }

    private static bool Is(string? first, string? second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    private static string Content(string line) => (Comment(line) is >= 0 and var comment ? line[..comment] : line).Trim();

    /// <summary>Posición del comentario, sin contar las almohadillas que van entre comillas.</summary>
    private static int Comment(string line)
    {
        bool quoted = false;
        for (int index = 0; index < line.Length; index++)
        {
            if (line[index] == '\\' && quoted) index++;
            else if (line[index] == '"') quoted = !quoted;
            else if (line[index] == '#' && !quoted) return index;
        }
        return -1;
    }

    /// <summary>Los nombres los eligen otros equipos: un salto de línea no puede añadir claves ni secciones.</summary>
    internal static string Clean(string name) => string.Concat(name.Select(letter => char.IsControl(letter) || letter is '\u2028' or '\u2029' ? ' ' : letter)).Trim();
    private static string Quote(string name)
    {
        string clean = Clean(name);
        return clean.Length > 0 && clean.IndexOfAny(['#', '"', '\\']) < 0 ? clean : '"' + clean.Replace("\\", "\\\\").Replace("\"", "\\\"") + '"';
    }
    private static string ReadName(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"') return value;
        var name = new StringBuilder();
        for (int index = 1; index < value.Length - 1; index++)
        {
            if (value[index] == '\\' && index + 1 < value.Length - 1) index++;
            name.Append(value[index]);
        }
        return name.ToString();
    }
    private static (string Key, string Value)? Pair(string line)
    {
        string text = Content(line);
        int equals = text.IndexOf('=');
        return equals <= 0 || text[0] == '[' ? null : (text[..equals].Trim(), text[(equals + 1)..].Trim());
    }

    // --- Lectura ---

    /// <summary>Una clave desconocida o repetida es un error: callarlo dejaría al usuario creyendo que su regla se aplica.</summary>
    internal static VpnConfig Read(string text)
    {
        if (text.Length > MaximumLength) throw new InvalidDataException("El archivo es demasiado grande.");
        var sections = new List<(string Kind, int Line, Dictionary<string, (string Value, int Line)> Values)>();
        string[] lines = text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            int number = index + 1;
            string content = Content(lines[index]);
            if (content.Length == 0) continue;
            if (content[0] == '[')
            {
                string kind = content.EndsWith(']') ? content[1..^1].Trim() : "";
                kind = new[] { Interface, Zone, Peer }.FirstOrDefault(name => Is(name, kind)) ?? throw Error(number, $"«{content}» no es una sección. Usa [Interface], [Zone] o [Peer].");
                if (kind != Peer && sections.Any(section => section.Kind == kind)) throw Error(number, $"[{kind}] aparece dos veces.");
                sections.Add((kind, number, new(StringComparer.OrdinalIgnoreCase)));
                continue;
            }
            if (Pair(content) is not { } pair) throw Error(number, "falta «Clave = valor».");
            if (sections.Count == 0) throw Error(number, "falta [Interface] antes de la primera clave.");
            var (current, _, values) = sections[^1];
            if (Is(pair.Key, "PrivateKey"))
                throw Error(number, "es un archivo de WireGuard. Borra PrivateKey (aquí cada equipo usa su identidad) y cambia PublicKey por Identity.");
            if (Is(pair.Key, "PublicKey")) throw Error(number, "QuicNet usa Identity, la identidad de 64 dígitos del otro equipo, en lugar de PublicKey.");
            if (!Keys(current).Contains(pair.Key, StringComparer.OrdinalIgnoreCase)) throw Error(number, $"«{pair.Key}» no existe en [{current}].");
            if (pair.Value.Length == 0) throw Error(number, $"«{pair.Key}» no tiene valor.");
            if (!values.TryAdd(pair.Key, (pair.Value, number)))
            {
                if (!Is(pair.Key, "AllowedIPs") && !Is(pair.Key, "Allow") && !Is(pair.Key, "Forward") && !Is(pair.Key, "AllowedEndpoints"))
                    throw Error(number, $"«{pair.Key}» está repetida.");
                values[pair.Key] = (values[pair.Key].Value + ", " + pair.Value, values[pair.Key].Line);
            }
        }

        var main = sections.FirstOrDefault(section => section.Kind == Interface);
        if (main.Values == null) throw new InvalidDataException("Falta la sección [Interface].");
        var zone = sections.FirstOrDefault(section => section.Kind == Zone).Values ?? new(StringComparer.OrdinalIgnoreCase);
        var (address, subnet) = Required(main.Values, main.Line, "Address", value =>
        {
            var prefix = VpnZone.ParseSubnet(VpnZoneSettings.ParseNetwork(value).ToString());
            return (Ipv4Prefix.Format(Ipv4Prefix.Address(value.Split('/')[0].Trim())), prefix);
        });
        var peers = sections.Where(section => section.Kind == Peer).Select(section => ReadPeer(section.Line, section.Values, subnet)).ToArray();
        foreach (var repeated in peers.GroupBy(peer => peer.Identity).Where(group => group.Count() > 1))
            throw Error(repeated.Last().Line, $"la identidad de {repeated.Last().Name} aparece dos veces.");
        return new()
        {
            Name = Value(main.Values, "Name", ReadName), Address = address, Subnet = subnet.ToString(),
            Kind = Value(main.Values, "Type", value => value.ToLowerInvariant() switch
            {
                "games" => VpnZoneKind.Games, "services" => VpnZoneKind.Services,
                _ => throw new InvalidDataException("Type es «games» o «services».")
            }, VpnZoneKind.Services),
            Mtu = Value(main.Values, "MTU", ReadMtu, 1420),
            Settings = new()
            {
                Allow = Value(main.Values, "Allow", value => VpnAccessRules.Parse(value).ToString()) ?? "all",
                Forward = Value(main.Values, "Forward", ReadNetworks) ?? [],
                UploadLimit = Value(main.Values, "UploadLimit", VpnZoneSettings.ParseLimit), DownloadLimit = Value(main.Values, "DownloadLimit", VpnZoneSettings.ParseLimit),
                Peers = [.. peers.Select(peer => peer.Settings)]
            },
            Id = zone.ContainsKey("Id") ? Value(zone, "Id", value => Guid.TryParse(value, out var id) && id != Guid.Empty ? id : throw new InvalidDataException("Id no es válido.")) : null,
            Owner = Value(zone, "Owner", ReadIdentity), Invitation = Value(zone, "Invitation", value => value),
            AddressRequests = Value(zone, "AddressRequests", ReadFlag), Isolated = Value(zone, "Isolated", ReadFlag), Peers = peers
        };
    }

    private static string[] Keys(string section) => section switch
    {
        Interface => ["Name", "Type", "Address", "MTU", "Allow", "Forward", "UploadLimit", "DownloadLimit"],
        Zone => ["Id", "Owner", "AddressRequests", "Isolated", "Invitation"],
        _ => ["Name", "Identity", "AllowedIPs", "Enabled", "Until", "Allow", "Forward", "AllowedEndpoints", "UploadLimit", "DownloadLimit", "MTU"]
    };

    private static VpnConfigPeer ReadPeer(int line, Dictionary<string, (string Value, int Line)> values, Ipv4Prefix subnet)
    {
        string identity = Required(values, line, "Identity", ReadIdentity);
        string? address = null;
        var routes = new List<string>();
        foreach (string entry in VpnZoneSettings.Split(values.GetValueOrDefault("AllowedIPs").Value))
        {
            int at = values["AllowedIPs"].Line;
            Ipv4Prefix prefix;
            try { prefix = VpnZoneSettings.ParseNetwork(entry); } catch (InvalidDataException ex) { throw Error(at, ex.Message); }
            if (prefix.Length == 32 && subnet.Contains(prefix.Network))
            {
                if (address != null) throw Error(at, $"un equipo solo puede tener una IP dentro de {subnet}.");
                address = Ipv4Prefix.Format(prefix.Network);
            }
            else routes.Add(prefix.ToString());
        }
        return new(line, identity, Value(values, "Name", ReadName) ?? "Dispositivo " + identity[..6], address, new()
        {
            Identity = identity, Routes = [.. routes], Blocked = !Value(values, "Enabled", ReadFlag, true),
            Until = values.ContainsKey("Until") ? Value(values, "Until", ReadDate) : null,
            Allow = Value(values, "Allow", value => VpnAccessRules.Parse(value).ToString()), Forward = Value(values, "Forward", ReadNetworks),
            From = Value(values, "AllowedEndpoints", value => VpnZoneSettings.Split(value).Select(VpnZoneSettings.ParseRealNetwork).ToArray()) ?? [],
            UploadLimit = Value(values, "UploadLimit", VpnZoneSettings.ParseLimit), DownloadLimit = Value(values, "DownloadLimit", VpnZoneSettings.ParseLimit),
            Mtu = values.ContainsKey("MTU") ? Value(values, "MTU", ReadMtu) : null
        });
    }

    private static string[] ReadNetworks(string value) =>
        Is(value, "none") ? [] : [.. VpnZoneSettings.Split(value).Select(entry => VpnZoneSettings.ParseNetwork(entry).ToString())];
    private static string ReadIdentity(string value) => VpnZone.IsIdentity(value) ? value.ToUpperInvariant()
        : throw new InvalidDataException("una identidad son 64 dígitos hexadecimales.");
    private static bool ReadFlag(string value) => value.ToLowerInvariant() switch
    {
        "true" or "yes" or "on" => true, "false" or "no" or "off" => false,
        _ => throw new InvalidDataException("el valor es «true» o «false».")
    };
    private static DateTimeOffset ReadDate(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.ToUniversalTime()
            : throw new InvalidDataException("la fecha va como 2027-02-01 o 2027-02-01T18:30:00Z.");
    private static int ReadMtu(string value)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int mtu)) mtu = 0;
        VpnZoneStore.ValidateMtu(mtu);
        return mtu;
    }

    private static T? Value<T>(Dictionary<string, (string Value, int Line)> values, string key, Func<string, T> read, T? missing = default)
    {
        if (!values.TryGetValue(key, out var entry)) return missing;
        try { return read(entry.Value); }
        catch (InvalidDataException ex) { throw Error(entry.Line, ex.Message); }
    }

    private static T Required<T>(Dictionary<string, (string Value, int Line)> values, int line, string key, Func<string, T> read) =>
        values.ContainsKey(key) ? Value(values, key, read)! : throw Error(line, $"falta {key}.");

    private static InvalidDataException Error(int line, string message) => new($"Línea {line}: {message}");
}
