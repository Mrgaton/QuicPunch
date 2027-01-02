// Las órdenes que atiende el núcleo. Llegan de su dueño o de root por el canal local, nunca por la red.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuicNet.Administration;
using QuicNet.Protocols;
using QuicNet.Updates;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunch.Permissions;

namespace QuicNet.Hosting;

internal sealed record EngineStatus(string Version, bool Configured, string? Name, string? Identity, NodeHealth Health, int Contacts, int Connected);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EngineStatus))]
internal sealed partial class EngineJsonContext : JsonSerializerContext { }

/// <summary>Lo que las órdenes necesitan del núcleo en el que están.</summary>
internal interface IEngineHost
{
    QuicPunch.QuicPunch Node { get; }
    bool Configured { get; }
    /// <summary>Hay una pantalla, así que alguien puede contestar lo que esté en «Preguntar».</summary>
    bool Attended { get; }
    SystemAdminHandler System { get; }
    AdminAccessHandler Verification { get; }
    AutoUpdateService? Updates { get; }
    QuicNet.Vpn.VpnZoneWorkspace? Zones { get; }
    Task SetupAsync(HeadlessSetup choices);
}

/// <param name="Name">Nulo conserva el que tenga.</param>
/// <param name="Tor">Solo Tor: nada sale directamente.</param>
/// <param name="Discovery">Anunciarse en el descubrimiento público. Nulo conserva lo elegido.</param>
internal sealed record HeadlessSetup(string? Name, bool Tor, bool DownloadTor, bool? Discovery);

internal sealed partial class EngineCommands(IEngineHost host)
{
    internal const string Usage = """
        quicnet                            Abre QuicNet. Si el núcleo no está en marcha, lo arranca
        quicnet start | stop | restart     Arranca el núcleo sin abrir la ventana, lo cierra o lo reinicia

        Este equipo
          quicnet setup --name NOMBRE      Primera configuración sin interfaz. --tor: solo Tor (--download-tor si no está
                                           instalado). --discovery: anunciarse en el descubrimiento público
          quicnet status [--json]          Estado de las conexiones y de las tareas internas
          quicnet invite                   Código para que otro equipo añada este
          quicnet update [auto on|off]     Busca una versión nueva y la instala, o decide si se hace solo
          quicnet url                      Dirección de un solo uso para abrir la interfaz en un navegador

        Contactos (por su nombre o el principio de su identidad)
          quicnet contacts
          quicnet add CÓDIGO [--trust]     Guarda un contacto. Sin --trust no puede hacer nada todavía
          quicnet trust | untrust | remove CONTACTO
          quicnet profile CONTACTO admin|contact
          quicnet permissions CONTACTO
          quicnet permit CONTACTO PERMISO deny|code|allow|default [--minutes N]
          quicnet code CONTACTO [CÓDIGO]   Configura su verificación en dos pasos

        Redes privadas (por su nombre o el de su archivo)
          quicnet vpn                      Estado, equipos conectados y consumo de cada una
          quicnet vpn show | up | down RED
          quicnet vpn join CÓDIGO          Entra en la red de otro con su invitación
          quicnet vpn check [RED|ARCHIVO]  Qué cambiaría al aplicar lo que has editado en los archivos .conf
          quicnet vpn reload [RED|ARCHIVO] Lo aplica. Con un archivo nuevo crea la red o entra en ella
          quicnet vpn export RED MIEMBRO   El archivo que debe usar ese equipo, con su invitación

        Administrar otro equipo
          quicnet remote CONTACTO          Qué se puede hacer en él
          quicnet remote CONTACTO unlock CÓDIGO
          quicnet remote CONTACTO status | services | service NOMBRE | logs NOMBRE [LÍNEAS]
          quicnet remote CONTACTO start | stop | restart NOMBRE
          quicnet remote CONTACTO reboot | poweroff

        Servidor Linux, sin pantalla
          sudo quicnet install             Lo deja como servicio, encendido siempre. Con --admin "nginx postgresql" permite
                                           cambiar esos servicios a distancia ("*", todos); con --power, reiniciar y apagar
          sudo quicnet uninstall           Lo retira y conserva su identidad y sus contactos
          quicnet engine                   Arranca el núcleo en primer plano, para otro supervisor

        Con --data CARPETA se elige otra carpeta de datos.
        """;

