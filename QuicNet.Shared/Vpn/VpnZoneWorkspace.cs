using System.Buffers.Text;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using QuicNet.Serialization;

namespace QuicNet.Vpn;

internal sealed record VpnZoneCommand(string Action, Guid Id, long Revision, string? Name, int Kind, string? Subnet,
    string? Address, string? Identity, string? Code, bool Enabled, int Mtu, string? Routes = null);

internal sealed record VpnZoneContact(string Identity, string Name);
internal sealed record VpnZoneView(JsonElement Zone, bool Enabled, int Mtu, string LocalIdentity, bool Owned, string State, string? Error,
    int ConnectedPeers, string[] ConnectedMembers, VpnZoneRouting? Routing = null);
internal sealed record VpnZoneWorkspaceView(VpnZoneView[] Zones, VpnZoneContact[] Contacts, string[] Suggestions, string? Error, bool RequiresAdmin);
internal sealed record VpnZoneCommandResult(bool Success, Guid Id, VpnZoneWorkspaceView Workspace, string? Code = null, bool Delivering = false);
internal sealed record VpnZoneMtuResult(bool Success, int Mtu, int MeasuredPeers, VpnZoneWorkspaceView Workspace);
internal sealed record VpnZoneInvitation(Guid Id, string Owner, string Recipient, SignedVpnZone Revision);
internal sealed record VpnZoneInvitationPreview(string Name, string Owner, string OwnerIdentity, string Subnet, string Address)
{
    internal Guid Id { get; init; }
}

internal sealed class VpnZoneWorkspace
{
    private const string InvitationPrefix = "qzone1.";
    private static readonly JsonSerializerOptions JsonOptions = SharedJson.WithOptions(new(JsonSerializerDefaults.Web));
    private readonly QuicPunch.QuicPunch _node;
    private readonly Func<(string Prefix, string Interface)[]>? _systemRoutes;
    private readonly VpnZoneStore? _store;
    private readonly string? _loadError;
    private readonly object _edit = new();
    public VpnZoneWorkspace(QuicPunch.QuicPunch node, Func<(string Prefix, string Interface)[]>? systemRoutes = null)
    {
        _node = node;
        _systemRoutes = systemRoutes;
        try { _store = new VpnZoneStore(Path.Combine(node.NodeAppDataPath, "vpn-zones.json")); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or CryptographicException)
        { _loadError = "No se pudo leer la configuración de zonas. Revisa vpn-zones.json."; }
    }

    internal string LocalIdentity => Convert.ToHexString(_node.CertManager.CertPublicHash);
    internal VpnZoneSnapshot[] Snapshot() => _store?.Snapshot() ?? [];
    internal Func<Guid, (string State, string? Error)>? RuntimeStatus { get; set; }
    internal Func<Guid, string[]>? ConnectedMembers { get; set; }
    internal Func<Guid, long, Task<VpnZoneMtuResult>>? OptimizeMtu { get; set; }
    internal Func<Guid, long, string, Task<VpnZoneCommandResult>>? RequestAddress { get; set; }
    internal Func<bool>? HasAdapterPermission { get; set; }
    internal SignedVpnZone? GetSignedRevision(Guid id, long revision) => _store?.GetSignedRevision(id, revision);

    internal void ApplyMeasuredMtu(Guid id, long revision, int previous, int mtu, Action<int> apply)
    {
        lock (_edit)
        {
            var store = _store ?? throw new InvalidDataException(_loadError);
            var zone = store.Snapshot().SingleOrDefault(item => item.Zone.Id == id);
            if (zone == null || !zone.Enabled || zone.Zone.Revision != revision || zone.Mtu != previous)
                throw new InvalidDataException("La zona ha cambiado durante la medición. Vuelve a intentarlo.");
            if (mtu == previous) return;
            apply(mtu);
            try { store.SetLocalPreferences(id, true, mtu, revision); }
            catch
            {
                apply(previous);
                throw;
            }
        }
    }

