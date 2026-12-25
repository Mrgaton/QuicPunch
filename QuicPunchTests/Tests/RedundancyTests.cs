// Redundancy for voice, screen audio and video: wire formats, recovery, old peers and a real QUIC path with losses.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using QuicNet.Protocols;
using QuicNet.Settings;
using QuicNet.Video;
using QuicNet.WebUi;
using QuicNet.WebUi.Modules;
using QuicPunch;
using QuicPunch.Audio;
using QuicPunch.Helpers;
using QuicPunch.Multiplexer;

namespace QuicPunchTests.Tests;

public static class RedundancyTests
{
    public static async Task RunAsync()
    {
        TestAudioFraming();
        TestVoiceRecovery();
        TestScreenAudioRecovery();
        TestVideoShards();
        await TestShardAssemblerAsync();
        await TestSettingsApiAsync();
        await TestLossyCallAsync();
    }

    private static void TestAudioFraming()
    {
        byte[] Frame(int sequence, int time, int length) => FrameOf(sequence, time, Enumerable.Repeat((byte)sequence, length).ToArray());
        byte[][] previous = [Frame(9, 90, 20), Frame(8, 80, 30)];
        var current = Frame(10, 100, 10);
        Span<Range> copies = stackalloc Range[2];

        var packet = RedundantAudioPacket.Build(current, previous, 2, 1200, 10);
        Assert(RedundantAudioPacket.TryRead(packet, copies, out int count, out var body) && count == 2, "Two copies were not packed");
        Assert(packet[copies[0]].All(b => b == 9) && packet[copies[0]].Length == 20 && packet[copies[1]].All(b => b == 8) &&
            packet[copies[1]].Length == 30 && packet[body].SequenceEqual(current[5..]), "Copies or current frame were altered");
        Assert(RedundantAudioPacket.TryRead(RedundantAudioPacket.Build(current, previous, 2, 45, 10), copies, out count, out _) && count == 1,
            "A copy that does not fit must be left out");
        Assert(ReferenceEquals(RedundantAudioPacket.Build(current, previous, 2, 20, 10), current) &&
            ReferenceEquals(RedundantAudioPacket.Build(current, previous, 0, 1200, 10), current), "A packet without copies must stay unchanged");
        // The microphone was muted between both frames: the sequence follows but the clock does not.
        Assert(RedundantAudioPacket.Build(Frame(10, 900, 10), previous, 2, 1200, 10)[0] == OpusVoiceCodec.CodecOpusFramed, "Speech from before a mute was repeated");
        var wrapped = RedundantAudioPacket.Build(Frame(0, 4, 10), [Frame(65535, 65530, 10)], 1, 1200, 10);
        Assert(wrapped[0] == RedundantAudioPacket.Codec, "Sequence and clock wrap was treated as a gap");
        for (int length = 0; length < packet.Length; length++)
            RedundantAudioPacket.TryRead(packet.AsSpan(0, length), copies, out _, out _);
        foreach (byte[] invalid in new byte[][] { [3], [3, 0, 0, 0, 0, 0, 1], [3, 0, 0, 0, 0, 9, 1, 0, 1, 1], [3, 0, 0, 0, 0, 1, 255, 255, 1, 1] })
            Assert(!RedundantAudioPacket.TryRead(invalid, copies, out _, out _), "An invalid packet was accepted");
        Console.WriteLine("PASS audio copies: order, size limit, mute, wrap and invalid input.");
    }