    private static readonly TimeSpan SetupLifetime = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, (byte[] Secret, long Created)> _codes = [];
    private QuicPunch.QuicPunch Node => host.Node;
    private PeerStore Contacts => Node.PeerStore ?? throw new InvalidOperationException("La agenda no está disponible.");

    internal async Task<ControlReply> ExecuteAsync(string[] args, CancellationToken token)
    {
        string[] rest = args[1..];
        if (args[0] == "status") return Status(rest);
        if (args[0] == "setup") return await SetupAsync(rest).ConfigureAwait(false);
        if (args[0] == "update") return await UpdateAsync(rest, token).ConfigureAwait(false);
        if (!host.Configured) return new(1, "Falta la configuración inicial. Abre QuicNet o usa «quicnet setup --name NOMBRE».");
        return (args[0], rest) switch
        {
            ("invite", []) => Invite(),
            ("contacts", []) => List(),
            ("add", [var code]) => await AddAsync(code, false, token).ConfigureAwait(false),
            ("add", [var code, "--trust"]) => await AddAsync(code, true, token).ConfigureAwait(false),
            ("trust", [var who]) => Trust(Find(who)),
            ("untrust", [var who]) => Untrust(Find(who)),
            ("remove", [var who]) => Remove(Find(who)),
            ("profile", [var who, "admin" or "contact"]) => Profile(Find(who), rest[1] == "admin"),
            ("permissions", [var who]) => Permissions(Find(who)),
            ("permit", [var who, var capability, var effect]) => Permit(Find(who), capability, effect, null),
            ("permit", [var who, var capability, var effect, "--minutes", var minutes]) => Permit(Find(who), capability, effect, minutes),
            ("code", [var who]) => StartCode(Find(who)),
            ("code", [var who, var code]) => FinishCode(Find(who), code),
            ("remote", [var who, .. var order]) => await RemoteAsync(Find(who), order, token).ConfigureAwait(false),
            ("vpn", _) => Vpn(rest),
            _ => new(2, Usage)
        };
    }

    private async Task<ControlReply> SetupAsync(string[] args)
    {
        string? name = null;
        bool tor = false, download = false, discovery = false;
        for (int i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--name" when i + 1 < args.Length: name = args[++i]; break;
                case "--tor": tor = true; break;
                case "--download-tor": download = true; break;
                case "--discovery": discovery = true; break;
                default: return new(2, Usage);
            }
        if (download && !tor || discovery && tor) return new(2, "--download-tor acompaña a --tor, y --discovery solo vale sin Tor.");
        await host.SetupAsync(new(name, tor, download, discovery)).ConfigureAwait(false);
        return new(0, $"""
            Listo. La identidad de este equipo es
              {Identity()}
            Añade este equipo desde otro con el código de «quicnet invite».
            """);
    }

    private async Task<ControlReply> UpdateAsync(string[] args, CancellationToken token)
    {
        if (host.Updates is not { } updates) return new(1, "Esta copia de QuicNet no se actualiza sola.");
        if (args is ["auto", "on" or "off"])
        {
            updates.SetAutomatic(args[1] == "on");
            return new(0, args[1] == "on" ? "QuicNet se actualizará solo." : "QuicNet solo se actualizará cuando lo pidas.");
        }
        if (args.Length != 0) return new(2, Usage);
        await updates.CheckAsync(token: token).ConfigureAwait(false);
        // La instalación cierra el núcleo: se responde antes de empezar.
        if (updates.Status is { Stage: "available" or "ready" } found)
        {
            _ = Task.Delay(500, CancellationToken.None).ContinueWith(_ => updates.InstallAsync(), TaskScheduler.Default).Unwrap();
            return new(0, $"Se descarga e instala QuicNet {found.LatestVersion}. El núcleo se reinicia al terminar.");
        }
        return new(updates.Status.Stage == "error" ? 1 : 0, $"QuicNet {ReleaseIdentity.Version}. {updates.Status.Message}");
    }

    private string Identity() => Convert.ToHexString((Node.IsWanStarted || Node.WanEnabled ? Node.CertManager : Node.TorCertManager).Device.Pin);

