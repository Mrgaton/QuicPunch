// Contenido del menú de la bandeja: qué se ofrece según lo que esté pasando. No dibuja nada.
using System.Globalization;
using QuicNet.WebUi;

namespace QuicNet;

/// <summary>One line of the tray menu. Without a text it is a separator; with children, a submenu.</summary>
internal sealed record TrayItem(string? Text, Func<Task>? Run = null)
{
    public static readonly TrayItem Separator = new((string?)null);
    public bool Checked { get; init; }
    public bool Default { get; init; }
    public TrayItem[]? Children { get; init; }
    /// <summary>One of <see cref="TrayMenuIcons"/>.</summary>
    public string? Icon { get; init; }
    public bool Heading { get; init; }
    public bool Danger { get; init; }
}

/// <summary>What the menu can ask for. The desktop binds it to the running application.</summary>
internal interface ITrayActions
{
    void Open(string? route);
    void AnswerCall(Guid requestId, bool accept);
    void StartCall(Guid peerId);
    void EndCall(Guid peerId);
    void SetMuted(bool muted);
    void SetDeafened(bool deafened);
    Task StopLocalVideoAsync();
    Task StopLocalSoundAsync();
    Task StopLocalClipboardAsync();
    Task SetDoNotDisturbAsync(bool enabled, DateTimeOffset? until);
    Task InstallUpdateAsync();
    void Exit();
}

internal static class DesktopTrayMenu
{
    internal const string CallRoute = "/call.html", UpdatesRoute = "/settings.html?section=updates";
    private const int MaxContacts = 12;

