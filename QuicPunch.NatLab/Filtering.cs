// Quién puede escribir a una asignación abierta hacia otro destino.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace QuicPunch.NatLab;

internal static class Filtering
{
    /// <summary>Who may write to a mapping that was opened towards a STUN server.</summary>
    internal static async Task RunAsync(LabNode a, LabNode b)
    {
        var servers = await Measure.ServersAsync();
        var heard = new ConcurrentQueue<string>();
        b.OnData = (port, source, data) => heard.Enqueue($"{Encoding.ASCII.GetString(data)} (en {port}, desde {source})");
        using var home = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        for (int i = 0; i < 6; i++)
        {
            int local = 40000 + Random.Shared.Next(20000);
            if (await b.MapAsync(local, servers[i % servers.Length]) is not { } open) continue;
            for (int n = 0; n < 3; n++)
            {
                await home.SendAsync(Encoding.ASCII.GetBytes($"casa->{open}"), open);
                await a.SendAsync(51000 + i, open, Encoding.ASCII.GetBytes($"a->{open}"));
            }
            Console.WriteLine($"  b:{local} abierto en {open}");
        }
        await Task.Delay(1500);
        Console.WriteLine(heard.IsEmpty ? "  Nadie ajeno atraviesa una asignacion abierta hacia otro destino." : string.Join('\n', heard.Distinct()));
    }
}