    private ControlReply Status(string[] args)
    {
        bool configured = host.Configured;
        var health = Node.GetHealth();
        var contacts = configured ? Contacts.SavedPeers.ToArray() : [];
        int connected = contacts.Count(contact => Connected(contact.PeerId));
        if (args is ["--json"])
            return new(0, JsonSerializer.Serialize(new EngineStatus(ReleaseIdentity.Version, configured, configured ? Node.CurrentPeer.Name : null,
                configured ? Identity() : null, health, contacts.Length, connected), EngineJsonContext.Default.EngineStatus));
        if (args.Length != 0) return new(2, Usage);
        if (!configured) return new(0, $"QuicNet {ReleaseIdentity.Version}\nFalta la configuración inicial: quicnet setup --name NOMBRE");
        var text = new StringBuilder($"QuicNet {ReleaseIdentity.Version} · {Node.CurrentPeer.Name}\nIdentidad  {Identity()}\nContactos  {contacts.Length}, {connected} conectados\n");
        foreach (var transport in health.Transports.Where(item => item.Wanted || item.Running))
        {
            text.Append($"{transport.Name,-10} {(transport.Running ? "en marcha" : "parado")}");
            if (!transport.Running)
            {
                string? problem = transport.Name == "TOR" ? Node.TorLastError ?? transport.LastError : Node.WanLastError ?? transport.LastError;
                if (problem != null) text.Append(": " + problem);
                if (transport.NextAttempt is { } next) text.Append($" Nuevo intento en {Math.Ceiling(next.TotalSeconds):0} s.");
            }
            text.Append('\n');
        }
        var restarted = health.Workers.Where(worker => worker.Restarts > 0).ToArray();
        text.Append(health.Responsive ? "Tareas     " : "Tareas     BLOQUEADAS · ").Append(restarted.Length == 0 ? "sin reinicios" :
            string.Join(", ", restarted.Select(worker => $"{worker.Name} reiniciada {worker.Restarts} veces ({worker.LastError})")));
        return new(0, text.ToString());
    }

    private ControlReply Invite()
    {
        string code = Node.IsWanStarted ? Node.GetToken(QuicPunch.QuicPunch.TransportType.Wan) : Node.GetToken(QuicPunch.QuicPunch.TransportType.Tor);
        if (code.Length == 0) return new(1, "Todavía no hay una dirección a la que conectarse. Mira «quicnet status» y prueba en unos segundos.");
        return new(0, $"qp://{code}\n\nIdentidad  {Identity()}\nCompruébala en el otro equipo antes de confiar en este.");
    }

    private bool Connected(Guid peer) => Node.TryGetPeerMultiplexer(peer, out var mux) && mux is { IsDisposed: false };
    private static string Short(byte[] pin) => Convert.ToHexString(pin)[..12];
    /// <summary>El guardado o, si no tiene, el que dice tener un contacto de confianza. Nulo si no se sabe.</summary>
    private string? KnownName(PeerStore.SavedPeer contact) => !string.IsNullOrWhiteSpace(contact.Name) ? contact.Name :
        contact.Trusted && Node.AvailablePeers.TryGetValue(contact.PeerId, out var peer) && !string.IsNullOrWhiteSpace(peer.Name) ? peer.Name : null;

    // El nombre lo elige el otro equipo: la identidad va siempre al lado para saber de quién se habla.
    private string NameOf(PeerStore.SavedPeer contact) => KnownName(contact) is { } name ? $"{Clean(name)} ({Short(contact.CertHash)})" : Short(contact.CertHash);

    // El nombre lo elige el otro equipo: no puede mover el cursor ni cambiar colores en el terminal.
    private static string Clean(string text) => new(text.Where(c => !char.IsControl(c)).ToArray());

    private PeerStore.SavedPeer Find(string who)
    {
        var all = Contacts.SavedPeers.ToArray();
        var found = all.Where(contact => string.Equals(KnownName(contact), who, StringComparison.Ordinal)).ToArray();
        // Un contacto puede llamarse como el principio de la identidad de otro: entonces no se adivina.
        if (who.Length >= 6) found = [.. found, .. all.Where(contact => Convert.ToHexString(contact.CertHash).StartsWith(who, StringComparison.OrdinalIgnoreCase) && !found.Contains(contact))];
        return found.Length switch
        {
            1 => found[0],
            0 => throw new InvalidDataException($"No hay ningún contacto «{Clean(who)}». Usa su nombre o al menos seis cifras de su identidad («quicnet contacts»)."),
            _ => throw new InvalidDataException($"Hay varios contactos que encajan con «{Clean(who)}». Usa el principio de su identidad.")
        };
    }

