// Las redes como archivos: cada una tiene su .conf en la carpeta vpn del perfil, que se puede editar, llevar a otro equipo o importar.
using System.Security.Cryptography;
using System.Text;

namespace QuicNet.Vpn;

/// <param name="Changed">El archivo del disco tiene cambios sin aprobar y <paramref name="Text"/> es ese contenido.</param>
internal sealed record VpnConfigText(string File, string Path, string Text, bool Changed);
/// <param name="Level">add, remove, change o warn.</param>
internal sealed record VpnConfigChange(string Level, string Text);
/// <param name="Kind">update, create o join.</param>
internal sealed record VpnConfigPreview(string Kind, Guid? Id, long Revision, string Name, VpnConfigChange[] Changes);

internal sealed partial class VpnZoneWorkspace
{
    private readonly string _folder;
    private readonly Dictionary<string, (DateTime Written, long Length, string Hash)> _hashes = new(StringComparer.OrdinalIgnoreCase);
    private sealed record ImportPlan(string Kind, VpnZone Zone, bool Sign, VpnZoneSettings Settings, int Mtu, string? Code, List<VpnConfigChange> Changes);

    /// <param name="recipient">El equipo que lo va a usar. Nulo, este.</param>
    internal VpnConfigText ReadConfig(Guid id, string? recipient = null)
    {
        lock (_edit)
        {
            var item = Snapshot().SingleOrDefault(item => item.Zone.Id == id && !item.Deleted) ?? throw new InvalidDataException("No se encontró la zona.");
            string name = item.File ?? UniqueName(item.Zone.Name);
            if (string.IsNullOrEmpty(recipient) || VpnZone.SameIdentity(recipient, LocalIdentity))
            {
                string? disk = ReadText(Path.Combine(_folder, name));
                bool changed = disk != null && item.FileHash != null && Hash(disk) != item.FileHash;
                return new(name, Path.Combine(_folder, name), changed ? disk! : VpnConfigFile.Write(item.Zone, item.Settings, item.Mtu, LocalIdentity, previous: disk), changed);
            }

            if (!VpnZone.SameIdentity(item.Zone.Owner, LocalIdentity)) throw new InvalidDataException("Solo el propietario puede preparar el archivo de otro equipo.");
            var member = item.Zone.Members.SingleOrDefault(member => VpnZone.SameIdentity(member.Identity, recipient))
                ?? throw new InvalidDataException("El dispositivo ya no pertenece a la zona.");
            var signed = GetSignedRevision(id, item.Zone.Revision) ?? throw new InvalidDataException("La zona ha cambiado. Vuelve a intentarlo.");
            // Se le propone usar lo que se le comparte. Lo verá, y decidirá, antes de aplicarlo.
            string[] offered = item.Settings.OfferedTo(member.Identity);
            var settings = new VpnZoneSettings
            {
                Allow = DefaultAccess(item.Zone.Kind),
                Peers = offered.Length == 0 ? [] : [new() { Identity = LocalIdentity, Routes = offered }]
            };
            return new(name, "", $"# Archivo de {VpnConfigFile.Clean(member.Name)} para la red {VpnConfigFile.Clean(item.Zone.Name)}. Solo sirve en ese equipo.\n" +
                $"# Ábrelo en QuicNet > Red privada > Importar antes del {item.Zone.ValidUntil:yyyy-MM-dd}.\n\n" +
                VpnConfigFile.Write(item.Zone with { Members = [.. item.Zone.Reachable(member.Identity).Append(member)] }, settings, item.Mtu, member.Identity,
                    EncodeInvitation(item.Zone, member.Identity, signed)), false);
        }
    }

    internal VpnConfigText ReadNewFile(string name)
    {
        lock (_edit)
        {
            if (!ReadFolder(Snapshot()).NewFiles.Contains(name)) throw new InvalidDataException("Ese archivo ya no está en la carpeta.");
            string path = Path.Combine(_folder, name);
            return new(name, path, ReadText(path) ?? throw new InvalidDataException("No se pudo leer el archivo."), true);
        }
    }

