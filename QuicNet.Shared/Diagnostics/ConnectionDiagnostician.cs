using System.Text.Json.Serialization;
using QuicPunch.Diagnostics;
using Step = QuicPunch.Diagnostics.ConnectionStep;

namespace QuicNet.Diagnostics;

// Explica por qué no conecta un contacto: en qué etapa se queda y qué causas son más probables.
// Es una función de los datos que recibe; no consulta la red ni el nodo.

/// <summary>What this device knows about its own network.</summary>
public sealed record NetworkFacts(
    bool WanStarted, bool TorStarted, bool DiscoveryEnabled, int RelaysConnected, int UdpPort,
    string[] PublicEndpoints, bool VariablePorts, string RouterMapping)
{
    /// <summary>Proven obstacles in the order in which they must be solved.</summary>
    public NetworkAdvice[] Problems { get; init; } = [];
}

/// <summary>What this device knows about the contact.</summary>
public sealed record ContactFacts(
    string Name, bool Tor, bool Trusted, bool Saved, bool Paused, bool Connected, bool Searching,
    string? Endpoint, int AddressCount, bool VariablePorts);

public sealed record ConnectionStage(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("detail")] string Detail);

public sealed record ConnectionCause(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("why")] string Why,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("likelihood")] string Likelihood);

public sealed record ConnectionLogLine(
    [property: JsonPropertyName("utc")] DateTime Utc,
    [property: JsonPropertyName("text")] string Text);

public sealed record ConnectionReport(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("stages")] ConnectionStage[] Stages,
    [property: JsonPropertyName("causes")] ConnectionCause[] Causes,
    [property: JsonPropertyName("facts")] string[] Facts,
    [property: JsonPropertyName("log")] ConnectionLogLine[] Log);

public static class ConnectionDiagnostician
{
    private const int UnansweredRounds = 3;
    private static readonly TimeSpan Recent = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Online = TimeSpan.FromMinutes(3);

    public static ConnectionReport Diagnose(NetworkFacts network, ContactFacts contact, ConnectionTrace trace, DateTime nowUtc)
    {
        var view = new View(network, contact, trace, nowUtc);
        var stages = contact.Tor ? TorStages(view) : DirectStages(view);
        // A later step means nothing while an earlier one is not passed.
        bool blocked = false;
        for (int index = 0; index < stages.Length; index++)
        {
            if (contact.Connected) stages[index] = stages[index] with { Status = "ok" };
            else if (blocked) stages[index] = stages[index] with { Status = "pending", Detail = "Sin llegar a esta etapa." };
            blocked |= stages[index].Status != "ok";
        }

        var causes = contact.Connected ? [] : Causes(view);
        string state = contact.Connected ? "connected"
            : stages.Any(stage => stage.Status == "failed") || causes.Any(cause => cause.Score >= 75) ? "failing"
            : contact.Searching ? "trying" : "idle";
        var stuck = stages.FirstOrDefault(stage => stage.Status == "failed");
        string summary = state switch
        {
            "connected" => contact.Tor ? "Conectado por Tor." : "Conectado" + (contact.Endpoint is { Length: > 0 } ep ? $" con {ep}." : "."),
            "failing" when stuck != null => $"Se queda en «{stuck.Title}».",
            "failing" => causes[0].Title + ".",
            "trying" => "Intentándolo ahora. Vuelve a mirar en unos segundos.",
            _ => "No hay ningún intento en curso."
        };
        return new ConnectionReport(contact.Name, state, summary, stages,
            [.. causes.Take(3).Select(cause => new ConnectionCause(cause.Title, cause.Why, cause.Action,
                cause.Score >= 80 ? "Muy probable" : cause.Score >= 55 ? "Probable" : "Posible"))],
            Facts(view), [.. trace.Events.Reverse().Select(entry => new ConnectionLogLine(entry.Utc, Describe(entry)))]);
    }

