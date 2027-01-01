// De cero a conectado: sesión con bloque, aprendizaje, saturación y calidad del camino conseguido.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace QuicPunch.NatLab;

internal sealed record PathQuality(double Median, double P95, double There, double Back)
{
    /// <summary>A path that opens and then goes silent is not a connection.</summary>
    internal bool Alive => Back > 50;
    public override string ToString() => $"RTT {Median:0.0} ms (p95 {P95:0.0}), ida {There:0.0} %, ida y vuelta {Back:0.0} %";
}

internal static class Connect
{
    internal static async Task RunAsync(int times, int perSecond, double seconds, double hold = 2.5, int holdRate = 400)
    {
        var results = new List<Attempt?>();
        for (int i = 0; i < times; i++)
        {
            var clock = Stopwatch.StartNew();
            var opening = (OpenAsync("a"), OpenAsync("b"));
            var (a, sa, triesA) = await opening.Item1;
            var (b, sb, triesB) = await opening.Item2;
            await using var closeA = a;
            await using var closeB = b;
            double ready = clock.Elapsed.TotalMilliseconds;
            var plan = Trials.Plan("saturate", sa, sb);
            var won = await Trials.PunchAsync(a, b, plan.A, plan.B, plan.Count, plan.Count, perSecond, seconds);
            results.Add(won);
            Console.WriteLine($"#{i} sesiones a={triesA} b={triesB}, listos en {ready:0} ms; apertura {(won == null ? "NO" : $"{won.Ms:0} ms, {won.Flows} flujos")}  " +
                (won?.Path == null ? "" : (await QualityAsync(a, b, won.Path, hold, holdRate)).ToString()));
        }
        Trials.Print("saturar", results);
    }

    private static async Task<(LabNode, PortSupport, int)> OpenAsync(string name)
    {
        for (int tries = 1; ; tries++)
        {
            var node = await LabNode.OpenAsync(name);
            if (await Punch.LearnAsync(node) is { Block: true } support) return (node, support, tries);
            await node.DisposeAsync();
        }
    }

    /// <summary>Echo of 1000 byte packets over the punched path: round trip times and loss.</summary>
    internal static async Task<PathQuality> QualityAsync(LabNode a, LabNode b, PunchedPath path, double seconds, int perSecond = 400)
    {
        var (asker, answerer) = path.AskedByA ? (a, b) : (b, a);
        var times = new ConcurrentBag<double>();
        int echoed = 0;
        answerer.OnData = (local, source, data) =>
        {
            if (data.Length != 1000 || local != path.AnswererLocal) return;
            Interlocked.Increment(ref echoed);
            _ = answerer.SendAsync(local, source, data.ToArray()).AsTask();
        };
        asker.OnData = (local, _, data) =>
        {
            if (data.Length == 1000 && local == path.AskerLocal) times.Add(Stopwatch.GetElapsedTime(BinaryPrimitives.ReadInt64BigEndian(data)).TotalMilliseconds);
        };
        int total = (int)(seconds * perSecond);
        var pace = Stopwatch.StartNew();
        for (int i = 0; i < total; i++)
        {
            byte[] packet = new byte[1000];
            BinaryPrimitives.WriteInt64BigEndian(packet, Stopwatch.GetTimestamp());
            await asker.SendAsync(path.AskerLocal, path.AskerTarget, packet);
            double ahead = (i + 1) * 1000.0 / perSecond - pace.Elapsed.TotalMilliseconds;
            if (ahead > 4) await Task.Delay((int)ahead);
        }
        await Task.Delay(400);
        a.OnData = b.OnData = null;
        double[] sorted = [.. times.Order()];
        return new(sorted.Length == 0 ? -1 : sorted[sorted.Length / 2], sorted.Length == 0 ? -1 : sorted[(int)(sorted.Length * .95)],
            100.0 * echoed / total, 100.0 * sorted.Length / total);
    }
}