    internal VpnConfigPreview PreviewConfig(string text, string? file = null)
    {
        lock (_edit)
        {
            var plan = Plan(text, file, DateTimeOffset.UtcNow);
            long revision = plan.Kind == "update" ? Snapshot().Single(item => item.Zone.Id == plan.Zone.Id).Zone.Revision : 0;
            return new(plan.Kind, plan.Kind == "create" ? null : plan.Zone.Id, revision, plan.Zone.Name, [.. plan.Changes]);
        }
    }

    private Guid Import(VpnZoneCommand command, VpnZoneStore store, DateTimeOffset now)
    {
        string text = command.Config ?? throw new InvalidDataException("Falta el contenido del archivo.");
        var plan = Plan(text, command.File, now);
        var current = store.Snapshot().SingleOrDefault(item => item.Zone.Id == plan.Zone.Id);
        if (plan.Kind == "update" && current!.Zone.Revision != command.Revision)
            throw new InvalidDataException("La zona ha cambiado. Revisa de nuevo el archivo.");
        string name = current?.File ?? (command.File is { } file && ReadFolder(store.Snapshot()).NewFiles.Contains(file) ? file : UniqueName(plan.Zone.Name));
        StoredVpnZone Apply(StoredVpnZone stored) => stored with { Settings = plan.Settings, Mtu = plan.Mtu, File = name, FileHash = Hash(text) };

        WriteText(name, WithoutInvitation(text)); // Lo que escribió el usuario, con sus comentarios, es ya el archivo de esta red.
        if (plan.Code != null)
        {
            var (zone, invitation, _) = CheckInvitation(plan.Code, LocalIdentity, now);
            store.ApplyRevision(zone.Id, zone.Owner, invitation.Revision, join: true);
            store.Update(zone.Id, null, Apply);
        }
        else if (plan.Sign)
            store.ApplyRevision(plan.Zone.Id, plan.Zone.Owner, Issue(plan.Zone, now), join: plan.Kind == "create", expectedRevision: current?.Zone.Revision ?? 0, change: Apply);
        else store.Update(plan.Zone.Id, command.Revision, Apply);
        store.Update(plan.Zone.Id, null, stored => stored with { FileHash = Hash(WithoutInvitation(text)) });
        return plan.Zone.Id;
    }

    private static string WithoutInvitation(string text) => string.Join("\n", text.ReplaceLineEndings("\n").Split('\n')
        .Where(line => !line.TrimStart().StartsWith("Invitation", StringComparison.OrdinalIgnoreCase)));

