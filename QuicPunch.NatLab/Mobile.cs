// El NAT de un operador móvil: si conserva el puerto, quién filtra (el teléfono o el operador) y qué decide la IP de salida.
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace QuicPunch.NatLab;

internal static class Mobile
{
    private const string PublicList = "https://raw.githubusercontent.com/pradt2/always-online-stun/refs/heads/master/valid_ipv4s.txt";

    /// <summary>The public list that the application already uses, kept in memory.</summary>
    internal static async Task<IPEndPoint[]> ManyServersAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        string text = await http.GetStringAsync(PublicList);
        return [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => IPEndPoint.TryParse(line, out var e) ? e : null).OfType<IPEndPoint>().DistinctBy(e => e.Address)];
    }

    /// <summary>Which public address each destination sees, and whether the port is kept. Written as CSV for study.</summary>
    internal static async Task DestinationsAsync(string name, string file)
    {
        await using var node = await LabNode.OpenAsync(name);
        var servers = (await ManyServersAsync()).Concat(await Measure.ServersAsync()).DistinctBy(s => s.Address).ToArray();
        var rows = new ConcurrentBag<(IPAddress Server, int Local, IPEndPoint Mapped)>();
        var tasks = new List<Task>();
        for (int i = 0; i < servers.Length; i++)
        {
            var server = servers[i];
            // Dos sockets por destino: dirán si la IP depende también del socket.
            for (int k = 0; k < 2; k++)
            {
                int local = Random.Shared.Next(1100, 65000);
                tasks.Add(Task.Run(async () => { if ((await node.MapAsync(local, server, 1500) ?? await node.MapAsync(local, server, 1500)) is { } m) rows.Add((server.Address, local, m)); }));
            }
            if (i % 8 == 7) await Task.Delay(50);
        }
        await Task.WhenAll(tasks);
        await File.WriteAllLinesAsync(file, rows.Select(r => $"{r.Server},{r.Local},{r.Mapped.Address},{r.Mapped.Port}"));
        var byServer = rows.GroupBy(r => r.Server).ToArray();
        Console.WriteLine($"{name}: {byServer.Length} destinos de {servers.Length}; puerto conservado {rows.Count(r => r.Local == r.Mapped.Port)}/{rows.Count}; " +
            $"destinos con dos IP segun el socket {byServer.Count(g => g.Select(r => r.Mapped.Address).Distinct().Count() > 1)}/{byServer.Count(g => g.Count() > 1)}");
        foreach (var g in rows.GroupBy(r => r.Mapped.Address).OrderByDescending(g => g.Count())) Console.WriteLine($"  {g.Key} {g.Count()}");
    }

    /// <summary>Who stops a packet that comes from somewhere the phone did not write to.</summary>
    internal static async Task FilteringAsync(string mobile, string home)
    {
        await using var m = (InterfaceNode)await LabNode.OpenAsync(mobile);
        await using var h = (InterfaceNode)await LabNode.OpenAsync(home);
        var server = (await Measure.ServersAsync())[0];
        var heard = new ConcurrentDictionary<string, int>();
        m.OnData = (port, source, data) => heard.AddOrUpdate($"{Encoding.ASCII.GetString(data)}", 1, (_, n) => n + 1);
        for (int round = 0; round < 4; round++)
        {
            int local = Trials.Locals(8) + 20000, from = local + 1, other = local + 2;
            if (await h.MapAsync(from, server) is not { } homeFrom || await h.MapAsync(other, server) is not { } homeOther) continue;

            async Task Case(string label, int socket, int sender, IPEndPoint target)
            {
                for (int i = 0; i < 3; i++) { await h.SendAsync(sender, target, Encoding.ASCII.GetBytes(label)); await Task.Delay(40); }
            }
            if (await m.MapAsync(local, server) is not { } one) continue;
            await Case("1. sin abrir nada", local, from, one);

            if (await m.MapAsync(local + 3, server) is not { } two) continue;
            await m.SendShortAsync(local + 3, homeFrom, new byte[1], 2);
            await Task.Delay(60);
            await Case("2. abierto solo el telefono", local + 3, from, two);
            if (round == 0) Console.WriteLine($"movil {one}, casa {homeFrom}");
        }
        await Task.Delay(500);
        Console.WriteLine(heard.IsEmpty ? "No llega nada." : string.Join('\n', heard.OrderBy(x => x.Key).Select(x => $"  {x.Key}: {x.Value}/12")));
    }

    /// <summary>Asks many servers once from one socket: enough to learn the rule of the exits.</summary>
    internal static async Task<(IPAddress Destination, IPAddress Exit)[]> SampleExitsAsync(LabNode node, int count)
    {
        var servers = await ManyServersAsync();
        Random.Shared.Shuffle(servers);
        int local = Trials.Locals(1);
        var found = await Task.WhenAll(servers.Take(count).Select(async (server, i) =>
        {
            await Task.Delay(i * 4);
            return (server.Address, Mapped: await node.MapAsync(local, server, 1200));
        }));
        // Algunos servidores de la lista contestan con su propia dirección privada.
        return [.. found.Where(f => f.Mapped != null && f.Mapped.Port == local).Select(f => (f.Address, f.Mapped!.Address))];
    }

    internal static async Task<ExitRule> LearnRuleAsync(LabNode node)
    {
        // Las respuestas que se pierden en una tanda las pone la siguiente.
        var known = new Dictionary<IPAddress, IPAddress>();
        for (int i = 0; i < 4; i++)
        {
            var fresh = await SampleExitsAsync(node, 400);
            int moved = fresh.Count(s => known.TryGetValue(s.Destination, out var before) && !before.Equals(s.Exit));
            if (moved > 3) known.Clear(); // El operador ha cambiado el reparto.
            foreach (var (destination, exit) in fresh) known[destination] = exit;
            if (ExitRule.Learn([.. known.Select(k => (k.Key, k.Value))]) is { } rule) return rule;
            Console.WriteLine($"  sin regla todavia: {fresh.Length} respuestas, {known.Count} destinos, {moved} cambiaron, {known.Values.Distinct().Count()} salidas");
        }
        throw new InvalidOperationException("This network follows no known rule.");
    }

    /// <summary>How many samples the rule needs, always checked against destinations that it did not see.</summary>
    internal static async Task RuleAsync(string name)
    {
        await using var node = await LabNode.OpenAsync(name);
        var all = await SampleExitsAsync(node, 400);
        foreach (int known in new[] { 24, 32, 40, 48, 56, 64, 80 })
        {
            int learned = 0, right = 0, unknown = 0, total = 0;
            for (int trial = 0; trial < 50; trial++)
            {
                Random.Shared.Shuffle(all);
                if (ExitRule.Learn(all[..known]) is not { } rule) continue;
                learned++;
                foreach (var (destination, exit) in all[known..])
                {
                    total++;
                    var guess = rule.For(destination);
                    if (guess == null) unknown++; else if (guess.Equals(exit)) right++;
                }
            }
            Console.WriteLine($"  {known} muestras: regla en {learned}/50; aciertos {right}/{total}, sin opinion {unknown}");
        }
        if (ExitRule.Learn(all) is { } final) Console.WriteLine($"{all.Length} destinos, mascaras {string.Join(' ', final.Masks.Select(m => m.ToString("x8")))}, salidas {string.Join(' ', final.Exits.Select(e => e.ToString()).Order())}");
    }

    /// <summary>
    /// Packets that leave together when a flow opens. This carrier cuts for good the uplink of a flow that is answered
    /// when it has sent only one; with eight, the answer finds them already gone.
    /// </summary>
    private const int Salvo = 8;

    /// <summary>And how long the other side holds its first answer, so that none overtakes the salvo.</summary>
    private const int Hold = 50;

    /// <summary>Reaches the carrier's NAT and not the router of the other side, which refuses a port that was knocked on too early.</summary>
    private const int ShortTtl = 6;

    /// <summary>Mobile against a stable router. A path only counts if it still works after opening.</summary>
    internal static async Task HomeAsync(string mobile, string home, int trials)
    {
        await using var m = (InterfaceNode)await LabNode.OpenAsync(mobile);
        await using var h = await LabNode.OpenAsync(home);
        var server = (await Measure.ServersAsync())[0];
        var rule = await LearnRuleAsync(m);
        var homeIp = (await h.MapAsync(Trials.Locals(1), server))!.Address;
        Console.WriteLine($"casa {homeIp}; salida calculada hacia casa {rule.For(homeIp)}");
        var tally = new Tally();
        for (int t = 0; t < trials; t++)
            foreach (var (name, salvo, hold, late, ttl) in new[]
            {
                ("un paquete", 1, 0, false, 64), ($"salva de {Salvo}", Salvo, 0, false, 64), ($"salva de {Salvo} + espera", Salvo, Hold, false, 64),
                ("casa abre despues", Salvo, Hold, true, 64), ("igual, con TTL corto", Salvo, Hold, true, ShortTtl)
            })
            {
                int lm = Trials.Locals(1), lh = Trials.Locals(1);
                // La señalización lleva lo que cada uno ve con STUN.
                var seenM = await m.MapAsync(lm, server);
                var seenH = await h.MapAsync(lh, server);
                if (seenM == null || seenH == null) continue;
                var toMobile = new IPEndPoint(rule.For(homeIp)!, seenM.Port);
                // Casa abre su router primero y calla hasta oír al móvil.
                if (late)
                {
                    for (int i = 0; i < Salvo; i++) await m.SendShortAsync(lm, seenH, new byte[1], (short)ttl);
                    await Task.Delay(80);
                }
                await h.SendAsync(lh, toMobile, new byte[1]);
                await Task.Delay(120);
                var won = await Trials.PunchAsync(m, h, _ => (lm, seenH), _ => (lh, toMobile), 1, 1, salvo * 4, 1, hold == 0 ? 10 : 0, salvo, hold);
                tally.Add(name, won, won?.Path is { } path ? await Connect.QualityAsync(m, h, path, 1, 40) : null);
            }
        tally.Print();
    }

    /// <summary>Opened paths and the ones that survive, for every variant.</summary>
    private sealed class Tally
    {
        private readonly Dictionary<string, List<(Attempt? Won, PathQuality? Quality)>> all = [];
        internal void Add(string name, Attempt? won, PathQuality? quality) { if (!all.TryGetValue(name, out var list)) all[name] = list = []; list.Add((won, quality)); }
        internal void Print()
        {
            foreach (var (name, list) in all)
            {
                double[] ms = [.. list.Where(x => x.Won != null).Select(x => x.Won!.Ms).Order()];
                var alive = list.Where(x => x.Quality is { Alive: true }).Select(x => x.Quality!).ToArray();
                Console.WriteLine($"  {name,-24} abren {ms.Length}/{list.Count}   vivos {alive.Length}/{list.Count}" + (ms.Length == 0 ? "" : $"   mediana {ms[ms.Length / 2]:0} ms, peor {ms[^1]:0} ms") +
                    (alive.Length == 0 ? "" : $"   RTT {alive.Select(q => q.Median).Order().ElementAt(alive.Length / 2):0} ms, ida y vuelta {alive.Average(q => q.Back):0} %"));
            }
        }
    }

    private sealed record Arm(string Name, bool KnownBlock, int Salvo, int Hold);

    /// <summary>
    /// Mobile, whose address depends on the destination, against WARP, whose port does too. WARP writes to the exit that
    /// the rule gives for its address; the mobile searches the ports of WARP. <paramref name="address"/> picks the exit of WARP.
    /// </summary>
    internal static async Task WarpAsync(string mobile, string warp, bool block, int trials, double seconds, string? address)
    {
        var opening = Punch.OpenBlockAsync(warp, block, address);
        await using var m = await LabNode.OpenAsync(mobile);
        var rule = await LearnRuleAsync(m);
        await using var w = await opening;
        var server = (await Measure.ServersAsync())[0];
        var support = (await Punch.LearnAsync(w))!;
        var exit = rule.For(support.Address)!;
        Console.WriteLine($"WARP {support}; el movil saldra hacia alli por {exit}");
        Arm[] arms = block
            ? [new("bloque", true, 1, 0), new("bloque + salva + espera", true, Salvo, Hold)]
            : [new("sin bloque", false, 1, 0), new("sin bloque + salva + espera", false, Salvo, Hold)];
        var tally = new Tally();
        for (int t = 0; t < trials; t++)
            foreach (var arm in arms)
            {
                int lm = Trials.Locals(1), lw = Trials.Locals(2048);
                if ((await m.MapAsync(lm, server) ?? await m.MapAsync(lm, server)) is not { } seen) continue;
                var toMobile = new IPEndPoint(exit, seen.Port);
                int first = arm.KnownBlock ? support.First : 1024, size = arm.KnownBlock ? support.Count : 64512;
                int start = Random.Shared.Next(size), step = size == 512 ? 2 * Random.Shared.Next(256) + 1 : 25013; // Primos con el tamaño.
                // Con salva, el móvil prueba menos puertos por segundo y el otro lado pone el resto de las asignaciones.
                var won = await Trials.PunchAsync(m, w, i => (lm, new(support.Address, first + (int)((start + (long)(i / arm.Salvo) * step) % size))), i => (lw + i, toMobile),
                    size * arm.Salvo, 2048, arm.Salvo == 1 ? 500 : 1000, seconds, 250, arm.Salvo, arm.Hold);
                tally.Add(arm.Name, won, won?.Path is { } path ? await Connect.QualityAsync(m, w, path, 1, 40) : null);
            }
        tally.Print();
    }

    /// <summary>
    /// What new flows cost on this network: one steady flow measures loss and delay, alone and while others open at each pace.
    /// The echo is a STUN server, so that nothing depends on a second NAT.
    /// </summary>
    internal static async Task LoadAsync(string name, string home, int[] rates)
    {
        await using var node = await LabNode.OpenAsync(name);
        await using var h = await LabNode.OpenAsync(home);
        var servers = await Measure.ServersAsync();
        var sink = await h.MapAsync(Trials.Locals(1), servers[0]); // Los flujos de carga van a casa, que los descarta.
        async Task<(int Ok, double Median, double P95)> Steady(double seconds)
        {
            int local = Trials.Locals(1);
            var times = new ConcurrentBag<double>();
            var tasks = new List<Task>();
            int total = (int)(seconds * 25);
            for (int i = 0; i < total; i++)
            {
                var server = servers[i % 2];
                tasks.Add(Task.Run(async () => { long at = System.Diagnostics.Stopwatch.GetTimestamp(); if (await node.MapAsync(local, server, 1500) != null) times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(at).TotalMilliseconds); }));
                await Task.Delay(40);
            }
            await Task.WhenAll(tasks);
            double[] sorted = [.. times.Order()];
            return (100 * sorted.Length / total, sorted.Length == 0 ? -1 : sorted[sorted.Length / 2], sorted.Length == 0 ? -1 : sorted[(int)(sorted.Length * .95)]);
        }
        var alone = await Steady(3);
        Console.WriteLine($"{name}  sin carga: llega {alone.Ok} %, RTT {alone.Median:0} ms, p95 {alone.P95:0} ms");
        foreach (int rate in rates)
        {
            using var stop = new CancellationTokenSource();
            int local = Trials.Locals(1);
            var load = Task.Run(async () =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                int start = Random.Shared.Next(64512);
                for (int n = 0; !stop.IsCancellationRequested;)
                {
                    await node.SendAsync(local, new IPEndPoint(sink!.Address, 1024 + (start + n * 25013 & 0x7fffffff) % 64512), new byte[9]);
                    double ahead = ++n * 1000.0 / rate - clock.Elapsed.TotalMilliseconds;
                    if (ahead > 4) await Task.Delay((int)ahead);
                }
            });
            var busy = await Steady(3);
            await stop.CancelAsync();
            await load;
            await Task.Delay(500);
            var after = await Steady(1.5);
            Console.WriteLine($"  {rate}/s: llega {busy.Ok} %, RTT {busy.Median:0} ms, p95 {busy.P95:0} ms;  despues llega {after.Ok} %, RTT {after.Median:0} ms");
        }
    }

    /// <summary>
    /// Mappings that answer once and then go silent, grouped by exit. Each socket asks each server four times; a server
    /// that never completes the four is down and does not count.
    /// </summary>
    internal static async Task DeadAsync(string name, int sockets, string file)
    {
        await using var node = await LabNode.OpenAsync(name);
        var servers = await ManyServersAsync();
        int first = Random.Shared.Next(20000, 50000);
        var found = new ConcurrentBag<(IPAddress Server, IPAddress Exit, int Local, int Mask)>();
        await Task.WhenAll(servers.SelectMany((server, s) => Enumerable.Range(0, sockets).Select(async i =>
        {
            await Task.Delay(s * 30 + i * 500);
            int local = first + i * 7, mask = 0;
            IPAddress? exit = null;
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async k =>
            {
                await Task.Delay(k * 300);
                if (await node.MapAsync(local, server, 2500) is { } mapped) { Interlocked.Or(ref mask, 1 << k); exit = mapped.Address; }
            }));
            if (exit != null) found.Add((server.Address, exit, local, mask));
        })));
        var alive = found.GroupBy(f => f.Server).Where(g => g.Any(f => f.Mask == 15)).SelectMany(g => g).ToArray();
        await File.WriteAllLinesAsync(file, alive.Select(f => $"{f.Server},{f.Exit},{f.Local},{f.Mask}"));
        Console.WriteLine($"{name}: {alive.Length} asignaciones");
        foreach (var g in alive.GroupBy(f => f.Exit).OrderBy(g => g.Key.ToString()))
            Console.WriteLine($"  {g.Key,-15} completas {g.Count(f => f.Mask == 15),4}   solo la primera {g.Count(f => f.Mask == 1),4}   otras {g.Count(f => f.Mask is not 15 and not 1),4}");
    }

    /// <summary>
    /// Follows paths to home packet by packet in both directions, to see which one is cut and when. Both sides send on
    /// their own, without waiting for each other. <paramref name="burst"/> sends the first ones together.
    /// </summary>
    internal static async Task TraceAsync(string mobile, string home, int paths, int burst, int size)
    {
        await using var m = await LabNode.OpenAsync(mobile);
        await using var h = await LabNode.OpenAsync(home);
        var server = (await Measure.ServersAsync())[0];
        var rule = await LearnRuleAsync(m);
        const int packets = 24;
        int firstM = Random.Shared.Next(20000, 50000), firstH = Trials.Locals(paths);
        var up = new char[paths][]; var down = new char[paths][]; var sources = new ConcurrentDictionary<IPEndPoint, bool>();
        for (int i = 0; i < paths; i++) { up[i] = new string('.', packets).ToCharArray(); down[i] = new string('.', packets).ToCharArray(); }
        h.OnData = (port, source, data) => { int i = port - firstH; if (i >= 0 && i < paths && data.Length == size && data[0] == 77) { up[i][data[1]] = '#'; sources.TryAdd(source, true); } };
        m.OnData = (port, _, data) => { int i = port - firstM; if (i >= 0 && i < paths && data.Length == size && data[0] == 77) down[i][data[1]] = '#'; };
        await Task.WhenAll(Enumerable.Range(0, paths).Select(async i =>
        {
            await Task.Delay(i * 40);
            if (await h.MapAsync(firstH + i, server) is not { } homeSide) return;
            var mobileSide = new IPEndPoint(rule.For(homeSide.Address)!, firstM + i);
            await h.SendAsync(firstH + i, mobileSide, new byte[1]);
            for (int n = 0; n < packets; n++)
            {
                byte[] data = new byte[size]; data[0] = 77; data[1] = (byte)n;
                await m.SendAsync(firstM + i, homeSide, data);
                await h.SendAsync(firstH + i, mobileSide, data);
                if (n >= burst) await Task.Delay(100);
            }
        }));
        await Task.Delay(1200);
        for (int i = 0; i < paths; i++) Console.WriteLine($"  {firstM + i}  sube {new string(up[i])}   baja {new string(down[i])}");
        Console.WriteLine("  origenes vistos: " + string.Join(' ', sources.Keys.GroupBy(s => s.Address).Select(g => $"{g.Key} x{g.Count()}")));
    }
}