    private sealed record View(NetworkFacts Network, ContactFacts Contact, ConnectionTrace Trace, DateTime Now)
    {
        public ConnectionTally? Fresh(string code, TimeSpan? window = null) =>
            Trace[code] is { } tally && Now - tally.LastUtc <= (window ?? Recent) ? tally : null;
        public string Ago(DateTime utc)
        {
            var age = Now - utc;
            return age < TimeSpan.FromSeconds(10) ? "ahora mismo"
                : age < TimeSpan.FromMinutes(1) ? $"hace {(int)age.TotalSeconds} s"
                : age < TimeSpan.FromHours(1) ? $"hace {(int)age.TotalMinutes} min"
                : $"hace {(int)age.TotalHours} h";
        }
        public int Unanswered => Trace[Step.ProbeSent] is { } probe && Now - probe.LastUtc <= Recent ? probe.Count : 0;
    }

    private static ConnectionStage[] DirectStages(View view)
    {
        var (network, contact) = (view.Network, view.Contact);
        var local = !network.WanStarted ? new ConnectionStage("Tu red", "failed", "La conexión directa está apagada.")
            : network.Problems.Length > 0 ? new("Tu red", "failed", network.Problems[0].Title + ".")
            : network.PublicEndpoints.Length == 0 ? new("Tu red", "failed", "Ningún servidor STUN ha respondido todavía.")
            : new("Tu red", "ok", network.VariablePorts ? "Sale a internet; el router cambia de puerto según el destino." : "Sale a internet con un puerto estable.");

        var announced = view.Trace[Step.Announced];
        var located = announced != null ? new ConnectionStage("Localizar el equipo", "ok", $"Publicó su presencia {view.Ago(announced.LastUtc)}.")
            : contact.AddressCount > 0 ? new("Localizar el equipo", "ok", "Tienes una dirección guardada.")
            : new("Localizar el equipo", "failed", "No hay ninguna dirección a la que llamar.");

        var reply = view.Fresh(Step.Reply);
        // A reply clears the count: these rounds were all sent after the last answer.
        var answered = view.Unanswered >= UnansweredRounds ? new ConnectionStage("Recibir respuesta", "failed", $"{view.Unanswered} rondas de saludos sin respuesta.")
            : reply != null ? new("Recibir respuesta", "ok", $"Respondió {view.Ago(reply.LastUtc)}.")
            : new("Recibir respuesta", contact.Searching ? "waiting" : "pending", contact.Searching ? "Saludando…" : "Sin intentos recientes.");

        return [local, located, answered, Agreement(view), Punch(view), Channel(view)];
    }

    private static ConnectionStage[] TorStages(View view)
    {
        var local = view.Network.TorStarted ? new ConnectionStage("Tor en este equipo", "ok", "En marcha.")
            : new("Tor en este equipo", "failed", "Tor está apagado.");
        var located = view.Contact.AddressCount > 0 ? new ConnectionStage("Dirección onion", "ok", "Conocida.")
            : new("Dirección onion", "failed", "No hay dirección onion del contacto.");
        var reply = view.Fresh(Step.Reply);
        var failed = view.Fresh(Step.Failed);
        var answered = reply != null ? new ConnectionStage("Recibir respuesta", "ok", $"Respondió {view.Ago(reply.LastUtc)}.")
            : failed != null ? new("Recibir respuesta", "failed", $"El intento de {view.Ago(failed.LastUtc)} no llegó.")
            : new("Recibir respuesta", view.Contact.Searching ? "waiting" : "pending", view.Contact.Searching ? "Abriendo circuito…" : "Sin intentos recientes.");
        return [local, located, answered, Agreement(view), Channel(view)];
    }

