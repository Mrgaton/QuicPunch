// Un nodo del laboratorio scripts/test-relay-net.sh: el relé, quien recibe la llamada o quien llama y mide. Se coordinan con
// archivos en una carpeta común; todo lo demás va por la red simulada.
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using QuicNet.Relay;
using QuicPunch;
using QuicPunch.Helpers;
using QuicPunchTests.Fixtures;

namespace QuicPunchTests.Tests;

internal static class RelayNetTests
{
    private const int Port = 8443, Quic = 40443;

    /// <summary>--test-relay-net carpeta relay | callee dirección | caller dirección</summary>
    public static async Task RunLabAsync(string[] args)
    {
        string[] values = [.. args.Skip(1).Where(arg => !arg.StartsWith("--"))];
        if (values.Length < 2) throw new ArgumentException("Run scripts/test-relay-net.sh.");
        string folder = values[0], role = values[1];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        RelaySockets.PreferBbr = Environment.GetEnvironmentVariable("QUICNET_TEST_RELAY_CC") != "cubic";
        if (role == "relay")
        {
            using var identity = RelayIdentity.Create();
            var options = new RelayOptions { Port = Port, AdminPort = 0, Limits = new() { CircuitMbps = 0, SustainedMbps = 0 } };
            await using var certificates = new RelayCertificates(options);
            await using var server = new RelayServer(options, identity, certificates);
            await server.StartAsync(token);
            Publish("relay", identity.Id);
            Console.WriteLine($"Relay congestion control: {server.CongestionControl}");
            await ReadAsync("done");
            var status = server.Status();
            Console.WriteLine($"Relay: {status.BytesRelayed / 1e6:0} MB, {status.PacketsDropped} packets dropped");
            return;
        }

        byte[] relay = await ReadAsync("relay"), tag = SHA256.HashData(relay)[..16];
        using var http = RelayLab.CreateHttp();
        using var own = PqIdentity.Ephemeral();
        Publish(role, own.Pin);
        byte[] peer = await ReadAsync(role == "caller" ? "callee" : "caller");
        await using var client = await RelayClient.ConnectAsync(new(new Uri($"https://{values[2]}:{Port}/"), relay), http, null, token);
        if (role == "callee")
        {
            await client.ListenAsync([tag], token);
            Publish("listening", [1]);
            await using var circuit = await (await client.ReceiveCallAsync(token)).AcceptAsync(token: token);
            var transport = MsQuicBridgeTransport.Create(own, peer);
            await using var tunnel = new CircuitTunnel(circuit, new IPEndPoint(IPAddress.Loopback, Quic));
            transport.Listen(Quic);
            Publish("quic", [1]);
            await transport.WaitConnectedAsync(token);
            await using var connection = QuicConnection.FromTransport(transport);
            await using var stream = await connection.AcceptInboundStreamAsync(token);
            byte[] buffer = new byte[256 * 1024];
            var clock = new Stopwatch();
            long received = 0;
            int read;
            // Los tres primeros segundos son el arranque de los dos controles de congestión.
            while ((read = await stream.ReadAsync(buffer, token)) > 0)
            {
                if (!clock.IsRunning) clock.Start();
                if (clock.Elapsed.TotalSeconds > 3) received += read;
                if (clock.Elapsed.TotalSeconds > 18) break;
            }
            Publish("rate", BitConverter.GetBytes(received * 8 / 1e6 / Math.Max(1, clock.Elapsed.TotalSeconds - 3)));
            await ReadAsync("done");
            return;
        }

        await ReadAsync("listening");
        var opening = Stopwatch.StartNew();
        await using (var circuit = await client.CallAsync(tag, token: token))
        {
            await ReadAsync("quic");
            await using var tunnel = new CircuitTunnel(circuit, null);
            var transport = MsQuicBridgeTransport.Create(own, peer, tunnel.Local);
            transport.Connect(tunnel.Local, 0);
            await transport.WaitConnectedAsync(token);
            double connected = opening.Elapsed.TotalMilliseconds;
            await using var connection = QuicConnection.FromTransport(transport);
            await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, token);
            using var enough = CancellationTokenSource.CreateLinkedTokenSource(token);
            var writing = Task.Run(async () =>
            {
                byte[] block = RandomNumberGenerator.GetBytes(256 * 1024);
                try { while (true) await stream.WriteAsync(block, enough.Token); }
                catch (Exception e) when (e is OperationCanceledException or IOException or System.Net.Quic.QuicException) { }
            });
            await Task.Delay(8000, token);
            connection.TryGetTelemetry(out var telemetry);
            double rate = BitConverter.ToDouble(await ReadAsync("rate"));
            Console.WriteLine($"RESULT {rate:0.0} Mbit/s, connected in {connected:0} ms, QUIC RTT under load {telemetry.RttMs:0} ms, {circuit.Transport}, dropped before sending {circuit.Dropped}");
            await enough.CancelAsync();
            Publish("done", [1]);
            await writing;
        }

        void Publish(string name, byte[] data)
        {
            File.WriteAllBytes(Path.Combine(folder, name + ".tmp"), data);
            File.Move(Path.Combine(folder, name + ".tmp"), Path.Combine(folder, name));
        }

        async Task<byte[]> ReadAsync(string name)
        {
            string path = Path.Combine(folder, name);
            while (!File.Exists(path)) await Task.Delay(20, token);
            return await File.ReadAllBytesAsync(path, token);
        }
    }
}