    private ControlReply List()
    {
        var contacts = Contacts.SavedPeers.OrderBy(KnownName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (contacts.Length == 0) return new(0, "No hay contactos. Añade uno con «quicnet add CÓDIGO».");
        return new(0, string.Join('\n', contacts.Select(contact =>
        {
            string profile = Contacts.Permissions.State.Contact(PermissionPolicy.Key(contact.CertHash)).Profile;
            return $"{Short(contact.CertHash)}  {(Connected(contact.PeerId) ? "conectado   " : "sin conexión")}  " +
                $"{(!contact.Trusted ? "sin confianza" : profile == PermissionProfile.AdministratorId ? "administrador" : profile == PermissionProfile.DefaultId ? "contacto     " : profile.PadRight(13))}  {Clean(KnownName(contact) ?? "")}";
        })));
    }

    private async Task<ControlReply> AddAsync(string code, bool trust, CancellationToken token)
    {
        byte[] pin;
        if (QuicPunch.QuicPunch.IsLocalInvitation(code))
        {
            // Un código local no lleva la identidad: hay que encontrar antes el equipo.
            pin = await Node.FindVerifiedInvitationAsync(code, token).ConfigureAwait(false);
            if (!Node.TryGetPeerByCertHash(pin, out var peer) || peer == null || !Contacts.AddOrUpdate(peer)) return new(1, "No se ha encontrado ese equipo en la red local.");
        }
        else
        {
            using var target = Utilities.DecodeEndpointToken(code);
            if (!target.TryGetCertificateHash(out var hash) || hash.Length != 32) return new(1, "Usa el código completo de invitación.");
            pin = hash.ToArray();
            if (pin.AsSpan().SequenceEqual(Node.CertManager.Device.Pin) || pin.AsSpan().SequenceEqual(Node.TorCertManager.Device.Pin)) return new(1, "Ese código es de este equipo.");
            if (!Node.SavePeer(code) && !Contacts.TryGet(pin, out _)) return new(1, "No se ha podido guardar el contacto.");
        }
        // Un servidor espera a sus contactos siempre, no solo a los que se han visto hace poco.
        Contacts.ToggleAutoConnect(pin, true, continuousWanSearch: true);
        if (trust) Node.TrustPeer(pin);
        return new(0, $"Guardado. Su identidad es\n  {Convert.ToHexString(pin)}\n" + (trust ? "Es de confianza." :
            $"Compárala con la que muestra ese equipo y ejecuta «quicnet trust {Short(pin)}». Hasta entonces no puede hacer nada."));
    }

    private ControlReply Trust(PeerStore.SavedPeer contact)
    {
        Node.TrustPeer(contact.CertHash);
        return new(0, $"{NameOf(contact)} es de confianza.");
    }

    private ControlReply Untrust(PeerStore.SavedPeer contact)
    {
        Node.UntrustPeer(contact.CertHash);
        return new(0, $"{NameOf(contact)} ya no es de confianza. Sus sesiones se han cerrado.");
    }

    private ControlReply Remove(PeerStore.SavedPeer contact)
    {
        Node.UntrustPeer(contact.CertHash);
        return Node.RemoveSavedPeer(contact.CertHash) ? new(0, $"{NameOf(contact)} ya no está en la agenda.") : new(1, "No se ha podido quitar.");
    }

    private ControlReply Profile(PeerStore.SavedPeer contact, bool administrator)
    {
        Contacts.Permissions.SetContactProfile(contact.CertHash, administrator ? PermissionProfile.AdministratorId : PermissionProfile.DefaultId);
        string text = $"{NameOf(contact)} usa el perfil {(administrator ? "Administrador" : "Contacto")}.";
        if (!contact.Trusted) text += $"\nNo tendrá efecto hasta que confíes en él: quicnet trust {Short(contact.CertHash)}";
        else if (administrator && !Contacts.Verification.Status(contact.CertHash).Configured)
            text += $"\nLo que pide código sigue cerrado hasta que configures el suyo: quicnet code {Short(contact.CertHash)}";
        return new(0, text);
    }

    private ControlReply Permissions(PeerStore.SavedPeer contact) => new(0, $"{NameOf(contact)}{(contact.Trusted ? "" : " (sin confianza: nada tiene efecto)")}\n" +
        string.Join('\n', PermissionCatalog.All.Select(item =>
        {
            var decision = Contacts.Permission(contact.CertHash, item.Id);
            // Sin pantalla no hay nadie que conteste: lo que se preguntaría se rechaza.
            string value = decision.Configured switch { PermissionEffect.Allow => "permitido", PermissionEffect.Code => decision.Allowed ? "con código (abierto)" : "con código", PermissionEffect.Ask => host.Attended ? "se pregunta" : "denegado (preguntar)", _ => "denegado" };
            return $"  {item.Id,-17} {value,-21} {item.Name}";
        })));

    private ControlReply Permit(PeerStore.SavedPeer contact, string capability, string effect, string? minutes)
    {
        if (PermissionCatalog.Find(capability) is not { } item) return new(1, $"No existe el permiso «{Clean(capability)}». Mira «quicnet permissions {Short(contact.CertHash)}».");
        PermissionEffect? value = effect switch { "deny" => PermissionEffect.Deny, "code" => PermissionEffect.Code, "allow" => PermissionEffect.Allow, "default" => null, _ => throw new InvalidDataException("Usa deny, code, allow o default.") };
        if (value is { } chosen && !item.Effects.Contains(chosen)) return new(1, $"{item.Name} no admite ese valor.");
        TimeSpan? duration = null;
        if (minutes != null)
        {
            if (value == null || !int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count is < 1 or > 525600) return new(1, "Los minutos van de 1 a 525600 y acompañan a un valor.");
            duration = TimeSpan.FromMinutes(count);
        }
        Contacts.Permissions.SetContactRule(contact.CertHash, capability, value, duration);
        return new(0, $"{item.Name}: {effect}{(duration != null ? $" durante {minutes} minutos" : "")} para {NameOf(contact)}." + (value == PermissionEffect.Allow && item.Risk != PermissionRisk.Low ? "\n" + item.Warning : ""));
    }

    private ControlReply StartCode(PeerStore.SavedPeer contact)
    {
        if (!contact.Trusted) return new(1, $"Confía antes en este contacto: quicnet trust {Short(contact.CertHash)}");
        if (Contacts.Verification.Status(contact.CertHash).Configured) return new(1, "Ya tiene verificación en dos pasos. Para cambiarla, quita el contacto y añádelo de nuevo.");
        byte[] secret = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        lock (_codes) _codes[Convert.ToHexString(contact.CertHash)] = (secret, Environment.TickCount64);
        return new(0, $"""
            Añade esta clave a la app de autenticación de quien vaya a entrar:
              {Totp.ToBase32(secret)}
              {Totp.Uri(secret, "QuicNet", "QuicNet")}
            Y confírmala antes de diez minutos con el código que muestre: quicnet code {Short(contact.CertHash)} CÓDIGO
            """);
    }

    private ControlReply FinishCode(PeerStore.SavedPeer contact, string code)
    {
        string key = Convert.ToHexString(contact.CertHash);
        byte[] secret;
        lock (_codes)
        {
            if (!_codes.TryGetValue(key, out var pending) || Environment.TickCount64 - pending.Created > SetupLifetime.TotalMilliseconds)
                return new(1, $"Pide antes una clave nueva: quicnet code {Short(contact.CertHash)}");
            secret = pending.Secret;
        }
        if (Contacts.Verification.Enable(contact.CertHash, secret, code.Replace(" ", ""), AdminVerification.DefaultDurationMinutes) is not { } recovery)
            return new(1, "El código no es correcto. Comprueba la hora de los dos equipos.");
        lock (_codes) _codes.Remove(key);
        return new(0, "Verificación en dos pasos activada. Guarda estos códigos de recuperación, cada uno vale una vez:\n  " + string.Join("\n  ", recovery));
    }

    private async Task<ControlReply> RemoteAsync(PeerStore.SavedPeer contact, string[] order, CancellationToken token)
    {
        if (!contact.Trusted) return new(1, $"Confía antes en este contacto: quicnet trust {Short(contact.CertHash)}");
        if (order is ["unlock", var code])
        {
            var access = await host.Verification.SendAsync(contact.PeerId, AdminAccessAction.Unlock, code.Replace(" ", ""), token).ConfigureAwait(false);
            return access switch
            {
                null => new(1, "Ese equipo no admite la verificación en dos pasos."),
                { Result: AdminUnlockResult.Unlocked } => new(0, $"Acceso abierto durante {access.DurationMinutes} minutos."),
                { Result: AdminUnlockResult.Locked } => new(1, $"Demasiados fallos. Prueba dentro de {access.RetrySeconds} s."),
                { Level: not AdminAccessLevel.Protected } => new(1, "Ese equipo no te pide ningún código."),
                _ => new(1, "El código no es correcto o ya se ha usado.")
            };
        }
        SystemRequest? request = order switch
        {
            [] => new(SystemOperation.Access),
            ["status"] => new(SystemOperation.Status),
            ["services"] => new(SystemOperation.Services),
            ["service", var name] => new(SystemOperation.Service, name),
            ["logs", var name] => new(SystemOperation.Logs, name, 100),
            ["logs", var name, var count] when int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out int lines) => new(SystemOperation.Logs, name, lines),
            ["start", var name] => new(SystemOperation.Start, name),
            ["stop", var name] => new(SystemOperation.Stop, name),
            ["restart", var name] => new(SystemOperation.Restart, name),
            ["reboot"] => new(SystemOperation.Reboot),
            ["poweroff"] => new(SystemOperation.PowerOff),
            _ => null
        };
        if (request == null) return new(2, Usage);
        var reply = await host.System.SendAsync(contact.PeerId, request, token).ConfigureAwait(false);
        return reply == null ? new(1, "La versión de QuicNet de ese equipo no tiene administración.") : Render(contact, reply);
    }