    private static ConnectionStage Agreement(View view)
    {
        const string title = "Acordar la conexión";
        if (view.Fresh(Step.IncomingDeclined) is { } rejected)
            return new(title, "failed", $"Este equipo rechazó su petición {view.Ago(rejected.LastUtc)}.");
        if (view.Fresh(Step.NegotiationAccepted) != null || view.Fresh(Step.IncomingRequest) != null)
            return new(title, "ok", "Los dos equipos se pusieron de acuerdo.");
        if (view.Fresh(Step.NegotiationDeclined) is { } declined)
            return new(title, "failed", $"Rechazó la petición {view.Ago(declined.LastUtc)}.");
        if (view.Fresh(Step.NegotiationTimeout) is { } timeout)
            return new(title, "failed", $"No contestó a la petición de {view.Ago(timeout.LastUtc)}.");
        return new(title, view.Fresh(Step.NegotiationStarted) != null ? "waiting" : "pending", "Sin petición contestada.");
    }

    private static ConnectionStage Punch(View view) =>
        view.Fresh(Step.PunchFailed) is { } failed ? new("Abrir el camino de datos", "failed", $"Ningún paquete volvió {view.Ago(failed.LastUtc)}.")
        : view.Fresh(Step.PunchOk) != null ? new("Abrir el camino de datos", "ok", "Camino UDP abierto.")
        : new("Abrir el camino de datos", "pending", "Sin intentar.");

    private static ConnectionStage Channel(View view) =>
        view.Fresh(Step.QuicFailed) is { } failed ? new("Canal cifrado", "failed", failed.Detail ?? "QUIC no llegó a establecerse.")
        : view.Fresh(Step.QuicOk) != null ? new("Canal cifrado", "pending", "Se abrió, pero ya no está conectado.")
        : new("Canal cifrado", "pending", "Sin intentar.");

    private readonly record struct Ranked(int Score, string Title, string Why, string Action);

    private static Ranked[] Causes(View view)
    {
        var (network, contact) = (view.Network, view.Contact);
        List<Ranked> found = [];
        void Add(int score, string title, string why, string action) => found.Add(new(score, title, why, action));

        if (contact.Paused)
            Add(100, "Lo desconectaste a mano", "Mientras esté así, QuicNet no lo busca ni acepta su conexión.", "Pulsa Conectar.");
        if (contact.Tor && !network.TorStarted)
            Add(100, "Tor está apagado", "Este contacto solo se alcanza por Tor.", "Activa el modo Tor.");
        if (!contact.Tor && !network.WanStarted)
            Add(100, "La conexión directa está apagada", "Sin ella no se envía ni se recibe nada por internet.", "Activa la conexión directa.");

        if (view.Fresh(Step.RejectedClock) is { } clock)
            Add(96, "Los relojes de los dos equipos no coinciden",
                $"Sus mensajes llegan, pero su hora difiere {clock.Detail} s de la de este equipo y se descartan.",
                "Activa la hora automática en los dos equipos.");
        if (view.Fresh(Step.IncomingDeclined) is { Detail: "untrusted" })
            Add(95, "Este equipo está rechazando su petición",
                "Intenta conectar, pero aquí no le has concedido confianza.", "Revisa su identidad y, si es quien esperas, confía en él.");
        if (view.Fresh(Step.IncomingDeclined) is { Detail: "capacity" })
            Add(70, "No quedan plazas de conexión", "Hay demasiadas conexiones abiertas o en preparación.", "Desconecta alguna y vuelve a intentarlo.");
        if (view.Fresh(Step.NegotiationDeclined) != null)
            Add(92, "Su equipo rechazó la conexión",
                "Contestó que no: normalmente porque todavía no confía en ti o no permite esta aplicación.",
                "Pídele que revise tu solicitud y te conceda confianza.");
        if (view.Fresh(Step.RejectedIdentity) != null)
            Add(90, "Sus respuestas no pasan la verificación",
                "La firma no corresponde a la identidad que tienes guardada: reinstaló la aplicación o alguien responde en su lugar.",
                "Confirma con él por otro medio y pídele una invitación nueva.");

        if (contact.Tor)
        {
            if (view.Fresh(Step.Failed) is { } failed && view.Fresh(Step.Reply) == null)
                Add(70, "Tor no llega hasta su dirección onion",
                    "Su aplicación está cerrada, sin Tor, o su dirección aún no se ha publicado en la red (tarda cerca de un minuto). " + failed.Detail,
                    "Confirma que la tiene abierta en modo Tor y vuelve a intentarlo.");
        }
        else if (network.WanStarted) DirectCauses(view, Add);

        if (view.Fresh(Step.NegotiationTimeout) != null && view.Fresh(Step.Reply) != null)
            Add(75, "Contesta a los saludos, pero no a la petición de conexión",
                "Su equipo está encendido y el camino funciona; la petición se queda sin respuesta.",
                "Que mire sus avisos y actualizad la aplicación en los dos equipos.");
        if (view.Fresh(Step.Failed) is { } generic && found.Count == 0)
            Add(50, "El último intento falló", generic.Detail ?? "Sin más datos.", "Vuelve a intentarlo y revisa este diagnóstico.");
        if (!contact.Trusted)
            Add(30, "Todavía no le has concedido confianza",
                "Se puede conectar, pero las aplicaciones quedan bloqueadas hasta que revises su identidad.", "Revisa su identidad.");

        return [.. found.OrderByDescending(cause => cause.Score)];
    }

