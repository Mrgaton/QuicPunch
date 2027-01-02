using System;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.WebUi;
using QuicNet.WebUi.Modules;
using QuicPunch;
using QuicPunch.Audio;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

public static class NativeAudioServiceTests
{
    public static async Task RunAsync()
    {
        Console.WriteLine("==================================================");
        Console.WriteLine("     NATIVE AUDIO SERVICE VERIFICATION TESTS      ");
        Console.WriteLine("==================================================");

        TestBackendCreation();
        using (var probe = new CaptureTestBackend())
        using (var audio = new NativeAudioService(probe))
        {
            audio.SetOutputDevice("earphones", open: false);
            if (await audio.TestOutputAsync() != null || probe.InputStarts != 0 || probe.OutputId != "earphones" ||
                !probe.Played.Any(frame => frame.Any(s => s != 0)) || audio.IsPlaybackRunning)
                throw new Exception("Test tone did not use only the selected output.");
            var tone = audio.TestOutputAsync();
            audio.Start("mic", "speakers");
            if (await tone == null || !audio.IsPlaybackRunning || probe.OutputId != "speakers")
                throw new Exception("Ending a test interrupted a new call.");
        }
        TestCaptureFailureAndRetry();
        TestMuteDeafenState();
        TestMasterAndPeerVolumeScaling();
        AdaptiveAudioBufferTests.Run();
        await TestWindowsMixerClockAsync();
        await TestIncomingPeerAudioMixingAsync();
        TestLoopbackMode();
        TestCapturePacketization();
        await TestDuplexAudioAsync();
        await TestWindowsPlaybackRingAsync();
        TestWindowsCallMode();
        await TestPlaybackRecoversFromStallAsync();
        await TestMicrophoneBitrateConfigurationAsync();

        Console.WriteLine("==================================================");
        Console.WriteLine("     ALL NATIVE AUDIO TESTS PASSED!               ");
        Console.WriteLine("==================================================");
    }

    private static void TestCaptureFailureAndRetry()
    {
        using var backend = new CaptureTestBackend { FailCapture = true };
        using var service = new NativeAudioService(backend);
        service.Start();
        if (service.IsCaptureRunning || service.CaptureError == null || !service.IsPlaybackRunning)
            throw new Exception("Capture failure must be visible without disabling playback.");
        backend.FailCapture = false;
        service.SetInputDevice("retry");
        if (!service.IsCaptureRunning || service.CaptureError != null)
            throw new Exception("Retry did not clear the microphone error.");
        backend.RejectedInput = "unplugged";
        if (service.SetInputDevice("unplugged") == null || !service.IsCaptureRunning ||
            service.CaptureError != null || service.CurrentInputDeviceId != "retry" || backend.InputId != "retry")
            throw new Exception("A failed device switch did not restore the previous working microphone.");
        service.Stop();
        if (service.IsCaptureRunning || service.IsPlaybackRunning)
            throw new Exception("Stop left audio devices reported as active.");
        int starts = backend.InputStarts;
        service.SetInputDevice("preferred", open: false);
        if (service.CurrentInputDeviceId != "preferred" || backend.InputStarts != starts)
            throw new Exception("Saving an input preference opened the microphone without a call or test.");
        Console.WriteLine("PASSED microphone failure reporting and retry");
    }

