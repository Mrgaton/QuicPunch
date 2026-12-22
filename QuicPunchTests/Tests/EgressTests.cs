using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using QuicPunch;
using QuicPunch.Helpers;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

// Solo Tor: ninguna petición puede salir directamente. No toca ninguna red externa.
internal static class EgressTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var owner = new object();
        try
        {
            Check(SecureNetwork.DirectDatagramsAllowed, "Without restrictions NTP may use UDP");

            SecureNetwork.SetEgress(owner, () => 0);
            Check(!SecureNetwork.DirectDatagramsAllowed, "A restricted node forbids direct UDP such as NTP");
            using (var client = new HttpClient(SecureNetwork.CreateHandler()))
            {
                string error = "";
                try { using var response = await client.GetAsync("https://192.0.2.1/", deadline.Token); }
                catch (HttpRequestException ex) { error = ex.ToString(); }
                Check(error.Contains("Tor todavía no está listo"), "Requests fail closed until Tor is ready");
            }

            await using var socks = new FakeSocks();
            SecureNetwork.SetEgress(owner, () => socks.Port);
            using (var client = new HttpClient(SecureNetwork.CreateHandler()) { Timeout = TimeSpan.FromSeconds(10) })
            {
                try { using var response = await client.GetAsync("https://192.0.2.1:8443/", deadline.Token); }
                catch (HttpRequestException) { }
                Check(socks.Targets.Contains("192.0.2.1:8443"), "HTTPS requests connect through the Tor SOCKS port");
            }

            // La resolución de nombres es la otra fuga posible: DoH también debe ir por el proxy.
            socks.Targets.Clear();
            try { await SecureNetwork.ResolveAsync("example.com", deadline.Token); }
            catch (SocketException) { }
            Check(socks.Targets.Contains("1.1.1.1:443"), "Name resolution goes through the Tor SOCKS port");

            socks.Targets.Clear();
            using (var client = new HttpClient(SecureNetwork.CreateHandler()) { Timeout = TimeSpan.FromSeconds(10) })
            {
                try { await PreciseTime.SyncWithHttpsAsync(); }
                catch (HttpRequestException) { }
                Check(socks.Targets.Count > 0, "The HTTPS time fallback also uses Tor");
            }
        }
        finally { SecureNetwork.SetEgress(owner, null); }
        Check(SecureNetwork.DirectDatagramsAllowed, "Removing the restriction restores direct traffic");

        await TestNodeAsync();
    }

    private static async Task TestNodeAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "qp-egress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using (var node = new QP(appDataPath: root) { WanEnabled = false, EnableUpnp = false })
            {
                Check(!SecureNetwork.DirectDatagramsAllowed, "Disabling WAN restricts the whole application");
                node.WanEnabled = true;
                Check(SecureNetwork.DirectDatagramsAllowed, "Enabling WAN lifts the restriction");
                node.WanEnabled = false;
            }
            Check(SecureNetwork.DirectDatagramsAllowed, "A disposed node stops restricting");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Acepta la negociación SOCKS5, anota el destino pedido y cierra.
    private sealed class FakeSocks : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        public ConcurrentBag<string> Targets { get; } = [];
        public int Port { get; }

        public FakeSocks()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
            catch (OperationCanceledException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var greeting = new byte[3];
                    await stream.ReadExactlyAsync(greeting, _stop.Token);
                    await stream.WriteAsync(new byte[] { 5, 0 }, _stop.Token);
                    var head = new byte[5];
                    await stream.ReadExactlyAsync(head, _stop.Token);
                    var rest = new byte[head[4] + 2];
                    await stream.ReadExactlyAsync(rest, _stop.Token);
                    Targets.Add(Encoding.ASCII.GetString(rest, 0, head[4]) + ":" + BinaryPrimitives.ReadUInt16BigEndian(rest.AsSpan(head[4])));
                    await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop;
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
