using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Diagnostics;
using System.Threading.Channels;
using System.Globalization;
using QuicPunch.Helpers;
using QuicNet.Protocols;
using Q = QuicPunch.QuicConnection;

using QuicPunch.Multiplexer;

namespace QuicPunchTests.Tests;

public static class QuicPerformanceTests
{
    public static Task RunAsync(string[] args) => RunCoreAsync(args, QuicCongestionAlgorithm.Bbr, multiplexed: true);
    public static Task RunBaselineAsync(string[] args) => RunCoreAsync(args, QuicCongestionAlgorithm.Cubic, multiplexed: false);
    public static Task RunCubicAsync(string[] args) => RunCoreAsync(args, QuicCongestionAlgorithm.Cubic, multiplexed: true);

    private static async Task RunCoreAsync(string[] args, QuicCongestionAlgorithm algorithm, bool multiplexed)
    {
        int rttMs = ReadOption(args, "--rtt-ms=", 80, 1000);
        int lossEvery = ReadOption(args, "--loss-every=", 500, 1_000_000);
        Console.WriteLine($"MsQuic native tuning supported: {MsQuicTuner.IsSupported}");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=perf-audit", key, HashAlgorithmName.SHA256);
        using var cert0 = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var cert = X509CertificateLoader.LoadPkcs12(cert0.Export(X509ContentType.Pfx), null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
        Console.WriteLine($"CASE algorithm={algorithm} multiplexed={multiplexed} loss_every={lossEvery} configured_rtt_ms={rttMs} path=loopback-proxy");
        MsQuicTuner.EnsureOptimalConfiguration(minMtu: 1248, congestionAlgorithm: algorithm);
        using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clientRequest = new CertificateRequest("CN=perf-audit-client", clientKey, HashAlgorithmName.SHA256);
        using var clientCert = clientRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        reservation.Dispose();
        using var serverDevice = PqIdentity.Ephemeral();
        using var clientDevice = PqIdentity.Ephemeral();
        await using var serverTransport = QuicPunch.MsQuicBridgeTransport.Create(serverDevice, clientDevice.Pin);
        serverTransport.Listen(port);
        await using var proxy = new DelayProxy(new IPEndPoint(IPAddress.Loopback, port), TimeSpan.FromMilliseconds(rttMs / 2.0), lossEvery);
        await using var clientTransport = QuicPunch.MsQuicBridgeTransport.Create(clientDevice, serverDevice.Pin, proxy.EndPoint);
        clientTransport.Connect(proxy.EndPoint, 0);
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Task.WhenAll(serverTransport.WaitConnectedAsync(setup.Token), clientTransport.WaitConnectedAsync(setup.Token));
        await using var client = Q.FromTransport(clientTransport);
        await using var server = Q.FromTransport(serverTransport);
        Console.WriteLine($"Server {Snapshot(server)}");
        Console.WriteLine($"Client {Snapshot(client)}");
        using (var serverHandler = new SpeedTestHandler())
        using (var clientHandler = new SpeedTestHandler())
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(100)))
        {
            var sp = new QuicPunch.PeerInfo { Name = "Audit server" }.SetCertificateHash(QuicPunch.Helpers.Sha3Crypto.Hash256(cert.GetPublicKey()));
            var cp = new QuicPunch.PeerInfo { Name = "Audit client" }.SetCertificateHash(QuicPunch.Helpers.Sha3Crypto.Hash256(clientCert.GetPublicKey()));
            var cw = client;
            var swrap = server;
            await using var serverMux = multiplexed ? new QuicPeerMultiplexer(swrap, cp, true, id => id == serverHandler.ProtocolId ? serverHandler : null, _ => true) : null;
            await using var clientMux = multiplexed ? new QuicPeerMultiplexer(cw, sp, false, id => id == clientHandler.ProtocolId ? clientHandler : null, _ => true) : null;
            if (multiplexed) await Task.WhenAll(serverMux!.StartAsync(), clientMux!.StartAsync());
            var incoming = multiplexed ? Task.CompletedTask : Task.Run(async () => { var st = await swrap.AcceptInboundStreamAsync(stop.Token); await serverHandler.HandleAsync(swrap, st, cp, stop.Token); });
            var sessionConnection = multiplexed ? await clientMux!.OpenVirtualSessionAsync(clientHandler.ProtocolId, stop.Token) : cw;
            var os = await sessionConnection.OpenOutboundStreamAsync(QuicPunch.QuicStreamType.Bidirectional, stop.Token);
            var outgoing = clientHandler.HandleAsync(sessionConnection, os, sp, stop.Token);
            var done = new TaskCompletionSource<SpeedTestHandler.SummaryPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            clientHandler.OnCompleted += (_, r) => done.TrySetResult(r);
            clientHandler.OnError += (_, e) => done.TrySetException(new Exception(e));
            using var process = Process.GetCurrentProcess();
            var startCpu = process.TotalProcessorTime;
            long startedAt = Stopwatch.GetTimestamp();
            await clientHandler.StartTestAsync(sp, SpeedTestHandler.TestMode.Both, 10, stop.Token);
            var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(85));
            Console.WriteLine(FormattableString.Invariant($"SPEEDTEST up_Mbps={result.UploadMbps:F2} down_Mbps={result.DownloadMbps:F2} baseline_rtt_ms={result.Baseline?.RttAverageMs:F2} loaded_rtt_ms={result.Quality?.RttAverageMs:F2} loaded_p95_ms={result.Quality?.RttP95Ms:F2} loaded_samples={result.Quality?.Received} wall_ms={Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} process_cpu_ms={(process.TotalProcessorTime - startCpu).TotalMilliseconds:F0}"));
            stop.Cancel();
            await Task.WhenAll(incoming, outgoing);
        }
        Console.WriteLine($"PROXY up_packets={proxy.UpPackets} down_packets={proxy.DownPackets} up_dropped={proxy.UpDropped} down_dropped={proxy.DownDropped} queue_overflow={proxy.Overflow}");
        if (proxy.Overflow != 0)
            throw new InvalidOperationException("The delay proxy overflowed. Exclude this result from comparisons.");
    }

    private static int ReadOption(string[] args, string prefix, int fallback, int max)
    {
        string? arg = args.SingleOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
        if (arg == null) return fallback;
        if (!int.TryParse(arg.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value > max)
            throw new ArgumentException($"{prefix} expects an integer between 0 and {max}.");
        return value;
    }

    // Control case: identical prepared flow-control windows, pacing and datagrams,
    // with CUBIC selected on the configuration BEFORE either endpoint starts.
    static string Snapshot(Q connection) => connection.TryGetTelemetry(out var t)
        ? $"cc={t.CongestionAlgorithm} rtt={t.RttMs:F1} mtu={t.PathMtu} tls={t.NegotiatedTlsGroupName}"
        : "telemetry unavailable";

    sealed class DelayProxy : IAsyncDisposable
    {
        readonly UdpClient front = new(new IPEndPoint(IPAddress.Loopback, 0)), back = new(new IPEndPoint(IPAddress.Loopback, 0));
        readonly CancellationTokenSource stop = new();
        readonly Task[] tasks;
        IPEndPoint? client;
        public long UpPackets, DownPackets, UpDropped, DownDropped, Overflow;
        public IPEndPoint EndPoint => (IPEndPoint)front.Client.LocalEndPoint!;
        public DelayProxy(IPEndPoint server, TimeSpan delay, int lossEvery)
        {
            back.Connect(server);
            long delayTicks = (long)(delay.TotalSeconds * Stopwatch.Frequency);
            var options = new BoundedChannelOptions(16_384) { SingleReader = true, SingleWriter = true };
            var up = Channel.CreateBounded<(byte[] Bytes, long Due)>(options);
            var down = Channel.CreateBounded<(byte[] Bytes, long Due)>(options);
            tasks = [Read(front, up.Writer, true), Read(back, down.Writer, false), Write(up.Reader, back, false), Write(down.Reader, front, true)];
            async Task Read(UdpClient socket, ChannelWriter<(byte[], long)> queue, bool fromClient)
            {
                int packetCount = 0;
                try
                {
                    while (true)
                    {
                        UdpReceiveResult packet;
                        try { packet = await socket.ReceiveAsync(stop.Token); }
                        // Windows reports ICMP port-unreachable as ConnectionReset when
                        // the QUIC endpoint closes before this UDP delay proxy.
                        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
                        { stop.Token.ThrowIfCancellationRequested(); continue; }
                        if (fromClient) Interlocked.Increment(ref UpPackets); else Interlocked.Increment(ref DownPackets);
                        if (lossEvery > 0 && ++packetCount % lossEvery == 0)
                        {
                            if (fromClient) Interlocked.Increment(ref UpDropped); else Interlocked.Increment(ref DownDropped);
                            continue;
                        }
                        if (fromClient) Volatile.Write(ref client, packet.RemoteEndPoint);
                        if (!queue.TryWrite((packet.Buffer, Stopwatch.GetTimestamp() + delayTicks)))
                            Interlocked.Increment(ref Overflow);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                finally { queue.TryComplete(); }
            }
            async Task Write(ChannelReader<(byte[] Bytes, long Due)> queue, UdpClient socket, bool toClient)
            {
                try
                {
                    await foreach (var packet in queue.ReadAllAsync(stop.Token))
                    {
                        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), packet.Due);
                        if (remaining > TimeSpan.Zero) await Task.Delay(remaining, stop.Token);
                        if (!toClient) await socket.SendAsync(packet.Bytes, stop.Token);
                        else if (Volatile.Read(ref client) is { } endpoint)
                            await socket.SendAsync(packet.Bytes, endpoint, stop.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException e) when (stop.IsCancellationRequested && e.SocketErrorCode == SocketError.ConnectionReset) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            front.Dispose();
            back.Dispose();
            try { await Task.WhenAll(tasks); }
            finally { stop.Dispose(); }
        }
    }

}
