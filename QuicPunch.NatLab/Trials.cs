// Intentos repetidos de una estrategia con el mismo ritmo y el mismo plazo, para compararlas.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;

namespace QuicPunch.NatLab;

/// <summary>Flow number i of a side: its source port and the public endpoint of the peer it writes to.</summary>
internal delegate (int Local, IPEndPoint Target) Flow(int i);

/// <summary>The path that worked: local port of each side and the public endpoint that each one writes to.</summary>
internal sealed record PunchedPath(bool AskedByA, int AskerLocal, IPEndPoint AskerTarget, int AnswererLocal, IPEndPoint AnswererTarget);

internal sealed record Attempt(double Ms, int Flows, PunchedPath? Path = null);

internal static class Trials
{
    /// <summary>Opens flows at a pace until one path works in both directions. Only what is known from signalling is used.</summary>
    internal static async Task<Attempt?> PunchAsync(LabNode a, LabNode b, Flow fromA, Flow fromB, int countA, int countB, int perSecond, double seconds, int? perSecondB = null, int salvoA = 1, int answerDelay = 0)
    {
        ulong tag = (ulong)Random.Shared.NextInt64();
        var clock = Stopwatch.StartNew();
        var won = new TaskCompletionSource<(double Ms, PunchedPath Path)>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Las asignaciones de intentos anteriores siguen abiertas y ayudarían a este: no cuentan.
        var heard = new System.Collections.Concurrent.ConcurrentDictionary<(bool, int), IPEndPoint>();
        var heardAt = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
        int firstA = fromA(0).Local, firstB = fromB(0).Local;
        Received Listen(LabNode me, int first, int count) => (local, source, data) =>
        {
            if (local < first || local >= first + count) return;
            if (data.Length < 9 || BinaryPrimitives.ReadUInt64BigEndian(data) != tag) return;
            if (data[8] == 1)
            {
                if (data.Length < 11) return;
                int other = BinaryPrimitives.ReadUInt16BigEndian(data[9..]);
                if (heard.TryGetValue((me != a, other), out var mine))
                    won.TrySetResult((clock.Elapsed.TotalMilliseconds, new(me == a, local, source, other, mine)));
                return;
            }
            byte[] answer = new byte[11];
            data[..8].CopyTo(answer);
            answer[8] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(9), (ushort)local);
            bool opening = heard.TryAdd((me == a, local), source);
            if (opening && answerDelay > 0 && me == b) _ = Task.Run(async () => { await Task.Delay(answerDelay); await me.SendAsync(local, source, answer); });
            else if (answerDelay == 0 || me == a || clock.ElapsedMilliseconds - heardAt.GetValueOrDefault(local) > answerDelay) _ = me.SendAsync(local, source, answer).AsTask();
            heardAt.TryAdd(local, clock.ElapsedMilliseconds);
        };
        a.OnData = Listen(a, firstA, countA);
        b.OnData = Listen(b, firstB, countB);
        async Task<int> Send(LabNode me, Flow flow, int count, int rate, int salvo)
        {
            byte[] probe = new byte[9];
            BinaryPrimitives.WriteUInt64BigEndian(probe, tag);
            int n = 0;
            while (rate > 0 && !won.Task.IsCompleted && clock.Elapsed.TotalSeconds < seconds)
            {
                var (local, target) = flow(n % count);
                await me.SendAsync(local, target, probe);
                double ahead = ++n * 1000.0 / rate - clock.Elapsed.TotalMilliseconds;
                // Una salva sale de una pieza: una respuesta que se cuele en medio la haría inútil.
                if (ahead > 4 && n % salvo == 0) await Task.Delay((int)ahead);
            }
            return n;
        }
        int[] used = await Task.WhenAll(Send(a, fromA, countA, perSecond, salvoA), Send(b, fromB, countB, perSecondB ?? perSecond, 1));
        await Task.WhenAny(won.Task, Task.Delay(400));
        a.OnData = b.OnData = null;
        return won.Task.IsCompletedSuccessfully ? new Attempt(won.Task.Result.Ms, used.Sum(), won.Task.Result.Path) : null;
    }

    // Al azar: una red que corta un par de puertos lo deja cortado minutos, y la ejecución siguiente lo heredaría.
    private static int nextLocal = Random.Shared.Next(10000, 50000);
    internal static int Locals(int count)
    {
        if (nextLocal + count > 65000) nextLocal = 10000;
        int first = nextLocal;
        nextLocal += count;
        return first;
    }

    /// <summary>Strategy by name. The two ports of <c>saturate</c> travel in the signalling, like the blocks.</summary>
    internal static (Flow A, Flow B, int Count) Plan(string name, PortSupport sa, PortSupport sb)
    {
        int la = Locals(4096), lb = la;
        int[] randomB = [.. Enumerable.Range(0, 4096).Select(_ => Random.Shared.Next())], randomA = [.. Enumerable.Range(0, 4096).Select(_ => Random.Shared.Next())];
        switch (name)
        {
            case "saturate": // Todos los sockets hacia un solo puerto: el reparto sin repetición lo acaba cubriendo.
            {
                var toB = new IPEndPoint(sb.Address, sb.First + Random.Shared.Next(sb.Count));
                var toA = new IPEndPoint(sa.Address, sa.First + Random.Shared.Next(sa.Count));
                return (i => (la + i, toB), i => (lb + i, toA), 640);
            }
            case "block": // Cumpleaños dentro del bloque conocido.
                return (i => (la + i, new(sb.Address, sb.First + randomB[i] % sb.Count)), i => (lb + i, new(sa.Address, sa.First + randomA[i] % sa.Count)), 4096);
            case "birthday": // Cumpleaños clásico: no sabe nada del reparto.
                return (i => (la + i, new(sb.Address, 1024 + randomB[i] % 64512)), i => (lb + i, new(sa.Address, 1024 + randomA[i] % 64512)), 4096);
            default: throw new ArgumentException(name);
        }
    }

    internal static async Task RunAsync(string[] strategies, int perSecond, int trials, double seconds)
    {
        var opening = (Punch.OpenBlockAsync("a", true), Punch.OpenBlockAsync("b", true));
        await using var a = await opening.Item1;
        await using var b = await opening.Item2;
        var sa = (await Punch.LearnAsync(a))!;
        var sb = (await Punch.LearnAsync(b))!;
        Console.WriteLine($"a={sa} b={sb} ritmo={perSecond}/s");
        var results = strategies.ToDictionary(s => s, _ => new List<Attempt?>());
        for (int t = 0; t < trials; t++)
            foreach (string strategy in strategies)
            {
                var plan = Plan(strategy, sa, sb);
                results[strategy].Add(await PunchAsync(a, b, plan.A, plan.B, plan.Count, plan.Count, perSecond, seconds));
            }
        foreach (var (name, list) in results) Print(name, list);
    }

    internal static void Print(string name, List<Attempt?> list)
    {
        var ok = list.OfType<Attempt>().OrderBy(r => r.Ms).ToArray();
        Console.WriteLine($"  {name,-10} {ok.Length}/{list.Count}" + (ok.Length == 0 ? "" :
            $"  mediana {ok[ok.Length / 2].Ms:0} ms  peor {ok[^1].Ms:0} ms  paquetes {ok[ok.Length / 2].Flows}   [{string.Join(' ', ok.Select(r => $"{r.Ms:0}"))}]"));
    }
}
