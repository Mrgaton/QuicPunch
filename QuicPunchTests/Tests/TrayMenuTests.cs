// Menú de la bandeja: qué ofrece en cada situación, qué hace cada opción y cómo llega a Windows.
using System.Runtime.InteropServices;
using QuicNet;
using QuicNet.WebUi;

namespace QuicPunchTests.Tests;

internal static class TrayMenuTests
{
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] private static extern nint GetSubMenu(nint menu, int position);
    [DllImport("user32.dll")] private static extern uint GetMenuState(nint menu, uint item, uint flags);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(nint menu, int position);
    [DllImport("user32.dll")] private static extern uint GetMenuDefaultItem(nint menu, uint byPosition, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMenuStringW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetMenuString(nint menu, uint item, [Out] char[] text, int length, uint flags);

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class Actions : ITrayActions
    {
        public readonly List<string> Done = [];
        public void Open(string? route) => Done.Add("open " + route);
        public void AnswerCall(Guid requestId, bool accept) => Done.Add($"answer {requestId} {accept}");
        public void StartCall(Guid peerId) => Done.Add("call " + peerId);
        public void EndCall(Guid peerId) => Done.Add("end " + peerId);
        public void SetMuted(bool muted) => Done.Add("mute " + muted);
        public void SetDeafened(bool deafened) => Done.Add("deafen " + deafened);
        public Task StopLocalVideoAsync() { Done.Add("stop video"); return Task.CompletedTask; }
        public Task StopLocalSoundAsync() { Done.Add("stop sound"); return Task.CompletedTask; }
        public Task StopLocalClipboardAsync() { Done.Add("stop clipboard"); return Task.CompletedTask; }
        public Task SetDoNotDisturbAsync(bool enabled, DateTimeOffset? until) { Done.Add($"dnd {enabled} {until:O}"); return Task.CompletedTask; }
        public Task InstallUpdateAsync() { Done.Add("install"); return Task.CompletedTask; }
        public void Exit() => Done.Add("exit");
    }

    public static async Task RunAsync()
    {
        var actions = new Actions();
        var now = new DateTimeOffset(new DateTime(2026, 6, 10, 17, 5, 0));
        Guid ana = Guid.NewGuid(), luis = Guid.NewGuid(), request = Guid.NewGuid();
        TrayItem[] Build(TrayState state) => DesktopTrayMenu.Build(state, actions, now);
        static TrayItem Find(TrayItem[] items, string text) => items.FirstOrDefault(item => item.Text == text)
            ?? throw new Exception($"Missing «{text}» in: {string.Join(" | ", items.Select(item => item.Text ?? "—"))}");
        async Task Expect(TrayItem item, params string[] expected)
        {
            actions.Done.Clear();
            await item.Run!();
            Check(actions.Done.SequenceEqual(expected), $"«{item.Text}» did: {string.Join(", ", actions.Done)}");
        }

        Check(Build(new()).Select(item => item.Text).SequenceEqual(["Abrir QuicNet", null, "Salir de QuicNet"]),
            "Before the first setup the menu must only open and close");

        var idle = new TrayState { Ready = true, UpdateStage = "current" };
        var menu = Build(idle);
        Check(menu[0] is { Text: "Abrir QuicNet", Default: true } && menu[^1].Text == "Salir de QuicNet", "Open must be first and exit last");
        Check(!menu.Any(item => item.Text is { } text && (text.Contains("Colgar") || text.Contains("micrófono"))), "Call controls must not appear without a call");
        Check(Find(menu, "Ningún contacto conectado") is { Run: null, Children: null }, "An empty contact list must not be selectable");
        await Expect(Find(menu, "Mensajes"), "open /chat.html");
        await Expect(Find(menu, "Actualizaciones"), "open /settings.html?section=updates");
        await Expect(Find(Find(menu, "Ir a").Children!, "Redes privadas"), "open /vpn.html");

        var quiet = Find(menu, "No molestar").Children!;
        await Expect(quiet[1], $"dnd True {now.AddHours(1):O}");
        await Expect(Find(quiet, "Hasta mañana a las 8:00"), $"dnd True {DesktopTrayMenu.NextMorning(now):O}");
        await Expect(quiet[^1], "dnd True ");
        Check(DesktopTrayMenu.NextMorning(new(new DateTime(2026, 6, 10, 2, 0, 0))).LocalDateTime == new DateTime(2026, 6, 10, 8, 0, 0),
            "At night the next morning is today");
        var silenced = Find(Build(idle with { DoNotDisturb = true, DoNotDisturbUntil = now.AddHours(1) }), "No molestar (hasta las 18:05)");
        Check(silenced.Checked, "Do not disturb must be shown as active");
        await Expect(silenced, "dnd False ");

        menu = Build(idle with { Connected = [new(ana, "Ana"), new(luis, "Luis")], Unread = [new(luis, "Luis", 2), new(ana, "Ana", 1)] });
        await Expect(Find(Find(menu, "Mensajes (3 sin leer)").Children!, "Luis (2)"), "open /chat.html?peer=" + luis);
        var contact = Find(Find(menu, "Contactos conectados (2)").Children!, "Ana").Children!;
        await Expect(Find(contact, "Llamar"), "call " + ana, "open /call.html");
        await Expect(Find(contact, "Enviar un mensaje"), "open /chat.html?peer=" + ana);

        menu = Build(idle with { IncomingCalls = [(request, "Ana")] });
        Check(menu[0] is { Text: "Te llama Ana", Run: null }, "An incoming call must be the first thing in the menu");
        await Expect(menu[1], $"answer {request} True");
        await Expect(menu[2], $"answer {request} False");
        await Expect(Find(Build(idle with { OutgoingCalls = [new(ana, "Ana")] }), "Cancelar la llamada a Ana"), "end " + ana);

        var call = idle with { Calls = [new(ana, "Ana")], Connected = [new(ana, "Ana")], Muted = true, SharedVideo = "screen", UpdateStage = "ready", UpdateVersion = "9.9.9" };
        menu = Build(call);
        Check(Find(menu, "Silenciar mi micrófono").Checked && !Find(menu, "Dejar de oír la llamada").Checked, "Audio switches must show their state");
        await Expect(Find(menu, "Silenciar mi micrófono"), "mute False");
        await Expect(Find(menu, "Dejar de compartir mi pantalla"), "stop video");
        Check(menu.All(item => item.Text != "Dejar de compartir el sonido del equipo"), "Sound that is not shared must not be offered to stop");
        await Expect(Find(Build(call with { SharedSound = true }), "Dejar de compartir el sonido del equipo"), "stop sound");
        await Expect(Find(Build(call with { SharedClipboard = true }), "Dejar de compartir el portapapeles"), "stop clipboard");
        await Expect(Find(menu, "Colgar"), "end " + ana);
        await Expect(Find(menu, "Actualizar a 9.9.9…"), "open /settings.html?section=updates");
        await Expect(Find(menu, "Colgar y salir de QuicNet"), "exit");
        Check(Find(Find(menu, "Contactos conectados (1)").Children!, "Ana").Children!.All(item => item.Text != "Llamar"), "A contact in a call cannot be called again");
        Check(Find(Build(call with { SharedVideo = "camera" }), "Apagar mi cámara").Run != null, "The camera must be named as such");
        await Expect(Find(Build(call with { Calls = [] }), "Actualizar a 9.9.9 y reiniciar"), "install");
        var group = Find(Build(call with { Calls = [new(ana, "Ana"), new(luis, "Luis")] }), "Colgar").Children!;
        await Expect(Find(group, "A Luis"), "end " + luis);
        await Expect(Find(group, "A todos"), "end " + ana, "end " + luis);

        if (OperatingSystem.IsWindows()) TestNativeMenu(Build(call with { Unread = [new(luis, "R&D\t\u202EsiuL", 1)] }));
        TestUnread();
    }

    /// <summary>The state and the actions of the menu against a running interface.</summary>
    internal static async Task CheckServerAsync(WebUiServer server, QuicNet.Settings.AppPreferencesStore preferences, QuicNet.Protocols.VoiceCallHandler voice)
    {
        var before = preferences.Snapshot();
        try
        {
            preferences.Update(p => p.OnboardingCompleted = false);
            Check(!server.ReadTrayState().Ready, "The menu must wait for the first setup");
            preferences.Update(p => { p.OnboardingCompleted = true; p.PresenceIdleMinutes = 17; });
            var until = DateTimeOffset.Now.AddHours(1);
            await server.SetDoNotDisturbAsync(true, until);
            var state = server.ReadTrayState();
            Check(state is { Ready: true, DoNotDisturb: true } && state.DoNotDisturbUntil == until && preferences.Snapshot().PresenceIdleMinutes == 17,
                "Do not disturb must be saved with its end and leave the other settings alone");
            await server.SetDoNotDisturbAsync(true, DateTimeOffset.Now.AddSeconds(-1));
            Check(!server.ReadTrayState().DoNotDisturb, "An expired do not disturb must not be shown as active");
            await server.SetDoNotDisturbAsync(false, until);
            Check(preferences.Snapshot().Notifications is { DoNotDisturb: false, DoNotDisturbUntil: null }, "Turning it off must forget its end");

            server.SetMuted(true); server.SetDeafened(true);
            Check(voice.AudioService.IsMuted && server.ReadTrayState() is { Muted: true, Deafened: true }, "The audio switches must act on the call");
            server.SetDeafened(false); server.SetMuted(false);
            Check(server.ReadTrayState() is { Muted: false, Deafened: false, Calls: [], SharedVideo: null }, "The audio switches must be reversible");

            var call = new WebUiServer.PendingPetitionItem(Guid.NewGuid(), voice.ProtocolId, "Voice", "Ana", Guid.NewGuid(),
                new(TaskCreationOptions.RunContinuationsAsynchronously));
            WebUiServer.PendingPetitions[call.RequestId] = call;
            Check(server.ReadTrayState().IncomingCalls.SequenceEqual([(call.RequestId, "Ana")]), "A ringing call must reach the menu");
            WebUiServer.AnswerCall(call.RequestId, accept: false);
            Check(!(await call.Tcs.Task.WaitAsync(TimeSpan.FromSeconds(1))).Accepted && server.ReadTrayState().IncomingCalls.Length == 0,
                "Rejecting from the menu must answer the caller");
            try { WebUiServer.AnswerCall(call.RequestId, accept: true); throw new Exception("A finished call was answered"); }
            catch (InvalidOperationException) { }
            try { server.StartCall(Guid.NewGuid()); throw new Exception("An unknown contact was called"); }
            catch (InvalidOperationException) { }
        }
        finally
        {
            preferences.Update(p =>
            {
                p.OnboardingCompleted = before.OnboardingCompleted;
                p.PresenceIdleMinutes = before.PresenceIdleMinutes;
                p.Notifications = before.Notifications;
            });
        }
    }

    private static void TestNativeMenu(TrayItem[] items)
    {
        Check(WindowsNotificationIcon.MenuText("R&D\t\u202EsiuL") == "R&&D siuL", "Contact names must not alter the menu");
        Check(WindowsNotificationIcon.MenuText(new string('x', 200)).Length == 61, "Long names must be cut");
        List<TrayItem> commands = [];
        nint menu = WindowsNotificationIcon.CreateMenu(items, commands);
        try
        {
            Check(menu != 0 && GetMenuItemCount(menu) == items.Length, "Windows did not receive every line");
            Compare(menu, items);
            Check(commands[(int)GetMenuDefaultItem(menu, 0, 0) - 1].Text == "Abrir QuicNet", "Opening must be the default action");

            using var icon = new WindowsNotificationIcon(Path.GetTempPath(), _ => { }, () => { });
            icon.PrepareTheme(icon.WindowHandle, menu, items);
            Compare(menu, items); // Un lector de pantalla lee el texto del menú, no lo dibujado.
        }
        finally { WindowsNotificationIcon.DestroyMenu(menu); }

        void Compare(nint handle, TrayItem[] expected)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                var item = expected[i];
                uint state = GetMenuState(handle, (uint)i, 0x400);
                if (item.Text == null) { Check((state & 0x800) != 0, "Separator lost"); continue; }
                var text = new char[128];
                int length = GetMenuString(handle, (uint)i, text, text.Length, 0x400);
                Check(new string(text, 0, length) == WindowsNotificationIcon.MenuText(item.Text), "Wrong text for " + item.Text);
                Check(item.Heading || item.Icon != null, "Missing icon for " + item.Text);
                Check(item.Icon == null || TrayMenuTheme.Commands(item.Icon).All(step => step.Values.Length == step.Command switch { 'M' or 'L' => 2, 'C' => 6, _ => 0 }),
                    "Wrong icon for " + item.Text);
                if (item.Children is { } children) { Compare(GetSubMenu(handle, i), children); continue; }
                Check((state & 1) != 0 == (item.Run == null), "Wrong enabled state for " + item.Text);
                Check((state & 8) != 0 == item.Checked, "Wrong mark for " + item.Text);
                if (item.Run != null) Check(ReferenceEquals(commands[(int)GetMenuItemID(handle, i) - 1], item), "Wrong action for " + item.Text);
            }
        }
    }

    private static void TestUnread()
    {
        string directory = Path.Combine(Path.GetTempPath(), "qp-tray-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ChatHistoryStore(Path.Combine(directory, "chat.db"));
            var start = DateTime.UtcNow.AddMinutes(-10);
            void Add(string peer, string id, int minute, bool mine = false, bool read = false, DateTime? expires = null) =>
                store.Save(new(peer, id, peer, "text", start.AddMinutes(minute), mine, true, expires) { IsRead = read });
            Add("a", "1", 1); Add("a", "2", 2); Add("a", "3", 3, read: true); Add("a", "4", 4, mine: true);
            Add("b", "5", 5); Add("b", "6", 6, expires: DateTime.UtcNow.AddMinutes(-1));
            Add("c", "7", 7, read: true);
            Check(store.LoadUnread().SequenceEqual([("b", 1), ("a", 2)]), "Unread must skip own, read and expired messages, newest conversation first");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }
}
