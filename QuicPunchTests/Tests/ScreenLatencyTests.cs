// Delay and cuts of a shared screen from capture to presentation, over real QUIC and simulated networks.
// The encoder and the decoder are models, so the result only depends on the transport and on the control of its queues.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using QuicNet.Protocols;
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Audio;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;
using QuicPunchTests.Fixtures;

namespace QuicPunchTests.Tests;

internal static class ScreenLatencyTests
{
    private const int Fps = 60, Bitrate = 12_000_000;

    /// <param name="Capacity">Megabits per second of the link at each second of the test; zero does not limit it.</param>
    private sealed record Network(string Name, double RttMs, double JitterMs, double Loss, Func<double, double> Capacity, int QueueMs = 300);
    private sealed record Result(string Network, string Mode, double P50, double P95, double P99, double FrozenPercent, int Freezes,
        double Shown, int Keys, double Mbps);

    private static readonly Network[] Networks =
    [
        new("lan", 1, 0, 0, _ => 0),
        new("wifi", 24, 12, 0.01, _ => 60),
        new("narrow", 40, 2, 0, _ => 6),
        new("far", 180, 4, 0.005, _ => 40),
        new("drop", 40, 2, 0, second => second is >= 4 and < 9 ? 4 : 30),
    ];

    private static bool Trace;

    internal static async Task RunAsync()
    {
        var narrow = await MeasureAsync(Networks.Single(network => network.Name == "narrow"), control: true, seconds: 7);
        var wifi = await MeasureAsync(Networks.Single(network => network.Name == "wifi"), control: false, seconds: 5);
        Print(narrow); Print(wifi);
        // Half of the requested rate fits in the narrow network. Without control of its queue almost nothing was seen.
        if (narrow.Shown < 95 || narrow.P50 > 130 || narrow.FrozenPercent > 15) throw new Exception($"A narrow connection delays or cuts the picture: {narrow}");
        if (wifi.Shown < 95 || wifi.P50 > 130 || wifi.FrozenPercent > 10) throw new Exception($"A few losses delay or cut the picture: {wifi}");
        Console.WriteLine("PASS shared screen over a narrow connection and over one with losses and jitter.");
    }

    internal static async Task RunBenchmarkAsync(string[] args)
    {
        Trace = args.Contains("--trace");
        string? only = args.FirstOrDefault(value => value.StartsWith("--network=", StringComparison.Ordinal))?[10..];
        double seconds = double.Parse(args.FirstOrDefault(value => value.StartsWith("--seconds=", StringComparison.Ordinal))?[10..] ?? "14", CultureInfo.InvariantCulture);
        Console.WriteLine("network  mode      p50    p95    p99  frozen  cuts  shown  keys   Mbps");
        foreach (var network in Networks.Where(value => only == null || value.Name == only))
            foreach (bool control in new[] { false, true })
                Print(await MeasureAsync(network, control, seconds));
    }

    /// <summary>Encodes the real main monitor, in memory only, while the rate changes several times.</summary>
    internal static async Task RunCaptureBenchmarkAsync(string[] args)
    {
        string encoder = args.Contains("--mf") ? "h264_mf" : "h264_nvenc";
        var display = ScreenCaptureInventory.Displays().OrderByDescending(value => value.Primary).First();
        int index = ScreenCaptureInventory.DxgiOutputIndex(display) ?? throw new Exception("This monitor has no DXGI output.");
        var options = new ScreenEncoderOptions { Encoder = encoder, Codec = "h264", Width = 1920, Height = 1080, Fps = 60, Bitrate = 12_000_000 };
        var (width, height) = WindowsScreenReader.Fit(display.Width, display.Height, options);
        bool ready = true;
        var reader = new WindowsScreenReader(options, [new(index, display.X, display.Y, display.Width, display.Height)], width, height, 1, ready: () => ready);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var times = new List<double>(); var encode = new List<double>();
        int keys = 0, changes = 0;
        long bytes = 0;
        var clock = Stopwatch.StartNew();
        try
        {
            await reader.ReadAsync(frame =>
            {
                times.Add(clock.Elapsed.TotalMilliseconds);
                encode.Add((frame.Timings!.Value.ComposeUs + frame.Timings.Value.EncodeUs) / 1000.0);
                bytes += frame.Data.Length;
                if (frame.KeyFrame) ++keys;
                if (times.Count % 60 == 0) reader.SetRate(++changes % 2 == 0 ? 12_000_000 : 5_000_000, 60, changes % 2 == 0 ? 100 : 40);
                if (times.Count == 200) { ready = false; _ = Task.Delay(100).ContinueWith(_ => ready = true); }
                return Task.CompletedTask;
            }, stop.Token);
        }
        catch (OperationCanceledException) { }
        double[] gaps = times.Zip(times.Skip(1), (a, b) => b - a).Order().ToArray();
        encode.Sort();
        Console.WriteLine(FormattableString.Invariant($"capture {display.Width}x{display.Height}@{display.RefreshRate}: {times.Count / clock.Elapsed.TotalSeconds:F1} FPS, interval p5 {gaps[gaps.Length / 20]:F1} p50 {gaps[gaps.Length / 2]:F1} p95 {gaps[gaps.Length * 95 / 100]:F1} max {gaps[^1]:F1} ms; GPU p50 {encode[encode.Count / 2]:F1} p95 {encode[encode.Count * 95 / 100]:F1} ms; {bytes * 8 / clock.Elapsed.TotalSeconds / 1e6:F2} Mbps; {changes} rate changes, {keys} key frames"));
        if (keys != 1) throw new Exception("A rate change restarted the encoder with a key frame.");
    }

