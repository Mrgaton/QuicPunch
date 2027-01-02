// Las redes privadas desde el terminal: un servidor sin pantalla edita sus archivos .conf y los aplica con «quicnet vpn reload».
using System.Globalization;
using System.Text;
using QuicNet.Vpn;

namespace QuicNet.Hosting;

internal sealed partial class EngineCommands
{
    private ControlReply Vpn(string[] order)
    {
        if (host.Zones is not { } zones) return new(1, "Este núcleo no tiene redes privadas.");
        return order switch
        {
            [] => VpnList(zones),
            ["show", var who] => VpnShow(zones, FindZone(zones, who)),
            ["up" or "down", var who] => VpnSwitch(zones, FindZone(zones, who), order[0] == "up"),
            ["join", var code] => VpnJoin(zones, code),
            ["check"] => VpnReload(zones, null, apply: false),
            ["check", var who] => VpnReload(zones, who, apply: false),
            ["reload"] => VpnReload(zones, null, apply: true),
            ["reload", var who] => VpnReload(zones, who, apply: true),
            ["export", var who, var member] => VpnExport(zones, FindZone(zones, who), member),
            _ => new(2, Usage)
        };
    }

    private static VpnZoneCommand Order(string action, Guid id = default, long revision = 0, bool enabled = false, int mtu = 0,
        string? code = null, string? config = null, string? file = null) =>
        new(action, id, revision, null, 0, null, null, null, code, enabled, mtu, Config: config, File: file);

    private static VpnZoneSnapshot[] Zones(VpnZoneWorkspace zones) =>
        [.. zones.Snapshot().Where(item => !item.Deleted).OrderBy(item => item.Zone.Name, StringComparer.CurrentCultureIgnoreCase)];

    private static VpnZoneSnapshot FindZone(VpnZoneWorkspace zones, string who)
    {
        var all = Zones(zones);
        var found = all.Where(item => string.Equals(item.Zone.Name, who, StringComparison.OrdinalIgnoreCase) || IsFile(item, who)).ToArray();
        if (found.Length == 0 && who.Length >= 6) found = [.. all.Where(item => item.Zone.Id.ToString().StartsWith(who, StringComparison.OrdinalIgnoreCase))];
        return found.Length switch
        {
            1 => found[0],
            0 => throw new InvalidDataException($"No hay ninguna red «{Clean(who)}». Mira «quicnet vpn»."),
            _ => throw new InvalidDataException($"Hay varias redes que encajan con «{Clean(who)}». Usa el nombre de su archivo.")
        };
    }

    private static bool IsFile(VpnZoneSnapshot item, string who) => item.File is { } file &&
        (string.Equals(file, who, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileNameWithoutExtension(file), who, StringComparison.OrdinalIgnoreCase));

    private static ControlReply VpnList(VpnZoneWorkspace zones)
    {
        var view = zones.GetView();
        if (view.Error != null) return new(1, view.Error);
        var all = Zones(zones);
        var text = new StringBuilder();
        foreach (var item in all)
        {
            var state = view.Zones.Single(zone => zone.Zone.GetProperty("id").GetGuid() == item.Zone.Id);
            var stats = zones.GetStats().Zones.Single(zone => zone.Id == item.Zone.Id);
            text.Append($"{State(state.State),-12} {Clean(item.Zone.Name),-24} {item.Zone.Subnet,-18} {(state.Owned ? "tuya" : "de otro"),-8} " +
                $"{stats.Connected} de {stats.Peers.Length} conectados  ↑ {Size(stats.TotalSent)}  ↓ {Size(stats.TotalReceived)}\n");
            if (state.Error != null) text.Append($"             {Clean(state.Error)}\n");
            if (state.FileChanged) text.Append($"             {item.File} tiene cambios sin aplicar: quicnet vpn check {item.File}\n");
        }
        if (all.Length == 0) text.Append("No hay redes privadas. Únete a una con «quicnet vpn join CÓDIGO» o crea un archivo .conf y usa «quicnet vpn reload».\n");
        foreach (string file in view.NewFiles) text.Append($"Sin usar     {file}: quicnet vpn check {file}\n");
        return new(0, text + $"Archivos en {view.Folder}");
    }

