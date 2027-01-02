// Todo lo que un contacto puede pedirle a este equipo: qué es, qué arriesga quien lo permite, qué valores
// admite y cuál se aplica mientras el usuario no diga otra cosa. Una función nueva se añade aquí y aparece
// sola en los perfiles y en la ficha de cada contacto.
namespace QuicPunch.Permissions;

/// <summary>De más a menos estricto. «Code» permite solo a quien ha abierto un pase con su código de dos pasos;
/// sin él se comporta como «Ask» y nunca concede de más.</summary>
public enum PermissionEffect { Deny, Ask, Code, Allow }

public enum PermissionRisk { Low, Medium, High }

/// <param name="Default">Valor para cualquier contacto.</param>
/// <param name="Administrator">Valor del perfil Administrador.</param>
/// <param name="CanAsk">Falso si no hay a quién preguntar a tiempo: entonces solo cabe denegar o permitir.</param>
/// <param name="NeedsCode">Falso donde pedir un código estorba más de lo que protege.</param>
/// <param name="Warning">Lo que puede hacer el contacto si se le permite sin preguntar.</param>
public sealed record PermissionCapability(string Id, string Name, string Category, string Summary, string Warning,
    PermissionRisk Risk, PermissionEffect Default, PermissionEffect Administrator, bool CanAsk = true, bool NeedsCode = true)
{
    public IReadOnlyList<PermissionEffect> Effects { get; } = new[]
        { PermissionEffect.Deny, PermissionEffect.Ask, PermissionEffect.Code, PermissionEffect.Allow }
        .Where(effect => (CanAsk || effect != PermissionEffect.Ask) && (NeedsCode || effect != PermissionEffect.Code)).ToArray();

    /// <summary>El valor admitido más parecido que no concede más que el pedido.</summary>
    public PermissionEffect Restrict(PermissionEffect effect) =>
        Effects.Contains(effect) ? effect : Effects.Last(value => value < effect);
}

public static class PermissionCatalog
{
    public const string Chat = "chat", Voice = "voice", VoiceSilent = "voice.silent", Camera = "camera",
        Microphone = "microphone", MicrophoneReceive = "microphone.lend", ScreenView = "screen.view",
        ScreenConfigure = "screen.configure", AudioListen = "audio.listen", ClipboardRead = "clipboard.read", ClipboardWrite = "clipboard.write", Input = "input", DiskConnect = "disk.connect", DiskExplore = "disk.explore",
        Vpn = "vpn", SpeedTest = "speedtest", Watch = "watch",
        SystemView = "system.view", SystemManage = "system.manage", ProtocolPrefix = "protocol:";

    private const string Talk = "Comunicación", Control = "Control de este equipo", Files = "Archivos", Network = "Red";

