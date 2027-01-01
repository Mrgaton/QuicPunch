// Qué reparto toca en cada sesión: cuántas IP de salida y cuántos bloques de 512 puertos.
using System.Net;

namespace QuicPunch.NatLab;

internal static class Survey
{
    internal static async Task RunAsync(string name, int sessions, int probes = 48)
    {
        var servers = (await Measure.ServersAsync()).ToArray();
        for (int session = 0; session < sessions; session++)
        {
            await using var node = await LabNode.OpenAsync(name);
            int first = Random.Shared.Next(10000, 60000);
            var found = await Task.WhenAll(Enumerable.Range(0, probes).Select(async i =>
            {
                await Task.Delay(i * 8);
                return (server: servers[i % servers.Length].Address, mapped: await node.MapAsync(first + i / 2, servers[i % servers.Length]));
            }));
            var ok = found.Where(f => f.mapped != null).ToArray();
            string ips = string.Join("  ", ok.GroupBy(f => f.mapped!.Address).OrderByDescending(g => g.Count()).Select(g =>
                $"{g.Key} x{g.Count()} bloques={g.Select(f => f.mapped!.Port / 512).Distinct().Count()} [{g.Min(f => f.mapped!.Port)}-{g.Max(f => f.mapped!.Port)}]"));
            Console.WriteLine($"{name}#{session}: {ok.Length}/{probes}  {ips}");
        }
    }
}
