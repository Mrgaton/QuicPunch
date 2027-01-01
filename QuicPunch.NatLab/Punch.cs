// Dónde pueden aparecer las asignaciones de un lado: su IP de salida y su bloque de puertos, aprendidos con STUN.
// Es lo único que los dos extremos necesitan decirse por la señalización.
using System.Net;

namespace QuicPunch.NatLab;

/// <summary>What one side tells the other: where its mappings may appear.</summary>
internal sealed record PortSupport(IPAddress Address, int First, int Count, bool Block)
{
    internal const int BlockSize = 512;
    public override string ToString() => $"{Address}:{First}-{First + Count - 1}{(Block ? " (bloque)" : "")}";
}

internal static class Punch
{
    private static readonly IPEndPoint[] Servers = Measure.ServersAsync().GetAwaiter().GetResult();

    /// <summary>A few STUN answers are enough to tell a 512 port block from the whole space.</summary>
    internal static async Task<PortSupport?> LearnAsync(LabNode node, int probes = 10)
    {
        int first = Random.Shared.Next(10000, 20000);
        // Dos tandas separadas: una sola puede caer entera en la misma ventana y parecer un bloque fijo.
        var found = new List<IPEndPoint>();
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass > 0) await Task.Delay(350);
            int from = first + pass * probes;
            found.AddRange((await Task.WhenAll(Enumerable.Range(0, probes).Select(i => node.MapAsync(from + i, Servers[i % Servers.Length], 300)))).OfType<IPEndPoint>());
        }
        if (found.Count < 4) return null;
        var main = found.GroupBy(f => f.Address).MaxBy(g => g.Count())!;
        int[] blocks = [.. found.Select(f => f.Port / PortSupport.BlockSize).Distinct()];
        return blocks.Length == 1 && main.Count() == found.Count
            ? new PortSupport(main.Key, blocks[0] * PortSupport.BlockSize, PortSupport.BlockSize, true)
            : new PortSupport(main.Key, 1024, 64512, false);
    }

    internal static async Task<LabNode> OpenBlockAsync(string name, bool block, string? address = null)
    {
        while (true)
        {
            var node = await LabNode.OpenAsync(name);
            if (await LearnAsync(node) is { } support && support.Block == block && (address == null || support.Address.ToString() == address)) return node;
            await node.DisposeAsync();
        }
    }
}
