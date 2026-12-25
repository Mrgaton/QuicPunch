using System.Text.Json;
using QuicNet.Diagnostics;
using QuicNet.WebUi;
using QuicPunch.Diagnostics;

namespace QuicPunchTests.Tests;

internal static class ConnectionDiagnosisTests
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private static readonly NetworkFacts Network = new(true, false, true, 3, 51820, ["203.0.113.24:40112"], false, "activa");
    private static readonly ContactFacts Contact = new("Ana", false, true, true, false, false, true, null, 2, false);

    public static Task RunAsync()
    {
        VerifyLog();
        VerifyReports();
        Console.WriteLine("Connection diagnosis: PASS");
        return Task.CompletedTask;
    }

    private static void VerifyLog()
    {
        var log = new ConnectionTraceLog();
        var peer = Guid.NewGuid();
        log.Record(peer, ConnectionStep.RejectedIdentity, onlyKnown: true);
        Check(log.Read(peer).Events.Length == 0, "An unauthenticated claim created a history");

        for (int round = 0; round < 500; round++) log.Record(peer, ConnectionStep.ProbeSent, new string('x', 1000));
        var trace = log.Read(peer);
        Check(trace.Events.Length == 1 && trace[ConnectionStep.ProbeSent]!.Count == 500 &&
            trace.Events[0].Detail!.Length == 200, "Retransmissions were not collapsed and bounded");
        log.Record(peer, ConnectionStep.Reply);
        Check(log.Read(peer)[ConnectionStep.ProbeSent] == null, "A reply did not reset the unanswered rounds");

        for (int step = 0; step < 100; step++) log.Record(peer, "step" + step);
        Check(log.Read(peer).Events.Length == 40, "Event history is unbounded");
        for (int other = 0; other < 300; other++) log.Record(Guid.NewGuid(), ConnectionStep.ProbeSent);
        Check(log.Read(peer).Events.Length == 0, "Contact history is unbounded");
    }

    private static ConnectionReport Diagnose(NetworkFacts network, ContactFacts contact, params (string Code, int Times, string? Detail)[] steps)
    {
        var log = new ConnectionTraceLog();
        var peer = Guid.NewGuid();
        foreach (var (code, times, detail) in steps)
            for (int i = 0; i < times; i++) log.Record(peer, code, detail);
        return ConnectionDiagnostician.Diagnose(network, contact, log.Read(peer), DateTime.UtcNow);
    }

    private static string Top(ConnectionReport report) => report.Causes.FirstOrDefault()?.Title ?? "";
    private static string Stuck(ConnectionReport report) => report.Stages.FirstOrDefault(s => s.Status == "failed")?.Title ?? "";

    private static void VerifyReports()
    {
        var silent = Diagnose(Network, Contact, (ConnectionStep.ProbeSent, 5, null));
        Check(silent.State == "failing" && Stuck(silent) == "Recibir respuesta" && Top(silent).Contains("cerrada"), "Silent contact: " + Top(silent));

        var online = Diagnose(Network, Contact, (ConnectionStep.Announced, 1, null), (ConnectionStep.ProbeSent, 5, null));
        Check(Top(online).StartsWith("Está en línea"), "Announced but silent contact: " + Top(online));

        var symmetric = Diagnose(Network with { VariablePorts = true }, Contact with { VariablePorts = true }, (ConnectionStep.ProbeSent, 5, null));
        Check(Top(symmetric) == "Los dos routers cambian de puerto" && symmetric.Causes[0].Likelihood == "Muy probable", "Two symmetric NATs: " + Top(symmetric));

        var clock = Diagnose(Network, Contact, (ConnectionStep.ProbeSent, 5, null), (ConnectionStep.RejectedClock, 2, "-312"));
        Check(Top(clock).Contains("relojes") && clock.Causes[0].Why.Contains("-312"), "Clock skew: " + Top(clock));

        var declined = Diagnose(Network, Contact, (ConnectionStep.Reply, 1, null), (ConnectionStep.NegotiationDeclined, 1, null));
        Check(Stuck(declined) == "Acordar la conexión" && Top(declined).Contains("rechazó"), "Declined: " + Top(declined));

        var punch = Diagnose(Network, Contact, (ConnectionStep.Reply, 1, null), (ConnectionStep.NegotiationAccepted, 1, null), (ConnectionStep.PunchFailed, 1, null));
        Check(Stuck(punch) == "Abrir el camino de datos" && punch.Stages[^1].Status == "pending", "Punch failure: " + Stuck(punch));

        var paused = Diagnose(Network, Contact with { Paused = true, Searching = false });
        Check(paused.State == "failing" && Top(paused) == "Lo desconectaste a mano", "Manual disconnection: " + Top(paused));
        Check(Stuck(Diagnose(Network with { WanStarted = false }, Contact)) == "Tu red", "Direct connection off");
        Check(Top(Diagnose(Network, Contact with { Tor = true })) == "Tor está apagado", "Tor off");

        string[] nowhere = [];
        var unproven = Diagnose(Network with { PublicEndpoints = nowhere, RelaysConnected = 0 }, Contact);
        Check(Top(unproven).StartsWith("Puede que") && unproven.Causes[0].Likelihood == "Probable", "Unproven UDP blocking was asserted: " + Top(unproven));
        NetworkAdvice[] problems = [new("proxy", "Hay un proxy", "Motivo", "Acción"), new("udp-blocked", "Sin UDP", "Motivo", "Acción")];
        var blocked = Diagnose(Network with { PublicEndpoints = nowhere, RelaysConnected = 0, Problems = problems }, Contact with { AddressCount = 0 });
        Check(Stuck(blocked) == "Tu red" && blocked.Stages[0].Detail == "Hay un proxy." && blocked.Causes[0].Title == "Hay un proxy" &&
            blocked.Causes[1].Title == "Sin UDP" && !blocked.Causes.Any(cause => cause.Title.StartsWith("Sin conexión con los servidores")),
            "Proven obstacles must come first and replace the guesses: " + Top(blocked));

        var idle = Diagnose(Network, Contact with { Searching = false });
        Check(idle.State == "idle" && idle.Causes.Length == 0, "Without attempts no cause may be invented: " + Top(idle));
        var connected = Diagnose(Network, Contact with { Connected = true }, (ConnectionStep.PunchFailed, 1, null));
        Check(connected.State == "connected" && connected.Causes.Length == 0 && connected.Stages.All(s => s.Status == "ok"), "Connected contact");

        string json = JsonSerializer.Serialize(symmetric, WebUiContext.JsonOptions);
        Check(json.Contains("\"likelihood\"") && json.Contains("\"stages\"") && json.Contains("\"utc\""), "Report contract: " + json);
    }
}
