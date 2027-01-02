using System.Text.Json.Serialization;

namespace QuicNet.Vpn;

public enum VpnZoneKind { Games, Services }

public sealed record VpnZoneMember(string Identity, string Name, string Address, bool Reserved);

/// <summary>The shared membership, addressing and traffic policy issued by a zone owner.</summary>
/// <param name="Isolated">Members only reach the owner, not each other. Omitted when false: older revisions stay identical.</param>
public sealed record VpnZone(
    Guid Id, string Name, VpnZoneKind Kind, string Subnet, string Owner, long Revision,
    DateTimeOffset ValidUntil, bool AllowAddressRequests, VpnZoneMember[] Members,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Isolated = false)
{
    private const int MaximumMembers = 128;
    private static readonly Ipv4Prefix[] PrivateNetworks =
        [Ipv4Prefix.Parse("10.0.0.0/8"), Ipv4Prefix.Parse("172.16.0.0/12"), Ipv4Prefix.Parse("192.168.0.0/16")];

    public static VpnZone Create(string name, VpnZoneKind kind, string subnet, string owner, string deviceName,
        string? address, bool allowAddressRequests, DateTimeOffset now)
    {
        var prefix = ParseSubnet(subnet);
        bool reserved = !string.IsNullOrWhiteSpace(address);
        var local = new VpnZoneMember(owner.ToUpperInvariant(), deviceName.Trim(),
            Ipv4Prefix.Format(reserved ? ParseHost(prefix, address!) : prefix.Network + 1), reserved);
        var zone = new VpnZone(Guid.NewGuid(), name.Trim(), kind, prefix.ToString(), local.Identity, 1,
            now + SignedVpnZone.MaximumLifetime, allowAddressRequests, [local]);
        zone.Validate();
        return zone;
    }

    public Ipv4Prefix Validate()
    {
        if (Id == Guid.Empty || Revision < 1 || string.IsNullOrWhiteSpace(Name) || Name.Length > 80 ||
            Kind is not (VpnZoneKind.Games or VpnZoneKind.Services) || !IsIdentity(Owner))
            throw new InvalidDataException("Los datos de la zona no son válidos.");

        var subnet = ParseSubnet(Subnet);
        if (Members is null || Members.Length is < 1 or > MaximumMembers)
            throw new InvalidDataException("La zona debe tener entre 1 y 128 dispositivos.");

        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<uint>();
        foreach (var member in Members)
        {
            if (member is null || !IsIdentity(member.Identity) || !identities.Add(member.Identity) ||
                string.IsNullOrWhiteSpace(member.Name) || member.Name.Length > 80)
                throw new InvalidDataException("Cada dispositivo necesita una identidad única y un nombre válido.");
            if (!addresses.Add(ParseHost(subnet, member.Address)))
                throw new InvalidDataException("Dos dispositivos tienen la misma IP en la zona.");
        }

        if (!identities.Contains(Owner))
            throw new InvalidDataException("El propietario debe pertenecer a la zona.");
        return subnet;
    }

    public VpnZone SetMember(string identity, string name, string? requestedAddress)
    {
        var subnet = Validate();
        var previous = Members.SingleOrDefault(member => SameIdentity(member.Identity, identity));
        var others = Members.Where(member => !SameIdentity(member.Identity, identity)).ToArray();
        var used = others.Select(member => Ipv4Prefix.Address(member.Address)).ToHashSet();
        uint address;
        bool reserved = !string.IsNullOrWhiteSpace(requestedAddress);
        if (reserved)
        {
            address = ParseHost(subnet, requestedAddress!);
            if (used.Contains(address)) throw new InvalidDataException("Esa IP ya pertenece a otro dispositivo.");
        }
        else if (previous != null)
        {
            address = Ipv4Prefix.Address(previous.Address);
            reserved = previous.Reserved;
        }
        else
        {
            uint broadcast = subnet.Network | ~subnet.Mask;
            address = subnet.Network + 1;
            while (address < broadcast && used.Contains(address)) address++;
            if (address == broadcast) throw new InvalidDataException("La subred no tiene ninguna IP libre.");
        }

        var member = new VpnZoneMember(identity.ToUpperInvariant(), name.Trim(), Ipv4Prefix.Format(address), reserved);
        var next = this with { Revision = checked(Revision + 1), Members = [.. others, member] };
        next.Validate();
        return next;
    }

    public VpnZone RemoveMember(string identity)
    {
        if (SameIdentity(Owner, identity)) throw new InvalidDataException("El propietario debe permanecer en la zona.");
        if (!Members.Any(member => SameIdentity(member.Identity, identity))) return this;
        return this with { Revision = checked(Revision + 1), Members = Members.Where(member => !SameIdentity(member.Identity, identity)).ToArray() };
    }

    /// <summary>The members that <paramref name="localIdentity"/> may exchange traffic with.</summary>
    public IEnumerable<VpnZoneMember> Reachable(string localIdentity)
    {
        bool all = !Isolated || SameIdentity(Owner, localIdentity);
        return Members.Where(member => !SameIdentity(member.Identity, localIdentity) && (all || SameIdentity(member.Identity, Owner)));
    }

    public VpnPolicy Compile(string localIdentity)
    {
        Validate();
        var local = Members.SingleOrDefault(member => SameIdentity(member.Identity, localIdentity))
            ?? throw new InvalidDataException("Este dispositivo no pertenece a la zona.");
        uint localAddress = Ipv4Prefix.Address(local.Address);
        return new VpnPolicy(localAddress, Reachable(localIdentity).Select(member =>
            new VpnPeerPolicy(new VpnPeerConfiguration
            {
                CertHash = member.Identity,
                VirtualAddress = member.Address,
                AllowBroadcast = Kind == VpnZoneKind.Games,
                AccessibleDestinations = [local.Address + "/32"]
            })));
    }

    public static Ipv4Prefix ParseSubnet(string subnet)
    {
        var prefix = Ipv4Prefix.Parse(subnet);
        if (prefix.Length is < 16 or > 30 || !PrivateNetworks.Any(range => range.Contains(prefix)))
            throw new InvalidDataException("Usa una subred IPv4 privada con prefijo entre /16 y /30.");
        return prefix;
    }

    public static bool Overlaps(Ipv4Prefix first, Ipv4Prefix second) => first.Contains(second) || second.Contains(first);

    internal static bool IsIdentity(string? identity) => identity?.Length == 64 && identity.All(Uri.IsHexDigit);

    internal static bool SameIdentity(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);

    private static uint ParseHost(Ipv4Prefix subnet, string address)
    {
        uint ip = Ipv4Prefix.Address(address);
        if (!subnet.Contains(ip) || ip == subnet.Network || ip == (subnet.Network | ~subnet.Mask))
            throw new InvalidDataException($"La IP {address} debe ser una dirección de equipo dentro de {subnet}.");
        return ip;
    }
}
