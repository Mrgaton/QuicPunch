// Qué IP pública usará un NAT hacia un destino nuevo, deducida de las que usó hacia otros.
//
// Muchos operadores reparten a sus clientes entre varias salidas con un hash lineal de la IP de destino (Toeplitz, CRC
// o un simple XOR). En ese caso, la diferencia XOR de dos destinos que salen por la misma IP pertenece a un subespacio
// fijo. Basta con generarlo a partir de las muestras: lo que queda fuera son las máscaras de bits que deciden la salida.
using System.Buffers.Binary;
using System.Net;
using System.Numerics;

namespace QuicPunch.NatLab;

internal sealed class ExitRule
{
    private readonly uint[] masks;
    private readonly Dictionary<int, IPAddress> exits;

    private ExitRule(uint[] masks, Dictionary<int, IPAddress> exits) { this.masks = masks; this.exits = exits; }

    internal IReadOnlyList<uint> Masks => masks;
    internal IPAddress[] Exits => [.. exits.Values.Distinct()];

    /// <summary>The exit towards that destination, or null if its class was never seen.</summary>
    internal IPAddress? For(IPAddress destination) => exits.GetValueOrDefault(Signature(Bits(destination)));

    /// <summary>
    /// Returns null unless the samples leave no doubt. A few servers answer with a wrong address, and one is enough to
    /// spoil the algebra: it learns from several subsets and keeps a rule that explains at least 95 % of them all.
    /// </summary>
    internal static ExitRule? Learn(IReadOnlyCollection<(IPAddress Destination, IPAddress Exit)> samples)
    {
        var all = samples.Where(s => !IsPrivate(s.Exit)).DistinctBy(s => s.Destination).ToArray();
        if (LearnExact(all) is { } clean) return clean;
        for (int attempt = 0; attempt < 40; attempt++)
        {
            Random.Shared.Shuffle(all);
            if (LearnExact(all[..Math.Min(all.Length, 56)]) is { } rule && all.Count(s => s.Exit.Equals(rule.For(s.Destination))) >= all.Length * 0.95) return rule;
        }
        return null;
    }

    private static bool IsPrivate(IPAddress address)
    {
        uint value = Bits(address);
        return value >> 24 is 10 or 127 || value >> 20 == 0xAC1 || value >> 16 is 0xC0A8 or 0xA9FE || value >> 22 == 0x191;
    }

    // Un reparto cualquiera no encaja en ninguna regla: sus diferencias generan todo el espacio.
    private static ExitRule? LearnExact((IPAddress Destination, IPAddress Exit)[] samples)
    {
        var groups = samples.GroupBy(s => s.Exit).Select(g => g.Select(s => Bits(s.Destination)).ToArray()).ToArray();
        uint[] basis = new uint[32]; // basis[i] tiene su bit más alto en i.
        int differences = 0, rank = 0;
        foreach (uint[] group in groups)
            for (int i = 1; i < group.Length; i++)
            {
                differences++;
                uint value = group[i] ^ group[0];
                while (value != 0)
                {
                    int top = BitOperations.Log2(value);
                    if (basis[top] == 0) { basis[top] = value; rank++; break; }
                    value ^= basis[top];
                }
            }
        // Doce diferencias de sobra que caen dentro del subespacio: por azar, menos de una entre cuatro mil.
        if (rank == 32 || differences < rank + 12) return null;

        // Forma reducida: las máscaras son los vectores ortogonales a todo el subespacio.
        for (int i = 0; i < 32; i++)
            if (basis[i] != 0)
                for (int j = i + 1; j < 32; j++)
                    if ((basis[j] >> i & 1) != 0) basis[j] ^= basis[i];
        var masks = new List<uint>();
        for (int free = 0; free < 32; free++)
        {
            if (basis[free] != 0) continue;
            uint mask = 1u << free;
            for (int i = 0; i < 32; i++) if (basis[i] != 0 && (basis[i] >> free & 1) != 0) mask |= 1u << i;
            masks.Add(mask);
        }
        if (masks.Count > 8) return null;
        var rule = new ExitRule([.. masks], []);
        foreach (var (destination, exit) in samples)
            if (!rule.exits.TryAdd(rule.Signature(Bits(destination)), exit) && !rule.For(destination)!.Equals(exit)) return null;
        return rule;
    }

    private int Signature(uint address)
    {
        int signature = 0;
        for (int i = 0; i < masks.Length; i++) signature |= (BitOperations.PopCount(address & masks[i]) & 1) << i;
        return signature;
    }

    private static uint Bits(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
}
