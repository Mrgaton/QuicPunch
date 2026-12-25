// Abuso: topes por origen, caudal, billetes ajenos, datos mal formados y lo que las estadísticas no deben revelar.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using QuicNet.Relay;
using QuicPunchTests.Fixtures;

namespace QuicPunchTests.Tests;

internal static class RelayLimitTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        Addresses();
        Sharing();
        await Task.WhenAll(AccessAsync(token), QuotasAsync(token), RateAsync(token), AbuseAsync(token), StatisticsAsync(token));
    }

    private static void Addresses()
    {
        var limiter = new AddressLimiter(2, 10);
        var one = IPAddress.Parse("198.51.100.1");
        Check(limiter.TryTake(one, 0) && limiter.TryTake(IPAddress.Parse("::ffff:198.51.100.1"), 0) && !limiter.TryTake(one, 0), "An address has a maximum, however it is written");
        int network = Enumerable.Range(2, 100).Count(i => limiter.TryTake(IPAddress.Parse($"198.51.100.{i}"), 0));
        Check(network == 6 && limiter.TryTake(IPAddress.Parse("198.51.101.1"), 0), "Changing address inside the same IPv4 network does not avoid it");
        var six = new AddressLimiter(2);
        Check(six.TryTake(IPAddress.Parse("2001:db8:1:1::1")) && six.TryTake(IPAddress.Parse("2001:db8:1:1::2")) && !six.TryTake(IPAddress.Parse("2001:db8:1:1::3")), "All of an IPv6 /64 counts as one address");
        Check(Enumerable.Range(2, 100).Count(i => six.TryTake(IPAddress.Parse($"2001:db8:1:{i:x}::1"))) == 6, "An IPv6 /48 also has a maximum");
        var rate = new AddressLimiter(100, 10);
        int taken = 0;
        for (int i = 0; i < 50; i++) if (rate.TryTake(one, 0)) { taken++; rate.Release(one); }
        Check(taken == 10 && rate.TryTake(one, 6_100) && !rate.TryTake(one, 6_100), "Attempts per minute are limited and recover gradually");
        var bounded = new AddressLimiter(1, 10, tracked: 1000);
        for (int i = 0; i < 20_000; i++) { var address = new IPAddress(BitConverter.GetBytes(i * 7919)); if (bounded.TryTake(address, i * 10)) bounded.Release(address); }
        Check(bounded.Tracked <= 1001, "Many different addresses do not exhaust the memory");
    }

    private static void Sharing()
    {
        double[] shares = CircuitTable.Share([100_000, 5_000_000, 5_000_000, 200_000], 3_300_000);
        Check(shares is [100_000, 1_500_000, 1_500_000, 200_000], "Light circuits get what they ask for and the rest is split evenly");
    }

    private static async Task<RelayReason?> RefusedAsync(Task task)
    {
        try { await task; return null; }
        catch (RelayRejectedException e) { return e.Reason; }
    }

    private static async Task AccessAsync(CancellationToken token)
    {
        await using var lab = await RelayLab.StartAsync(new() { AdminPort = 0, AccessKey = "solo amigos" });
        Check(await RefusedAsync(lab.ConnectAsync(token)) == RelayReason.AccessKey, "A private relay refuses those without the key");
        await using var friend = await lab.ConnectAsync(token, options: new() { AccessKey = "solo amigos" });
        Check(friend.Welcome.MaxListening > 0, "A private relay admits those with the key");
        await lab.Server.StopAsync();
        await friend.Closed.WaitAsync(TimeSpan.FromSeconds(5), token);
        Check(friend.Draining, "The relay warns before stopping");
    }

    private static async Task QuotasAsync(CancellationToken token)
    {
        await using var lab = await RelayLab.StartAsync(new() { AdminPort = 0, Limits = new() { CircuitsPerAddress = 4, CallsPerTagPerMinute = 3 } });
        await using var a = await lab.ConnectAsync(token);
        await using var b = await lab.ConnectAsync(token);
        // Los dos extremos salen de esta misma dirección, así que cada circuito cuenta dos veces.
        var first = await RelayLab.JoinAsync(a, b, token);
        var second = await RelayLab.JoinAsync(a, b, token);
        RelayReason? third = await RefusedAsync(RelayLab.JoinAsync(a, b, token));
        Check(third == RelayReason.Full, "Circuits per address are limited");
        await first.Caller.DisposeAsync();
        await first.Callee.DisposeAsync();
        await Task.Delay(700, token);
        var again = await RelayLab.JoinAsync(a, b, token);
        Check(true, "Finishing a circuit frees its place");
        foreach (var circuit in new[] { second.Caller, second.Callee, again.Caller, again.Callee }) await circuit.DisposeAsync();

        byte[] tag = RandomNumberGenerator.GetBytes(16);
        await b.ListenAsync([tag], token);
        await Task.Delay(100, token);
        var reasons = new List<RelayReason?>();
        for (int i = 0; i < 4; i++)
        {
            var calling = a.CallAsync(tag, token: token);
            if (i < 3) await (await b.ReceiveCallAsync(token)).DeclineAsync(token);
            reasons.Add(await RefusedAsync(calling));
        }
        Check(reasons is [RelayReason.Declined, RelayReason.Declined, RelayReason.Declined, RelayReason.Quota], "Nobody can be called without limit");
    }

    private static async Task RateAsync(CancellationToken token)
    {
        async Task<double> MeasureAsync(RelayLimits limits)
        {
            await using var lab = await RelayLab.StartAsync(new() { AdminPort = 0, Limits = limits });
            await using var a = await lab.ConnectAsync(token);
            await using var b = await lab.ConnectAsync(token);
            var (from, to) = await RelayLab.JoinAsync(a, b, token);
            await using (from) await using (to)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var sending = Task.Run(async () => { byte[] packet = new byte[1200]; while (!stop.IsCancellationRequested) { for (int i = 0; i < 40; i++) from.Send(packet); await Task.Delay(5); } });
                byte[] buffer = new byte[RelayChannel.MaxMessage];
                var clock = Stopwatch.StartNew();
                long received = 0;
                TimeSpan started = TimeSpan.FromSeconds(1.5), ended = TimeSpan.FromSeconds(5.5);
                while (clock.Elapsed < ended)
                {
                    int length = await to.ReceiveBatchAsync(buffer, token);
                    if (clock.Elapsed > started) received += length;
                }
                await stop.CancelAsync();
                await sending;
                return received * 8 / 1e6 / (ended - started).TotalSeconds;
            }
        }
        double[] rates = await Task.WhenAll(MeasureAsync(new() { CircuitMbps = 8 }), MeasureAsync(new() { CircuitMbps = 40, BurstMegabytes = 1, SustainedMbps = 2 }),
            MeasureAsync(new() { CircuitMbps = 0, SustainedMbps = 0, TotalMbps = 6 }), MeasureAsync(new() { CircuitMbps = 40, MonthlyGigabytes = 0.0005 }));
        Console.WriteLine("Mbit/s: " + string.Join(", ", rates.Select(rate => rate.ToString("0.00"))));
        Check(rates[0] is > 6.5 and < 8.8, "A circuit is limited to its rate");
        Check(rates[1] is > 1.5 and < 2.6, "A long transfer drops to the sustained rate");
        Check(rates[2] is > 4 and < 6.8, "The whole relay respects its total rate");
        Check(rates[3] < 0.4, "Past the monthly limit only a minimum remains");
    }

    private static async Task AbuseAsync(CancellationToken token)
    {
        await using var lab = await RelayLab.StartAsync(new() { AdminPort = 0, Limits = new() { ChannelsPerAddress = 60, NewChannelsPerMinute = 200 } });
        var root = new UriBuilder(lab.Endpoint().Address) { Scheme = "wss" }.Uri;
        async Task<bool> ClosedAsync(params byte[][] messages)
        {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri(root, "ws"), lab.Http(), token);
            try
            {
                foreach (byte[] message in messages) await socket.SendAsync(message, WebSocketMessageType.Binary, true, token);
                while (true)
                {
                    var result = await socket.ReceiveAsync(new byte[16 * 1024], token).WaitAsync(TimeSpan.FromSeconds(12), token);
                    if (result.MessageType == WebSocketMessageType.Close) return true;
                }
            }
            catch (Exception e) when (e is WebSocketException or IOException) { return true; }
            catch (TimeoutException) { return false; }
        }
        byte[] random = RandomNumberGenerator.GetBytes(3000);
        var results = await Task.WhenAll(ClosedAsync(RandomNumberGenerator.GetBytes(32)), ClosedAsync(random), ClosedAsync([1], random), ClosedAsync(new byte[500]), ClosedAsync(new byte[16 * 1024 - 1]), ClosedAsync(new byte[40 * 1024]));
        Check(results.All(closed => closed), "Made-up tickets, noise and oversized messages close the connection");
        Check(await ClosedAsync(), "A connection that says nothing is closed after ten seconds");

        using (var page = new ClientWebSocket())
        {
            page.Options.SetRequestHeader("Origin", "https://example.org");
            bool refused = false;
            try { await page.ConnectAsync(new Uri(root, "ws"), lab.Http(), token); }
            catch (WebSocketException) { refused = page.HttpStatusCode is HttpStatusCode.Forbidden or 0; }
            Check(refused, "A web page cannot use its visitors as clients");
        }

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = new() { RemoteCertificateValidationCallback = static (_, _, _, _) => true } });
        async Task<int> StatusAsync(HttpMethod method, string path, byte[]? body = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(lab.Endpoint().Address, path)) { Content = body == null ? null : new ByteArrayContent(body) };
            using var response = await http.SendAsync(request, token);
            return (int)response.StatusCode;
        }
        string session = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        Check(await StatusAsync(HttpMethod.Get, "") == 200 && await StatusAsync(HttpMethod.Get, "ws") == 404 && await StatusAsync(HttpMethod.Get, "admin") == 404 && await StatusAsync(HttpMethod.Get, "metrics") == 404 && await StatusAsync(HttpMethod.Get, "status") == 404,
            "Visitors only see the home page; statistics are not public");
        Check(await StatusAsync(HttpMethod.Post, "u/short/0", [1]) == 404 && await StatusAsync(HttpMethod.Post, $"u/{session}/-1", [1]) == 404 && await StatusAsync(HttpMethod.Post, $"u/{session}/7", [1]) == 410, "Invalid sessions are refused");
        Check(await StatusAsync(HttpMethod.Post, $"u/{session}/0", new byte[100_000]) == 413, "An oversized batch is refused");
        byte[] ask = [0, 1, 0]; // Un mensaje de un byte: pide las claves.
        Check(await StatusAsync(HttpMethod.Post, $"u/{session}/0", ask) == 200 && await StatusAsync(HttpMethod.Post, $"u/{session}/0", ask) == 200 && await StatusAsync(HttpMethod.Post, $"u/{session}/5", ask) == 400, "A repeated batch is accepted once; a missing one is an error");
        byte[] one = await http.GetByteArrayAsync(new Uri(lab.Endpoint().Address, $"d/{session}/0"), token), two = await http.GetByteArrayAsync(new Uri(lab.Endpoint().Address, $"d/{session}/0"), token);
        Check(one.Length == RelayIdentity.PublicBytes + 2 && one.AsSpan().SequenceEqual(two), "A response lost on the way can be requested again");

        // Un vecino que agota su cupo de conexiones no debe impedir que se sirva a quien ya está dentro.
        await using var inside = await lab.ConnectAsync(token);
        var flood = new List<ClientWebSocket>();
        int refusals = 0;
        for (int i = 0; i < 80; i++)
        {
            var socket = new ClientWebSocket();
            flood.Add(socket);
            try { await socket.ConnectAsync(new Uri(root, "ws"), lab.Http(), token); }
            catch (WebSocketException) { refusals++; }
        }
        Check(refusals >= 20 && await RefusedAsync(inside.CallAsync(RandomNumberGenerator.GetBytes(16), token: token)) == RelayReason.NotFound, $"An address cannot open connections without limit ({refusals} of 80 refused) and those inside keep working");
        flood.ForEach(socket => socket.Dispose());
    }

    private static async Task StatisticsAsync(CancellationToken token)
    {
        string folder = Directory.CreateTempSubdirectory("quicnet-relay-test-").FullName;
        int admin;
        using (var reservation = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { reservation.Start(); admin = ((IPEndPoint)reservation.LocalEndpoint).Port; }
        try
        {
            await using (var lab = await RelayLab.StartAsync(new() { AdminPort = admin, DataDirectory = folder }))
            {
                await using var a = await lab.ConnectAsync(token);
                await using var b = await lab.ConnectAsync(token);
                var (from, to) = await RelayLab.JoinAsync(a, b, token);
                await using (from) await using (to)
                {
                    from.Send(new byte[1000]);
                    await to.ReceiveBatchAsync(new byte[RelayChannel.MaxMessage], token);
                    await Task.Delay(100, token);
                    using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new($"http://127.0.0.1:{admin}/") };
                    string status = await http.GetStringAsync("status", token), metrics = await http.GetStringAsync("metrics", token);
                    Check(status.Contains("\"circuits\": 1") && status.Contains("\"controls\": 2") && metrics.Contains("quicnet_relay_relayed_bytes_total 1002\n") && metrics.Contains("quicnet_relay_channels_total{transport=\"websocket\"} 4"), "Statistics count devices, circuits and traffic");
                    Check(!(status + metrics).Contains("127.0.0.1") && !(status + metrics).Contains("::1"), "Statistics reveal no addresses");
                    using var foreign = new HttpRequestMessage(HttpMethod.Get, "status") { Headers = { Host = "attacker.example" } };
                    using var response = await http.SendAsync(foreign, token);
                    Check(response.StatusCode == HttpStatusCode.Forbidden, "A web page cannot read the statistics through another name");
                }
            }
            var restored = new RelayStatistics(Path.Combine(folder, "traffic.json"));
            Check(restored.MonthBytes == 1002, "The month's traffic survives a restart");
            restored.Save(DateTime.UtcNow.AddMonths(1));
            Check(restored.MonthBytes == 0, "The count starts again each month");
        }
        finally { Directory.Delete(folder, true); }
    }
}
