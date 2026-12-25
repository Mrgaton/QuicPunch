using System.Text.Json.Serialization;
using QuicPunch.Diagnostics;
using Obstacle = QuicPunch.Diagnostics.NetworkObstacle;

namespace QuicNet.Diagnostics;

/// <summary>A network problem in the user's words.</summary>
public sealed record NetworkAdvice(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("why")] string Why,
    [property: JsonPropertyName("action")] string Action);

// Traduce cada bloqueo de red: qué pasa, qué sigue funcionando y qué puede hacer el usuario.
internal static class NetworkAdvisor
{
    internal static NetworkAdvice Explain(NetworkProblem problem)
    {
        string? detail = string.IsNullOrWhiteSpace(problem.Detail) ? null : problem.Detail;
        return problem.Kind switch
        {
            Obstacle.Offline => new("offline", "Este equipo no tiene red",
                "No hay ninguna conexión activa.", "Conéctate a una Wi‑Fi, a un cable o a los datos móviles."),
            Obstacle.CaptivePortal => new("captive-portal", "Esta red pide iniciar sesión",
                "Hasta que entres en su página de acceso no deja salir nada" + (detail == null ? "." : $" ({detail})."),
                "Abre el navegador, completa el acceso y vuelve a comprobar."),
            Obstacle.Clock => new("clock", "La fecha o la hora de este equipo no es correcta",
                "Los certificados de todos los servidores aparecen como caducados o todavía no válidos.",
                "Activa la hora automática del sistema."),
            Obstacle.TlsInspection => new("tls-inspection", "Esta red inspecciona las conexiones cifradas",
                "Un equipo intermedio sustituye los certificados" + (detail == null ? "" : $" y firma como «{detail}»") +
                ". QuicNet los rechaza y no envía nada, para que nadie pueda leer lo que viaja.",
                "Pide a quien administra la red que excluya QuicNet de la inspección, o usa otra red. Un antivirus con «análisis HTTPS» produce lo mismo."),
            Obstacle.ServersReplaced => new("servers-replaced", "La red responde en lugar de los servidores",
                "Los certificados recibidos son de otro sitio. Suele ser una página de bloqueo o de acceso.",
                "Abre el navegador por si la red pide entrar; si no, consulta a quien la administra."),
            Obstacle.Proxy => new("proxy", "Esta red solo deja salir por un proxy",
                "El sistema tiene configurado un proxy" + (detail == null ? "" : $" ({detail})") + " y no hay salida directa. QuicNet todavía no puede usar proxies.",
                "Usa otra red o pide una salida directa a quien la administra."),
            Obstacle.ProxyAuthentication => new("proxy-auth", "El proxy de esta red pide usuario y contraseña",
                "No hay salida directa" + (detail == null ? "" : $" y el proxy {detail} exige identificarse") + ". QuicNet todavía no puede usar proxies.",
                "Usa otra red o pide una salida directa a quien la administra."),
            Obstacle.ProxyDenied => new("proxy-denied", "El proxy de esta red ha rechazado la conexión",
                "Contestó que no está permitida" + (detail == null ? "" : $" ({detail})") + ". Es una norma de la red, no una avería.",
                "Pide permiso a quien la administra o usa otra red."),
            Obstacle.DnsBlocked => new("dns-blocked", "Esta red bloquea el DNS cifrado",
                "Hay internet, pero no se llega a los servidores que QuicNet usa para buscar direcciones sin que la red vea los nombres.",
                "Permite el DNS por HTTPS en el router, el cortafuegos o el control parental, o usa otra red."),
            Obstacle.HttpsBlocked => new("https-blocked", "Esta red no deja pasar conexiones cifradas",
                "Responde a otras conexiones, pero ninguna por el puerto 443 llega a completarse.",
                "Abre el navegador por si la red pide entrar y revisa el cortafuegos o el antivirus."),
            Obstacle.NoInternet => new("no-internet", "No hay salida a internet",
                "El equipo está conectado a una red, pero ningún servidor responde.",
                "Revisa el router, la VPN o el cortafuegos. Con contactos de tu misma red aún puedes conectar."),
            _ => new("udp-blocked", "Esta red no deja pasar UDP",
                "Hay internet, pero ningún servidor contesta por UDP, que es lo que usan las conexiones directas, las llamadas y los archivos. Los mensajes de texto a contactos guardados pueden seguir llegando con retraso.",
                "Permite QuicNet en el cortafuegos, prueba sin VPN o usa otra red. Con contactos añadidos por Tor también puedes conectar.")
        };
    }

    internal static NetworkAdvice[] Explain(IEnumerable<NetworkProblem> problems) => [.. problems.Select(Explain)];
}