    internal static TrayItem[] Build(TrayState state, ITrayActions actions, DateTimeOffset now)
    {
        var open = Do("Abrir QuicNet", TrayMenuIcons.Open, () => actions.Open(null)) with { Default = true };
        if (!state.Ready) return [open, TrayItem.Separator, Do("Salir de QuicNet", TrayMenuIcons.Exit, actions.Exit)];

        List<TrayItem> items = [];
        // Lo que no puede esperar va primero.
        foreach (var (request, name) in state.IncomingCalls)
        {
            items.Add(new($"Te llama {name}") { Heading = true });
            items.Add(Do("Contestar", TrayMenuIcons.Call, () => actions.AnswerCall(request, true)));
            items.Add(Do("Rechazar", TrayMenuIcons.HangUp, () => actions.AnswerCall(request, false)) with { Danger = true });
            items.Add(TrayItem.Separator);
        }
        foreach (var call in state.OutgoingCalls)
            items.Add(Do($"Cancelar la llamada a {call.Name}", TrayMenuIcons.HangUp, () => actions.EndCall(call.Id)) with { Danger = true });
        if (state.Calls.Length > 0)
        {
            items.Add(new(state.Calls is [var only]
                ? (only.Reconnecting ? "Reconectando con " : "En llamada con ") + only.Name
                : $"En llamada con {state.Calls.Length} personas") { Heading = true });
            items.Add(Do("Silenciar mi micrófono", TrayMenuIcons.Microphone, () => actions.SetMuted(!state.Muted)) with { Checked = state.Muted });
            items.Add(Do("Dejar de oír la llamada", TrayMenuIcons.Headphones, () => actions.SetDeafened(!state.Deafened)) with { Checked = state.Deafened });
            if (state.SharedVideo != null)
                items.Add(new(state.SharedVideo == "camera" ? "Apagar mi cámara" : "Dejar de compartir mi pantalla", actions.StopLocalVideoAsync)
                {
                    Icon = state.SharedVideo == "camera" ? TrayMenuIcons.Camera : TrayMenuIcons.Screen
                });
            if (state.SharedSound) items.Add(new("Dejar de compartir el sonido del equipo", actions.StopLocalSoundAsync) { Icon = TrayMenuIcons.Speaker });
            if (state.SharedClipboard) items.Add(new("Dejar de compartir el portapapeles", actions.StopLocalClipboardAsync) { Icon = TrayMenuIcons.Clipboard });
            items.Add(Do("Ver la llamada", TrayMenuIcons.View, () => actions.Open(CallRoute)));
            if (state.Calls is [var single]) items.Add(Do("Colgar", TrayMenuIcons.HangUp, () => actions.EndCall(single.Id)) with { Danger = true });
            else items.Add(new("Colgar")
            {
                Icon = TrayMenuIcons.HangUp, Danger = true,
                Children = [.. state.Calls.Select(call => Do("A " + call.Name, TrayMenuIcons.Contact, () => actions.EndCall(call.Id))), TrayItem.Separator,
                    Do("A todos", TrayMenuIcons.Contacts, () => { foreach (var call in state.Calls) actions.EndCall(call.Id); })]
            });
        }
        if (items.Count > 0 && items[^1] != TrayItem.Separator) items.Add(TrayItem.Separator);

        items.Add(open);
        items.Add(Messages(state, actions));
        items.Add(Contacts(state, actions));
        items.Add(new("Ir a")
        {
            Icon = TrayMenuIcons.Tools,
            Children = [Go("Llamadas", TrayMenuIcons.Call, CallRoute), Go("Ver juntos", TrayMenuIcons.Watch, "/watch.html"),
                Go("Redes privadas", TrayMenuIcons.Network, "/vpn.html"), Go("Disco virtual", TrayMenuIcons.Disk, "/virtual-disk.html"),
                Go("Prueba de velocidad", TrayMenuIcons.Speed, "/speedtest.html")]
        });
        items.Add(TrayItem.Separator);
        items.Add(DoNotDisturb(state, actions, now));
        items.Add(Go("Ajustes", TrayMenuIcons.Settings, "/settings.html"));
        items.Add(state.UpdateStage switch
        {
            "downloading" => new("Descargando la actualización…") { Icon = TrayMenuIcons.Update },
            "installing" => new("Instalando la actualización…") { Icon = TrayMenuIcons.Update },
            // Instalar cuelga: con una llamada, la página de actualizaciones lo pregunta.
            "available" or "ready" when state.Calls.Length > 0 => Go($"Actualizar a {state.UpdateVersion}…", TrayMenuIcons.Update, UpdatesRoute),
            "available" or "ready" => new($"Actualizar a {state.UpdateVersion} y reiniciar", actions.InstallUpdateAsync) { Icon = TrayMenuIcons.Update },
            _ => Go("Actualizaciones", TrayMenuIcons.Update, UpdatesRoute)
        });
        items.Add(TrayItem.Separator);
        items.Add(Do(state.Calls.Length > 0 ? "Colgar y salir de QuicNet" : "Salir de QuicNet", TrayMenuIcons.Exit, actions.Exit) with { Danger = state.Calls.Length > 0 });
        return [.. items];

        TrayItem Go(string text, string icon, string route) => Do(text, icon, () => actions.Open(route));
    }

    private static TrayItem Do(string text, string icon, Action action) =>
        new(text, () => { action(); return Task.CompletedTask; }) { Icon = icon };
    private static string ChatRoute(Guid peer) => "/chat.html?peer=" + peer;

    private static TrayItem Messages(TrayState state, ITrayActions actions)
    {
        var all = Do("Mensajes", TrayMenuIcons.Message, () => actions.Open("/chat.html"));
        if (state.Unread.Length == 0) return all;
        return new($"Mensajes ({state.Unread.Sum(peer => peer.Unread)} sin leer)")
        {
            Icon = TrayMenuIcons.Message,
            Children = [.. state.Unread.Take(MaxContacts).Select(peer => Do($"{peer.Name} ({peer.Unread})", TrayMenuIcons.Contact, () => actions.Open(ChatRoute(peer.Id)))),
                TrayItem.Separator, all with { Text = "Todas las conversaciones" }]
        };
    }

