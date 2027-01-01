// Límite de asignaciones nuevas y qué cuentan los avisos ICMP.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace QuicPunch.NatLab;

internal static class Limits
{
    /// <summary>Opens new flows at a fixed pace, each one asked once, and counts how many are answered in every half second.</summary>
    internal static async Task NewFlowsAsync(string name, int perSecond, double seconds, bool block = true)
    {
        await using var node = await Punch.OpenBlockAsync(name, block);
        var servers = await Measure.ServersAsync();
        int total = (int)(perSecond * seconds), first = Random.Shared.Next(10000, 30000);
        var ok = new ConcurrentBag<double>();
        var clock = Stopwatch.StartNew();
        var tasks = new List<Task>();
        for (int i = 0; i < total; i++)
        {
            int local = first + i; var server = servers[i % servers.Length]; double at = i / (double)perSecond;
            tasks.Add(Task.Run(async () => { if (await node.MapAsync(local, server, 1500) != null) ok.Add(at); }));
            double ahead = (i + 1) * 1000.0 / perSecond - clock.Elapsed.TotalMilliseconds;
            if (ahead > 4) await Task.Delay((int)ahead);
        }
        await Task.WhenAll(tasks);
        Console.WriteLine($"[limite] {name} {perSecond}/s: {ok.Count}/{total}  por medio segundo: " +
            string.Join(' ', ok.GroupBy(at => (int)(at * 2)).OrderBy(g => g.Key).Select(g => g.Count())));
    }

    /// <summary>Sends with a growing TTL and prints what the ICMP errors quote.</summary>
    internal static async Task IcmpAsync(string name, IPAddress target)
    {
        await using var node = (WarpNode)await Punch.OpenBlockAsync(name, true);
        var support = await Punch.LearnAsync(node);
        var lines = new ConcurrentQueue<string>();
        node.OnIcmp = packet =>
        {
            int header = (packet[0] & 15) * 4;
            var from = new IPAddress(packet.Slice(12, 4));
            var icmp = packet[header..];
            var quote = icmp.Length >= 36 ? icmp[8..] : default;
            lines.Enqueue($"  {from} tipo {icmp[0]}/{icmp[1]} " + (quote.Length < 28 ? "sin cita" :
                $"cita {new IPAddress(quote.Slice(12, 4))}:{BinaryPrimitives.ReadUInt16BigEndian(quote[20..])} -> {new IPAddress(quote.Slice(16, 4))}:{BinaryPrimitives.ReadUInt16BigEndian(quote[22..])}" +
                $" suma {BinaryPrimitives.ReadUInt16BigEndian(quote[26..]):x4}"));
        };
        Console.WriteLine($"[icmp] {name} bloque {support}; origen interno {node.Inside}");
        for (byte ttl = 1; ttl <= 14; ttl++)
        {
            byte[] packet = node.Build(33000 + ttl, new IPEndPoint(target, 40000), new byte[9], ttl);
            lines.Enqueue($" ttl {ttl}: suma enviada {BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(26)):x4}");
            await node.SendRawAsync(packet);
            await Task.Delay(150);
        }
        await Task.Delay(700);
        Console.WriteLine(string.Join('\n', lines));
    }
}