    private ImportPlan Plan(string text, string? file, DateTimeOffset now)
    {
        var store = _store ?? throw new InvalidDataException(_loadError);
        var config = VpnConfigFile.Read(text);
        string local = LocalIdentity;
        if (config.Peers.FirstOrDefault(peer => VpnZone.SameIdentity(peer.Identity, local)) is { } self)
            throw new InvalidDataException($"Línea {self.Line}: esa identidad es la de este equipo, que ya es [Interface]. El archivo es para otro.");
        var current = store.Snapshot().SingleOrDefault(item => item.Zone.Id == config.Id && !item.Deleted);
        var changes = new List<VpnConfigChange>();
        VpnZone zone;
        string kind;
        bool sign = false;
        string? code = null;
        if (current != null)
        {
            kind = "update";
            zone = current.Zone;
            if (VpnZone.SameIdentity(zone.Owner, local))
            {
                zone = Build(zone, config, local);
                sign = !SameZone(zone, current.Zone);
                if (sign) zone = zone with { Revision = checked(zone.Revision + 1), ValidUntil = now + SignedVpnZone.MaximumLifetime };
            }
            else
            {
                // El archivo que vuelve a mandar el propietario puede traer una lista más nueva que la de este equipo.
                if (config.Invitation != null && CheckInvitation(config.Invitation, local, now).Zone is { } invited && invited.Id == zone.Id && invited.Revision > zone.Revision)
                    (zone, code) = (invited, config.Invitation);
                RequireSigned(zone, config, local);
            }
        }
        else if (config.Invitation != null)
        {
            kind = "join";
            (zone, _, _) = CheckInvitation(code = config.Invitation, local, now);
            if (config.Id != null && config.Id != zone.Id) throw new InvalidDataException("La invitación del archivo es de otra red.");
            RequireSigned(zone, config, local);
        }
        else
        {
            if (config.Owner != null && !VpnZone.SameIdentity(config.Owner, local))
                throw new InvalidDataException("Esta red es de otra persona y el archivo no trae invitación. Pídele el que exporta para tu equipo.");
            kind = "create";
            string name = config.Name ?? Path.GetFileNameWithoutExtension(file) ?? "";
            zone = Build(VpnZone.Create(string.IsNullOrWhiteSpace(name) ? "Red importada" : name, config.Kind, config.Subnet, local,
                DeviceName(_node.CurrentPeer.Name), config.Address, config.AddressRequests, now), config, local) with { Revision = 1 };
            sign = true;
        }

        var settings = KeepAgreed(config.Settings, current?.Settings ?? VpnZoneSettings.Default).Normalize(zone, local);
        if (current?.Enabled != false) CheckRoutes(zone.Id, settings, store, OtherNetworks(settings, store));
        if (current == null || current.Enabled && current.Zone.Subnet != zone.Subnet) CheckOverlap(zone, store);
        Describe(changes, current?.Zone, zone, current?.Settings ?? VpnZoneSettings.Default, settings, current?.Mtu ?? 1420, config.Mtu, local);
        if (kind == "create" && zone.Members.Length > 1)
            changes.Add(new("warn", "Es una red nueva: cada equipo entrará cuando le envíes su invitación o su archivo."));
        return new(kind, zone, sign, settings, config.Mtu, code, changes);
    }

    /// <summary>La lista del propietario pasa a ser la del archivo. Quien no aparece deja de ser miembro.</summary>
    private static VpnZone Build(VpnZone basis, VpnConfig config, string local)
    {
        VpnZoneMember Member(string identity, string name, string address)
        {
            var previous = basis.Members.SingleOrDefault(member => VpnZone.SameIdentity(member.Identity, identity));
            // Un nombre con caracteres que el archivo no puede llevar no cuenta como un cambio.
            if (previous != null && VpnConfigFile.Clean(previous.Name) == name) name = previous.Name;
            return new(identity.ToUpperInvariant(), name, address, previous == null || previous.Address != address || previous.Reserved);
        }
        var own = basis.Members.Single(member => VpnZone.SameIdentity(member.Identity, local));
        var fixedMembers = config.Peers.Where(peer => peer.Address != null).Select(peer => Member(peer.Identity, peer.Name, peer.Address!)).ToArray();
        string zoneName = config.Name == null || VpnConfigFile.Clean(basis.Name) == config.Name ? basis.Name : config.Name;
        var zone = basis with
        {
            Name = zoneName, Kind = config.Kind, Subnet = config.Subnet, AllowAddressRequests = config.AddressRequests, Isolated = config.Isolated,
            Members = [Member(own.Identity, VpnConfigFile.Clean(own.Name), config.Address), .. fixedMembers]
        };
        foreach (var peer in config.Peers.Where(peer => peer.Address == null)) zone = zone.SetMember(peer.Identity, peer.Name, null);
        var order = basis.Members.Select((member, index) => (member.Identity, index)).ToDictionary(item => item.Identity, item => item.index, StringComparer.OrdinalIgnoreCase);
        zone = zone with { Revision = basis.Revision, Members = [.. zone.Members.OrderBy(member => order.GetValueOrDefault(member.Identity, int.MaxValue))] };
        zone.Validate();
        return zone;
    }

    private static bool SameZone(VpnZone first, VpnZone second) => first.Name == second.Name && first.Kind == second.Kind && first.Subnet == second.Subnet && first.AllowAddressRequests == second.AllowAddressRequests &&
        first.Isolated == second.Isolated && first.Members.SequenceEqual(second.Members);