    private static ControlReply Render(PeerStore.SavedPeer contact, SystemReply reply)
    {
        switch (reply.Result)
        {
            case SystemReply.Denied: return new(1, reply.Message is { } reason ? Clean(reason) : "Ese equipo no te lo permite.");
            case SystemReply.Code: return new(1, $"Ese equipo pide tu código de dos pasos: quicnet remote {Short(contact.CertHash)} unlock CÓDIGO");
            case SystemReply.Unsupported or SystemReply.Failed: return new(1, Clean(reply.Message ?? "No se ha podido hacer."));
        }
        if (reply.Access is { } access)
        {
            static string Level(string value) => value switch { "allow" => "sí", "code" => "con código", _ => "no" };
            return new(0, $"Ver el estado          {Level(access.View)}\nAdministrar            {Level(access.Manage)}\nOperaciones            {Clean(string.Join(", ", access.Operations))}" +
                (access.Services.Length > 0 ? $"\nServicios con cambios  {Clean(string.Join(", ", access.Services))}" : ""));
        }
        if (reply.Status is { } status)
        {
            static string Size(long bytes) => bytes >= 1L << 40 ? $"{bytes / (double)(1L << 40):0.0} TB" : $"{bytes / (double)(1L << 30):0.0} GB";
            static string Time(long seconds) => TimeSpan.FromSeconds(seconds) is var time && time.TotalDays >= 1 ? $"{(int)time.TotalDays} d {time.Hours} h" : $"{time.Hours} h {time.Minutes} min";
            var text = new StringBuilder($"{Clean(status.Host)} · {Clean(status.System)} ({Clean(status.Architecture)}) · QuicNet {Clean(status.Version)}\n");
            text.Append($"Encendido  {Time(status.UptimeSeconds)}; QuicNet, {Time(status.NodeUptimeSeconds)}\n");
            text.Append($"Carga      {string.Join(" ", status.Load.Select(value => value.ToString("0.00", CultureInfo.InvariantCulture)))} ({status.Processors} procesadores)\n");
            text.Append($"Memoria    {Size(status.MemoryAvailable)} libres de {Size(status.MemoryTotal)}");
            foreach (var disk in status.Disks) text.Append($"\nDisco      {Size(disk.Free)} libres de {Size(disk.Total)} en {Clean(disk.Mount)}");
            if (status.RestartNeeded) text.Append("\nHay actualizaciones que esperan un reinicio.");
            foreach (string problem in status.Problems) text.Append("\nAviso      " + Clean(problem));
            return new(0, text.ToString());
        }
        if (reply.Services is { } services)
            return new(0, string.Join('\n', services.Select(item => $"{Clean(item.Active),-9} {Clean(item.Name),-40} {Clean(item.Description)}" +
                (item.Since != null ? $"\n          {Clean(item.Detail)} desde {Clean(item.Since)}; {item.Restarts} reinicios; arranque {Clean(item.Enabled ?? "-")}" + (item.Memory > 0 ? $"; {item.Memory >> 20} MB" : "") : ""))));
        return new(0, reply.Lines is { } log ? string.Join('\n', log.Select(Clean)) : "Hecho.");
    }
}
