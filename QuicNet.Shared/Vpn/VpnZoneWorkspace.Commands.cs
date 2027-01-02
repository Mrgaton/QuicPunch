// Los cambios que pide el usuario: quién es miembro, cómo se trata a cada uno y qué redes existen.
using System.Buffers.Text;
using System.Text.Json;
using QuicNet.Serialization;

namespace QuicNet.Vpn;

internal sealed partial class VpnZoneWorkspace
{
    public VpnZoneCommandResult Execute(VpnZoneCommand command)
    {
        lock (_edit)
        {
            var store = _store ?? throw new InvalidDataException(_loadError);
            var now = DateTimeOffset.UtcNow;
            Guid id = command.Id;
            string? code = null;
            switch (command.Action)
            {
                case "create": id = Create(command, store, now); break;
                case "join": id = Join(command, store, now); break;
                case "import": id = Import(command, store, now); break;
                default:
                    var current = store.Snapshot().SingleOrDefault(item => item.Zone.Id == id && !item.Deleted)
                        ?? throw new InvalidDataException("No se encontró la zona.");
                    if (command.Action == "reset-usage") { Usage.Reset(id, command.Identity); break; }
                    if (command.Action == "discard-file") { RestoreFile(current); break; }
                    if (current.Zone.Revision != command.Revision)
                        throw new InvalidDataException("La zona ha cambiado. Vuelve a abrirla antes de guardar.");
                    code = ExecuteOn(current, command, store, now);
                    break;
            }
            SyncFiles();
            return new(true, id, GetView(), code);
        }
    }

    private Guid Create(VpnZoneCommand command, VpnZoneStore store, DateTimeOffset now)
    {
        // El propietario decide las direcciones. Dejar que las cambien los miembros es una concesión explícita.
        var zone = VpnZone.Create(command.Name ?? "", (VpnZoneKind)command.Kind, command.Subnet ?? "", LocalIdentity,
            DeviceName(_node.CurrentPeer.Name), command.Address, allowAddressRequests: false, now);
        var settings = new VpnZoneSettings { Allow = command.Access ?? "all" }.Normalize(zone, LocalIdentity);
        CheckOverlap(zone, store);
        store.ApplyRevision(zone.Id, LocalIdentity, Issue(zone, now), join: true, expectedRevision: 0, change: stored => stored with { Settings = settings });
        return zone.Id;
    }

    private Guid Join(VpnZoneCommand command, VpnZoneStore store, DateTimeOffset now)
    {
        var (zone, invitation, _) = CheckInvitation(command.Code, LocalIdentity, now);
        CheckOverlap(zone, store);
        var settings = new VpnZoneSettings { Allow = command.Access ?? DefaultAccess(zone.Kind) }.Normalize(zone, LocalIdentity);
        store.ApplyRevision(zone.Id, zone.Owner, invitation.Revision, join: true,
            change: stored => stored.Settings == null ? stored with { Settings = settings } : stored);
        return zone.Id;
    }

    /// <summary>A una red de servicios ajena se entra para usar los de otros: lo propio queda cerrado hasta que se abra.</summary>
    internal static string DefaultAccess(VpnZoneKind kind) => kind == VpnZoneKind.Games ? "all" : "icmp";

    private string? ExecuteOn(VpnZoneSnapshot current, VpnZoneCommand command, VpnZoneStore store, DateTimeOffset now)
    {
        var zone = current.Zone;
        string local = LocalIdentity;
        bool owned = VpnZone.SameIdentity(zone.Owner, local);
        switch (command.Action)
        {
            case "preferences":
                if (command.Enabled)
                {
                    CheckOverlap(zone, store);
                    CheckRoutes(zone.Id, current.Settings, store, OtherNetworks(current.Settings, store));
                }
                store.SetLocalPreferences(zone.Id, command.Enabled, command.Mtu, command.Revision);
                return null;
            case "settings":
                var settings = KeepAgreed((command.Settings ?? throw new InvalidDataException("Faltan los ajustes de la red.")), current.Settings).Normalize(zone, local);
                if (current.Enabled) CheckRoutes(zone.Id, settings, store, OtherNetworks(settings, store));
                store.Update(zone.Id, command.Revision, stored => stored with { Settings = settings, Mtu = command.Mtu == 0 ? stored.Mtu : command.Mtu });
                return null;
            case "delete":
                Delete(current, owned, store, now);
                return null;
        }

        if (!owned) throw new InvalidDataException("Solo el propietario puede cambiar los dispositivos de la zona.");
        var existing = zone.Members.SingleOrDefault(member => VpnZone.SameIdentity(member.Identity, command.Identity ?? ""));
        switch (command.Action)
        {
            case "invite":
                // A quien ya es miembro, por ejemplo desde un archivo, no hace falta tenerlo de contacto.
                var contact = GetContacts().SingleOrDefault(contact => VpnZone.SameIdentity(contact.Identity, command.Identity ?? ""));
                if (contact == null && (existing == null || VpnZone.SameIdentity(existing.Identity, local)))
                    throw new InvalidDataException("El dispositivo debe ser un contacto autorizado.");
                zone = zone.SetMember(contact?.Identity ?? existing!.Identity, existing?.Name ?? contact!.Name, command.Address);
                break;
            case "reserve" when existing != null:
                zone = zone.SetMember(existing.Identity, string.IsNullOrWhiteSpace(command.Name) ? existing.Name : command.Name, command.Address);
                break;
            case "remove" when existing != null: zone = zone.RemoveMember(existing.Identity); break;
            case "allow-address-requests": zone = zone with { AllowAddressRequests = command.Enabled, Revision = checked(zone.Revision + 1) }; break;
            case "isolate": zone = zone with { Isolated = command.Enabled, Revision = checked(zone.Revision + 1) }; break;
            case "rename": zone = zone with { Name = (command.Name ?? "").Trim(), Revision = checked(zone.Revision + 1) }; break;
            default: throw new InvalidDataException("No se pudo aplicar el cambio al dispositivo de la zona.");
        }

        var signed = Issue(zone with { ValidUntil = now + SignedVpnZone.MaximumLifetime }, now);
        store.ApplyRevision(zone.Id, local, signed, expectedRevision: command.Revision, change: stored => DropFormerMembers(stored, zone, local));
        return command.Action == "invite" ? EncodeInvitation(zone, command.Identity!, signed) : null;
    }

