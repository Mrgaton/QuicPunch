// Cómo reparte WARP las direcciones y los puertos: lo primero que hay que saber para no buscar a ciegas.
using System.Net;
using System.Net.Sockets;

namespace QuicPunch.NatLab;

internal static class Measure
{
    private static readonly (string Host, int Port)[] Catalog =
    [
        ("stun.l.google.com", 19302), ("stun1.l.google.com", 19302), ("stun2.l.google.com", 19302), ("stun3.l.google.com", 19302),
        ("stun4.l.google.com", 19302), ("stun.cloudflare.com", 3478), ("stun.nextcloud.com", 3478), ("stun.sipgate.net", 3478),
        ("stun.voip.blackberry.com", 3478), ("stun.antisip.com", 3478), ("stun.freeswitch.org", 3478), ("stun.voipgate.com", 3478),
        ("stunserver2025.stunprotocol.org", 3478), ("stun.stunprotocol.org", 3478), ("stun.1und1.de", 3478), ("stun.bethesda.net", 3478),
        ("stun.mixvoip.com", 3478), ("stun.hot-chilli.net", 3478), ("stun.fitauto.ru", 3478), ("stun.pure-ip.com", 3478),
    ];

    internal static async Task<IPEndPoint[]> ServersAsync()
    {
        var found = await Task.WhenAll(Catalog.Select(async entry =>
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(entry.Host, AddressFamily.InterNetwork).WaitAsync(TimeSpan.FromSeconds(4));
                return addresses.Take(1).Select(address => new IPEndPoint(address, entry.Port)).ToArray();
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException) { return []; }
        }));
        return [.. found.SelectMany(list => list).DistinctBy(server => server.Address)];
    }

    internal static async Task RunAsync(LabNode node)
    {
        var servers = await ServersAsync();
        int local = Random.Shared.Next(20000, 60000);
        Console.WriteLine($"== {node.Name}: un socket ({local}) hacia {servers.Length} servidores, dos veces");
        for (int pass = 0; pass < 2; pass++)
        {
            var results = await Task.WhenAll(servers.Select(async server => (server, mapped: await node.MapAsync(local, server))));
            foreach (var (server, mapped) in results.Where(r => r.mapped != null)) Console.WriteLine($"  {server,-24} {mapped}");
            Console.WriteLine("  --");
        }

        var google = servers[0];
        Console.WriteLine($"== {node.Name}: el mismo servidor en otros puertos, mismo socket");
        foreach (int port in new[] { 19302, 19303, 19304, 19305, 19306, 19307, 19308, 19309, 3478 })
            Console.WriteLine($"  :{port,-6} {await node.MapAsync(local, new IPEndPoint(google.Address, port)) }");

        Console.WriteLine($"== {node.Name}: sockets consecutivos hacia un servidor");
        for (int i = 0; i < 24; i++) Console.Write($"{local + 100 + i}->{await node.MapAsync(local + 100 + i, google)}  ");
        Console.WriteLine();
    }
}
