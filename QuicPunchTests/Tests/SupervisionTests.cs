using System.Net;
using QuicPunch;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

/// <summary>A node left alone for weeks: what stops by itself has to start again by itself.</summary>
internal static class SupervisionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }

    private static async Task Until(Func<bool> condition, string message, int seconds = 10)
    {
        long end = Environment.TickCount64 + seconds * 1000;
        while (!condition() && Environment.TickCount64 < end) await Task.Delay(10);
        Check(condition(), message);
    }

    public static async Task RunAsync()
    {
        Fixtures.LoopbackOnlyNetwork.Configure();
        await TestKeeperRetries();
        await TestKeeperObeysTheUser();
        await TestWorkersRestart();
        await TestWanStartsLater();
    }

    private static async Task TestKeeperRetries()
    {
        bool running = false, allowed = true;
        int starts = 0;
        var keeper = new TransportKeeper("TEST", () => running, _ =>
        {
            if (++starts < 3) throw new IOException("no route " + starts);
            running = true;
            return Task.CompletedTask;
        }, () => allowed) { Delay = failures => TimeSpan.FromMilliseconds(40 * (failures + 1)) };

        await keeper.CheckAsync(default);
        Check(starts == 0 && keeper.Pending == null, "a transport nobody asked for is not started");
        keeper.Want(true);
        Check(keeper.Pending > TimeSpan.Zero, "the explicit start goes first");
        await Task.Delay(60);
        allowed = false;
        await keeper.CheckAsync(default);
        Check(starts == 0, "nothing is tried while it needs the user");
        allowed = true;
        await keeper.CheckAsync(default);
        var health = keeper.Health();
        Check(starts == 1 && health is { Wanted: true, Running: false, Failures: 1, LastError: "no route 1", NextAttempt: not null }, "a failure is counted and explained");
        await keeper.CheckAsync(default);
        Check(starts == 1, "it waits before trying again");
        for (int i = 0; i < 100 && !running; i++) { await Task.Delay(20); await keeper.CheckAsync(default); }
        Check(running && starts == 3 && keeper.Health() is { Failures: 0, LastError: null, NextAttempt: null }, "it insists until it works and forgets the failures");
        running = false;
        await Task.Delay(60);
        await keeper.CheckAsync(default);
        Check(running && starts == 4, "it starts again when it dies later, like the Tor process");

        var standard = new TransportKeeper("TEST", () => false, _ => Task.CompletedTask);
        Check(standard.Delay(0).TotalSeconds == 5 && standard.Delay(1).TotalSeconds == 10 && standard.Delay(50).TotalSeconds == 300, "waits grow from 5 s to 5 min");
    }

    private static async Task TestKeeperObeysTheUser()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keeper = new TransportKeeper("TEST", () => false, async token => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); })
            { Delay = _ => TimeSpan.Zero };
        keeper.Want(true);
        var attempt = keeper.CheckAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        keeper.Want(false);
        await attempt.WaitAsync(TimeSpan.FromSeconds(5));
        Check(keeper.Health() is { Wanted: false, Failures: 0, NextAttempt: null }, "turning it off cancels the attempt in progress at once");
    }

    private static QP Node(Func<TimeSpan> interval)
    {
        var node = new QP(appDataPath: Path.Combine(Path.GetTempPath(), "qp-supervision-" + Guid.NewGuid().ToString("N")), listeningPort: 0)
        {
            PeerMaintenanceInterval = interval, WorkerRestartDelay = _ => TimeSpan.FromMilliseconds(20),
            EnableUpnp = false, StunServerEndpoints = [], RunNostrMailbox = false
        };
        node.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
        node.Discovery.LanDiscoveryPort = 0;
        return node;
    }

    private static async Task TestWorkersRestart()
    {
        int failures = 0;
        bool broken = true;
        await using var node = Node(() =>
        {
            if (Volatile.Read(ref broken)) { Interlocked.Increment(ref failures); throw new InvalidOperationException("unexpected state"); }
            return TimeSpan.FromMilliseconds(20);
        });
        node.WanEnabled = false;
        await node.StartAsync();
        NodeWorkerHealth Worker(string name) => node.GetHealth().Workers.Single(worker => worker.Name == name);
        await Until(() => Volatile.Read(ref failures) > 4 && Worker("connections").Restarts > 1 && Worker("contacts").Restarts > 1,
            "the workers that look for contacts start again after an unexpected error");
        Check(Worker("connections").LastError == "unexpected state", "the reason is kept");
        Volatile.Write(ref broken, false);
        await Task.Delay(100);
        int restarts = Worker("connections").Restarts;
        await Task.Delay(200);
        var health = node.GetHealth();
        Check(health is { Started: true, Responsive: true } && Worker("connections") is { Running: true } worker && worker.Restarts == restarts &&
            worker.Idle < TimeSpan.FromSeconds(1), "and then they keep working");
        Check(health.Workers.Select(item => item.Name).SequenceEqual(["connections", "contacts", "maintenance", "ping", "transports"]), "every worker is watched");
        await node.StopAsync();
        Check(node.GetHealth().Workers.All(item => !item.Running), "stopping the node stops them without a restart");
    }

    private static async Task TestWanStartsLater()
    {
        var hold = SecureNetwork.HoldEgress();
        try
        {
            await using var node = Node(() => TimeSpan.FromMilliseconds(50));
            await node.StartAsync();
            var wan = node.GetHealth().Transports.Single(item => item.Name == "WAN");
            Check(node.IsStarted && !node.IsWanStarted && node.WanLastError != null && wan is { Wanted: true, Running: false, NextAttempt: not null },
                "a node whose WAN fails at start says so and has the next attempt ready");
            Check(node.GetHealth().Responsive, "a transport that is down does not ask for a restart of the process");
            hold.Dispose();
            await Until(() => node.IsWanStarted && node.GetHealth().Transports[0].Running, "WAN starts by itself when the cause is gone", 20);
            Check(node.LocalBoundPort > 0 && node.WanLastError == null && node.NatCoordinator != null, "it is a complete start");

            await node.StopWanAsync();
            node.HurryTransports();
            await Task.Delay(1500);
            Check(!node.IsWanStarted && !node.GetHealth().Transports[0].Wanted, "WAN turned off on purpose stays off");
        }
        finally { hold.Dispose(); }
    }
}
