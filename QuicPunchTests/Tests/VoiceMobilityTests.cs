using System.Diagnostics;
using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using QuicNet.Protocols;
using QuicNet.Serialization;
using QuicNet.Video;
using QuicNet.WebUi;
using QuicNet.WebUi.Modules;
using QuicPunch;
using QuicPunch.Audio;
using QuicPunch.Helpers;
using Node = QuicPunch.QuicPunch;

namespace QuicPunchTests.Tests;

internal static class VoiceMobilityTests
{
    public static async Task RunAsync(string[] args)
    {
        if (args.Length >= 4 && args[1] == "--wire-side")
        {
            await RunWireSideAsync(args[2], args[3]);
            return;
        }
        await RunReceptionChecksAsync();
        await RunIndependentCallAsync();
    }

    private static async Task RunReceptionChecksAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "qp-voice-mobility-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var node = new QuicPunch.QuicPunch(appDataPath: directory, listeningPort: 0);
            using var handler = new VoiceCallHandler(node, new QuicPunch.Audio.NullAudioBackend());
            using var peer = new PeerInfo();
            var control = new IPEndPoint(IPAddress.Loopback, 12345);
            var migrated = new IPEndPoint(IPAddress.Loopback, 54321);
            peer.ActiveEndPoint = control;
            using var stream = new SessionRecoveryTests.SilentStream();
            var transport = new Transport();
            await using var connection = QuicConnection.FromTransport(transport);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.OnCallEstablished += _ => established.TrySetResult();
            Task call = handler.HandleAsync(connection, stream, peer, lifetime.Token);
            try
            {
                await established.Task.WaitAsync(lifetime.Token);
                var session = VoiceCallHandler.ActiveCalls[peer.Id];
                const byte video = VoiceCallHandler.FrameTypeScreenShareVideo;
                if (session.AcceptMediaSequence(video, 1, new byte[] { 0 }) ||
                    !session.AcceptMediaSequence(video, 2, new byte[] { 1 }) ||
                    session.AcceptMediaSequence(video, 4, new byte[] { 0 }) ||
                    !session.AcceptMediaSequence(video, 3, new byte[] { 1 }) ||
                    session.AcceptMediaSequence(video, 2, new byte[] { 1 }) ||
                    !session.AcceptMediaSequence(video, 5, new byte[] { 1 }))
                    throw new Exception("A rejected delta poisoned a late recovery frame or admitted a stale frame.");
                session.BeginRemoteMediaEpoch(2);
                if (session.AcceptMediaSequence(video, 1, new byte[] { 1 }, epoch: 1) ||
                    !session.AcceptMediaSequence(video, 1, new byte[] { 1 }, epoch: 2))
                    throw new Exception("A new screen encoder retained the previous sequence window.");
                Task reordered = session.WaitForVideoPredecessorAsync(3, 2, false, VoiceCallHandler.VideoReorderGrace(350, 20), lifetime.Token);
                await Task.Delay(35, lifetime.Token);
                if (reordered.IsCompleted || !session.AcceptMediaSequence(video, 2, new byte[] { 0 }, epoch: 2))
                    throw new Exception("Smooth playback did not keep the reordered frame eligible.");
                await reordered.WaitAsync(TimeSpan.FromMilliseconds(200), lifetime.Token);
                if (!session.AcceptMediaSequence(video, 3, new byte[] { 0 }, epoch: 2) ||
                    VoiceCallHandler.VideoLifetime(0, 20) >= VoiceCallHandler.VideoLifetime(350, 20) ||
                    VoiceCallHandler.VideoReorderGrace(0, 100) < TimeSpan.FromMilliseconds(150) ||
                    VoiceCallHandler.VideoLifetime(0, 200) < VoiceCallHandler.VideoReorderGrace(0, 200) + TimeSpan.FromMilliseconds(200))
                    throw new Exception("Presentation priority and the delay of the route did not control the media deadlines.");
                if (!session.WaitForVideoPredecessorAsync(9, 2, true, TimeSpan.FromSeconds(5), lifetime.Token).IsCompleted)
                    throw new Exception("A key frame waited for pictures it does not depend on.");
                Console.WriteLine("PASS: media loss skips stale/dependent frames and recovers on a new keyframe or encoder epoch");
                transport.Datagrams.Migrate(migrated);
                if (!control.Equals(peer.ActiveEndPoint) || !migrated.Equals(peer.QuicEndPoint))
                    throw new Exception("Voice migration overwrote the control route or failed to update the QUIC route.");
                Console.WriteLine("PASS: migration during an active voice call preserves the control route");

                handler.PlatformScreenProfile = new("fixture", 1, 1920, 1080, 60, "avc1", null, 1);
                await VoiceCallHandler.StartScreenShareAsync(1920, 1080, 1, 60);
                var capture = new KeyFrameCapture();
                handler.GetPlatformScreenCapture = () => capture;
                session.SupportsVideoRecovery = true;
                var epoch = session.BeginMediaEpoch(ReadOnlyMemory<byte>.Empty)[11..];
                var staleEpoch = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(staleEpoch, BinaryPrimitives.ReadUInt32BigEndian(epoch) + 1);
                session.ReceiveVideoRecovery(staleEpoch);
                if (capture.Requests != 0) throw new Exception("A stale recovery request reached the active encoder.");
                session.ReceiveVideoRecovery(epoch);
                session.ReceiveVideoRecovery(epoch);
                if (capture.Requests != 1) throw new Exception("Recovery did not request one platform keyframe immediately.");
                Console.WriteLine("PASS: negotiated video recovery requests a keyframe from the active platform encoder");
                var sample = new ScreenReceptionSample(1, 1, 1920, 1080, "hardware", 1, 60, 60, 60, 4_000_000, new(1280, 704, false));
                ScreenReceptionStatus? Receive(ScreenReceptionSample value) =>
                    session.ReceiveReception(JsonSerializer.SerializeToUtf8Bytes(value, SharedJson.Options));
                if (Receive(sample) != null) throw new Exception("A legacy receiver sent an unnegotiated report.");
                session.NativeVideoCapabilities = new(true, "fixture", 2, 2, [], receiveReportVersion: 1);
                if (Receive(sample with { generation = 2 }) != null || Receive(sample with { height = 720 }) != null)
                    throw new Exception("A report was attributed to the wrong output profile.");
                if (Receive(sample) is not { verifiedProfiles.Length: 0 })
                    throw new Exception("The first presented frame must confirm playback without verifying 60 FPS.");
                for (int i = 0; i < 3; i++)
                {
                    await Task.Delay(1600, lifetime.Token);
                    sample = sample with { presented = sample.presented + 120 };
                    if (Receive(sample) == null) throw new Exception("A valid report was rejected.");
                }
                if (session.VerifiedProfiles is not [{ width: 1920, height: 1080, fps: 60, source: "playback" }])
                    throw new Exception("Sustained playback did not verify the exact output combination.");
                if (session.ScreenReception is not { recent: true, sustainedIngressBitrate: 4_000_000 })
                    throw new Exception("Sustained receive rate was not attributed to the current route.");
                transport.Datagrams.Migrate(control);
                if (session.ScreenReception is not { recent: false })
                    throw new Exception("A previous route's samples remained current after migration.");
                Console.WriteLine("PASS: only sustained presentation verifies a screen profile");
                await TestLateViewerAsync(handler, session, sample, lifetime.Token);
                await TestShareResumesAfterLockAsync(handler);
            }
            finally
            {
                handler.PlatformScreenProfile = null;
                await VoiceCallHandler.StopScreenShareAsync();
                lifetime.Cancel();
                try { await call.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task TestLateViewerAsync(VoiceCallHandler handler, VoiceCallHandler.VoiceCallSession session, ScreenReceptionSample sample, CancellationToken ct)
    {
        var flow = (bool automatic, int fps) => new VoiceCallHandler.ScreenFlow(12_000_000, fps, 100, () => [session], () => false, automatic);
        var recommended = flow(true, 120);
        recommended.Ready();
        if (recommended.Rate.Fps != 120 || session.ComfortableFps != null) throw new Exception("The rate was limited before anybody fell behind.");

        var previous = handler.PlatformScreenProfile!;
        handler.PlatformScreenProfile = previous with { Fps = 120, Generation = 2 };
        byte[] Report(ScreenReceptionSample value) => JsonSerializer.SerializeToUtf8Bytes(value, SharedJson.Options);
        sample = sample with { generation = 2, ingressFps = 120, decodedFps = 120, presentedFps = 60, waitMs = 12, showMs = 4 };
        if (session.ReceiveReception(Report(sample with { waitMs = -1 })) != null) throw new Exception("An impossible delay was accepted.");
        for (int i = 0; i < 4; i++)
        {
            if (session.ReceiveReception(Report(sample)) == null) throw new Exception("A report with delays was rejected.");
            if (i < 3 && session.ComfortableFps != null) throw new Exception("One bad moment limited the rate.");
            await Task.Delay(1050, ct);
        }
        if (session.ComfortableFps != 60) throw new Exception("A viewer that shows half of the pictures did not limit the rate.");
        recommended.Ready();
        var chosen = flow(false, 120);
        chosen.Ready();
        if (recommended.Rate.Fps != 60 || chosen.Rate.Fps != 120) throw new Exception("Only a recommended rate goes back to 60.");

        if (session.SentScreenTiming is not { generation: 2, encodeMs: null, networkMs: >= 0 })
            throw new Exception("The sender does not know its part of the delay.");
        session.ReceiveScreenTiming("""{"generation":1,"encodeMs":5,"queueMs":1,"networkMs":9}"""u8.ToArray());
        if (session.ReceivedScreenTiming != null) throw new Exception("A delay arrived without a shared screen.");
        session.RemoteVideo = new(Guid.NewGuid(), 1920, 1080, 1, 60, "screen");
        foreach (string wrong in new[] { """{"queueMs":-1}""", """{"networkMs":1e9}""", "null", "{", "[]" })
            session.ReceiveScreenTiming(System.Text.Encoding.UTF8.GetBytes(wrong));
        if (session.ReceivedScreenTiming != null) throw new Exception("An impossible delay was accepted.");
        session.ReceiveScreenTiming("""{"generation":1,"encodeMs":5,"queueMs":1,"networkMs":9,"later":true}"""u8.ToArray());
        if (session.ReceivedScreenTiming is not { encodeMs: 5, queueMs: 1, networkMs: 9 }) throw new Exception("The delay of the sender was lost.");
        session.RemoteVideo = null;
        handler.PlatformScreenProfile = previous;
        Console.WriteLine("PASS: a recommended rate goes back to 60 for a viewer that falls behind, and each side knows its part of the delay");
    }

    private static async Task RunIndependentCallAsync()
    {
        var directory = Directory.CreateTempSubdirectory("qp-voice-wire-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        try
        {
            await Task.WhenAll(RunSideAsync("caller"), RunSideAsync("recipient"));
            Console.WriteLine("PASS: two independent processes exchanged bidirectional Opus audio over native QUIC before and after recovery");
        }
        finally { directory.Delete(recursive: true); }

        async Task RunSideAsync(string role)
        {
            string host = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test process path.");
            var start = new ProcessStartInfo(host)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(VoiceMobilityTests).Assembly.Location);
            foreach (string argument in new[] { "--test-voice-mobility", "--wire-side", directory.FullName, role, "--verbose" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start " + role);
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(deadline.Token); }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Call fixture {role} failed: {await output}\n{await errors}");
        }
    }

    private static async Task RunWireSideAsync(string root, string role)
    {
        if (role is not ("caller" or "recipient")) throw new ArgumentException("Unknown voice fixture role.");
        bool caller = role == "caller";
        string otherRole = caller ? "recipient" : "caller";
        Fixtures.LoopbackOnlyNetwork.Configure();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        CancellationToken token = deadline.Token;
        await using var node = new Node(appDataPath: Path.Combine(root, role))
        {
            EnableUpnp = false,
            StunServerEndpoints = [],
            PeerTransport = new() { AutoConnectDiscoveredPeers = false, HeartbeatInterval = TimeSpan.FromMilliseconds(150) }
        };
        node.Discovery.LanDiscoveryPort = 0;
        node.Discovery.WanNostrDiscoveryEnabled = false;
        using var backend = new WireAudioBackend();
        using var handler = new VoiceCallHandler(node, backend);
        node.RegisterProtocol(handler);
        using var devices = new VirtualDeviceHandler(node, () => new VirtualDeviceTests.StreamingCamera(), () => null);
        if (Environment.GetEnvironmentVariable("QUICNET_TEST_OBS") == "1") node.RegisterProtocol(devices);

        int decisions = 0;
        node.Manager.HandshakeRequested += async (request, ct) =>
        {
            if (caller || request.ProtocolId != handler.ProtocolId)
                throw new InvalidOperationException("Unexpected voice consent request.");
            Interlocked.Increment(ref decisions);
            request.ConfirmPending?.Invoke();
            await WaitForMarkerAsync("pending-confirmed", ct);
            return new HandshakeDecision(true, 0, CancellationToken.None);
        };
        var sessions = Channel.CreateUnbounded<(Guid Id, bool Recovered)>();
        handler.OnCallEstablished += peer =>
        {
            var connection = VoiceCallHandler.ActiveCalls[peer.Id].Connection;
            sessions.Writer.TryWrite((connection.SessionId, connection.IsRecoveredSession));
        };
        await node.StartAsync(token);
        await node.Mailbox.StopAsync();
        node.CurrentPeer.Addresses = [IPAddress.Loopback];
        node.CurrentPeer.PortArray = [(ushort)node.LocalBoundPort];
        string identity = Path.Combine(root, role + "-identity");
        await File.WriteAllLinesAsync(identity + ".tmp", [
            node.LocalBoundPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Convert.ToHexString(node.CurrentPeer.CertHash),
            Convert.ToBase64String(node.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true))
        ], token);
        File.Move(identity + ".tmp", identity);
        await WaitForMarkerAsync(otherRole + "-identity", token);
        var remote = await File.ReadAllLinesAsync(Path.Combine(root, otherRole + "-identity"), token);
        var remoteHash = Convert.FromHexString(remote[1]);
        node.TrustPeer(remoteHash);
        await node.ProcessIncomingPacketAsync(Convert.FromBase64String(remote[2]),
            new IPEndPoint(IPAddress.Loopback, int.Parse(remote[0], System.Globalization.CultureInfo.InvariantCulture)), Node.TransportType.Wan);
        if (!node.TryGetPeerByCertHash(remoteHash, out var contact) || contact == null)
            throw new InvalidOperationException("The signed voice fixture contact was not available.");
        Mark(role + "-ready");
        await WaitForMarkerAsync(otherRole + "-ready", token);

        if (Environment.GetEnvironmentVariable("QUICNET_TEST_OBS") == "1")
        {
            if (caller) devices.Request(contact.Id, camera:true, microphone:false);
            else
            {
                while (devices.Status.session == null) await Task.Delay(20, token);
                var request = devices.Status.session!;
                if (!request.incoming || request.phase != "pending" || !request.camera || request.microphone)
                    throw new Exception("Wrong consent request over QUIC.");
                devices.Respond(request.id, "accept");
            }
            while (devices.Status.session?.phase != "active")
            {
                if (devices.Status.session == null) throw new Exception("Device session ended before first frame.");
                await Task.Delay(20, token);
            }
            if (!VoiceCallHandler.ActiveCalls.IsEmpty) throw new Exception("Virtual camera started a voice call.");
            if (caller) devices.Respond(devices.Status.session!.id, "stop");
            while (devices.Status.session != null) await Task.Delay(20, token);
            Mark(role + "-camera-closed");
            await WaitForMarkerAsync(otherRole + "-camera-closed", token);
        }

        Task dial = caller ? node.InitQuicConnection(handler.ProtocolId, contact, 0, token, pending =>
        {
            if (pending) Mark("pending-confirmed");
        }) : Task.CompletedTask;
        var first = await sessions.Reader.ReadAsync(token);
        if (first.Id == Guid.Empty || first.Recovered || !File.Exists(Path.Combine(root, "pending-confirmed")))
            throw new InvalidOperationException("The initial call did not follow the remote consent transition.");
        await VerifyAudioAsync("initial");
        var originalCall = VoiceCallHandler.ActiveCalls[contact.Id];
        if (caller)
        {
            while (originalCall.RemoteScreenControlVersion == null) await Task.Delay(20, token);
            await handler.SetVideoReceptionAsync(contact.Id, false);
            await WaitForMarkerAsync("video-paused", token);
        }
        else
        {
            while (originalCall.PeerReceivesVideo) await Task.Delay(20, token);
            Mark("video-paused");
        }
        if (caller)
        {
            if (!node.TryGetPeerMultiplexer(contact.Id, out var mux) || mux == null)
                throw new InvalidOperationException("No native QUIC connection to interrupt.");
            await mux.DisposeAsync();
        }
        var second = await sessions.Reader.ReadAsync(token);
        if (second.Id != first.Id || !second.Recovered || (!caller && Volatile.Read(ref decisions) != 1))
            throw new InvalidOperationException("The call did not recover its accepted logical session.");
        var recoveredCall = VoiceCallHandler.ActiveCalls[contact.Id];
        if (caller ? recoveredCall.ReceiveVideo : recoveredCall.PeerReceivesVideo)
            throw new InvalidOperationException("Transport recovery re-enabled video against the viewer's choice.");
        await VerifyAudioAsync("after-recovery");
        if (caller)
        {
            await node.CloseProtocolSessionAsync(contact.Id, handler.ProtocolId);
            await dial.WaitAsync(token);
            Mark("caller-finished");
        }
        else await WaitForMarkerAsync("caller-finished", token);

        async Task VerifyAudioAsync(string phase)
        {
            backend.HeardAudio = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Mark(role + "-" + phase + "-listening");
            await WaitForMarkerAsync(otherRole + "-" + phase + "-listening", token);
            var frame = new short[OpusVoiceCodec.DefaultFrameSize];
            for (int i = 0; i < frame.Length; i++) frame[i] = (short)(10000 * Math.Sin(2 * Math.PI * i / 48));
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            string finished = phase + "-heard";
            string remoteFinished = Path.Combine(root, otherRole + "-" + finished);
            do
            {
                backend.Capture(frame);
                if (backend.HeardAudio.Task.IsCompleted && !File.Exists(Path.Combine(root, role + "-" + finished)))
                    Mark(role + "-" + finished);
                if (backend.HeardAudio.Task.IsCompleted && File.Exists(remoteFinished)) return;
            } while (await timer.WaitForNextTickAsync(token));
        }

        void Mark(string name) => File.WriteAllText(Path.Combine(root, name), "");
        async Task WaitForMarkerAsync(string name, CancellationToken ct)
        {
            while (!File.Exists(Path.Combine(root, name))) await Task.Delay(20, ct);
        }
    }

    private sealed class WireAudioBackend : INativeAudioBackend
    {
        private volatile Action<short[]>? _capture;
        internal volatile TaskCompletionSource HeardAudio = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "Bidirectional Opus test backend";
        public bool IsSupported => true;
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => [];
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => [];
        public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null) { _capture = onPcmSamples; return true; }
        public void StopCapture() => _capture = null;
        public bool StartPlayback(string? deviceId = null) => true;
        public void PlaySamples(short[] pcmSamples)
        {
            if (pcmSamples.Any(sample => sample > 1000)) HeardAudio.TrySetResult();
        }
        public void StopPlayback() { }
        public void Dispose() => StopCapture();
        internal void Capture(short[] samples) => _capture?.Invoke(samples);
    }

    private static async Task TestShareResumesAfterLockAsync(VoiceCallHandler handler)
    {
        await VoiceCallHandler.StopScreenShareAsync();
        handler.GetPlatformScreenCapture = null;
        using var cancellation = new CancellationTokenSource();
        await using var hub = new WebUiWebSocketHub(cancellation);
        using var module = new VoiceApiModule(handler, hub);
        var capture = new LockedCapture();
        await module.StartPlatformCaptureAsync(capture, new() { Width = 1280, Height = 720, Bitrate = 3_000_000 });
        capture.End(locked: true);
        await capture.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (VoiceCallHandler.IsLocalScreenSharing || capture.Starts.Count != 1)
            throw new Exception("A locked device kept sharing or asked for consent before it was unlocked.");
        capture.Unlocked.SetResult();
        // The decoder check of a peer that does not answer takes six seconds.
        for (int i = 0; i < 240 && !(capture.Starts.Count == 2 && VoiceCallHandler.IsLocalScreenSharing); i++) await Task.Delay(50);
        if (capture.Starts.Count != 2 || !VoiceCallHandler.IsLocalScreenSharing || capture.Starts[0] != capture.Starts[1])
            throw new Exception("The share did not resume with the same settings after unlocking.");

        capture.Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.End(locked: false);
        for (int i = 0; i < 100 && VoiceCallHandler.IsLocalScreenSharing; i++) await Task.Delay(50);
        await Task.Delay(200);
        if (VoiceCallHandler.IsLocalScreenSharing || capture.Waiting.Task.IsCompleted || capture.Starts.Count != 2)
            throw new Exception("A share that the user stopped was resumed.");
        Console.WriteLine("PASS: a share ended by the lock screen resumes once, and a deliberate stop does not");
    }

    private sealed class LockedCapture : IPlatformScreenCapture
    {
        private Action<string?> _stopped = _ => { };
        internal List<ScreenEncoderOptions> Starts { get; } = [];
        internal TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Unlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool StoppedByLock { get; private set; }
        public Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output, Action<string?> stopped,
            CancellationToken ct = default)
        {
            _stopped = stopped; StoppedByLock = false;
            Starts.Add(options);
            return Task.FromResult(new NativeScreenProfile("fixture", 1, 1280, 720, 60, "avc1", null, Starts.Count, "android"));
        }
        internal void End(bool locked) { StoppedByLock = locked; _stopped(null); }
        public async Task<bool> WaitForReturnAsync(Func<bool> wanted)
        {
            Waiting.TrySetResult();
            await Unlocked.Task;
            return wanted();
        }
        public void Resume() { }
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class KeyFrameCapture : IPlatformScreenCapture
    {
        internal int Requests { get; private set; }
        public void RequestKeyFrame() => Requests++;
        public Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output, Action<string?> stopped,
            CancellationToken ct = default) => throw new NotSupportedException();
        public void Resume() { }
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class Transport : IQuicConnectionTransport
    {
        private readonly SessionRecoveryTests.SilentConnection _inner = new();
        public Datagrams Datagrams { get; } = new();
        public IQuicDatagramChannel DatagramChannel => Datagrams;
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => _inner.RemoteEndPoint;
        public ValueTask<IQuicStreamTransport> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken ct = default) => _inner.OpenOutboundStreamAsync(type, ct);
        public ValueTask<IQuicStreamTransport> AcceptInboundStreamAsync(CancellationToken ct = default) => _inner.AcceptInboundStreamAsync(ct);
        public ValueTask CloseAsync(long code, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() { Datagrams.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class Datagrams : IQuicDatagramChannel
    {
        public bool IsSendEnabled => true;
        public bool IsReceiveEnabled => true;
        public ushort MaxSendDatagramLength => 1200;
        public bool Send(ReadOnlySpan<byte> bytes) => true;
        public Channel<byte[]> IncomingDatagrams { get; } = Channel.CreateBounded<byte[]>(1);
        public event Action<byte[]>? OnDatagramReceived { add { } remove { } }
        public event Action<IPEndPoint>? OnPeerAddressChanged;
        public void Migrate(IPEndPoint endpoint) => OnPeerAddressChanged?.Invoke(endpoint);
        public void Dispose() => IncomingDatagrams.Writer.TryComplete();
    }
}