    private static void DirectCauses(View view, Action<int, string, string, string> add)
    {
        var (network, contact) = (view.Network, view.Contact);
        bool online = view.Fresh(Step.Announced, Online) != null;

        for (int index = 0; index < network.Problems.Length; index++)
            add(98 - index, network.Problems[index].Title, network.Problems[index].Why, network.Problems[index].Action);
        if (network.Problems.Length == 0 && network.PublicEndpoints.Length == 0)
            add(60, "Puede que tu red no deje salir UDP",
                "Ningún servidor STUN ha contestado todavía: suele ser un cortafuegos, una VPN o una red de empresa o de hotel.",
                "Permite QuicNet en el cortafuegos, prueba sin VPN o desde otra red; como alternativa, usa Tor.");

        if (contact.AddressCount == 0 && view.Trace[Step.Announced] == null)
        {
            if (!network.DiscoveryEnabled)
                add(80, "No hay forma de saber dónde está", "El descubrimiento está apagado y no tienes una dirección suya.",
                    "Activa el descubrimiento o pídele una invitación nueva.");
            else if (network.RelaysConnected == 0 && network.Problems.Length == 0)
                add(85, "Sin conexión con los servidores de descubrimiento", "No se puede recibir su presencia.",
                    "Revisa tu conexión a internet o el cortafuegos.");
            else if (network.RelaysConnected > 0)
                add(60, "No ha publicado su presencia", "Su aplicación está cerrada o tiene el descubrimiento apagado.",
                    "Pídele que la abra o que te envíe una invitación.");
        }

        if (view.Unanswered >= UnansweredRounds)
        {
            if (network.VariablePorts && contact.VariablePorts)
                add(82, "Los dos routers cambian de puerto",
                    "Es un NAT simétrico en ambos lados: cada uno saluda a un puerto que el otro ya no usa.",
                    "Abre un puerto en uno de los dos routers, usa IPv6 si ambos lo tienen o conectad por Tor.");
            else if (network.VariablePorts || contact.VariablePorts)
                add(55, "Uno de los dos routers cambia de puerto",
                    "Con NAT simétrico en un lado la conexión directa puede tardar o fallar.",
                    "Deja el intento unos minutos; si no sale, abre un puerto o usad Tor.");

            if (online)
                add(65, "Está en línea, pero los paquetes no llegan",
                    "Ha publicado su presencia hace nada: algo entre los dos descarta el UDP.",
                    "Permitid QuicNet en el cortafuegos de los dos equipos y probad desde otra red; como alternativa, Tor.");
            else
            {
                add(70, "Su aplicación puede estar cerrada o sin red", "No contesta y no ha publicado su presencia hace poco.",
                    "Confirma con él que la tiene abierta.");
                if (contact.Saved && contact.AddressCount > 0)
                    add(45, "La dirección guardada puede ser antigua", "Las direcciones de casa y del móvil cambian cada cierto tiempo.",
                        "Pídele una invitación nueva.");
            }
        }

        if (view.Fresh(Step.RejectedRoute) != null)
            add(60, "La respuesta llega desde otra dirección",
                "El acuerdo venía por un camino distinto del que se había comprobado; se ignora por seguridad.",
                "Vuelve a conectar; si usa una VPN, probad sin ella.");
        if (view.Fresh(Step.PunchFailed) != null)
            add(85, "El camino de datos no se abre",
                "Os ponéis de acuerdo, pero ningún paquete del puerto de datos llega de vuelta.",
                "Suele ser el router o el cortafuegos de uno de los dos: abrid un puerto, probad otra red o usad Tor.");
        if (view.Fresh(Step.QuicFailed) is { } quic)
            add(78, "El camino se abre, pero falla el canal cifrado", quic.Detail ?? "QUIC no llegó a establecerse.",
                "Actualizad la aplicación en los dos equipos y probad sin antivirus o VPN que filtren UDP.");
    }