    private static void Print(Result r) => Console.WriteLine(FormattableString.Invariant(
        $"{r.Network,-8} {r.Mode,-7} {r.P50,5:F0}  {r.P95,5:F0}  {r.P99,5:F0}  {r.FrozenPercent,5:F1}%  {r.Freezes,4}  {r.Shown,4:F0}%  {r.Keys,4}  {r.Mbps,5:F1}"));

    private static async Task<Result> MeasureAsync(Network network, bool control, double seconds)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(QuicPunchConnection).TypeHandle);
        if (!VoiceCallHandler.ActiveCalls.IsEmpty) throw new Exception("This test needs isolated call state.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 40));
        DelayProxy? proxy = null;
        await using var pair = await NativeBridgePair.CreateAsync(deadline.Token,
            server => (proxy = new(server, TimeSpan.FromMilliseconds(network.RttMs / 2), lossRatio: network.Loss)
                { JitterMs = network.JitterMs, UpQueueMs = network.QueueMs }).EndPoint);
        await using var relay = proxy!;
        using var viewerIdentity = PqIdentity.Ephemeral(); using var senderIdentity = PqIdentity.Ephemeral();
        using var node = new QuicPunch.QuicPunch(deadline.Token) { PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
        using var viewer = new VoiceCallHandler(node, new NullAudioBackend());
        using var sender = new VoiceCallHandler(node, new NullAudioBackend());
        var viewerPeer = new PeerInfo { Name = "Viewer" }.SetCertificateHash(viewerIdentity.Pin.ToArray());
        var senderPeer = new PeerInfo { Name = "Sender" }.SetCertificateHash(senderIdentity.Pin.ToArray());
        await using var viewerMux = new QuicPeerMultiplexer(pair.Server, senderPeer, true, id => id == viewer.ProtocolId ? viewer : null, _ => true);
        await using var senderMux = new QuicPeerMultiplexer(pair.Client, viewerPeer, false, id => id == sender.ProtocolId ? sender : null, _ => true);
        await viewerMux.StartAsync(); await senderMux.StartAsync();
        var connection = await senderMux.OpenVirtualSessionAsync(sender.ProtocolId);
        var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        _ = Task.Run(() => sender.HandleAsync(connection, stream, viewerPeer, stop.Token));
        await Until(() => VoiceCallHandler.ActiveCalls.ContainsKey(viewerPeer.Id) && VoiceCallHandler.ActiveCalls.ContainsKey(senderPeer.Id));
        var outgoing = VoiceCallHandler.ActiveCalls[viewerPeer.Id];
        var incoming = VoiceCallHandler.ActiveCalls[senderPeer.Id];
        incoming.IsScreenShareAllowed = false; // Only one direction is measured.
        incoming.IsOutboundMuted = true;
        await VoiceCallHandler.SetLocalScreenCodecCapabilitiesAsync(2, 2, 2);
        await Until(() => outgoing.Network.redundancySupported && outgoing.RemoteScreenControlVersion >= 2);

        int frames = (int)(seconds * Fps);
        var sentAt = new long[frames];
        var arrivedAt = new long[frames];
        var sizes = new int[frames];
        int keys = 0;
        var trace = new List<string>();
        viewer.OnScreenFrameReceived += (_, _, data) => arrivedAt[BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(1))] = Stopwatch.GetTimestamp();
        Volatile.Write(ref relay.UpBitsPerSecond, network.Capacity(0) * 1e6);
        await Task.Delay(500);
        relay.LossEnabled = network.Loss > 0;
        await VoiceCallHandler.StartScreenShareAsync(1920, 1080, 1, Fps);

        await Task.Factory.StartNew(() =>
        {
            using var clock = new PreciseWait();
            var random = new Random(8);
            var flow = new VoiceCallHandler.ScreenFlow(Bitrate, Fps, 100, () => [outgoing], () => control);
            long waiting = outgoing.ScreenTransport.awaitingKey, drops = outgoing.ScreenTransport.capacityDrops, expired = outgoing.ScreenTransport.expired;
            long started = Stopwatch.GetTimestamp(), lastKey = 0;
            double nextFrame = 0;
            bool key = true;
            for (int i = 0; i < frames; i++)
            {
                double at = i * 1000.0 / Fps;
                if (Trace && i % 30 == 0)
                {
                    var state = outgoing.VideoRecipient;
                    trace.Add(FormattableString.Invariant($"  {at / 1000:F1}s {flow.Rate} queue {state.QueueMs:F0} route {state.RttMs:F0} parity {outgoing.VideoParity} {outgoing.Network.videoPause} loss {outgoing.Network.lossPercent:F2}% rebuilt {incoming.ScreenTransport.rebuilt} unacked {outgoing.ScreenTransport.inFlight} lost {state.Lost}"));
                }
                double remaining = at - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (remaining > 0) clock.Wait(stop.Token.WaitHandle, remaining);
                Volatile.Write(ref relay.UpBitsPerSecond, network.Capacity(at / 1000) * 1e6);
                // The display still changes at its own rate when the encoder is asked for fewer frames.
                if (at + 1 < nextFrame || !flow.Ready()) continue;
                var rate = flow.Rate;
                nextFrame = Math.Max(nextFrame, at) + 1000.0 / rate.Fps;
                double average = rate.Bitrate / 8.0 / Fps;
                // Motion varies, and every few seconds the whole picture changes and fills the encoder's buffer.
                double size = key || i % 240 == 200 ? rate.Bitrate / 8.0 * rate.BufferMs / 1000 : average * (0.5 + random.NextDouble());
                var frame = new byte[Math.Max(64, (int)size)];
                random.NextBytes(frame);
                frame[0] = key ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), i);
                sentAt[i] = Stopwatch.GetTimestamp();
                sizes[i] = frame.Length;
                if (key) { ++keys; lastKey = sentAt[i]; }
                VoiceCallHandler.SendScreenFrameAsync(frame).GetAwaiter().GetResult();
                var now = outgoing.ScreenTransport;
                key = (now.awaitingKey, now.capacityDrops, now.expired) != (waiting, drops, expired) && Stopwatch.GetElapsedTime(lastKey).TotalMilliseconds >= 250;
                if (key) (waiting, drops, expired) = (now.awaitingKey, now.capacityDrops, now.expired);
            }
        }, TaskCreationOptions.LongRunning);
        await Task.Delay(700);
        trace.ForEach(Console.WriteLine);
        var result = Present(network.Name, control, sentAt, arrivedAt, sizes, keys, sizes.Sum(value => (long)value) * 8 / seconds / 1e6);
        await VoiceCallHandler.StopScreenShareAsync();
        viewer.Hangup(senderPeer.Id); sender.Hangup(viewerPeer.Id); stop.Cancel();
        await Until(() => VoiceCallHandler.ActiveCalls.IsEmpty);
        return result;
    }

    private static Result Present(string network, bool control, long[] sentAt, long[] arrivedAt, int[] sentBytes, int keys, double mbps)
    {
        var playout = new VideoPlayoutClock();
        double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
        long origin = sentAt.First(value => value != 0);
        double previous = double.NaN, shown = 0;
        var delays = new List<double>();
        double frozen = 0; int freezes = 0, encoded = 0;
        for (int i = 0; i < sentAt.Length; i++)
        {
            if (sentAt[i] == 0) continue;
            ++encoded;
            if (arrivedAt[i] == 0) continue;
            double pts = Ms(origin, sentAt[i]), arrival = Ms(origin, arrivedAt[i]);
            double due = playout.Schedule(pts, arrival, control ? 0 : 80);
            double presented = Math.Max(shown, Math.Max(due, arrival));
            if (!double.IsNaN(previous) && presented - previous > 100) 
            {
                ++freezes; frozen += presented - previous;
                if (Trace) Console.WriteLine(FormattableString.Invariant($"  cut at {pts / 1000:F2}s: {presented - previous:F0} ms, frame {i} of {sentBytes[i]} bytes arrived {arrival - pts:F0} ms after capture"));
            }
            previous = shown = presented;
            delays.Add(presented - pts);
        }
        delays.Sort();
        double At(double part) => delays.Count == 0 ? double.NaN : delays[(int)((delays.Count - 1) * part)];
        return new(network, control ? "control" : "normal", At(0.5), At(0.95), At(0.99), 100 * frozen / Ms(origin, sentAt[^1] != 0 ? sentAt[^1] : sentAt.Last(value => value != 0)),
            freezes, 100.0 * delays.Count / encoded, keys, mbps);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        if (!condition()) throw new Exception("The simulated call did not reach the expected state.");
    }
}