    private static void RequireSigned(VpnZone zone, VpnConfig config, string local)
    {
        static InvalidDataException Denied(string what, int line = 0) =>
            new((line == 0 ? "" : $"Línea {line}: ") + $"solo el propietario de la red puede cambiar {what}.");
        var own = zone.Members.SingleOrDefault(member => VpnZone.SameIdentity(member.Identity, local)) ?? throw new InvalidDataException("Este equipo ya no es miembro de la red.");
        if (config.Name != null && config.Name != VpnConfigFile.Clean(zone.Name)) throw Denied("su nombre");
        if (config.Kind != zone.Kind) throw Denied("su tipo");
        if (config.Subnet != zone.Subnet || config.Address != own.Address) throw Denied("tu dirección");
        if (config.AddressRequests != zone.AllowAddressRequests || config.Isolated != zone.Isolated) throw Denied("[Zone]");
        foreach (var peer in config.Peers)
        {
            var member = zone.Members.SingleOrDefault(member => VpnZone.SameIdentity(member.Identity, peer.Identity));
            if (member == null) throw Denied("quién forma parte de ella", peer.Line);
            if (peer.Address != null && peer.Address != member.Address) throw Denied("la IP de un equipo", peer.Line);
        }
    }

    private static void Describe(List<VpnConfigChange> changes, VpnZone? before, VpnZone after, VpnZoneSettings old, VpnZoneSettings next, int oldMtu, int mtu, string local)
    {
        void Add(string level, string text) => changes.Add(new(level, text));
        string Name(string identity) => after.Members.FirstOrDefault(member => VpnZone.SameIdentity(member.Identity, identity))?.Name ?? identity[..8];
        string Own(VpnZone zone) => zone.Members.Single(member => VpnZone.SameIdentity(member.Identity, local)).Address;
        static string Speed(long value) => value == 0 ? "sin límite" : VpnZoneSettings.FormatLimit(value) + "bit/s";
        static string Access(string rules) => rules switch { "all" => "todo", "none" => "nada", _ => rules };
        static string List(string[] values) => values.Length == 0 ? "ninguna" : string.Join(", ", values);

        if (before == null)
        {
            Add("add", $"Red {after.Name}, {after.Subnet}. Este equipo será {Own(after)}.");
            Add(next.Allow == "all" ? "warn" : "change", $"Los demás podrán abrir en este equipo: {Access(next.Allow)}.");
        }
        else
        {
            if (before.Name != after.Name) Add("change", $"Nombre: {after.Name} (antes {before.Name}).");
            if (before.Kind != after.Kind) Add("change", after.Kind == VpnZoneKind.Games ? "Se admite la difusión para descubrir partidas." : "Deja de admitirse la difusión.");
            if (before.Subnet != after.Subnet) Add("warn", $"Subred: {after.Subnet} (antes {before.Subnet}). Se cortarán las conexiones abiertas.");
            if (Own(before) != Own(after)) Add("change", $"Tu IP: {Own(after)} (antes {Own(before)}).");
            if (old.Allow != next.Allow) Add(next.Allow == "all" ? "warn" : "change", $"Los demás podrán abrir en este equipo: {Access(next.Allow)} (antes {Access(old.Allow)}).");
        }
        if ((before?.AllowAddressRequests ?? false) != after.AllowAddressRequests)
            Add(after.AllowAddressRequests ? "warn" : "change", after.AllowAddressRequests ? "Los miembros podrán cambiar su propia IP." : "Los miembros ya no podrán cambiar su IP.");
        if ((before?.Isolated ?? false) != after.Isolated) Add("change", after.Isolated ? "Los miembros solo verán al propietario." : "Los miembros se verán entre sí.");
        if (oldMtu != mtu) Add("change", $"MTU de la interfaz: {mtu} (antes {oldMtu}).");
        if (!old.Forward.SequenceEqual(next.Forward)) Add(next.Forward.Length > 0 ? "warn" : "change", $"Redes de este equipo que se comparten: {List(next.Forward)}.");
        if (old.UploadLimit != next.UploadLimit) Add("change", $"Subida de toda la red: {Speed(next.UploadLimit)}.");
        if (old.DownloadLimit != next.DownloadLimit) Add("change", $"Bajada de toda la red: {Speed(next.DownloadLimit)}.");

        foreach (var gone in before?.Members.Where(member => !after.Members.Any(item => VpnZone.SameIdentity(item.Identity, member.Identity))) ?? [])
            Add("remove", $"{gone.Name} deja de ser miembro.");
        foreach (var member in after.Members.Where(member => !VpnZone.SameIdentity(member.Identity, local)))
        {
            var previous = before?.Members.FirstOrDefault(item => VpnZone.SameIdentity(item.Identity, member.Identity));
            if (previous == null) Add("add", $"{member.Name}, con la IP {member.Address}.");
            else if (previous.Name != member.Name || previous.Address != member.Address) Add("change", $"{previous.Name}: pasa a ser {member.Name}, {member.Address}.");
            var (was, now) = (old.Peer(member.Identity), next.Peer(member.Identity));
            string who = Name(member.Identity);
            if (was.Blocked != now.Blocked) Add("change", now.Blocked ? $"{who}: bloqueado en este equipo." : $"{who}: se permite de nuevo.");
            if (was.Until != now.Until) Add("change", now.Until is { } until ? $"{who}: acceso hasta el {until.ToLocalTime():dd/MM/yyyy HH:mm}." : $"{who}: acceso sin fecha de fin.");
            if (was.Allow != now.Allow) Add(now.Allow == "all" ? "warn" : "change", $"{who} podrá abrir en este equipo: {Access(now.Allow ?? next.Allow)}.");
            if (!was.Routes.SequenceEqual(now.Routes))
                Add(now.Routes.Length > 0 ? "warn" : "change", now.Routes.Contains("0.0.0.0/0") ? $"Todo el tráfico IPv4 de este equipo saldrá por {who}, si lo acepta."
                    : $"Redes a las que irás a través de {who}, si lo acepta: {List(now.Routes)}.");
            if (now.Forward == null ? was.Forward != null : was.Forward == null || !was.Forward.SequenceEqual(now.Forward))
                Add("change", $"Redes de este equipo que se comparten con {who}: {List(now.Forward ?? next.Forward)}.");
            if (!was.From.SequenceEqual(now.From)) Add("change", now.From.Length == 0 ? $"{who} podrá conectarse desde cualquier red." : $"{who} solo podrá conectarse desde {List(now.From)}.");
            if (was.UploadLimit != now.UploadLimit || was.DownloadLimit != now.DownloadLimit) Add("change", $"{who}: subida {Speed(now.UploadLimit)}, bajada {Speed(now.DownloadLimit)}.");
            if (was.Mtu != now.Mtu) Add("change", $"{who}: MTU {now.Mtu?.ToString() ?? "automático"}.");
        }
    }