    /// <summary>Lo ajustado para quien se va no debe esperarle: una fecha de fin ya vencida lo expulsaría nada más volver.</summary>
    private static StoredVpnZone DropFormerMembers(StoredVpnZone stored, VpnZone zone, string local) =>
        stored.Settings == null ? stored : stored with { Settings = stored.Settings.Fit(zone, local) };

    private static string EncodeInvitation(VpnZone zone, string recipient, SignedVpnZone signed) =>
        InvitationPrefix + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
            new VpnZoneInvitation(zone.Id, zone.Owner, recipient.ToUpperInvariant(), signed), SharedJsonContext.Default.VpnZoneInvitation));

    /// <summary>Qué rutas aceptó cada equipo lo sabe el motor: no se toma de la interfaz ni de un archivo.</summary>
    private static VpnZoneSettings KeepAgreed(VpnZoneSettings next, VpnZoneSettings current) =>
        next with { Peers = [.. (next.Peers ?? []).Select(peer => peer with { Agreed = current.Peer(peer.Identity ?? "").Agreed })] };

    private Ipv4Prefix[] OtherNetworks(VpnZoneSettings settings, VpnZoneStore store)
    {
        if (!settings.AllRoutes.Any()) return [];
        // Las que ya están instaladas por esta misma red no son un conflicto.
        var own = store.Snapshot().SelectMany(item => item.Settings.AllRoutes).ToHashSet();
        return [.. OccupiedNetworks().Where(network => !own.Contains(network))];
    }

    /// <summary>El otro equipo comparte ya estas redes: desde ahora se instalan y dejan de salir por fuera de la VPN.</summary>
    internal void AcceptRoutes(Guid id, string identity, string[] routes)
    {
        lock (_edit)
        {
            if (_store == null) return;
            _store.Update(id, null, stored =>
            {
                var settings = stored.Settings ?? VpnZoneSettings.Default;
                var peer = settings.Peer(identity);
                string[] agreed = [.. peer.Agreed.Union(routes.Intersect(peer.Routes))];
                return agreed.Length == peer.Agreed.Length ? stored : stored with { Settings = settings.With(peer with { Agreed = agreed }) };
            });
        }
    }

    private void Delete(VpnZoneSnapshot current, bool owned, VpnZoneStore store, DateTimeOffset now)
    {
        RemoveFile(current);
        Usage.Reset(current.Zone.Id, null);
        if (!owned || current.Zone.Members.Length == 1) { store.Remove(current.Zone.Id); return; }
        // Los miembros solo obedecen a una lista firmada: se publica vacía y se guarda hasta que ya no pueda hacer falta.
        var closed = current.Zone with
        {
            Revision = checked(current.Zone.Revision + 1), ValidUntil = now + SignedVpnZone.MaximumLifetime,
            Members = [.. current.Zone.Members.Where(member => VpnZone.SameIdentity(member.Identity, current.Zone.Owner))]
        };
        store.ApplyRevision(closed.Id, closed.Owner, Issue(closed, now), expectedRevision: current.Zone.Revision,
            change: stored => stored with { Deleted = true, Enabled = false, Settings = null, File = null, FileHash = null });
    }

    internal VpnStatsView GetStats() => new([.. Snapshot().Where(item => !item.Deleted).Select(item => ReadStats?.Invoke(item) ?? StoredStats(item))]);

    /// <summary>Lo que se sabe de una red sin que el motor esté en marcha: lo que ya consumió.</summary>
    internal VpnZoneStats StoredStats(VpnZoneSnapshot item)
    {
        var peers = item.Zone.Reachable(LocalIdentity).Select(member =>
        {
            var usage = Usage.Peer(item.Zone.Id, member.Identity);
            return new VpnPeerStats(member.Identity, false, null, usage.LastSeen, usage.SessionSent, usage.SessionReceived, usage.Sent, usage.Received, usage.Since,
                0, 0, usage.Blocked, usage.Limited, usage.Unagreed, 0, 0, 0, null, null, false, [], [], null, 0);
        }).ToArray();
        return Summarize(item.Zone.Id, peers, [], []);
    }

    /// <summary>Los totales incluyen lo que gastó quien ya no es miembro: fue tráfico de esta red.</summary>
    internal VpnZoneStats Summarize(Guid id, VpnPeerStats[] peers, long[] sent, long[] received)
    {
        var all = Usage.Zone(id).ToArray();
        return new(id, peers.Count(peer => peer.Connected), all.Sum(usage => usage.SessionSent), all.Sum(usage => usage.SessionReceived),
            all.Sum(usage => usage.Sent), all.Sum(usage => usage.Received), all.Length == 0 ? null : all.Min(usage => usage.Since),
            peers.Sum(peer => peer.SendRate), peers.Sum(peer => peer.ReceiveRate), sent, received, peers);
    }
}
