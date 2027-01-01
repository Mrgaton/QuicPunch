// Apertura entre dos NAT que cambian de IP y de puerto, cuando su reparto sigue un reloj. Cada lado aprende en qué
// instantes del ciclo sus asignaciones nuevas caen casi siempre en el mismo bloque, lo anuncia y dispara entonces.
// Las ventanas se emparejan por número: no hace falta que los dos relojes coincidan.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace QuicPunch.NatLab;

/// <summary>At <paramref name="Phase"/> ms of the sender's own cycle, a share of its new mappings falls in this block.</summary>
internal sealed record Window(int Phase, IPAddress Address, int First, double Share);

internal static class Phase
{
    internal const int Cycle = 4096, BurstMs = 120, Burst = 200;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    internal static async Task<Window[]> LearnAsync(LabNode node, int cycles, int count)
    {
        var servers = await Measure.ServersAsync();
        var seen = new ConcurrentBag<(int Phase, IPAddress Address, int Block)>();
        var tasks = new List<Task>();
        long start = Clock.ElapsedMilliseconds;
        for (int n = 0; Clock.ElapsedMilliseconds - start < cycles * Cycle; n++)
        {
            int local = Trials.Locals(1); var server = servers[n % servers.Length];
            tasks.Add(Task.Run(async () =>
            {
                int phase = (int)(Clock.ElapsedMilliseconds % Cycle);
                if (await node.MapAsync(local, server, 1000) is { } m) seen.Add((phase, m.Address, m.Port / 512));
            }));
            long ahead = start + n * 1000L / 200 - Clock.ElapsedMilliseconds;
            if (ahead > 4) await Task.Delay((int)ahead);
        }
        await Task.WhenAll(tasks);
        var all = seen.ToArray();
        var ranked = Enumerable.Range(0, Cycle / 32).Select(k => k * 32).Select(phase =>
        {
            var near = all.Where(s => Distance(s.Phase, phase) <= BurstMs / 2).ToArray();
            var best = near.GroupBy(s => (s.Address, s.Block)).MaxBy(g => g.Count());
            // Con pocas muestras la moda sale inflada: se descuenta una.
            return best == null ? null : new Window(phase, best.Key.Address, best.Key.Block * 512, (best.Count() - 1.0) / near.Length);
        }).OfType<Window>().OrderByDescending(w => w.Share);
        var chosen = new List<Window>();
        foreach (var w in ranked)
            if (chosen.Count < count && chosen.All(c => Distance(c.Phase, w.Phase) >= Cycle / count * 3 / 4)) chosen.Add(w);
        return [.. chosen];
    }

    private static int Distance(int a, int b) { int d = Math.Abs(a - b) % Cycle; return Math.Min(d, Cycle - d); }

    internal static async Task<Attempt?> PunchAsync(LabNode a, LabNode b, Window[] wa, Window[] wb, int cycles, ConcurrentDictionary<string, long>? hits = null)
    {
        ulong tag = (ulong)Random.Shared.NextInt64();
        int pairs = Math.Min(wa.Length, wb.Length), sent = 0;
        // Un puerto fijo por ventana y lado: el reparto sin repetición lo acaba cubriendo.
        int[] pa = [.. wa.Select(w => w.First + Random.Shared.Next(512))], pb = [.. wb.Select(w => w.First + Random.Shared.Next(512))];
        long start = Clock.ElapsedMilliseconds;
        var won = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        Received Listen(LabNode me) => (local, source, data) =>
        {
            if (data.Length != 9 || BinaryPrimitives.ReadUInt64BigEndian(data) != tag) return;
            if (hits != null)
            {
                // Recuento: no se para al primer acierto.
                hits.TryAdd($"{(me == a ? "a" : "b")}:{local}<-{source}", Clock.ElapsedMilliseconds - start);
                return;
            }
            if (data[8] == 1) { won.TrySetResult(Clock.ElapsedMilliseconds - start); return; }
            byte[] answer = data.ToArray(); answer[8] = 1;
            _ = me.SendAsync(local, source, answer).AsTask();
        };
        a.OnData = Listen(a);
        b.OnData = Listen(b);
        async Task Side(LabNode me, Window[] mine, Window[] theirs, int[] ports)
        {
            byte[] probe = new byte[9];
            BinaryPrimitives.WriteUInt64BigEndian(probe, tag);
            var opened = new PriorityQueue<(int Local, IPEndPoint Target), long>();
            int local = 10000, again = 0;
            long end = start + cycles * (long)Cycle;
            while (!won.Task.IsCompleted && Clock.ElapsedMilliseconds < end)
            {
                long now = Clock.ElapsedMilliseconds;
                var (k, wait) = Enumerable.Range(0, pairs).Select(k => (k, wait: ((mine[k].Phase - BurstMs / 2 - now) % Cycle + Cycle) % Cycle)).MinBy(x => x.wait);
                // Entre ventanas se repite cada flujo una vez, por si el acierto se perdió, y después solo para que no caduque.
                while (opened.TryPeek(out var old, out long due) && due < Clock.ElapsedMilliseconds && Clock.ElapsedMilliseconds < now + wait - 30)
                {
                    opened.Dequeue();
                    await me.SendAsync(old.Local, old.Target, probe);
                    opened.Enqueue(old, due + 20000);
                    if (++again % 5 == 0) await Task.Delay(5);
                }
                long rest = now + wait - Clock.ElapsedMilliseconds;
                if (rest > 0) await Task.WhenAny(won.Task, Task.Delay((int)rest));
                var target = new IPEndPoint(theirs[k].Address, ports[k]);
                var pace = Stopwatch.StartNew();
                for (int i = 0; i < Burst && !won.Task.IsCompleted; i++)
                {
                    if (hits != null) target = new IPEndPoint(theirs[k].Address, theirs[k].First + Random.Shared.Next(512));
                    await me.SendAsync(local, target, probe);
                    opened.Enqueue((local, target), Clock.ElapsedMilliseconds + 1200);
                    if (++local > 64000) local = 10000;
                    Interlocked.Increment(ref sent);
                    double ahead = (i + 1) * (double)BurstMs / Burst - pace.Elapsed.TotalMilliseconds;
                    if (ahead > 2) await Task.Delay((int)ahead);
                }
            }
        }
        await Task.WhenAll(Side(a, wa, wb, pb), Side(b, wb, wa, pa));
        await Task.WhenAny(won.Task, Task.Delay(500));
        a.OnData = b.OnData = null;
        return won.Task.IsCompletedSuccessfully ? new Attempt(won.Task.Result, sent) : null;
    }