    public static IReadOnlyList<PermissionCapability> All { get; } =
    [
        new(Chat, "Mensajes", Talk, "Escribirte y ofrecerte archivos en el chat.",
            "Puede escribirte cuando quiera. Los archivos que ofrezca siguen esperando a que los aceptes.",
            PermissionRisk.Low, PermissionEffect.Allow, PermissionEffect.Allow, CanAsk: false, NeedsCode: false),
        new(Voice, "Llamadas", Talk, "Llamarte por voz o vídeo.",
            "QuicNet contesta solo: el contacto oye tu micrófono desde el primer momento, aunque no estés delante.",
            PermissionRisk.High, PermissionEffect.Ask, PermissionEffect.Code),
        new(VoiceSilent, "Contestar sin avisar", Talk, "Que las llamadas que se contestan solas no muestren ningún aviso.",
            "No sabrás que alguien ha entrado en una llamada con este equipo. Pensado para equipos sin nadie delante.",
            PermissionRisk.High, PermissionEffect.Deny, PermissionEffect.Code, CanAsk: false),
        new(Watch, "Ver vídeos juntos", Talk, "Invitarte a una sala de QuicWatch.",
            "Entras en su sala sin confirmarlo. Se reproduce lo que elijan los participantes.",
            PermissionRisk.Low, PermissionEffect.Ask, PermissionEffect.Allow, NeedsCode: false),

        new(ScreenView, "Ver la pantalla", Control, "Pedir que este equipo comparta su pantalla.",
            "Ve todo lo que haya en pantalla cuando quiera: mensajes, documentos y contraseñas visibles.",
            PermissionRisk.High, PermissionEffect.Ask, PermissionEffect.Code),
        new(ScreenConfigure, "Ajustar la transmisión", Control, "Cambiar la calidad, el monitor y el tamaño del escritorio que compartes.",
            "Puede elegir qué monitor se ve y cambiar el tamaño del escritorio mientras compartes.",
            PermissionRisk.Medium, PermissionEffect.Deny, PermissionEffect.Code, CanAsk: false),
        new(AudioListen, "Oír el sonido del equipo", Control, "Escuchar lo que suena en este equipo, sin la voz de la llamada.",
            "Oye todo lo que suene cuando quiera: vídeos, avisos y llamadas de otros programas.",
            PermissionRisk.High, PermissionEffect.Ask, PermissionEffect.Code),
        new(ClipboardRead, "Leer tu portapapeles", Control, "Recibir el texto que copies en este equipo durante una llamada.",
            "Recibe todo lo que copies mientras esté activo. Puede incluir contraseñas que su programa no marque como privadas.",
            PermissionRisk.High, PermissionEffect.Ask, PermissionEffect.Code),
        new(ClipboardWrite, "Escribir en tu portapapeles", Control, "Que lo que copie en su equipo se pueda pegar en este.",
            "Cambia lo que vas a pegar cuando quiera. Comprueba lo que pegas en un terminal o en un pago.",
            PermissionRisk.Medium, PermissionEffect.Ask, PermissionEffect.Code),
        new(Input, "Controlar ratón y teclado", Control, "Manejar este equipo mientras compartes la pantalla.",
            "Es como sentarse delante: puede abrir programas, ejecutar comandos, borrar archivos y apagar el equipo.",
            PermissionRisk.High, PermissionEffect.Ask, PermissionEffect.Code),
        new(Camera, "Usar esta cámara", Control, "Ver por la cámara de este equipo desde el suyo.",
            "Puede encender la cámara y mirar cuando quiera.",
            PermissionRisk.High, PermissionEffect.Ask, PermissionEffect.Code),
        new(Microphone, "Usar este micrófono", Control, "Escuchar por el micrófono de este equipo desde el suyo.",
            "Puede encender el micrófono y escuchar cuando quiera.",
            PermissionRisk.High, PermissionEffect.Ask, PermissionEffect.Code),
        new(MicrophoneReceive, "Prestarte su micrófono", Control, "Conectar su micrófono como entrada de audio de este equipo.",
            "Los programas que usan el micrófono de este equipo oirán lo que él envíe.",
            PermissionRisk.Medium, PermissionEffect.Ask, PermissionEffect.Code),

        // Nacen denegados y con código, y nunca preguntan: quien los usa no espera a que haya alguien delante.
        new(SystemView, "Ver el estado del equipo", Control, "Consultar memoria, discos, servicios y registros de este equipo.",
            "Ve qué programas funcionan y lo que apuntan en sus registros, que puede incluir datos privados.",
            PermissionRisk.Medium, PermissionEffect.Deny, PermissionEffect.Code, CanAsk: false),
        new(SystemManage, "Administrar el sistema", Control, "Iniciar y parar servicios de este equipo, reiniciarlo o apagarlo.",
            "Puede dejar sin servicio este equipo. Solo actúa donde se haya instalado la administración, y en los servicios elegidos al hacerlo.",
            PermissionRisk.High, PermissionEffect.Deny, PermissionEffect.Code, CanAsk: false),

        new(DiskConnect, "Abrir tus carpetas compartidas", Files, "Conectar con las carpetas a las que le has dado acceso.",
            "Entra sin que lo confirmes, solo en las carpetas compartidas con él y con el permiso de cada una.",
            PermissionRisk.Medium, PermissionEffect.Ask, PermissionEffect.Allow),
        new(DiskExplore, "Explorar todos los archivos", Files, "Ver y compartirse cualquier carpeta de este equipo, aunque no la hayas compartido.",
            "Puede leer, copiar, cambiar y borrar cualquier archivo al que llegue tu usuario.",
            PermissionRisk.High, PermissionEffect.Deny, PermissionEffect.Code, CanAsk: false),

        new(Vpn, "Redes privadas", Network, "Añadirte a sus redes privadas para jugar en LAN o llegar a sus servicios.",
            "Este equipo entra en su red sin que lo confirmes. Sus miembros llegan a los servicios que tu cortafuegos deje abiertos.",
            PermissionRisk.Medium, PermissionEffect.Ask, PermissionEffect.Allow),
        new(SpeedTest, "Pruebas de velocidad", Network, "Medir la velocidad entre los dos equipos.",
            "Puede ocupar tu conexión durante unos segundos y gastar datos.",
            PermissionRisk.Low, PermissionEffect.Ask, PermissionEffect.Allow, NeedsCode: false)
    ];

    private static readonly Dictionary<string, PermissionCapability> ById = All.ToDictionary(item => item.Id, StringComparer.Ordinal);

    public static string ForProtocol(Guid protocol) => ProtocolPrefix + protocol.ToString("D");

    /// <summary>Nulo si no es una capacidad conocida ni el identificador de un protocolo añadido por otro programa.</summary>
    public static PermissionCapability? Find(string? id)
    {
        if (id == null) return null;
        if (ById.TryGetValue(id, out var known)) return known;
        if (!id.StartsWith(ProtocolPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(id[ProtocolPrefix.Length..], "D", out var protocol) || id != ForProtocol(protocol)) return null;
        return new(id, "Protocolo " + protocol.ToString("D"), "Otras aplicaciones", "Abrir una sesión de una aplicación externa.",
            "La aplicación empieza sin que lo confirmes. Permítelo solo si sabes qué hace.",
            PermissionRisk.High, PermissionEffect.Ask, PermissionEffect.Code);
    }

    /// <summary>Nombres que usaban las versiones con «permisos automáticos».</summary>
    internal static IEnumerable<string> FromLegacy(string[] permissions)
    {
        // Antes, elegir el monitor pedía además ser administrador. Ahora basta tener los dos permisos de pantalla: quien
        // los tenía sueltos conserva el que ya usaba sin preguntar, y el otro se puede conceder a mano.
        bool seesScreen = permissions.Contains("screen-share-request");
        foreach (string permission in permissions)
            if (permission switch
            {
                "screen-share-request" => ScreenView,
                "screen-settings" when !seesScreen => ScreenConfigure,
                "virtual-disk" => DiskConnect,
                "voice" or "vpn" or "speedtest" or "watch" => permission,
                _ => null
            } is { } current) yield return current;
    }
}