    private static string State(string value) => value switch
    { "active" => "activa", "paused" => "apagada", "expired" => "caducada", "revoked" => "sin acceso", "error" => "con error", _ => "en espera" };

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 40 => (bytes / (double)(1L << 40)).ToString("0.0", CultureInfo.InvariantCulture) + " TB",
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        >= 1L << 10 => (bytes >> 10) + " KB",
        _ => bytes + " B"
    };

    private static ControlReply VpnShow(VpnZoneWorkspace zones, VpnZoneSnapshot item)
    {
        var stats = zones.GetStats().Zones.Single(zone => zone.Id == item.Zone.Id);
        var text = new StringBuilder($"{Clean(item.Zone.Name)} · {item.Zone.Subnet}{(item.Enabled ? "" : " · apagada")}\n");
        text.Append($"Ahora      ↑ {Size(stats.SendRate)}/s  ↓ {Size(stats.ReceiveRate)}/s\nTotal      ↑ {Size(stats.TotalSent)}  ↓ {Size(stats.TotalReceived)}\n");
        foreach (var member in item.Zone.Members)
        {
            var peer = stats.Peers.FirstOrDefault(peer => VpnZone.SameIdentity(peer.Identity, member.Identity));
            text.Append($"\n{member.Address,-15} {Clean(member.Name)} ({member.Identity[..12]})");
            if (peer == null) { text.Append(VpnZone.SameIdentity(member.Identity, zones.LocalIdentity) ? "  este equipo" : "  no os veis"); continue; }
            text.Append(peer.Connected ? $"  conectado{(peer.Rtt is { } rtt ? $", {rtt.ToString("0.#", CultureInfo.InvariantCulture)} ms" : "")}, MTU {peer.Mtu}" : "  sin conexión");
            text.Append($"\n                ↑ {Size(peer.TotalSent)}  ↓ {Size(peer.TotalReceived)}");
            if (peer.BlockedPackets > 0) text.Append($"  {peer.BlockedPackets} paquetes que no se permiten");
            if (peer.UnagreedPackets > 0) text.Append($"  {peer.UnagreedPackets} sin acuerdo de rutas");
        }
        return new(0, text.ToString());
    }

    private static ControlReply VpnSwitch(VpnZoneWorkspace zones, VpnZoneSnapshot item, bool enabled)
    {
        zones.Execute(Order("preferences", item.Zone.Id, item.Zone.Revision, enabled, item.Mtu));
        return new(0, $"{Clean(item.Zone.Name)} queda {(enabled ? "encendida" : "apagada")}.");
    }

    private static ControlReply VpnJoin(VpnZoneWorkspace zones, string code)
    {
        var joined = zones.Execute(Order("join", code: code));
        var item = zones.Snapshot().Single(item => item.Zone.Id == joined.Id);
        return new(0, $"Este equipo ya es miembro de {Clean(item.Zone.Name)}. Los demás pueden abrir en él: {item.Settings.Allow}.\nCámbialo en {item.File} y usa «quicnet vpn reload».");
    }

    private static ControlReply VpnExport(VpnZoneWorkspace zones, VpnZoneSnapshot item, string who)
    {
        var found = item.Zone.Members.Where(member => string.Equals(member.Name, who, StringComparison.Ordinal) ||
            who.Length >= 6 && member.Identity.StartsWith(who, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (found.Length != 1) return new(1, $"Indica un miembro de {Clean(item.Zone.Name)} por su nombre o al menos seis cifras de su identidad.");
        return new(0, zones.ReadConfig(item.Zone.Id, found[0].Identity).Text);
    }

    private static ControlReply VpnReload(VpnZoneWorkspace zones, string? who, bool apply)
    {
        var view = zones.GetView();
        if (view.Error != null) return new(1, view.Error);
        var all = Zones(zones);
        var pending = view.Zones.Where(zone => zone.FileChanged).Select(zone => all.Single(item => item.Zone.Id == zone.Zone.GetProperty("id").GetGuid())).ToArray();
        // Un archivo nuevo crea una red o entra en una: se pide por su nombre.
        var files = who == null ? [] : view.NewFiles.Where(file => string.Equals(file, who, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(file), who, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (who != null && files.Length == 0) { var chosen = FindZone(zones, who); pending = [.. pending.Where(item => item.Zone.Id == chosen.Zone.Id)]; }
        else if (who != null) pending = [];
        if (pending.Length == 0 && files.Length == 0) return new(0, "No hay cambios que aplicar.");

        var text = new StringBuilder();
        bool failed = false;
        foreach (var source in pending.Select(item => zones.ReadConfig(item.Zone.Id)).Concat(files.Select(zones.ReadNewFile)))
        {
            text.Append(source.File).Append('\n');
            try
            {
                var preview = zones.PreviewConfig(source.Text, source.File);
                foreach (var change in preview.Changes)
                    text.Append(change.Level switch { "add" => "  + ", "remove" => "  - ", "warn" => "  ! ", _ => "  · " }).Append(Clean(change.Text)).Append('\n');
                if (preview.Changes.Length == 0) text.Append("  Sin cambios de configuración.\n");
                if (apply) zones.Execute(Order("import", preview.Id ?? Guid.Empty, preview.Revision, config: source.Text, file: source.File));
            }
            catch (InvalidDataException ex) { failed = true; text.Append("  Error: ").Append(Clean(ex.Message)).Append('\n'); }
        }
        return new(failed ? 1 : 0, text + (failed ? "Lo que tiene errores no se ha aplicado." : apply ? "Aplicado." : "Para aplicarlo: quicnet vpn reload" + (who == null ? "" : " " + Clean(who))));
    }
}