    private static string[] Facts(View view)
    {
        var (network, contact) = (view.Network, view.Contact);
        if (contact.Tor)
            return [network.TorStarted ? "Tor: en marcha" : "Tor: apagado"];
        List<string> facts =
        [
            $"Puerto UDP de este equipo: {(network.UdpPort > 0 ? network.UdpPort : "sin abrir")}",
            "Dirección pública según STUN: " + (network.PublicEndpoints.Length > 0 ? string.Join(", ", network.PublicEndpoints) : "sin respuesta"),
            "Tu router: " + (network.VariablePorts ? "cambia de puerto (NAT simétrico)" : "mantiene el puerto"),
            "Apertura de puertos del router: " + network.RouterMapping,
            network.DiscoveryEnabled ? $"Servidores de descubrimiento conectados: {network.RelaysConnected}" : "Descubrimiento: apagado",
            $"Direcciones suyas conocidas: {contact.AddressCount}",
            "Su router: " + (contact.VariablePorts ? "cambia de puerto" : "mantiene el puerto o no se sabe")
        ];
        if (contact.Endpoint is { Length: > 0 }) facts.Add("Última ruta usada: " + contact.Endpoint);
        return [.. facts];
    }

    private static string Describe(ConnectionEvent entry)
    {
        string text = entry.Code switch
        {
            Step.Announced => "Publicó su presencia",
            Step.ProbeSent => "Saludos enviados",
            Step.Reply => "Respuesta autenticada recibida",
            Step.RejectedClock => "Mensaje descartado: hora distinta (segundos)",
            Step.RejectedIdentity => "Mensaje descartado: firma o identidad incorrecta",
            Step.RejectedRoute => "Acuerdo ignorado: llega desde otra dirección",
            Step.NegotiationStarted => "Petición de conexión enviada",
            Step.NegotiationAccepted => "Petición aceptada",
            Step.NegotiationTimeout => "Petición sin respuesta",
            Step.NegotiationDeclined => "Petición rechazada por el otro equipo",
            Step.IncomingRequest => "Petición de conexión recibida",
            Step.IncomingDeclined => "Petición rechazada en este equipo",
            Step.PunchOk => "Camino UDP abierto",
            Step.PunchFailed => "El camino UDP no se abrió",
            Step.QuicOk => "Canal cifrado establecido",
            Step.QuicFailed => "Falló el canal cifrado",
            Step.Failed => "El intento terminó con error",
            _ => entry.Code
        };
        return entry.Detail is { Length: > 0 } detail ? $"{text}: {detail}" : text;
    }
}