    // --- La carpeta ---

    /// <summary>Deja cada archivo como está la red. No toca el que tiene cambios del usuario sin aprobar.</summary>
    private void SyncFiles()
    {
        if (_store == null) return;
        foreach (var item in Snapshot().Where(item => !item.Deleted && item.Zone.Members.Any(member => VpnZone.SameIdentity(member.Identity, LocalIdentity))))
        {
            try
            {
                string name = item.File ?? UniqueName(item.Zone.Name);
                string? disk = ReadText(Path.Combine(_folder, name));
                if (disk != null && Hash(disk) != item.FileHash) continue;
                string text = VpnConfigFile.Write(item.Zone, item.Settings, item.Mtu, LocalIdentity, previous: disk ?? FileHeader);
                if (text != disk) WriteText(name, text);
                string hash = Hash(text);
                if (item.File != name || item.FileHash != hash) _store.Update(item.Zone.Id, null, stored => stored with { File = name, FileHash = hash });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { Console.Error.WriteLine($"[VPN] No se pudo escribir el archivo de {item.Zone.Name}: {ex.Message}"); }
        }
    }

    private const string FileHeader = "# Red privada de QuicNet. No contiene claves: cada equipo se reconoce por su identidad.\n" +
        "# Puedes editarlo. Los cambios esperan a que los apruebes en la aplicación o con «quicnet vpn reload».\n";

    private void RestoreFile(VpnZoneSnapshot item)
    {
        if (item.File == null) return;
        string text = VpnConfigFile.Write(item.Zone, item.Settings, item.Mtu, LocalIdentity);
        WriteText(item.File, FileHeader + "\n" + text);
        _store!.Update(item.Zone.Id, null, stored => stored with { FileHash = Hash(FileHeader + "\n" + text) });
    }

    private void RemoveFile(VpnZoneSnapshot item)
    {
        if (item.File == null) return;
        string path = Path.Combine(_folder, item.File);
        try
        {
            if (ReadText(path) is not { } disk) return;
            if (Hash(disk) == item.FileHash) File.Delete(path);
            else File.Move(path, path + ".bak", overwrite: true); // Tenía cambios del usuario: no se pierden.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidDataException($"No se pudo retirar {item.File}. Ciérralo si está abierto en otro programa.", ex); }
    }

    private (HashSet<Guid> Changed, string[] NewFiles) ReadFolder(VpnZoneSnapshot[] zones)
    {
        lock (_edit)
        {
            var changed = new HashSet<Guid>();
            try
            {
                if (!Directory.Exists(_folder)) return (changed, []);
                var files = new DirectoryInfo(_folder).EnumerateFiles("*.conf").Where(file => file.Length <= VpnConfigFile.MaximumLength).Take(256)
                    .ToDictionary(file => file.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var item in zones)
                {
                    if (item.File == null || !files.Remove(item.File, out var file) || item.FileHash == null) continue;
                    if (!_hashes.TryGetValue(file.FullName, out var known) || known.Written != file.LastWriteTimeUtc || known.Length != file.Length)
                        _hashes[file.FullName] = known = (file.LastWriteTimeUtc, file.Length, Hash(ReadText(file.FullName) ?? ""));
                    if (known.Hash != item.FileHash) changed.Add(item.Zone.Id);
                }
                return (changed, [.. files.Keys.Order(StringComparer.CurrentCultureIgnoreCase)]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (changed, []); }
        }
    }

    private string UniqueName(string zone)
    {
        var letters = zone.Normalize(NormalizationForm.FormD).Where(letter => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(letter) != System.Globalization.UnicodeCategory.NonSpacingMark)
            .Select(letter => char.IsAsciiLetterOrDigit(letter) ? char.ToLowerInvariant(letter) : '-');
        string name = string.Join('-', string.Concat(letters).Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (name.Length > 32) name = name[..32].TrimEnd('-');
        // Windows reserva estos nombres también con extensión.
        if (name.Length == 0 || name is "con" or "prn" or "aux" or "nul" || name.Length == 4 && (name.StartsWith("com") || name.StartsWith("lpt"))) name = ("vpn-" + name).TrimEnd('-');
        var used = Snapshot().Select(item => item.File).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int number = 1; ; number++)
        {
            string file = (number == 1 ? name : $"{name}-{number}") + ".conf";
            if (!used.Contains(file) && !File.Exists(Path.Combine(_folder, file))) return file;
        }
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n"))));

    private static string? ReadText(string path)
    {
        var file = new FileInfo(path);
        return !file.Exists ? null : file.Length > VpnConfigFile.MaximumLength ? throw new InvalidDataException("El archivo es demasiado grande.") : File.ReadAllText(path);
    }

    private void WriteText(string name, string text)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            string path = Path.Combine(_folder, name), temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temporary, text.ReplaceLineEndings("\n")); File.Move(temporary, path, overwrite: true); }
            finally { File.Delete(temporary); }
        }
        catch (UnauthorizedAccessException ex) { throw new InvalidDataException($"No se pudo escribir {name}.", ex); }
    }
}