    private static TrayItem Contacts(TrayState state, ITrayActions actions)
    {
        if (state.Connected.Length == 0) return new("Ningún contacto conectado") { Icon = TrayMenuIcons.Contacts };
        var busy = state.Calls.Concat(state.OutgoingCalls).Select(call => call.Id).ToHashSet();
        List<TrayItem> contacts = [];
        foreach (var peer in state.Connected.Take(MaxContacts))
        {
            var message = Do("Enviar un mensaje", TrayMenuIcons.Message, () => actions.Open(ChatRoute(peer.Id)));
            contacts.Add(new(peer.Name)
            {
                Icon = TrayMenuIcons.Contact,
                // La ventana se abre en la llamada: ahí se ve si contesta o por qué no.
                Children = busy.Contains(peer.Id) ? [message]
                    : [message, Do("Llamar", TrayMenuIcons.Call, () => { actions.StartCall(peer.Id); actions.Open(CallRoute); })]
            });
        }
        if (state.Connected.Length > MaxContacts)
            contacts.AddRange([TrayItem.Separator, Do("Ver todos", TrayMenuIcons.Contacts, () => actions.Open("/"))]);
        return new($"Contactos conectados ({state.Connected.Length})") { Icon = TrayMenuIcons.Contacts, Children = [.. contacts] };
    }

    private static TrayItem DoNotDisturb(TrayState state, ITrayActions actions, DateTimeOffset now)
    {
        if (state.DoNotDisturb)
        {
            string until = state.DoNotDisturbUntil is { } end ? $" (hasta {When(end, now)})" : "";
            return new("No molestar" + until, () => actions.SetDoNotDisturbAsync(false, null)) { Checked = true, Icon = TrayMenuIcons.DoNotDisturb };
        }
        var morning = NextMorning(now);
        return new("No molestar")
        {
            Icon = TrayMenuIcons.DoNotDisturb,
            Children = [Until("Durante 30 minutos", now.AddMinutes(30)), Until("Durante 1 hora", now.AddHours(1)),
                Until("Durante 4 horas", now.AddHours(4)), Until("Hasta " + When(morning, now), morning),
                Until("Hasta que lo desactive", null)]
        };

        TrayItem Until(string text, DateTimeOffset? end) => new(text, () => actions.SetDoNotDisturbAsync(true, end))
        {
            Icon = end == null ? TrayMenuIcons.DoNotDisturb : TrayMenuIcons.Clock
        };
    }

    internal static DateTimeOffset NextMorning(DateTimeOffset now)
    {
        var local = now.LocalDateTime;
        var morning = local.Date.AddHours(8);
        return new(local < morning ? morning : morning.AddDays(1));
    }

    private static string When(DateTimeOffset end, DateTimeOffset now)
    {
        var (day, today) = (end.LocalDateTime, now.LocalDateTime.Date);
        string time = (day.Hour == 1 ? "la " : "las ") + day.ToString("H:mm", CultureInfo.InvariantCulture);
        return day.Date == today ? time
            : day.Date == today.AddDays(1) ? "mañana a " + time
            : $"el {day.ToString("d/M", CultureInfo.InvariantCulture)} a {time}";
    }
}

/// <summary>Runs the menu actions on the application that is open.</summary>
internal sealed class DesktopTrayActions(WebUiServer web, Action<string?> open, Action exit) : ITrayActions
{
    public void Open(string? route) => open(route);
    public void AnswerCall(Guid requestId, bool accept) => WebUiServer.AnswerCall(requestId, accept);
    public void StartCall(Guid peerId) => web.StartCall(peerId);
    public void EndCall(Guid peerId) => web.EndCall(peerId);
    public void SetMuted(bool muted) => web.SetMuted(muted);
    public void SetDeafened(bool deafened) => web.SetDeafened(deafened);
    public Task StopLocalVideoAsync() => web.StopLocalVideoAsync();
    public Task StopLocalSoundAsync() => web.StopLocalSoundAsync();
    public Task StopLocalClipboardAsync() => web.StopLocalClipboardAsync();
    public Task SetDoNotDisturbAsync(bool enabled, DateTimeOffset? until) => web.SetDoNotDisturbAsync(enabled, until);
    public void Exit() => exit();

    public async Task InstallUpdateAsync()
    {
        if (web.Updates is not { } updates) return;
        // Pudo empezar una llamada con el menú abierto.
        if (QuicNet.Protocols.VoiceCallHandler.ActiveCalls.IsEmpty) await updates.InstallAsync().ConfigureAwait(false);
        // Si no ha empezado a instalarse, la página explica qué ha pasado.
        if (updates.Status.Stage != "installing") open(DesktopTrayMenu.UpdatesRoute);
    }
}
