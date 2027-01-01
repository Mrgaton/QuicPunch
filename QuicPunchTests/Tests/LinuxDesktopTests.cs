// Escritorio de Linux: textos que viajan por el bus, menú de la bandeja, y con --test-linux-desktop-live lo mismo contra la sesión real.
using System.Diagnostics;
using QuicNet;
using QuicNet.Linux;
using QuicNet.Video;

namespace QuicPunchTests.Tests;

internal static class LinuxDesktopTests
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }

    public static async Task RunAsync()
    {
        Check(SessionBus.Quote("a'b\\c\nd\0") == "'a\\'b\\\\c\\u000ad'", "A text can never end its own string");
        string notice = LinuxNotifications.Arguments("", 7, "<Ana>", "<b>x</b> & 'y'", markup: true, call: false, ["default", "Abrir"]);
        Check(notice.StartsWith("('QuicNet', uint32 7, '', '<Ana>', '&lt;b&gt;x&lt;/b&gt; &amp; \\'y\\'', @as ['default', 'Abrir'],", StringComparison.Ordinal), "A message cannot carry markup");
        Check(LinuxNotifications.Arguments("", 0, "a", "<b>", markup: false, call: true, []).Contains("'<b>'") , "A server without markup receives the text as it is");
        Check(X11LocalPresence.IsVirtual("Virtual core XTEST pointer") && !X11LocalPresence.IsVirtual("Logitech USB Mouse"), "What a contact sends does not count as somebody here");
        var inhibitor = new DesktopInhibitor("Test", () => null);
        await inhibitor.Hold(true);
        Check(OperatingSystem.IsLinux() == inhibitor.Held && !inhibitor.Granted, "Without a session bus nothing fails");
        await inhibitor.Hold(false);
        Check(!inhibitor.Held, "Releasing always ends the request");
    }

    /// <summary>Uses the services of the desktop that is open: two notices, an icon and a request to stay awake, for some seconds.</summary>
    public static async Task RunLiveAsync(string[] args)
    {
        if (SessionBus.Shared is not { } bus) { Console.WriteLine("SKIP: there is no session bus"); return; }

        if (DesktopUpdateIdle.GetIdleTime() is { } idle) Check(idle >= TimeSpan.Zero && idle < TimeSpan.FromDays(30), $"Nobody has used this computer for {idle.TotalSeconds:F0} s");
        else Console.WriteLine("SKIP: this desktop does not report inactivity");

        // With --idle it also shows how the count grows while nobody touches the computer.
        for (int i = 0; args.Contains("--idle") && i < 20; i++)
        {
            Console.WriteLine($"Inactive for {DesktopUpdateIdle.GetIdleTime()?.TotalSeconds:F1} s");
            await Task.Delay(1500);
        }

        // Con los monitores encendidos no cambia nada; solo comprueba que el compositor entiende la pregunta.
        Console.WriteLine($"Monitors that had to be turned on: {WaylandDesktop.WakeMonitors()}");

        var inhibitor = new DesktopInhibitor("Prueba de QuicNet");
        await inhibitor.Hold(true);
        bool granted = inhibitor.Granted;
        await inhibitor.Hold(false);
        Check(granted && !inhibitor.Granted, "The desktop accepts to stay awake and takes it back");

        await TestTrayAsync(bus);

        if (LinuxNotifications.Connect(bus, null) is not { } notices) { Console.WriteLine("SKIP: nobody shows notifications"); return; }
        uint first = notices.Show("QuicNet", "Aviso de prueba 1 de 2", "test", false, ["default", "Abrir"], null);
        uint second = notices.Show("QuicNet", "Aviso de prueba 2 de 2, se retira solo", "test", false, ["default", "Abrir"], null);
        Check(first != 0 && second != 0, $"Two notices about the same are shown ({first} and {second})");
        await Task.Delay(1500);
        var closed = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.Subscribe("org.freedesktop.Notifications", "/org/freedesktop/Notifications", "org.freedesktop.Notifications", "NotificationClosed",
            values => { if (values[0].Number == second) closed.TrySetResult(second); });
        await Task.Delay(200);
        notices.Withdraw("test");
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Console.WriteLine("PASS The notice goes away when it is no longer true");
    }

    // The menu is read over the bus, as the panel does.
    private static async Task TestTrayAsync(SessionBus panel)
    {
        const string menuType = "com.canonical.dbusmenu";
        using var bus = SessionBus.Open()!;
        string service = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
        int opened = 0, exited = 0, muted = 0;
        using var tray = LinuxTrayIcon.Create(bus, DesktopWindowManager.PrepareWindowIcon(Path.GetTempPath()), () => opened++, () => exited++)
            ?? throw new Exception("The icon could not be published");
        Console.WriteLine($"Tray in sight: {tray.Visible}");
        BusValue Property(string name) => panel.Property(service, "/StatusNotifierItem", "org.kde.StatusNotifierItem", name) ?? throw new Exception("No " + name);
        Check(Property("Id").Text == "quicnet" && Property("Menu").Text == "/MenuBar", "The icon says who it is");
        Check(Property("IconPixmap").Items[0] is { Items: [{ Number: 48 }, { Number: 48 }, { Items.Length: 48 * 48 * 4 }] }, "The icon has a picture");

        BusValue[] Layout(int parent = 0, int depth = -1) =>
            panel.Call(service, "/MenuBar", menuType, "GetLayout", $"({parent}, {depth}, @as [])") ?? throw new Exception("No menu");
        static BusValue[] Children(BusValue item) => [.. item.Items[2].Items.Select(child => child.Items[0])];
        static string Label(BusValue item) => item.Items[1].Items.FirstOrDefault(pair => pair.Items[0].Text == "label")?.Items[1].Items[0].Text ?? "—";
        void Click(BusValue item) => panel.Call(service, "/MenuBar", menuType, "Event", $"({item.Items[0].Text}, 'clicked', <0>, uint32 0)");

        var before = Children(Layout()[1]);
        Check(before.Select(Label).SequenceEqual(["Abrir QuicNet", "—", "Salir de QuicNet"]), "Until it is ready the menu only opens and closes");
        tray.Menu = () => [new("Con_guion") { Heading = true }, new("Más") { Children = [new("Silenciar", () => { muted++; return Task.CompletedTask; }) { Checked = true }] },
            new("Salir", () => { exited++; return Task.CompletedTask; })];
        tray.MenuChanged();
        var layout = Layout()[1];
        var after = Children(layout);
        Check(after.Select(Label).SequenceEqual(["Con__guion", "Más", "Salir"]) && Label(Children(after[1])[0]) == "Silenciar", "The menu follows the application, with its submenus");
        Check(Children(Children(Layout(depth: 1)[1])[1]).Length == 0 && Children(Layout((int)after[1].Items[0].Number)[1]).Length == 1, "A panel can read one level at a time");
        Click(before[0]);
        Click(Children(after[1])[0]);
        Click(after[2]);
        panel.Call(service, "/StatusNotifierItem", "org.kde.StatusNotifierItem", "Activate", "(0, 0)");
        for (int i = 0; i < 40 && (opened, muted, exited) != (2, 1, 1); i++) await Task.Delay(50);
        Check((opened, muted, exited) == (2, 1, 1), "Each option does what it said when it was drawn, also in a menu from before");
        await Task.Delay(1500);
        tray.Dispose();
        for (int i = 0; i < 40 && panel.Property(service, "/StatusNotifierItem", "org.kde.StatusNotifierItem", "Id") != null; i++) await Task.Delay(50);
        Check(panel.Property(service, "/StatusNotifierItem", "org.kde.StatusNotifierItem", "Id") == null, "The icon goes away on closing");
    }
}
