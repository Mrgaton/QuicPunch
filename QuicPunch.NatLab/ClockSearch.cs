// ¿Sigue el reparto un reloj? Autocorrelación de los bloques con el tiempo entre dos asignaciones nuevas.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace QuicPunch.NatLab;

internal static class ClockSearch
{
    internal static async Task RunAsync(string name, int seconds)
    {
        const int bin = 32;
        await using var node = await Punch.OpenBlockAsync(name, false);
        var servers = await Measure.ServersAsync();
        var seen = new ConcurrentBag<(int At, IPAddress Address, int Block)>();
        var tasks = new List<Task>();
        var clock = Stopwatch.StartNew();
        for (int n = 0; clock.Elapsed.TotalSeconds < seconds; n++)
        {
            int local = Trials.Locals(1);
            var server = servers[n % servers.Length];
            tasks.Add(Task.Run(async () =>
            {
                int at = (int)clock.ElapsedMilliseconds;
                if (await node.MapAsync(local, server, 1000) is { } m) seen.Add((at, m.Address, m.Port / PortSupport.BlockSize));
            }));
            double ahead = (n + 1) * 1000.0 / 220 - clock.Elapsed.TotalMilliseconds;
            if (ahead > 4) await Task.Delay((int)ahead);
        }
        await Task.WhenAll(tasks);

        var all = seen.OrderBy(s => s.At).ToArray();
        int bins = seconds * 1000 / bin;
        long[] same = new long[bins + 1], pairs = new long[bins + 1];
        for (int i = 0; i < all.Length; i++)
            for (int j = i + 1; j < all.Length; j++)
            {
                int lag = Math.Min(bins, (all[j].At - all[i].At) / bin);
                pairs[lag]++;
                if (all[i].Block == all[j].Block && all[i].Address.Equals(all[j].Address)) same[lag]++;
            }
        double chance = same.Sum() / (double)pairs.Sum();
        // Lejos del cero, para no contar que dos envíos seguidos se parecen.
        var best = Enumerable.Range(1000 / bin, bins - 1000 / bin).Where(lag => pairs[lag] > 1500)
            .Select(lag => (Ms: lag * bin, Share: same[lag] / (double)pairs[lag])).OrderByDescending(x => x.Share).Take(6).ToArray();
        Console.WriteLine($"{name}: {all.Length} asignaciones; coinciden por azar {chance:P1}; seguidas {same[0] / (double)Math.Max(1, pairs[0]):P1}; " +
            $"mejores retardos {string.Join("  ", best.Select(x => $"{x.Ms} ms {x.Share:P1}"))}");
    }
}
