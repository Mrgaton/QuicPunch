// Salida por un contacto sobre una conexión QUIC real entre dos multiplexores del mismo equipo.
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using QuicNet.Routing;
using QuicPunch;
using QuicPunch.Multiplexer;

namespace QuicPunchTests.Tests;

public static partial class AppRoutingTests
{
    private static async Task TestPeerExitAsync(CancellationToken token)
    {
        if (!System.Net.Quic.QuicConnection.IsSupported) { Console.WriteLine("SKIP exit through a contact: no QUIC here"); return; }
        Fixtures.LoopbackOnlyNetwork.Configure();
        await using var pair = await Fixtures.NativeBridgePair.CreateAsync(token);
        // En todas las direcciones: el contacto llega por el nombre del equipo, que no es 127.0.0.1.
        await using var sink = new Echo(raw: true, IPAddress.Any);

        var borrower = new PeerInfo { Name = "Borrower" }.SetCertificateHash(new byte[32].Select((_, i) => (byte)i).ToArray());
        var lender = new PeerInfo { Name = "Lender" }.SetCertificateHash(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray());
        bool consent = false, local = true;
        // La política se crea una vez; el permiso y el alcance cambian mientras tanto, como al tocar los ajustes.
        var policy = new ExitPolicy { Allowed = _ => consent, AllowLocalNetwork = true };
        var strict = new ExitPolicy { Allowed = _ => consent };
        var handlers = new[] { new ExitTunnelHandler(policy), new ExitTunnelHandler(strict) };
        ExitTunnelHandler Handler() => handlers[local ? 0 : 1];

        await using var serving = new QuicPeerMultiplexer(pair.Server, borrower, isServer: true,
            protocolLookup: id => id == ExitTunnelHandler.Id ? Handler() : null, accessCheck: _ => true,
            sessionAccessCheck: (peer, _, _) => Task.FromResult(Handler().IncomingSessionPolicy(peer) == true));
        await using var using_ = new QuicPeerMultiplexer(pair.Client, lender, isServer: false, protocolLookup: _ => null, accessCheck: _ => true);
        await serving.StartAsync(token);
        await using var _ = using_;
        await using_.StartAsync(token);

        async Task<Exception?> TryAsync(PeerTunnel tunnel, string host)
        {
            try
            {
                await using var connection = await tunnel.ConnectAsync(host, sink.Port, token);
                return null;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { return ex; }
        }

        await using (var denied = new PeerTunnel(_ => new(using_)))
            Check(await TryAsync(denied, "127.0.0.1") is TunnelRefusedException, "Without consent there is no exit.");
        Check(Handler().Served == 0, "Nothing was opened without consent.");

        consent = true;
        await using var tunnel = new PeerTunnel(_ => new(using_));
        var router = new AppRouter(tunnel);
        var profile = new RouteProfile { Name = "app", Tunnel = "peer" };
        await using var gateway = new LocalGateway(router, profile);
        var socks = new Socks5Tunnel(gateway.Endpoint) { Name = "app", UserName = "route", Password = gateway.Credential.Password };

        // Aplicación -> pasarela -> QUIC -> contacto -> destino. El destino de la prueba está en el propio equipo,
        // así que se pide por un nombre que solo el contacto resuelve.
        byte[] sent = new byte[8 * 1024 * 1024];
        Random.Shared.NextBytes(sent);
        var timer = Stopwatch.StartNew();
        await using (var connection = await socks.ConnectAsync(Environment.MachineName, sink.Port, token))
        {
            Console.WriteLine($"MEASURE exit through a contact: {timer.Elapsed.TotalMilliseconds:F0} ms for the first connection, session included");
            timer.Restart();
            var writing = Task.Run(async () =>
            {
                await connection.Stream.WriteAsync(sent, token);
                connection.CompleteWrites();
            }, token);
            var received = new MemoryStream();
            await connection.Stream.CopyToAsync(received, token);
            await writing;
            Check(received.ToArray().AsSpan().SequenceEqual(sent), $"8 MiB arrive intact through the contact ({received.Length}).");
            Console.WriteLine($"MEASURE exit through a contact: {8 / timer.Elapsed.TotalSeconds:F0} MiB/s each way over QUIC on loopback");
        }

        timer.Restart();
        await using (await tunnel.ConnectAsync(Environment.MachineName, sink.Port, token)) { }
        double byName = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        await using (await tunnel.ConnectAsync("127.0.0.1", sink.Port, token)) { }
        Console.WriteLine($"MEASURE exit through a contact: next connection {byName:F0} ms by name, {timer.Elapsed.TotalMilliseconds:F1} ms by address");

        var parallel = Enumerable.Range(0, 40).Select(async _ =>
        {
            await using var connection = await tunnel.ConnectAsync(Environment.MachineName, sink.Port, token);
            byte[] ping = [1, 2, 3];
            await connection.Stream.WriteAsync(ping, token);
            await connection.Stream.ReadExactlyAsync(new byte[3], token);
        });
        await Task.WhenAll(parallel);
        Check(Handler().Served >= 41, "Many connections share one session: " + Handler().Served);

        consent = false;
        Check(await TryAsync(tunnel, Environment.MachineName) is TunnelRefusedException, "Withdrawing consent stops new connections.");
        consent = true;

        local = false;
        await using (var public_ = new PeerTunnel(_ => new(using_)))
            foreach (string host in new[] { "127.0.0.1", "localhost", "192.168.1.1", "169.254.169.254", Environment.MachineName })
                Check(await TryAsync(public_, host) is TunnelRefusedException, "The exit does not reach its own network: " + host);

        await using (var gone = new PeerTunnel(_ => new((QuicPeerMultiplexer?)null)))
            Check(await TryAsync(gone, "example.com") is IOException, "Without the contact nothing goes out.");
        Console.WriteLine("PASS exit through a contact: consent, data, concurrency, revocation and local network");
    }
}