    // Un NAT que usa un solo bloque es el caso fácil de lo mismo: cualquier instante vale.
    private static async Task<Window[]> FixedAsync(LabNode node, int windows)
    {
        var support = (await Punch.LearnAsync(node))!;
        return [.. Enumerable.Range(0, windows).Select(k => new Window(k * Cycle / windows, support.Address, support.First, support.Block ? 1 : 0))];
    }

    internal static async Task RunAsync(int windows, int cycles, bool blockB = false)
    {
        var opening = (Punch.OpenBlockAsync("a", false), Punch.OpenBlockAsync("b", blockB));
        await using var a = await opening.Item1;
        await using var b = await opening.Item2;
        var learning = (LearnAsync(a, 2, windows), blockB ? FixedAsync(b, windows) : LearnAsync(b, 2, windows));
        var wa = await learning.Item1;
        var wb = await learning.Item2;
        string Show(Window[] w) => string.Join(' ', w.Select(x => $"{x.Phase}ms->{x.Address.GetAddressBytes()[2]}/{x.First / 512}:{x.Share:P0}"));
        Console.WriteLine($"a [{Show(wa)}]\nb [{Show(wb)}]");
        // Lo que predice el modelo en cada ciclo: relleno de cada bloque por los dos lados.
        double miss = 1;
        for (int k = 0; k < Math.Min(wa.Length, wb.Length); k++)
            miss *= 1 - Math.Min(1, Burst * cycles * wa[k].Share / 512) * Math.Min(1, Burst * cycles * wb[k].Share / 512);
        var result = await PunchAsync(a, b, wa, wb, cycles);
        Console.WriteLine($"  fase: {(result == null ? "no" : $"SI {result.Ms:0} ms con {result.Flows} flujos")}  (modelo: {1 - miss:P0} en {cycles} ciclos)");
    }

    /// <summary>The same bursts towards STUN servers: how many flows get in and how many fall in the announced block.</summary>
    internal static async Task CheckAsync(string name, int burst, int burstMs)
    {
        await using var node = await Punch.OpenBlockAsync(name, false);
        var windows = await LearnAsync(node, 2, 4);
        // Alterna un servidor ajeno y otro de la propia Cloudflare, por si su red trata distinto lo que se queda dentro.
        var all = await Measure.ServersAsync();
        IPEndPoint[] servers = [all[0], all.First(s => s.Address.ToString().StartsWith("162.159.", StringComparison.Ordinal))];
        for (int cycle = 0; cycle < 4; cycle++)
            foreach (var w in windows.OrderBy(w => w.Phase))
            {
                long wait = ((w.Phase - burstMs / 2 - Clock.ElapsedMilliseconds) % Cycle + Cycle) % Cycle;
                await Task.Delay((int)wait);
                var server = servers[cycle % 2];
                int first = Trials.Locals(burst);
                long at = Clock.ElapsedMilliseconds;
                var answers = new List<Task<IPEndPoint?>>();
                for (int i = 0; i < burst; i++)
                {
                    answers.Add(node.MapAsync(first + i, server, 600));
                    double ahead = (i + 1) * (double)burstMs / burst - (Clock.ElapsedMilliseconds - at);
                    if (ahead > 2) await Task.Delay((int)ahead);
                }
                var ok = (await Task.WhenAll(answers)).OfType<IPEndPoint>().ToArray();
                var top = ok.GroupBy(m => (m.Address, m.Port / 512)).OrderByDescending(g => g.Count()).Take(3).Select(g => $"{g.Key.Address.GetAddressBytes()[2]}/{g.Key.Item2}:{g.Count()}");
                Console.WriteLine($"{name} c{cycle} fase {w.Phase} {server.Address}: entran {ok.Length}/{burst}, en {w.Address.GetAddressBytes()[2]}/{w.First / 512} ({w.Share:P0}) caen {ok.Count(m => m.Address.Equals(w.Address) && m.Port / 512 == w.First / 512)}; mas vistos {string.Join(' ', top)}");
            }
    }

