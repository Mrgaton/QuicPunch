// Simulador: los tipos de NAT que WARP no permite probar, con las mismas reglas de filtrado exacto medidas allí.
using System.Runtime.InteropServices;

namespace QuicPunch.NatLab;

/// <summary>
/// A NAT that filters by exact address and port. Addresses are 0..Ips-1 and ports 0..Space-1. With <see cref="PerTarget"/>
/// false the public port is the same for every destination; the address may still change with the destination.
/// </summary>
internal sealed class SimNat(Random random, int ips, int space, bool perTarget, bool addressPerSocket = true)
{
    private readonly Dictionary<(int Socket, int Ip, int Port), (int Ip, int Port)> map = [];
    private readonly Dictionary<(int Ip, int Port), HashSet<(int Ip, int Port)>> open = [];
    private readonly Dictionary<int, int> fixedPort = [];
    private readonly Dictionary<(int Socket, int Ip), int> chosen = [];
    internal int Ips => ips;
    internal int Space => space;
    internal int Sent { get; private set; }

    internal int Port(int socket) => fixedPort.TryGetValue(socket, out int port) ? port : fixedPort[socket] = random.Next(space);

    /// <summary>Opens or reuses a mapping and returns where the packet comes from.</summary>
    internal (int Ip, int Port) Send(int socket, (int Ip, int Port) target)
    {
        Sent++;
        var key = (socket, target.Ip, target.Port);
        if (!map.TryGetValue(key, out var from))
        {
            if (!perTarget)
            {
                // El mismo puerto siempre; la IP la decide el destino (y, según el operador, también el socket).
                var choice = (addressPerSocket ? socket : 0, target.Ip);
                if (!chosen.TryGetValue(choice, out int ip)) chosen[choice] = ip = random.Next(ips);
                from = (ip, Port(socket));
            }
            else
                // Sin repetir puerto hacia el mismo destino, como el reparto medido.
                do from = (random.Next(ips), random.Next(space)); while (open.TryGetValue(from, out var used) && used.Contains(target));
            map[key] = from;
            (CollectionsMarshal.GetValueRefOrAddDefault(open, from, out _) ??= []).Add(target);
        }
        return from;
    }

    internal bool Accepts((int Ip, int Port) from, (int Ip, int Port) to) => open.TryGetValue(to, out var allowed) && allowed.Contains(from);
}

internal static class Simulate
{
    /// <summary>Alternates packets of both sides until one is accepted, and returns how many were sent in all.</summary>
    private static int? Run(SimNat a, SimNat b, Func<int, (int Socket, (int, int) Target)?> fromA, Func<int, (int Socket, (int, int) Target)?> fromB, int limit)
    {
        for (int i = 0; i < limit; i++)
        {
            if (fromA(i) is { } x && b.Accepts(a.Send(x.Socket, x.Target), x.Target)) return a.Sent + b.Sent;
            if (fromB(i) is { } y && a.Accepts(b.Send(y.Socket, y.Target), y.Target)) return a.Sent + b.Sent;
        }
        return null;
    }

    private static void Report(string name, int trials, Func<Random, int?> trial)
    {
        int?[] results = new int?[trials];
        Parallel.For(0, trials, i => results[i] = trial(new Random(i * 7919 + 17)));
        int[] ok = [.. results.OfType<int>().Order()];
        Console.WriteLine($"  {name,-58} {100.0 * ok.Length / trials,5:0.0} %" + (ok.Length == 0 ? "" : $"   mediana {ok[ok.Length / 2],6}   p95 {ok[(int)(ok.Length * .95)],6} paquetes"));
    }

    internal static void RunAll()
    {
        const int trials = 2000, all = 64512;
        Console.WriteLine("Solo cambia la IP (el puerto se conoce). Cada lado tiene k IP:");
        foreach (int k in new[] { 2, 4, 8 })
            foreach (int sockets in new[] { 1, 2, 4, 8 })
                Report($"malla k={k}, {sockets} socket(s), IP segun socket y destino", trials, r => Mesh(r, k, sockets, true));
        Report("malla k=4, 8 sockets, IP solo segun destino", trials, r => Mesh(r, 4, 8, false));
        Report("un socket hacia una sola IP vista por STUN, k=4", trials, r => Single(r, 4));

        Console.WriteLine("Puerto fijo contra puerto por destino, 2000 paquetes por lado:");
        foreach (int n in new[] { all, 4096, 512 })
        {
            Report($"256 sockets contra sondeo de todo el espacio (bloque real {n})", trials, r => Cone(r, n, all));
            if (n != all) Report($"256 sockets contra sondeo del bloque de {n}", trials, r => Cone(r, n, n));
        }

        Console.WriteLine("Puerto por destino en los dos lados, 2000 paquetes por lado:");
        foreach (int n in new[] { 512, 1024, 2048, 4096 })
        {
            Report($"saturar, bloque de {n}", trials, r => Symmetric(r, 1, n, true, 2000));
            Report($"cumpleaños dentro del bloque de {n}", trials, r => Symmetric(r, 1, n, false, 2000));
        }
        Report("cumpleaños sin saber el bloque (64512)", trials, r => Symmetric(r, 1, all, false, 2000));
        Console.WriteLine("IP y puerto por destino en los dos lados, 2 IP y bloque en cada una:");
        Report("saturar, 2 IP x 512, 2000 paquetes por lado", trials, r => Symmetric(r, 2, 512, true, 2000));
        Report("cumpleaños, 2 IP x 512, 2000 paquetes por lado", trials, r => Symmetric(r, 2, 512, false, 2000));
    }

    // Cada socket escribe a todas las IP del otro. Hace falta que la IP que elige cada NAT hacia la otra coincida.
    private static int? Mesh(Random r, int k, int sockets, bool perSocket)
    {
        var a = new SimNat(r, k, 64512, false, perSocket);
        var b = new SimNat(r, k, 64512, false, perSocket);
        return Run(a, b, i => (i / k % sockets, (i % k, b.Port(i / k % sockets))), i => (i / k % sockets, (i % k, a.Port(i / k % sockets))), k * sockets * 2);
    }

    private static int? Single(Random r, int k)
    {
        var a = new SimNat(r, k, 64512, false);
        var b = new SimNat(r, k, 64512, false);
        int ia = r.Next(k), ib = r.Next(k);
        return Run(a, b, _ => (0, (ib, b.Port(0))), _ => (0, (ia, a.Port(0))), 4);
    }

    private static int? Cone(Random r, int space, int searched)
    {
        var cone = new SimNat(r, 1, 64512, false);
        var hard = new SimNat(r, 1, space, true);
        int start = r.Next(searched), step = 2 * r.Next(searched / 2) + 1;
        while (Gcd(step, searched) != 1) step += 2;
        return Run(cone, hard, i => (0, (0, (int)((start + (long)i * step) % searched))), i => (i % 256, (0, cone.Port(0))), 2000);
    }

    private static int Gcd(int a, int b) { while (b != 0) (a, b) = (b, a % b); return a; }

    private static int? Symmetric(Random r, int ips, int space, bool saturate, int limit)
    {
        var a = new SimNat(r, ips, space, true);
        var b = new SimNat(r, ips, space, true);
        var toA = (r.Next(ips), r.Next(space));
        var toB = (r.Next(ips), r.Next(space));
        return saturate
            ? Run(a, b, i => (i, toB), i => (i, toA), limit)
            : Run(a, b, i => (i, (r.Next(ips), r.Next(space))), i => (i, (r.Next(ips), r.Next(space))), limit);
    }
}