    internal void ReceiveRevision(Guid id, string sender, SignedVpnZone signed)
    {
        lock (_edit)
        {
            var current = Snapshot().SingleOrDefault(item => item.Zone.Id == id);
            if (current == null || !VpnZone.SameIdentity(current.Zone.Owner, sender)) return;
            _store?.ApplyRevision(id, sender, signed);
        }
    }

    internal void ReserveRequestedAddress(Guid id, string sender, string address)
    {
        lock (_edit)
        {
            var store = _store ?? throw new InvalidDataException(_loadError);
            var current = store.Snapshot().SingleOrDefault(item => item.Zone.Id == id);
            var now = DateTimeOffset.UtcNow;
            if (current == null || !current.Enabled || !current.Zone.AllowAddressRequests || current.Zone.ValidUntil <= now ||
                !VpnZone.SameIdentity(current.Zone.Owner, LocalIdentity) || VpnZone.SameIdentity(sender, LocalIdentity))
                throw new InvalidDataException("Esta zona no admite solicitudes de IP.");
            var member = current.Zone.Members.SingleOrDefault(item => VpnZone.SameIdentity(item.Identity, sender))
                ?? throw new InvalidDataException("El dispositivo ya no pertenece a la zona.");
            if (member.Reserved && member.Address == address) return;
            var zone = current.Zone.SetMember(member.Identity, member.Name, address) with { ValidUntil = now + SignedVpnZone.MaximumLifetime };
            store.ApplyRevision(id, zone.Owner, Issue(zone, now), expectedRevision: current.Zone.Revision);
        }
    }

    internal void RenewOwnedZones(DateTimeOffset now)
    {
        lock (_edit)
        {
            if (_store == null) return;
            string local = LocalIdentity;
            foreach (var item in Snapshot().Where(item => VpnZone.SameIdentity(item.Zone.Owner, local) &&
                item.Zone.ValidUntil < now.AddDays(2)))
            {
                var revision = item.Zone with { Revision = checked(item.Zone.Revision + 1), ValidUntil = now + SignedVpnZone.MaximumLifetime };
                _store.ApplyRevision(revision.Id, local, Issue(revision, now), expectedRevision: item.Zone.Revision);
            }
        }
    }