    /// <summary>
    /// How long a mapping without answers lives. Silent flows open in a known window; asked later, in another phase,
    /// they only show the block of that window if the mapping is still the first one.
    /// </summary>
    internal static async Task LifetimeAsync(string name, bool load)
    {
        await using var node = await Punch.OpenBlockAsync(name, false);
        var w = (await LearnAsync(node, 2, 1))[0];
        var server = (await Measure.ServersAsync())[0];
        int[] waits = [0, 2500, 6500, 10500, 14500, 22800];
        const int each = 32;
        int first = Trials.Locals(waits.Length * each);
        await Task.Delay((int)(((w.Phase - BurstMs / 2 - Clock.ElapsedMilliseconds) % Cycle + Cycle) % Cycle));
        long opened = Clock.ElapsedMilliseconds;
        for (int i = 0; i < waits.Length * each; i++)
        {
            await node.SendAsync(first + i, server, new byte[9]);
            if (i % 8 == 7) await Task.Delay(4);
        }
        using var stop = new CancellationTokenSource();
        var noise = !load ? Task.CompletedTask : Task.Run(async () =>
        {
            for (int n = 0; !stop.IsCancellationRequested; n++)
            {
                await node.SendAsync(10000 + n % 9000, new IPEndPoint(IPAddress.Parse("104.28.192.82"), 20000 + n / 9000), new byte[9]);
                if (n % 200 == 199) await Task.Delay(1000);
            }
        });
        var line = new List<string>();
        for (int g = 0; g < waits.Length; g++)
        {
            long rest = opened + waits[g] - Clock.ElapsedMilliseconds;
            if (rest > 0) await Task.Delay((int)rest);
            int from = first + g * each;
            var found = (await Task.WhenAll(Enumerable.Range(0, each).Select(i => node.MapAsync(from + i, server, 800)))).OfType<IPEndPoint>().ToArray();
            line.Add($"{waits[g] / 1000.0:0.0}s {found.Count(m => m.Address.Equals(w.Address) && m.Port / 512 == w.First / 512)}/{found.Length}");
        }
        await stop.CancelAsync();
        await noise;
        Console.WriteLine($"{name} carga={load} bloque al {w.Share:P0}: conservan el bloque original  {string.Join("   ", line)}");
    }

    /// <summary>Counts every pair that meets in a fixed time, against the number that the measured shares predict.</summary>
    internal static async Task CountAsync(bool blockA, bool blockB, int cycles)
    {
        const int windows = 4;
        var opening = (Punch.OpenBlockAsync("a", blockA), Punch.OpenBlockAsync("b", blockB));
        await using var a = await opening.Item1;
        await using var b = await opening.Item2;
        var learning = (blockA ? FixedAsync(a, windows) : LearnAsync(a, 2, windows), blockB ? FixedAsync(b, windows) : LearnAsync(b, 2, windows));
        var wa = await learning.Item1;
        var wb = await learning.Item2;
        var hits = new ConcurrentDictionary<string, long>();
        await PunchAsync(a, b, wa, wb, cycles, hits);
        double m = Burst * cycles, expected = Enumerable.Range(0, Math.Min(wa.Length, wb.Length)).Sum(k => m * m * wa[k].Share * wb[k].Share / 512 / 512);
        Console.WriteLine($"{(blockA ? "bloque" : "disperso")}-{(blockB ? "bloque" : "disperso")} {wa[0].Address} {wb[0].Address} esperadas {expected:0.0}  vistas por a {hits.Keys.Count(h => h[0] == 'a')}, por b {hits.Keys.Count(h => h[0] == 'b')}");
        foreach (var (pair, at) in hits.OrderBy(h => h.Value)) Console.WriteLine($"    {at,6} ms {pair}");
    }
}