    private static async Task TestWindowsMixerClockAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        static double[] Measure(bool precise)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var clock = precise ? WindowsAudioClock.TryCreate(cancel.Token) : null;
            if (precise && clock == null) throw new Exception("Windows high-resolution clock unavailable on the test host.");
            using var standard = precise ? null : new PeriodicTimer(TimeSpan.FromMilliseconds(OpusVoiceCodec.DefaultFrameDurationMs));
            var intervals = new List<double>();
            long previous = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < 40; i++)
            {
                if (!(clock?.WaitForNextTick() ?? standard!.WaitForNextTickAsync(cancel.Token).AsTask().GetAwaiter().GetResult()))
                    throw new Exception("Mixer clock stopped unexpectedly.");
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                intervals.Add((now - previous) * 1000.0 / System.Diagnostics.Stopwatch.Frequency); previous = now;
            }
            if (clock != null)
            {
                Thread.Sleep(85); clock.WaitForNextTick();
                if (clock.MissedDeadlines < 2) throw new Exception("A stalled clock did not skip expired deadlines.");
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                cancel.Cancel();
                if (clock.WaitForNextTick() || elapsed.ElapsedMilliseconds > 250)
                    throw new Exception("Native mixer wait did not observe cancellation.");
            }
            return intervals.Skip(1).ToArray(); // Exclude JIT/first-tick startup.
        }
        var baseline = await Task.Factory.StartNew(() => Measure(false), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var precise = await Task.Factory.StartNew(() => Measure(true), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        static string Describe(double[] values) => $"mean={values.Average():F2}ms, min={values.Min():F2}ms, max={values.Max():F2}ms, p95 error={values.Select(v => Math.Abs(v-OpusVoiceCodec.DefaultFrameDurationMs)).Order().ElementAt((int)(values.Length*.95)):F2}ms";
        Console.WriteLine("Mixer cadence, standard: " + Describe(baseline));
        Console.WriteLine("Mixer cadence, Windows precise: " + Describe(precise));
        Console.WriteLine("PASSED Windows deadline clock, stall recovery and cancellation (no added audio queue)");
    }

    private static void TestBackendCreation()
    {
        Console.Write("[TEST 1] NativeAudioService backend initialization... ");
        using var service = new NativeAudioService();
        string backend = service.BackendName;

        if (string.IsNullOrEmpty(backend))
            throw new Exception("Expected non-empty BackendName");

        var inputs = service.GetInputDevices();
        var outputs = service.GetOutputDevices();

        if (inputs == null || outputs == null)
            throw new Exception("Input or output devices returned null");

        Console.WriteLine($"PASSED (Backend: {backend}, Inputs: {inputs.Count}, Outputs: {outputs.Count})");
    }

    private static void TestMuteDeafenState()
    {
        Console.Write("[TEST 2] Local mute and deafen controls... ");
        using var service = new NativeAudioService();

        if (service.IsMuted || service.IsDeafened)
            throw new Exception("Expected initial mute and deafen state to be false");

        service.IsMuted = true;
        if (!service.IsMuted)
            throw new Exception("Expected IsMuted == true after setting true");

        service.IsDeafened = true;
        if (!service.IsDeafened)
            throw new Exception("Expected IsDeafened == true after setting true");

        service.IsMuted = false;
        service.IsDeafened = false;
        if (service.IsMuted || service.IsDeafened)
            throw new Exception("Expected mute and deafen to be reset to false");

        Console.WriteLine("PASSED");
    }

    private static void TestMasterAndPeerVolumeScaling()
    {
        Console.Write("[TEST 3] Master and peer volume adjustment... ");
        using var service = new NativeAudioService();

        service.MasterVolume = 1.5f;
        if (Math.Abs(service.MasterVolume - 1.5f) > 0.001f)
            throw new Exception($"Expected MasterVolume to be 1.5, got {service.MasterVolume}");

        // Test clamping
        service.MasterVolume = 3.0f;
        if (service.MasterVolume > 2.0f)
            throw new Exception($"Expected MasterVolume clamped to 2.0, got {service.MasterVolume}");

        service.MasterVolume = -0.5f;
        if (service.MasterVolume < 0.0f)
            throw new Exception($"Expected MasterVolume clamped to 0.0, got {service.MasterVolume}");

        Guid peerId = Guid.NewGuid();
        service.SetPeerVolume(peerId, 0.8f);
        if (Math.Abs(service.GetPeerVolume(peerId) - 0.8f) > 0.001f)
            throw new Exception($"Expected peer volume to be 0.8, got {service.GetPeerVolume(peerId)}");

        service.SetPeerMuted(peerId, true);
        if (!service.GetPeerMuted(peerId))
            throw new Exception("Expected peer to be muted");

        service.SetPeerMuted(peerId, false);
        if (service.GetPeerMuted(peerId))
            throw new Exception("Expected peer mute to be false");

        Console.WriteLine("PASSED");
    }

    private static async Task TestIncomingPeerAudioMixingAsync()
    {
        Console.Write("[TEST 4] Opus packet decoding and peer jitter queue... ");
        using var backend = new CaptureTestBackend();
        using var service = new NativeAudioService(backend);
        service.Start();

        // Encode a test frame with Opus
        using var codec = new OpusVoiceCodec(48000, 1, 64000);
        short[] sine = new short[2880];
        for (int i = 0; i < sine.Length; i++)
        {
            sine[i] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0) * 16000.0);
        }
        byte[] opusPacket = codec.Encode(sine, sine.Length);

        Guid peerId = Guid.NewGuid();
        bool levelFired = false;
        service.OnPeerAudioLevel += (id, level) =>
        {
            if (id == peerId && level > 0.01f)
                levelFired = true;
        };

        // Enqueue audio packet for peer
        service.EnqueueIncomingAudio(peerId, opusPacket);

        // Allow background mixing thread to decode and process frame
        await Task.Delay(150);

        service.RemovePeer(peerId);
        service.Stop();
        if (!levelFired) throw new Exception("Playback did not meter decoded audio.");
        Console.WriteLine("PASSED decoded audio and playback meter");
    }

    private static void TestLoopbackMode()
    {
        Console.Write("[TEST 5] Mic loopback diagnostic test mode... ");
        using var backend = new CaptureTestBackend();
        using var service = new NativeAudioService(backend);
        service.Start("selected-microphone", "selected-speaker");
        int transmitted = 0;
        service.OnAudioPacketReady += _ => transmitted++;
        bool metered = false;
        service.OnLocalAudioLevel += level => metered |= level > 0;

        if (service.IsTestLoopback)
            throw new Exception("Expected initial test loopback to be false");

        service.IsTestLoopback = true;
        if (!service.IsTestLoopback)
            throw new Exception("Expected IsTestLoopback == true");

        short[] frame = Enumerable.Repeat((short)3000, OpusVoiceCodec.DefaultFrameSize).ToArray();
        backend.Capture(frame);
        if (!metered || !backend.Played.TryDequeue(out var echoed) || !echoed.SequenceEqual(frame))
            throw new Exception("Microphone test must deliver captured samples to playback, not just update the meter.");
        if (transmitted != 0) throw new Exception("Local loopback produced a network packet.");
        backend.Capture(frame[..240]);
        service.IsTestLoopback = false;
        backend.Capture(frame[..240]);
        if (transmitted != 0) throw new Exception("Loopback audio leaked into a later frame.");
        if (service.IsTestLoopback)
            throw new Exception("Expected IsTestLoopback == false");

        Console.WriteLine("PASSED");
    }

    private static void TestCapturePacketization()
    {
        using var backend = new CaptureTestBackend();
        using var service = new NativeAudioService(backend);
        using var reference = new OpusVoiceCodec { Pauses = true };
        service.Start();
        var packets = new List<byte[]>();
        service.OnAudioPacketReady += packets.Add;
        short[] signal = Enumerable.Range(0, 1440).Select(i => (short)(5000 * Math.Sin(i * 0.07))).ToArray();
        backend.Capture(signal[..123]);
        if (packets.Count != 0) throw new Exception("Encoded an incomplete microphone frame.");
        backend.Capture(signal[123..1123]); backend.Capture(signal[1123..]);
        if (packets.Count != 3) throw new Exception("Partial/batched capture lost 10ms frames.");
        ushort previousTimestamp = 0;
        for (int i = 0; i < 3; i++)
        {
            OpusVoiceCodec.TryUnpackFramed(packets[i], out ushort seq, out ushort timestamp, out var payload);
            if (seq != i + 1 || (i > 0 && unchecked((ushort)(timestamp - previousTimestamp)) != 10) ||
                OpusPacket.Samples(payload) != 480 ||
                !packets[i].SequenceEqual(reference.EncodeFramed(signal.AsSpan(i * 480, 480), seq, timestamp)))
                throw new Exception("Capture packetization changed PCM, duration, sequence or media timestamps.");
            previousTimestamp = timestamp;
        }
        service.IsMuted = true; backend.Capture(new short[240]);
        service.IsMuted = false; backend.Capture(new short[240]);
        if (packets.Count != 3) throw new Exception("Unmute transmitted buffered samples captured while muted.");
        backend.Capture(new short[240]);
        if (packets.Count != 4) throw new Exception("Unmute did not resume full frames.");
        Console.WriteLine("PASSED 10ms packetization, sample-exact batched capture, timestamps and mute boundary");
    }

    private static async Task TestDuplexAudioAsync()
    {
        using var firstBackend = new CaptureTestBackend();
        using var secondBackend = new CaptureTestBackend();
        using var first = new NativeAudioService(firstBackend);
        using var second = new NativeAudioService(secondBackend);
        first.Start(); second.Start();
        Guid firstId = Guid.NewGuid(), secondId = Guid.NewGuid();
        first.OnAudioPacketReady += data => second.EnqueueIncomingAudio(firstId, data);
        second.OnAudioPacketReady += data => first.EnqueueIncomingAudio(secondId, data);
        var frame = Enumerable.Range(0, OpusVoiceCodec.DefaultFrameSize)
            .Select(i => (short)(Math.Sin(i * 2 * Math.PI * 440 / 48000) * 6000)).ToArray();
        for (int i = 0; i < 5; i++) { firstBackend.Capture(frame); secondBackend.Capture(frame); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!firstBackend.Played.Any(p => p.Any(v => v != 0)) || !secondBackend.Played.Any(p => p.Any(v => v != 0)))
            await Task.Delay(10, timeout.Token);
        Console.WriteLine("PASSED bidirectional microphone -> framed Opus -> decode -> mixer -> output");
    }

    // Opens each microphone in communications mode without starting it: nothing is recorded and no indicator lights up.
    public static void TestWindowsCallMode()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var backend = new WindowsWaveAudioBackend();
        int opened = 0;
        foreach (var microphone in backend.GetInputDevices())
        {
            string? endpoint = microphone.IsDefault ? null : WindowsCallCapture.EndpointId(1, int.Parse(microphone.Id));
            if (!microphone.IsDefault && endpoint == null) throw new Exception("A WinMM microphone has no Core Audio endpoint.");
            try
            {
                var effects = WindowsCallCapture.Probe(endpoint);
                opened++;
                Console.WriteLine($"Communications mode [{(microphone.IsDefault ? "default" : microphone.Id)}]: " +
                    (effects is { } e ? $"echo={e.Echo}, noise={e.Noise}" : "Windows does not report its effects"));
            }
            catch (Exception ex) when (ex.HResult is unchecked((int)0x80070490) or unchecked((int)0x88890004) or unchecked((int)0x8889000A))
            {
                Console.WriteLine($"SKIP communications mode: 0x{ex.HResult:X8}"); // No microphone, unplugged or in exclusive use.
            }
        }
        if (backend.GetOutputDevices().Any(d => !d.IsDefault)) WindowsCallCapture.KeepOwnVolume(null);
        Console.WriteLine($"PASSED communications mode opens {opened} microphones without recording");
    }

    public static async Task TestWindowsPlaybackRingAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var backend = new WindowsWaveAudioBackend();
        if (!backend.GetOutputDevices().Any(d => !d.IsDefault))
        {
            Console.WriteLine("SKIP WinMM hardware verification: no output device.");
            return;
        }
        for (int restart = 0; restart < 2; restart++)
        {
            backend.PlaybackChannels = restart + 1; // Mono for the virtual devices, stereo for calls.
            if (!backend.StartPlayback()) throw new Exception(backend.PlaybackError);
            // Silence exercises the real driver without playing a tone or opening the microphone.
            for (int i = 0; i < 3; i++) backend.PlaySamples(new short[960]);
            if (backend.SubmittedPlaybackFrames != 4)
                throw new Exception("WinMM discarded its first frames before ever queueing audio.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (backend.CompletedPlaybackFrames < 4) await Task.Delay(10, timeout.Token);
            backend.PlaySamples(new short[480]);
            while (backend.CompletedPlaybackFrames < 6) await Task.Delay(10, timeout.Token);
            if (backend.PlaybackError != null) throw new Exception(backend.PlaybackError);
            backend.StopPlayback();
        }
        if (backend.StartPlayback(int.MaxValue.ToString()) || backend.PlaybackError == null)
            throw new Exception("Invalid output device must surface a playback error.");
        if (!backend.StartPlayback() || backend.PlaybackError != null)
            throw new Exception("Selecting a working output must clear the playback error.");
        foreach (var output in backend.GetOutputDevices())
        {
            if (!backend.StartPlayback(output.Id))
            {
                if (output.IsDefault || !backend.PlaybackBusy || backend.PlaybackError == null)
                    throw new Exception($"{output.Name}: {backend.PlaybackError}");
                Console.WriteLine($"SKIP continuous playback [{output.Name}]: {backend.PlaybackError}");
                if (!backend.StartPlayback() || backend.PlaybackBusy || backend.PlaybackError != null)
                    throw new Exception("Could not recover the default output after an allocated endpoint.");
                backend.PlaySamples(new short[480]);
                if (backend.SubmittedPlaybackFrames != 2 || backend.PlaybackError != null)
                    throw new Exception("The restored output did not accept audio.");
                continue;
            }
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using (var clock = WindowsAudioClock.TryCreate(stop.Token) ?? throw new Exception("WinMM continuous test requires the Windows audio clock."))
            {
                var silence = new short[OpusVoiceCodec.DefaultFrameSize];
                for (int tick = 0; tick < 300; tick++)
                {
                    if (!clock.WaitForNextTick()) throw new Exception("Continuous playback timed out.");
                    backend.PlaySamples(silence);
                }
                Console.WriteLine($"WinMM 10ms [{output.Name}]: dropped={backend.DroppedPlaybackFrames}, write errors={backend.FailedPlaybackWrites}, peak buffers={backend.PeakPlaybackBuffers}, longest delivery interval={backend.LongestPlaybackIntervalMs:F1}ms, missed deadlines={clock.MissedDeadlines}, refills={backend.PlaybackRefills}");
                if (backend.DroppedPlaybackFrames != 0 || backend.FailedPlaybackWrites != 0 || backend.PlaybackError != null)
                    throw new Exception($"Continuous WinMM playback failed on {output.Name}: {backend.PlaybackError ?? "see ring statistics"}.");
            }
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (backend.CompletedPlaybackFrames < backend.SubmittedPlaybackFrames) await Task.Delay(10, drain.Token);
        }
        Console.WriteLine("PASSED real WinMM initial buffers, completion, reuse, restart and device failure/retry");
    }

    private static async Task TestPlaybackRecoversFromStallAsync()
    {
        Console.Write("[TEST 6] Playback recovers with recent speech after a stalled output... ");
        using var backend = new StalledPlaybackBackend();
        using var service = new NativeAudioService(backend);
        service.Start();
        Guid peerId = Guid.NewGuid();
        static byte[] PcmFrame(short value)
        {
            byte[] packet = new byte[1 + OpusVoiceCodec.DefaultFrameSize * sizeof(short)];
            for (int i = 1; i < packet.Length; i += 2)
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(i, 2), value);
            return packet;
        }
        try
        {
            service.EnqueueIncomingAudio(peerId, PcmFrame(1000));
            if (!backend.Entered.Wait(TimeSpan.FromSeconds(2))) throw new Exception("Mixer did not start playback.");
            for (short value = 1001; value <= 1050; value++) service.EnqueueIncomingAudio(peerId, PcmFrame(value));
            if (service.GetPeerBufferedAudioMs(peerId) > PeerAudioContext.MaximumBufferedMs) throw new Exception("Stalled playback exceeded the bounded adaptive queue.");
            backend.Resume.Set();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (backend.Played.Count < 4) await Task.Delay(10, timeout.Token);
            short[] played = backend.Played.ToArray();
            if (played[2] < 1035 || !backend.Played.Any(v => v >= 1035))
                throw new Exception("Playback retained stale speech after the output recovered.");
        }
        finally { backend.Resume.Set(); service.Stop(); }
        Console.WriteLine("PASSED");
    }

    private static async Task TestMicrophoneBitrateConfigurationAsync()
    {
        Console.Write("[TEST 7] WebUI bitrate controls captured packets and respects every active call... ");
        string appDataPath = Path.Combine(Path.GetTempPath(), "QuicPunch-Audio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(appDataPath);
        try
        {
            using var node = new QuicPunch.QuicPunch(appDataPath: appDataPath, listeningPort: 0)
            {
                PeerTransport = new() { AutoConnectDiscoveredPeers = false }
            };
            using var backend = new CaptureTestBackend();
            using var handler = new VoiceCallHandler(node, backend);
            using var cancellation = new CancellationTokenSource();
            await using var hub = new WebUiWebSocketHub(cancellation);
            var preferencePath = Path.Combine(appDataPath, "audio-settings.json");
            var preferences = new QuicNet.Settings.AppPreferencesStore(preferencePath);
            preferences.Update(p => p.VoiceBitrate = 64000);
            using var module = new VoiceApiModule(handler, hub, preferences);
            if (handler.RequestedBitrate != 64000) throw new Exception("Saved voice quality ignored.");
            using var referenceCodec = new OpusVoiceCodec { Pauses = true };
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var listener = new HttpListener();
            using var portReservation = new TcpListener(IPAddress.Loopback, 0);
            portReservation.Start();
            int port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
            portReservation.Stop();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            byte[]? lastPacket = null;
            int packetCount = 0;
            handler.AudioService.OnAudioPacketReady += packet => { lastPacket = packet; packetCount++; };
            handler.AudioService.Start();
            short[] samples = new short[OpusVoiceCodec.DefaultFrameSize];
            var random = new Random(1234);
            for (int i = 0; i < samples.Length; i++) samples[i] = (short)random.Next(-16000, 16001);

            async Task SetBitrateAsync(int bitrate, HttpStatusCode expectedStatus = HttpStatusCode.OK)
            {
                Task<HttpListenerContext> accepting = listener.GetContextAsync();
                Task<HttpResponseMessage> sending = client.PostAsJsonAsync(
                    $"http://127.0.0.1:{port}/api/voice/codec-settings", new { bitrate });
                HttpListenerContext context = await accepting.WaitAsync(TimeSpan.FromSeconds(5));
                try
                {
                    if (!await module.HandleRequestAsync("/api/voice/codec-settings", context.Request, context.Response))
                        throw new Exception("Voice settings endpoint was not handled.");
                }
                finally { context.Response.Close(); }
                using HttpResponseMessage response = await sending;
                if (response.StatusCode != expectedStatus)
                    throw new Exception($"Unexpected bitrate settings response: {response.StatusCode}.");
                if (expectedStatus == HttpStatusCode.OK)
                {
                    using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    if (body.RootElement.GetProperty("bitrate").GetInt32() != handler.AudioService.Bitrate)
                        throw new Exception("The UI reported a different bitrate from the microphone encoder.");
                    if (new QuicNet.Settings.AppPreferencesStore(preferencePath).Snapshot().VoiceBitrate != bitrate)
                        throw new Exception("Voice bitrate did not persist.");
                    if (body.RootElement.GetProperty("requestedBitrate").GetInt32() != bitrate)
                        throw new Exception("The UI settings response lost the requested bitrate.");
                }
            }

            async Task<JsonDocument> ReadVoiceStateAsync()
            {
                Task<HttpListenerContext> accepting = listener.GetContextAsync();
                Task<HttpResponseMessage> sending = client.GetAsync($"http://127.0.0.1:{port}/api/voice/state");
                HttpListenerContext context = await accepting.WaitAsync(TimeSpan.FromSeconds(5));
                try { await module.HandleRequestAsync("/api/voice/state", context.Request, context.Response); }
                finally { context.Response.Close(); }
                using HttpResponseMessage response = await sending;
                response.EnsureSuccessStatusCode();
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            }

            async Task AssertVoiceStateAsync(int requested, int effective)
            {
                using var body = await ReadVoiceStateAsync();
                if (body.RootElement.GetProperty("requestedOpusBitrate").GetInt32() != requested ||
                    body.RootElement.GetProperty("opusBitrate").GetInt32() != effective)
                    throw new Exception("Voice state conflated the requested bitrate with its adaptive limit.");
            }

            void AssertCapturedPacket(int expectedBitrate)
            {
                // The encoder forgets the past after any gap. A mute makes that independent of how long the requests took.
                handler.AudioService.IsMuted = true; handler.AudioService.IsMuted = false;
                referenceCodec.ResetEncoder();
                lastPacket = null;
                backend.Capture(samples);
                if (lastPacket == null || !OpusVoiceCodec.TryUnpackFramed(lastPacket, out ushort sequence, out ushort timestamp, out _))
                    throw new Exception("The microphone did not produce a sequenced Opus packet.");
                if (sequence != packetCount || handler.AudioService.Bitrate != expectedBitrate)
                    throw new Exception("Microphone sequence or effective bitrate diverged.");
                referenceCodec.Bitrate = expectedBitrate;
                byte[] expected = referenceCodec.EncodeFramed(samples, sequence, timestamp);
                if (!lastPacket.AsSpan().SequenceEqual(expected))
                    throw new Exception("The captured packet was not encoded at the configured bitrate.");
            }

            async Task ToggleMicrophoneTestAsync(bool enabled)
            {
                Task<HttpListenerContext> accepting = listener.GetContextAsync();
                Task<HttpResponseMessage> sending = client.PostAsJsonAsync($"http://127.0.0.1:{port}/api/voice/test-mic", new { enabled });
                var context = await accepting.WaitAsync(TimeSpan.FromSeconds(5));
                try { await module.HandleRequestAsync("/api/voice/test-mic", context.Request, context.Response); }
                finally { context.Response.Close(); }
                using var response = await sending;
                response.EnsureSuccessStatusCode();
            }

            try
            {
                await AssertVoiceStateAsync(64000, 64000);
                AssertCapturedPacket(64000);
                await SetBitrateAsync(96000);
                await AssertVoiceStateAsync(96000, 96000);
                AssertCapturedPacket(96000);
                handler.AudioService.Start("chosen-input", "chosen-output");
                handler.AudioService.Stop();
                await ToggleMicrophoneTestAsync(true);
                if (backend.InputId != "chosen-input" || backend.OutputId != "chosen-output")
                    throw new Exception("Test-mic replaced the selected audio devices with system defaults.");
                int starts = backend.InputStarts + backend.OutputStarts;
                await ToggleMicrophoneTestAsync(true);
                if (backend.InputStarts + backend.OutputStarts != starts)
                    throw new Exception("Test-mic unnecessarily restarted an active audio path.");
                await ToggleMicrophoneTestAsync(false);
                handler.AudioService.Start(handler.AudioService.CurrentInputDeviceId, handler.AudioService.CurrentOutputDeviceId);
                await SetBitrateAsync(8000);
                AssertCapturedPacket(8000);
                await SetBitrateAsync(128000);
                AssertCapturedPacket(128000);
                foreach (int bitrate in new[] { 160000, 192000, 256000, 300000 })
                {
                    await SetBitrateAsync(bitrate);
                    AssertCapturedPacket(bitrate);
                    await AssertVoiceStateAsync(bitrate, bitrate);
                }
                await SetBitrateAsync(300001, HttpStatusCode.BadRequest);
                AssertCapturedPacket(300000);
                await SetBitrateAsync(64000);
                AssertCapturedPacket(64000);

                using var firstPeer = new PeerInfo();
                using var secondPeer = new PeerInfo();
                Guid logicalId = Guid.NewGuid();
                node.RaiseSessionState(new(firstPeer.Id, handler.ProtocolId, logicalId, SessionState.Connected));
                using var callState = await ReadVoiceStateAsync();
                long started = callState.RootElement.GetProperty("logicalCalls")[0].GetProperty("startedAtUnixMs").GetInt64();
                node.RaiseSessionState(new(firstPeer.Id, handler.ProtocolId, logicalId, SessionState.Reconnecting));
                node.RaiseSessionState(new(firstPeer.Id, handler.ProtocolId, Guid.NewGuid(), SessionState.Closed));
                using var reconnecting = await ReadVoiceStateAsync();
                var logical = reconnecting.RootElement.GetProperty("logicalCalls")[0];
                if (!logical.GetProperty("reconnecting").GetBoolean() || logical.GetProperty("sessionId").GetGuid() != logicalId ||
                    logical.GetProperty("startedAtUnixMs").GetInt64() != started)
                    throw new Exception("Recovery did not preserve the logical call and its start time in the WebUI snapshot.");
                node.RaiseSessionState(new(firstPeer.Id, handler.ProtocolId, logicalId, SessionState.Closed));
                using var closed = await ReadVoiceStateAsync();
                if (closed.RootElement.GetProperty("logicalCalls").GetArrayLength() != 0)
                    throw new Exception("A closed call was kept in the WebUI recovery snapshot.");
                using var firstSession = new VoiceCallHandler.VoiceCallSession(handler, firstPeer, new MemoryStream(),
                    QuicPunch.QuicConnection.CreateDummy(new MemoryStream(), QuicConnectionRole.Client));
                using var secondSession = new VoiceCallHandler.VoiceCallSession(handler, secondPeer, new MemoryStream(),
                    QuicPunch.QuicConnection.CreateDummy(new MemoryStream(), QuicConnectionRole.Client));
                for (int i = 0; i < 5; i++) handler.UpdateAudioBitrate(firstSession, 0, 150);
                AssertCapturedPacket(64000); // Stable intercontinental RTT is not congestion.
                handler.UpdateAudioTelemetry(firstSession, new() { RttMs = 150, SendTotalPackets = 1000, SendSuspectedLostPackets = 100 });
                handler.UpdateAudioTelemetry(firstSession, new() { RttMs = 150, SendTotalPackets = 1100, SendSuspectedLostPackets = 110 });
                AssertCapturedPacket(56000);
                handler.UpdateAudioTelemetry(firstSession, new() { RttMs = 150, SendTotalPackets = 1200, SendSuspectedLostPackets = 110 });
                AssertCapturedPacket(64000); // Historical loss does not prevent recovery.
                handler.UpdateAudioTelemetry(firstSession, new() { RttMs = 150, SendTotalPackets = 10, SendSuspectedLostPackets = 0 });
                AssertCapturedPacket(64000); // Reset counters must not underflow.
                handler.UpdateAudioBitrate(firstSession, 0.1, 150);
                AssertCapturedPacket(56000);
                handler.UpdateAudioBitrate(secondSession, 0, 20);
                AssertCapturedPacket(56000); // A healthy peer cannot undo another peer's limit.
                await SetBitrateAsync(128000);
                await AssertVoiceStateAsync(128000, 56000);
                AssertCapturedPacket(56000);
                await SetBitrateAsync(64000);
                handler.UpdateAudioBitrate(secondSession, 0.1, 150);
                handler.UpdateAudioBitrate(secondSession, 0.1, 150);
                AssertCapturedPacket(48000);
                secondSession.Dispose();
                handler.UpdateAudioBitrate(secondSession, 0.2, 200); // Late telemetry is ignored.
                AssertCapturedPacket(56000);
                handler.UpdateAudioBitrate(firstSession, 0, 20);
                AssertCapturedPacket(64000);
                await SetBitrateAsync(8000);
                handler.UpdateAudioBitrate(firstSession, 0.1, 150);
                AssertCapturedPacket(8000); // Congestion must never raise a low user setting.
                firstSession.Dispose();
                await SetBitrateAsync(64000);
                AssertCapturedPacket(64000);

                handler.AudioService.IsMuted = true;
                int beforeMute = packetCount;
                backend.Capture(samples);
                if (packetCount != beforeMute) throw new Exception("Muted microphone transmitted audio.");
                handler.AudioService.IsMuted = false;
                handler.AudioService.IsDeafened = true;
                AssertCapturedPacket(64000);

                Task settings = Task.Run(() =>
                {
                    for (int i = 0; i < 50; i++) handler.RequestedBitrate = i % 2 == 0 ? 8000 : 128000;
                });
                int beforeConcurrent = packetCount;
                for (int i = 0; i < 50; i++) backend.Capture(samples);
                await settings;
                if (packetCount != beforeConcurrent + 50)
                    throw new Exception("Concurrent bitrate changes interrupted microphone encoding.");
            }
            finally
            {
                cancellation.Cancel();
                handler.AudioService.Stop();
            }
        }
        finally { Directory.Delete(appDataPath, recursive: true); }
        Console.WriteLine("PASSED");
    }

    private sealed class CaptureTestBackend : INativeAudioBackend
    {
        private Action<short[]>? _onSamples;
        public string? InputId, OutputId;
        public int InputStarts, OutputStarts;
        public readonly System.Collections.Concurrent.ConcurrentQueue<short[]> Played = new();
        public string Name => "Test microphone";
        public bool FailCapture { get; set; }
        public string? RejectedInput { get; set; }
        public string? CaptureError => FailCapture || (RejectedInput != null && InputId == RejectedInput) ? "Permission denied" : null;
        public bool IsSupported => true;
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => [];
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => [];
        public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null) { InputStarts++; InputId = deviceId; _onSamples = CaptureError == null ? onPcmSamples : null; return _onSamples != null; }
        public void Capture(short[] samples) => _onSamples?.Invoke(samples);
        public void StopCapture() => _onSamples = null;
        public bool StartPlayback(string? deviceId = null) { OutputStarts++; OutputId = deviceId; return true; }
        public void PlaySamples(short[] samples) { Played.Enqueue(samples.ToArray()); }
        public void StopPlayback() { }
        public void Dispose() { }
    }

    private sealed class StalledPlaybackBackend : INativeAudioBackend
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<short> Played = new();
        public readonly System.Threading.ManualResetEventSlim Entered = new();
        public readonly System.Threading.ManualResetEventSlim Resume = new();
        public string Name => "Test output";
        public bool IsSupported => true;
        public System.Collections.Generic.IReadOnlyList<AudioDeviceInfo> GetInputDevices() => [];
        public System.Collections.Generic.IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => [];
        public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null) => true;
        public void StopCapture() { }
        public bool StartPlayback(string? deviceId = null) => true;
        public void PlaySamples(short[] samples)
        {
            if (samples.All(v => v == 0)) return;
            Played.Enqueue(samples[^1]);
            if (Played.Count == 1) { Entered.Set(); Resume.Wait(TimeSpan.FromSeconds(3)); }
        }
        public void StopPlayback() { }
        public void Dispose() { Resume.Set(); }
    }
}