    public VpnZoneWorkspaceView GetView()
    {
        var current = Snapshot();
        var now = DateTimeOffset.UtcNow;
        string local = LocalIdentity;
        var views = current.OrderBy(item => item.Zone.Name, StringComparer.CurrentCultureIgnoreCase).Select(item =>
        {
            var zone = item.Zone;
            bool owns = VpnZone.SameIdentity(zone.Owner, local);
            var runtime = RuntimeStatus?.Invoke(zone.Id) ?? ("saved", null);
            string state = !zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, local)) ? "revoked" :
                !item.Enabled ? "paused" : zone.ValidUntil <= now ? "expired" : runtime.Item1;
            string[] connected = state == "active" ? ConnectedMembers?.Invoke(zone.Id) ?? [] : [];
            return new VpnZoneView(JsonSerializer.SerializeToElement(zone, JsonOptions), item.Enabled, item.Mtu, local, owns, state,
                item.Enabled && zone.ValidUntil > now ? runtime.Item2 : null, connected.Length, connected, Routing: item.Routing);
        }).ToArray();
        Ipv4Prefix[] occupied;
        try { occupied = OccupiedNetworks().Concat(current.Select(item => item.Zone.Validate())).ToArray(); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        { return new(views, GetContacts(), [], _loadError ?? "No se pudieron comprobar las rutas IPv4 del sistema.", RequiresAdmin()); }
        var suggestions = new[] { Suggest("10.0.", 0, occupied), Suggest("192.168.", 20, occupied) };
        return new(views, GetContacts(), suggestions, _loadError, RequiresAdmin());
    }

    private bool RequiresAdmin() => HasAdapterPermission?.Invoke() == false;

    public VpnZoneCommandResult Execute(VpnZoneCommand command)
    {
        lock (_edit)
        {
            var store = _store ?? throw new InvalidDataException(_loadError);
            string local = LocalIdentity;
            var now = DateTimeOffset.UtcNow;
            string? code = null;
            Guid id = command.Id;
            if (command.Action == "create")
            {
                var zone = VpnZone.Create(command.Name ?? "", (VpnZoneKind)command.Kind, command.Subnet ?? "", local,
                    DeviceName(_node.CurrentPeer.Name), command.Address, allowAddressRequests: true, now);
                CheckOverlap(zone, store);
                id = zone.Id;
                store.ApplyRevision(id, local, Issue(zone, now), join: true, expectedRevision: 0);
            }
            else if (command.Action == "join")
            {
                var (zone, invitation, _) = CheckInvitation(command.Code, local, now);
                CheckOverlap(zone, store);
                id = zone.Id;
                store.ApplyRevision(id, zone.Owner, invitation.Revision, join: true);
            }
            else
            {
                var current = store.Snapshot().SingleOrDefault(item => item.Zone.Id == id)
                    ?? throw new InvalidDataException("No se encontró la zona.");
                var zone = current.Zone;
                if (zone.Revision != command.Revision)
                    throw new InvalidDataException("La zona ha cambiado. Vuelve a abrirla antes de guardar.");
                if (command.Action == "preferences")
                {
                    if (command.Enabled) CheckOverlap(zone, store);
                    store.SetLocalPreferences(id, command.Enabled, command.Mtu, command.Revision);
                }
                else if (command.Action == "routing")
                {
                    if (!zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, local)))
                        throw new InvalidDataException("Este equipo ya no es miembro de la zona.");
                    var routing = VpnZoneRouting.Parse(zone, local, command.Identity, command.Routes, command.Enabled);
                    if (routing is { Forward: false })
                    {
                        var otherZones = store.Snapshot().Where(item => item.Zone.Id != id && item.Enabled).ToArray();
                        foreach (string route in routing.Routes)
                        {
                            var prefix = Ipv4Prefix.Parse(route);
                            if (prefix.Length == 0 && otherZones.Any(item => item.Routing is { Forward: false } other && other.Routes.Contains("0.0.0.0/0")) ||
                                prefix.Length != 0 && otherZones.Any(item =>
                                    VpnZone.Overlaps(prefix, item.Zone.Validate()) ||
                                    item.Routing is { Forward: false } existing && existing.Routes.Select(Ipv4Prefix.Parse).Any(other =>
                                        other.Length != 0 && VpnZone.Overlaps(prefix, other))))
                                throw new InvalidDataException("La ruta coincide con otra zona activa o con su salida general.");
                        }
                    }
                    store.SetRouting(id, command.Revision, routing);
                }
                else
                {
                    if (!VpnZone.SameIdentity(zone.Owner, local))
                        throw new InvalidDataException("Solo el propietario puede cambiar los dispositivos de la zona.");
                    var existing = zone.Members.SingleOrDefault(member => VpnZone.SameIdentity(member.Identity, command.Identity ?? ""));
                    if (command.Action == "invite")
                    {
                        var contact = GetContacts().SingleOrDefault(contact => VpnZone.SameIdentity(contact.Identity, command.Identity ?? ""))
                            ?? throw new InvalidDataException("El dispositivo debe ser un contacto autorizado.");
                        zone = zone.SetMember(contact.Identity, contact.Name, command.Address);
                    }
                    else if (existing != null && command.Action == "reserve")
                        zone = zone.SetMember(existing.Identity, existing.Name, command.Address);
                    else if (existing != null && command.Action == "remove")
                        zone = zone.RemoveMember(existing.Identity);
                    else if (command.Action == "allow-address-requests")
                        zone = zone with { AllowAddressRequests = command.Enabled, Revision = checked(zone.Revision + 1) };
                    else if (command.Action == "rename")
                        zone = zone with { Name = (command.Name ?? "").Trim(), Revision = checked(zone.Revision + 1) };
                    else throw new InvalidDataException("No se pudo aplicar el cambio al dispositivo de la zona.");

                    zone = zone with { ValidUntil = now + SignedVpnZone.MaximumLifetime };
                    var signed = Issue(zone, now);
                    if (command.Action == "invite")
                        code = InvitationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
                            new VpnZoneInvitation(zone.Id, zone.Owner, command.Identity!.ToUpperInvariant(), signed), SharedJsonContext.Default.VpnZoneInvitation));
                    store.ApplyRevision(id, local, signed, expectedRevision: command.Revision);
                }
            }
            return new(true, id, GetView(), code);
        }
    }

    internal string ZoneName(Guid id) => Snapshot().FirstOrDefault(item => item.Zone.Id == id)?.Zone.Name ?? "";

    internal bool IsMember(Guid id) => Snapshot().Any(item => item.Zone.Id == id &&
        item.Zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, LocalIdentity)));

    /// <param name="sender">Quien la entrega, si llega por una conexión: solo vale si la red es suya.</param>
    internal VpnZoneInvitationPreview PreviewInvitation(string? code, string? sender = null)
    {
        var (zone, invitation, member) = CheckInvitation(code, LocalIdentity, DateTimeOffset.UtcNow);
        if (sender != null && !VpnZone.SameIdentity(invitation.Owner, sender))
            throw new InvalidDataException("La invitación es de la red de otra persona.");
        string owner = zone.Members.Single(item => VpnZone.SameIdentity(item.Identity, invitation.Owner)).Name;
        return new(zone.Name, owner, invitation.Owner[..12], zone.Subnet, member.Address) { Id = zone.Id };
    }

    private (VpnZone Zone, VpnZoneInvitation Invitation, VpnZoneMember Member) CheckInvitation(string? code, string local, DateTimeOffset now)
    {
        var invitation = DecodeInvitation(code);
        if (!VpnZone.SameIdentity(invitation.Recipient, local))
            throw new InvalidDataException("La invitación está destinada a otro dispositivo.");
        if (_node.AccessController.IsExplicitlyDenied(Convert.FromHexString(invitation.Owner)))
            throw new InvalidDataException("Has bloqueado al propietario de esta zona.");
        VpnZone zone;
        try { zone = invitation.Revision.Verify(invitation.Id, invitation.Owner, now); }
        catch (CryptographicException ex) { throw new InvalidDataException("La firma de la invitación no es válida.", ex); }
        var member = zone.Members.SingleOrDefault(item => VpnZone.SameIdentity(item.Identity, local))
            ?? throw new InvalidDataException("Tu dispositivo no pertenece a la zona de esta invitación.");
        return (zone, invitation, member);
    }

    private SignedVpnZone Issue(VpnZone zone, DateTimeOffset now)
    {
        return SignedVpnZone.Issue(zone, _node.CertManager.Device, now);
    }

    private static VpnZoneInvitation DecodeInvitation(string? code)
    {
        if (code == null || !code.StartsWith(InvitationPrefix, StringComparison.Ordinal) || code.Length > 125000)
            throw new InvalidDataException("El código de invitación no es válido.");
        try
        {
            var invitation = JsonSerializer.Deserialize(Base64Url.DecodeFromChars(code.AsSpan(InvitationPrefix.Length)), SharedJsonContext.Default.VpnZoneInvitation);
            if (invitation?.Revision is not { Payload: not null, Signature: not null, OwnerCertificate: not null } ||
                !VpnZone.IsIdentity(invitation.Owner) || !VpnZone.IsIdentity(invitation.Recipient))
                throw new InvalidDataException("La invitación no contiene los datos de la zona.");
            return invitation;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or CryptographicException)
        { throw new InvalidDataException("El código de invitación no es válido.", ex); }
    }

    private VpnZoneContact[] GetContacts() => (_node.PeerStore?.SavedPeers ?? [])
        .Where(peer => peer.Trusted && peer.CertHash.Length == 32 && _node.IsTrustedPeer(peer.CertHash))
        .Select(peer => new VpnZoneContact(Convert.ToHexString(peer.CertHash), DeviceName(peer.Name)))
        .Where(contact => !VpnZone.SameIdentity(contact.Identity, LocalIdentity))
        .OrderBy(contact => contact.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private static string DeviceName(string? name)
    {
        string trimmed = name?.Trim() ?? "";
        return trimmed.Length == 0 ? "Dispositivo" : trimmed[..Math.Min(80, trimmed.Length)];
    }

    private void CheckOverlap(VpnZone zone, VpnZoneStore store, IEnumerable<Ipv4Prefix>? systemNetworks = null)
    {
        var prefix = zone.Validate();
        var occupied = (systemNetworks ?? OccupiedNetworks()).Concat(store.Snapshot().Where(item => item.Enabled && item.Zone.Id != zone.Id).Select(item => item.Zone.Validate()));
        foreach (var other in occupied)
            if (VpnZone.Overlaps(prefix, other)) throw new InvalidDataException($"La subred {prefix} coincide con una red en uso ({other}).");
    }

    internal static string AdapterName(Guid id) => "qzone" + id.ToString("N")[..10];

    internal void ValidateActivation(VpnZone zone, Ipv4Prefix[] systemNetworks)
    {
        if (_store is not { } store) return;
        CheckOverlap(zone, store, systemNetworks);
        var active = store.Snapshot().Where(item => item.Enabled && item.Zone.Id != zone.Id).ToArray();
        var config = store.Snapshot().FirstOrDefault(item => item.Zone.Id == zone.Id)?.Routing;
        if (config is not { Forward: false }) return;
        foreach (var route in config.Routes.Select(Ipv4Prefix.Parse))
        {
            if (route.Length == 0)
            {
                if (active.Any(item => item.Routing is { Forward: false } routing && routing.Routes.Contains("0.0.0.0/0")) ||
                    systemNetworks.Any(other => other.Length == 1))
                    throw new InvalidDataException("Otra VPN ya tiene una salida general.");
            }
            else if (systemNetworks.Any(other => VpnZone.Overlaps(other, route)) ||
                active.Any(item => VpnZone.Overlaps(item.Zone.Validate(), route) ||
                    item.Routing is { Forward: false } routing && routing.Routes.Select(Ipv4Prefix.Parse).Any(other => other.Length != 0 && VpnZone.Overlaps(other, route))))
                throw new InvalidDataException($"La ruta {route} coincide con otra ruta o zona activa.");
        }
    }

    internal Ipv4Prefix[] GetOccupiedNetworks() => OccupiedNetworks().Distinct().ToArray();

    private IEnumerable<Ipv4Prefix> OccupiedNetworks()
    {
        var managed = Snapshot().Select(item => AdapterName(item.Zone.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var route in _systemRoutes?.Invoke() ?? [])
            if (!managed.Contains(route.Interface)) yield return Ipv4Prefix.Parse(route.Prefix);
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback || managed.Contains(adapter.Name)) continue;
            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
                if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                    yield return Ipv4Prefix.Parse($"{address.Address}/{address.PrefixLength}");
        }
    }

    private static string Suggest(string prefix, int first, Ipv4Prefix[] occupied)
    {
        for (int offset = 0; offset < 256; offset++)
        {
            string candidate = $"{prefix}{(offset + first) % 256}.0/24";
            if (!occupied.Any(other => VpnZone.Overlaps(Ipv4Prefix.Parse(candidate), other))) return candidate;
        }
        return "";
    }
}