    private static void TestVoiceRecovery()
    {
        using var codec = new OpusVoiceCodec();
        var plain = Enumerable.Range(0, 3000).Select(i => codec.EncodeFramed(Speech(i), (ushort)(65000 + i), (ushort)(i * 10))).ToArray();
        // Same losses for every level: 5% of the packets, sometimes two in a row.
        var random = new Random(5);
        var lost = Enumerable.Range(0, plain.Length).Select(i => i > 100 && random.NextDouble() < 0.05).ToArray();
        for (int i = 400; i < plain.Length - 1; i += 400) lost[i] = lost[i + 1] = true;

        AudioBufferStatistics Play(int copies)
        {
            double now = 0;
            using var context = new PeerAudioContext(() => now);
            for (int i = 0; i < plain.Length; i++)
            {
                now = i * 10 + 5;
                byte[][] previous = i > 1 ? [plain[i - 1], plain[i - 2]] : [];
                if (!lost[i]) context.Enqueue(RedundantAudioPacket.Build(plain[i], previous, copies, 1200, 10));
                now = i * 10 + 10;
                Assert(context.ReadFrame().Length == 480, "Playback skipped a frame");
            }
            return context.Statistics;
        }
        var none = Play(0); var one = Play(1); var two = Play(2);
        Console.WriteLine($"  voice, 5% loss: concealed {none.ConcealedPackets} / {one.ConcealedPackets} / {two.ConcealedPackets} frames with 0 / 1 / 2 copies; " +
            $"buffer {none.BufferedMs:F0} / {one.BufferedMs:F0} / {two.BufferedMs:F0} ms; invalid {one.InvalidPackets + two.InvalidPackets}");
        Assert(none.ConcealedPackets > 100 && one.ConcealedPackets < none.ConcealedPackets / 4 && two.ConcealedPackets <= none.ConcealedPackets / 20,
            "Copies did not recover the lost speech");
        Assert(one.RecoveredPackets > 0 && one.InvalidPackets == 0 && two.InvalidPackets == 0 && two.DuplicatePackets == 0, "Copies were miscounted");
        Assert(two.BufferedMs - none.BufferedMs < 25, "Copies added too much delay");

        // Copies that arrive although nothing was lost must not change what is heard.
        double clock = 0;
        using var clean = new PeerAudioContext(() => clock);
        using var protectedAudio = new PeerAudioContext(() => clock);
        for (int i = 0; i < 300; i++)
        {
            clock = i * 10 + 5;
            clean.Enqueue(plain[i]);
            protectedAudio.Enqueue(RedundantAudioPacket.Build(plain[i], i > 0 ? [plain[i - 1]] : [], 1, 1200, 10));
            clock = i * 10 + 10;
            Assert(clean.ReadFrame().SequenceEqual(protectedAudio.ReadFrame()), "Copies changed the decoded voice");
        }
        Assert(protectedAudio.Statistics.RecoveredPackets == 0, "A frame that arrived was counted as recovered");
        Console.WriteLine("PASS voice copies: recovery, unchanged clean audio and bounded delay.");
        TestVoiceSummaries();
    }

    // Losses that come together, as on a busy Wi-Fi: copies of one or two frames cannot cover them.
    private static void TestVoiceSummaries()
    {
        using var codec = new OpusVoiceCodec { Summaries = true };
        var packets = Enumerable.Range(0, 3000).Select(i => codec.EncodeFramed(OpusCodecTests.Voice(i), (ushort)(65000 + i), (ushort)(i * 10))).ToArray();
        var plain = packets.Select(OpusVoiceCodec.WithoutSummary).ToArray();
        var random = new Random(11);
        var lost = new bool[packets.Length];
        for (int i = 100; i < packets.Length - 10; i += random.Next(30, 70))
            for (int length = random.Next(1, 6); length > 0; length--) lost[i++] = true;

        (AudioBufferStatistics Statistics, double Milliseconds) Play(int every)
        {
            double now = 0; var times = new List<double>();
            using var context = new PeerAudioContext(() => now);
            for (int i = 0; i < packets.Length; i++)
            {
                now = i * 10 + 5;
                if (!lost[i]) context.Enqueue(every > 0 && i % every == 0 ? packets[i] : plain[i]);
                now = i * 10 + 10;
                long started = Stopwatch.GetTimestamp();
                Assert(context.ReadFrame().Length == 480, "Playback skipped a frame");
                if (i > 200) times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            times.Sort();
            return (context.Statistics, times[times.Count * 99 / 100]);
        }
        var none = Play(0); var all = Play(1); var half = Play(2);
        Console.WriteLine($"  bursts of 10-50 ms, {lost.Count(l => l) * 100.0 / lost.Length:F0}% loss: concealed {none.Statistics.ConcealedPackets} without summaries, " +
            $"{half.Statistics.ConcealedPackets} with alternate ones, {all.Statistics.ConcealedPackets} with all; buffer {none.Statistics.BufferedMs:F0} / {half.Statistics.BufferedMs:F0} / {all.Statistics.BufferedMs:F0} ms; 99% of frames under {all.Milliseconds:F1} ms");
        Assert(half.Statistics.ConcealedPackets < none.Statistics.ConcealedPackets / 4 && all.Statistics.ConcealedPackets < none.Statistics.ConcealedPackets / 4,
            "Summaries did not rebuild the lost speech");
        Assert(half.Statistics.SummaryPackets > 100 && half.Statistics.InvalidPackets == 0, "Rebuilt frames were miscounted");
        Assert(half.Statistics.BufferedMs - none.Statistics.BufferedMs < 90, "Summaries added too much delay");

        // The buffer returns to its usual delay once the losses end.
        double clock = 0;
        using var calm = new PeerAudioContext(() => clock);
        for (int i = 0; i < 9000; i++)
        {
            clock = i * 10 + 5;
            if (i is < 100 or > 1000 || i % 60 > 3) calm.Enqueue(Renumber(i < 1000 ? packets[i % 3000] : plain[i % 3000], i));
            clock = i * 10 + 10;
            calm.ReadFrame();
            if (i == 990) Assert(calm.Statistics.TargetMs >= 40, "Repeated bursts did not raise the reserve");
        }
        Assert(calm.Statistics.TargetMs <= 20 && calm.Statistics.BufferedMs < 45, "The reserve outlived the losses");
        TestPausedVoice();
        Console.WriteLine("PASS voice summaries: bursts rebuilt, bounded delay and pauses that are not losses.");

        static byte[] Renumber(byte[] packet, int i)
        {
            var copy = packet.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(1), (ushort)i);
            BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(3), (ushort)(i * 10));
            return copy;
        }
    }

    // The real sender: a microphone that speaks, stops for two seconds and speaks again.
    private static void TestPausedVoice()
    {
        using var backend = new SilentBackend();
        using var service = new NativeAudioService(backend);
        var sent = new List<byte[]>();
        service.OnAudioPacketReady += sent.Add;
        service.Start();
        double now = 0;
        using var context = new PeerAudioContext(() => now);
        var random = new Random(5);
        int quietPackets = 0, lateSilence = 0;
        long concealed = 0;
        for (int i = 0; i < 700; i++)
        {
            bool speaking = i is < 200 or >= 400;
            backend.Capture(speaking ? OpusCodecTests.Voice(i) : Enumerable.Range(0, 480).Select(_ => (short)random.Next(-30, 31)).ToArray());
            now = i * 10 + 5;
            foreach (var packet in sent) { context.Enqueue(packet); if (!speaking && i > 230) quietPackets++; }
            sent.Clear();
            now = i * 10 + 10;
            var output = context.ReadFrame();
            if (i is > 260 and < 400) Assert(output.Max(v => Math.Abs((int)v)) < 2000, "The pause was not quiet");
            if (i > 410 && output.All(v => v == 0)) lateSilence++;
            concealed = context.Statistics.ConcealedPackets;
        }
        Console.WriteLine($"  a two-second pause: {quietPackets} packets instead of 170, {concealed} frames concealed");
        Assert(quietPackets < 40, "The pause was transmitted");
        Assert(concealed == 0 && lateSilence == 0 && context.Statistics.LatePackets == 0, "The pause was treated as a loss");
        // Muting inside a pause leaves nothing behind.
        for (int i = 0; i < 200; i++)
        {
            if (i < 60) backend.Capture(Enumerable.Range(0, 480).Select(_ => (short)random.Next(-30, 31)).ToArray());
            now += 10;
            foreach (var packet in sent) context.Enqueue(packet);
            sent.Clear();
            context.ReadFrame();
        }
        Assert(context.ReadFrame().All(v => v == 0), "Background noise outlived the muted microphone");
    }

    private sealed class SilentBackend : INativeAudioBackend
    {
        private Action<short[]>? _captured;
        public string Name => "Test";
        public bool IsSupported => true;
        public void Capture(short[] samples) => _captured!(samples);
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => [];
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => [];
        public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null) { _captured = onPcmSamples; return true; }
        public void StopCapture() { }
        public bool StartPlayback(string? deviceId = null) => true;
        public void PlaySamples(short[] pcmSamples) { }
        public void StopPlayback() { }
        public void Dispose() { }
    }

    private static void TestScreenAudioRecovery()
    {
        var encoder = new ScreenAudioEncoder();
        var packets = Enumerable.Range(0, 20).Select(i => encoder.Encode(ScreenAudioTests.Tone(960, i * 960)).Single()).ToArray();
        byte[] With(int i, int copies) => RedundantAudioPacket.Build(packets[i], [packets[i - 1], packets[i - 2]], copies, ScreenAudioDecoder.MaximumPacketBytes, 20);

        var reference = new ScreenAudioDecoder();
        var expected = packets.Take(9).SelectMany(p => reference.Decode(p)).ToArray();
        var decoder = new ScreenAudioDecoder();
        var recovered = packets.Take(6).Append(With(8, 2)).SelectMany(p => decoder.Decode(p)).ToArray();
        Assert(recovered.SequenceEqual(expected), "Two lost packets were not rebuilt exactly");
        Assert(decoder.RecoveredFrames == 2 && decoder.ConcealedFrames == 0, "Rebuilt frames were miscounted");
        Assert(decoder.Decode(With(12, 1)).Length == 4 * ScreenAudioFormat.FrameBytes && decoder.RecoveredFrames == 3 && decoder.ConcealedFrames == 2,
            "Losses beyond the copies must still be concealed");
        Assert(decoder.Decode(With(13, 2)).Length == ScreenAudioFormat.FrameBytes, "Copies of received audio must not be played twice");
        Assert(decoder.Decode([3, 0, 0, 0, 0, 1, 9, 0, 1]).Length == 0, "An invalid packet produced sound");
        Console.WriteLine("PASS screen audio copies: exact recovery, concealment beyond them and no repeats.");
    }

    private static void TestVideoShards()
    {
        var random = new Random(3);
        int cases = 0;
        foreach (int length in new[] { 1, 7, 1100, 1101, 5000, 8 * 1100, 60_001, 200_000 })
            foreach (int parity in new[] { 1, 2 })
            {
                var unit = new byte[length]; random.NextBytes(unit);
                var shards = VideoShards.Encode(unit, parity);
                int data = shards.Length - parity;
                Assert(data == VideoShards.DataShards(length), "Unexpected shard count");
                for (int a = 0; a < shards.Length; a++)
                    for (int b = a; b < (parity == 1 ? a + 1 : shards.Length); b++)
                    {
                        var received = shards.ToArray<byte[]?>();
                        received[a] = received[b] = null;
                        Assert(VideoShards.Decode(received, data, length).SequenceEqual(unit), $"Shards {a},{b} of {length} bytes were not rebuilt");
                        cases++;
                    }
                Assert(VideoShards.TryReadHeader(shards[0], length, out _, out _, out _, out int read) && read == length &&
                    !VideoShards.TryReadHeader(shards[0], length - 1, out _, out _, out _, out _) &&
                    !VideoShards.TryReadHeader(shards[0].AsSpan(0, shards[0].Length - 1), length, out _, out _, out _, out _), "Header limits were not enforced");
            }
        var large = new byte[2 * 1024 * 1024];
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < 20; i++) VideoShards.Encode(large, 2);
        Console.WriteLine($"PASS video shards: {cases} loss combinations rebuilt; {20 * large.Length / 1e6 / Stopwatch.GetElapsedTime(started).TotalSeconds:F0} MB/s with double parity.");
    }

    private static async Task TestShardAssemblerAsync()
    {
        var assembler = new VideoShardAssembler();
        var unit = new byte[20_000]; new Random(4).NextBytes(unit);
        var shards = VideoShards.Encode(unit, 1);
        using var limit = new CancellationTokenSource(300);
        var waiting = shards.Skip(2).Select(s => assembler.AddAsync(1, 7, s, 1 << 20, CancellationToken.None)).ToList();
        await Task.Delay(30);
        Assert(waiting.All(t => !t.IsCompleted), "A unit was delivered before it was complete");
        waiting.Add(assembler.AddAsync(1, 7, shards[0], 1 << 20, CancellationToken.None));
        var results = await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(2));
        Assert(results.Count(r => r != null) == 1 && results.Single(r => r != null)!.Value is { Rebuilt: true } done && done.Unit.SequenceEqual(unit),
            "The unit must be delivered exactly once");
        Assert(await assembler.AddAsync(1, 7, shards[1], 1 << 20, CancellationToken.None) == null, "A late shard revived a finished unit");
        try { await assembler.AddAsync(1, 8, shards[1], 1 << 20, limit.Token); throw new Exception("An incomplete unit never expired"); }
        catch (OperationCanceledException) { }
        try { await assembler.AddAsync(1, 9, [9, 9, 9], 1 << 20, limit.Token); throw new Exception("An invalid shard was accepted"); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS shard assembler: single delivery, late shards, expiry and invalid input.");
    }

    private static async Task TestSettingsApiAsync()
    {
        string directory = Directory.CreateTempSubdirectory("QuicNet-Redundancy-").FullName;
        var saved = (VoiceCallHandler.VoiceRedundancy, VoiceCallHandler.ScreenAudioRedundancy, VoiceCallHandler.VideoRedundancy);
        try
        {
            string path = Path.Combine(directory, "settings.json");
            using var node = new QuicPunch.QuicPunch(appDataPath: directory, listeningPort: 0) { PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var handler = new VoiceCallHandler(node, new NullAudioBackend());
            using var cancellation = new CancellationTokenSource();
            await using var hub = new WebUiWebSocketHub(cancellation);
            using var module = new VoiceApiModule(handler, hub, new AppPreferencesStore(path));
            using var listener = new HttpListener();
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            async Task<(HttpStatusCode Status, string Body)> SendAsync(string? json)
            {
                const string route = "/api/voice/redundancy";
                string url = $"http://127.0.0.1:{port}{route}";
                var accepting = listener.GetContextAsync();
                var sending = json == null ? http.GetAsync(url) : http.PostAsync(url, new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
                var context = await accepting.WaitAsync(TimeSpan.FromSeconds(5));
                try { Assert(await module.HandleRequestAsync(route, context.Request, context.Response), "The redundancy route was not handled"); }
                finally { context.Response.Close(); }
                using var response = await sending;
                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }
            Assert((await SendAsync(null)).Body.Contains("\"voice\":\"auto\""), "Automatic must be the default");
            var changed = await SendAsync("{\"voice\":\"high\",\"video\":\"off\"}");
            Assert(changed.Status == HttpStatusCode.OK && changed.Body.Contains("\"screenAudio\":\"auto\""), "Omitted media must keep their setting");
            foreach (string invalid in new[] { "{\"voice\":\"2\"}", "{\"voice\":2}", "{\"voice\":\"off\",\"video\":\"extreme\"}" })
                Assert((await SendAsync(invalid)).Status == HttpStatusCode.BadRequest, "An unknown level was accepted: " + invalid);
            Assert(VoiceCallHandler.VoiceRedundancy == RedundancyMode.high && VoiceCallHandler.VideoRedundancy == RedundancyMode.off, "A rejected request changed the settings");
            var stored = new AppPreferencesStore(path).Snapshot();
            Assert(stored is { VoiceRedundancy: RedundancyMode.high, ScreenAudioRedundancy: RedundancyMode.auto, VideoRedundancy: RedundancyMode.off }, "The levels were not saved");
            Console.WriteLine("PASS redundancy settings: defaults, partial changes, rejection and persistence.");
        }
        finally
        {
            (VoiceCallHandler.VoiceRedundancy, VoiceCallHandler.ScreenAudioRedundancy, VoiceCallHandler.VideoRedundancy) = saved;
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed record LossResult(string Name, int Sent, int Received, double P95Ms, double MegaBytes, int Voice, long Rebuilt);

    // The same call over a relay with 100 ms of round trip and 2% loss in each direction.
    private static async Task TestLossyCallAsync()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(QuicPunchConnection).TypeHandle);
        Assert(VoiceCallHandler.ActiveCalls.IsEmpty, "This test needs isolated call state");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        Fixtures.DelayProxy? proxy = null;
        await using var pair = await Fixtures.NativeBridgePair.CreateAsync(deadline.Token,
            server => (proxy = new(server, TimeSpan.FromMilliseconds(50), lossRatio: 0.02)).EndPoint);
        await using var relay = proxy!;
        using var viewerCert = Certificate(); using var senderCert = Certificate();
        using var node = new QuicPunch.QuicPunch(deadline.Token) { PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
        using var viewer = new VoiceCallHandler(node, new NullAudioBackend());
        using var sender = new VoiceCallHandler(node, new NullAudioBackend());
        var viewerPeer = new PeerInfo { Name = "Viewer" }.SetCertificateHash(QuicPunch.Helpers.Sha3Crypto.Hash256(viewerCert.GetPublicKey()));
        var senderPeer = new PeerInfo { Name = "Sender" }.SetCertificateHash(QuicPunch.Helpers.Sha3Crypto.Hash256(senderCert.GetPublicKey()));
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

        var arrivals = new Dictionary<int, long>();
        viewer.OnScreenFrameReceived += (_, _, data) => { lock (arrivals) arrivals[BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(1))] = Stopwatch.GetTimestamp(); };
        int voicePackets = 0;
        using var codec = new OpusVoiceCodec { Summaries = true };
        ushort voiceSequence = 0;
        var saved = (VoiceCallHandler.VoiceRedundancy, VoiceCallHandler.ScreenAudioRedundancy, VoiceCallHandler.VideoRedundancy);
        try
        {
            VoiceCallHandler.VideoRedundancy = VoiceCallHandler.VoiceRedundancy = RedundancyMode.auto;
            Assert(outgoing.VideoParity == 0 && outgoing.VoiceProtection == 0, "Automatic protection spent bandwidth without any loss");
            relay.LossEnabled = true;
            var off = await MeasureAsync("off", RedundancyMode.off, compatible: true);
            var medium = await MeasureAsync("medium", RedundancyMode.medium, compatible: true);
            var high = await MeasureAsync("high", RedundancyMode.high, compatible: true);
            var old = await MeasureAsync("old peer", RedundancyMode.high, compatible: false, seconds: 1.5);
            foreach (var r in new[] { off, medium, high, old })
                Console.WriteLine($"  video {r.Name,-8} {100.0 * r.Received / r.Sent:F1}% of {r.Sent} frames, p95 {r.P95Ms:F0} ms, {r.MegaBytes:F2} MB sent, {r.Rebuilt} rebuilt; voice packets with a summary {r.Voice}");
            Assert(medium.Rebuilt > 0 && high.Rebuilt > 0 && off.Rebuilt == 0, "Lost shards were not rebuilt");
            Assert(high.Received >= off.Received * high.Sent / off.Sent, "Protection made video worse");
            Assert(old.Rebuilt == 0 && old.Received > 0, "An old peer received the new formats");
            Assert(off.Voice == 0 && medium.Voice > 0 && high.Voice > medium.Voice * 1.5, "The voice setting was not applied");
            CheckSummaryPrivacy(outgoing);

            outgoing.ReceiveRedundancyCapabilities([1, 7]);
            VoiceCallHandler.VideoRedundancy = VoiceCallHandler.VoiceRedundancy = RedundancyMode.auto;
            Assert(outgoing.VoiceProtection > 0 && sender.AudioService.SpeechSummaries, "Automatic protection ignored measured losses");
            Volatile.Write(ref outgoing.RemoteVideoBufferMs, 330);
            Assert(outgoing.VideoParity == 0, "A retransmission that arrives in time must be preferred");
            for (int i = 0; i < 31; i++) outgoing.ObserveNetwork(0, 100, 500);
            Assert(outgoing.VoiceProtection == 0, "Automatic protection never stopped");

            // A call that moves to a longer route must not look congested for the rest of its life.
            long now = Environment.TickCount64;
            outgoing.ResetRtt(20);
            outgoing.ObserveRtt(90, now + 1_000); outgoing.ObserveNetwork(0, 90, 500);
            Assert(outgoing.IsCongested, "A sudden delay was not noticed");
            for (int second = 2; second <= 100; second += 2) outgoing.ObserveRtt(90, now + second * 1_000L);
            outgoing.ObserveNetwork(0, 90, 500);
            Assert(!outgoing.IsCongested && outgoing.MinimumRttMs == 90, "The delay of the previous route never expired");
            outgoing.ObserveNetwork(0.1, 90, 500);
            Assert(outgoing.ExpectedLoss == 0.1, "The encoder did not learn the measured loss");
            for (int i = 0; i < 40; i++) outgoing.ObserveNetwork(0, 90, 500);
            Assert(outgoing.ExpectedLoss == 0, "The encoder kept protecting against losses that ended");
        }
        finally { (VoiceCallHandler.VoiceRedundancy, VoiceCallHandler.ScreenAudioRedundancy, VoiceCallHandler.VideoRedundancy) = saved; }
        await VoiceCallHandler.StopScreenShareAsync();
        viewer.Hangup(senderPeer.Id); sender.Hangup(viewerPeer.Id); stop.Cancel();
        Console.WriteLine("PASS lossy call: rebuilt video, automatic levels and compatibility with old peers.");

        async Task<LossResult> MeasureAsync(string name, RedundancyMode mode, bool compatible, double seconds = 5)
        {
            VoiceCallHandler.VideoRedundancy = VoiceCallHandler.VoiceRedundancy = mode;
            outgoing.ReceiveRedundancyCapabilities(compatible ? [1, 7] : [1]);
            await VoiceCallHandler.StartScreenShareAsync(1920, 1080, 1, 60);
            await Task.Delay(300);
            lock (arrivals) arrivals.Clear();
            voicePackets = 0;
            void CountCopies(PeerInfo peer, byte[] data) { if (peer.Id == senderPeer.Id && OpusVoiceCodec.HasSummary(data)) voicePackets++; }
            viewer.OnAudioDatagramReceived += CountCopies;
            long bytes = Interlocked.Read(ref relay.UpBytes), rebuilt = incoming.ScreenTransport.rebuilt, waiting = outgoing.ScreenTransport.awaitingKey;
            int frames = (int)(seconds * 60);
            var sentAt = new long[frames];
            var random = new Random(8);
            long started = Stopwatch.GetTimestamp();
            bool key = true;
            for (int i = 0; i < frames; i++)
            {
                while (Stopwatch.GetElapsedTime(started).TotalSeconds < i / 60.0) await Task.Delay(1);
                var frame = new byte[key ? 50_000 : random.Next(4_000, 14_000)];
                random.NextBytes(frame);
                frame[0] = key ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), i);
                sentAt[i] = Stopwatch.GetTimestamp();
                await VoiceCallHandler.SendScreenFrameAsync(frame);
                await VoiceCallHandler.BroadcastAudioDatagramAsync(codec.EncodeFramed(OpusCodecTests.Voice(i), ++voiceSequence, (ushort)(voiceSequence * 10)));
                // Stands in for the encoder: a requested keyframe is ready for the next frame.
                long now = outgoing.ScreenTransport.awaitingKey;
                key = now != waiting; waiting = now;
            }
            await Task.Delay(600);
            viewer.OnAudioDatagramReceived -= CountCopies;
            lock (arrivals)
            {
                var delays = arrivals.Where(a => a.Key < frames).Select(a => Stopwatch.GetElapsedTime(sentAt[a.Key], a.Value).TotalMilliseconds).Order().ToArray();
                return new(name, frames, delays.Length, delays.Length > 0 ? delays[delays.Length * 95 / 100] : 0,
                    (Interlocked.Read(ref relay.UpBytes) - bytes) / 1e6, voicePackets, incoming.ScreenTransport.rebuilt - rebuilt);
            }
        }
    }

    // Someone who was muted for this person must not learn what was said from the summary of a later packet.
    private static void CheckSummaryPrivacy(VoiceCallHandler.VoiceCallSession session)
    {
        VoiceCallHandler.VoiceRedundancy = RedundancyMode.high;
        using var codec = new OpusVoiceCodec { Summaries = true };
        ushort sequence = 20_000;
        byte[] Next() { sequence++; return codec.EncodeFramed(OpusCodecTests.Voice(sequence), sequence, (ushort)(sequence * 10)); }
        int Kept(int count) { int kept = 0; for (int i = 0; i < count; i++) if (session.KeepsVoiceSummary(Next())) kept++; return kept; }
        Kept(40);
        Assert(Kept(10) == 10, "Summaries never started");
        session.IsOutboundMuted = true; for (int i = 0; i < 30; i++) Next();
        session.IsOutboundMuted = false;
        Assert(Kept(18) == 0, "A summary described speech from a mute");
        Assert(Kept(20) > 10, "Summaries did not return after the mute");
        for (int i = 0; i < 3; i++) Next();
        Assert(Kept(18) == 0, "A summary described packets that were not sent");
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Assert(condition(), "The simulated call did not reach the expected state");
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=Redundancy", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
    }

    private static short[] Speech(int frame)
    {
        var samples = new short[480];
        for (int i = 0; i < samples.Length; i++)
        {
            double time = (frame * 480 + i) / 48000.0, pitch = 2 * Math.PI * 140 * time + 3 * Math.Sin(time * 5);
            samples[i] = (short)((0.4 + 0.6 * Math.Pow(Math.Sin(time * 6.7), 2)) * (5000 * Math.Sin(pitch) + 1800 * Math.Sin(pitch * 3) + 700 * Math.Sin(pitch * 7)));
        }
        return samples;
    }

    private static byte[] FrameOf(int sequence, int time, byte[] payload)
    {
        var frame = new byte[5 + payload.Length];
        frame[0] = OpusVoiceCodec.CodecOpusFramed;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(1), (ushort)sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(3), (ushort)time);
        payload.CopyTo(frame, 5);
        return frame;
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
}
