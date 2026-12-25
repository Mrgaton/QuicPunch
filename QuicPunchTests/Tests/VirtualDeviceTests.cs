using System.IO.MemoryMappedFiles;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using QuicNet.Serialization;
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Audio;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

internal static class VirtualDeviceTests
{
    private sealed class Endpoints : WindowsAudioDefaults.IEndpoints
    {
        public string[] Current = ["speaker", "music", "headset", "mic", "studio", "usb"];
        public string? Reject;
        public string Read(int flow, int role) => Current[flow * 3 + role];
        public bool Available = true;
        public string? Cable(int flow) => !Available ? null : flow == 0 ? "speaker-cable" : "mic-cable";
        public bool Set(string id, int role)
        {
            if (Reject == id + role) return false;
            Current[(id is "speaker" or "music" or "headset" or "speaker-cable" ? 0 : 3) + role] = id;
            return true;
        }
    }

    private static void CheckAudioDefaults(string path)
    {
        var devices = new Endpoints();
        string[] initial = [..devices.Current];
        using (var session = WindowsAudioDefaults.Begin(false, devices, path))
        {
            Check(session?.Applied == true && devices.Current[..3].SequenceEqual(initial[..3]) &&
                devices.Current[3..].All(id => id == "mic-cable"), "Capture role selection failed.");
            devices.Current[4] = "manual";
        }
        Check(devices.Current[3] == "mic" && devices.Current[4] == "manual" && devices.Current[5] == "usb", "Manual choice lost.");
        devices.Current[4] = "studio";
        using (var session = WindowsAudioDefaults.Begin(false, devices, path))
        {
            devices.Current[4] = "manual";
            Check(session!.Observe() && !session.Applied, "A manual change must release the role.");
            devices.Current[4] = "mic-cable";
        }
        Check(devices.Current[4] == "mic-cable" && devices.Current[3] == "mic" && devices.Current[5] == "usb",
            "A later deliberate cable selection must survive disconnect.");
        devices.Current[4] = "studio";
        devices.Reject = "mic-cable1";
        Check(WindowsAudioDefaults.Begin(false, devices, path) == null && devices.Current.SequenceEqual(initial), "Partial change not reverted.");
        devices.Reject = null;
        using (var install = WindowsAudioDefaults.Begin(true, devices, path))
        {
            Check(install != null, "Installation snapshot missing.");
            devices.Current = ["speaker-cable","speaker-cable","speaker-cable","mic-cable","mic-cable","mic-cable"];
        }
        Check(devices.Current.SequenceEqual(initial), "Installation changed system defaults.");
        devices.Available = false;
        using (var pending = WindowsAudioDefaults.Begin(true, devices, path)) pending!.CheckAfterRestart();
        devices.Available = true;
        devices.Current[0] = "speaker-cable";
        devices.Current[4] = "manual";
        using (var next = WindowsAudioDefaults.Begin(true, devices, path))
            Check(next != null && devices.Current[0] == "speaker" && devices.Current[4] == "manual", "Delayed installation changed defaults.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    private sealed class Audio : INativeAudioBackend
    {
        public string Name => "Test";
        public bool IsSupported => true;
        public bool Capturing;
        public bool Cable;
        public bool RemoteOnly;
        public bool CableMic;
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => RemoteOnly
            ? [new("default", "Default Microphone", true, true)]
            : CableMic ? [new("0", "CABLE Output (VB-Audio Virtual", false, true)] : [];
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => RemoteOnly ? [
            new("default", "Default Speakers", true, false),
            new("0", "Remote Audio", false, false)] : [
            new("default", "CABLE Input (VB-Audio)", true, false),
            new("0", "Speakers", false, false),
            new("1", Cable ? "CABLE Input (VB-Audio Virtual C" : "CABLE Output", false, false)];
        public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null)
        {
            Capturing = true;
            onPcmSamples(new short[480]);
            return true;
        }
        public void StopCapture() => Capturing = false;
        public bool StartPlayback(string? deviceId = null) => throw new Exception("Unexpected local playback.");
        public void StopPlayback() { }
        public void PlaySamples(short[] pcmSamples) => throw new Exception();
        public void Dispose() => StopCapture();
    }

    private sealed class Camera(byte[] packet) : IPlatformScreenCapture
    {
        public bool Running;
        public NativeCamera[] Cameras() => [new("camera:front", "Frontal")];
        public async Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output,
            Action<string?> stopped, CancellationToken ct = default)
        {
            Check(options.Source == "camera:front" && !options.ShareAudio && options.VirtualDeviceSession != null,
                "Unexpected camera source.");
            Running = true;
            await output(packet);
            return new("fixture", 1, 640, 360, 30, "avc1", null, 1);
        }
        public void Resume() { }
        public Task StopAsync() { Running = false; return Task.CompletedTask; }
    }

    internal sealed class StreamingCamera : IPlatformScreenCapture
    {
        private readonly CancellationTokenSource _stop = new();
        private Task? _sender;
        public NativeCamera[] Cameras() => [new("camera:test", "Test")];
        public Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output,
            Action<string?> stopped, CancellationToken ct = default)
        {
            using var input = typeof(NativeVideoRuntime).Assembly.GetManifestResourceStream("QuicNet.NativeVideo.Probes.json")!;
            var packets = JsonSerializer.Deserialize(input, NativeVideoJsonContext.Default.NativeVideoFixtureArray)!
                .Single(f => f.codecId == 1).packets.Select(Convert.FromBase64String).ToArray();
            _sender = Task.Run(async () =>
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
                for (int i = 0; !lifetime.IsCancellationRequested; i++)
                {
                    await output(packets[i % packets.Length]);
                    await Task.Delay(33, lifetime.Token);
                }
            });
            return Task.FromResult(new NativeScreenProfile("fixture", 1, 640, 360, 30, "avc1", null, 1));
        }
        public void Resume() { }
        public async Task StopAsync()
        {
            _stop.Cancel();
            try { await _sender!; } catch (OperationCanceledException) { }
            _stop.Dispose();
        }
    }

    internal static async Task RunAsync()
    {
        using var input = typeof(NativeVideoRuntime).Assembly.GetManifestResourceStream("QuicNet.NativeVideo.Probes.json")!;
        var frames = JsonSerializer.Deserialize(input, NativeVideoJsonContext.Default.NativeVideoFixtureArray)!
            .Single(f => f.codecId == 1).packets.Select(Convert.FromBase64String).ToArray();
        var annex = WindowsVirtualDevices.AnnexB(frames[0]);
        var android = new NativeCapturePacketizer(1, 640, 360, 1).Packet(annex, 0, true)!;
        Check(WindowsVirtualDevices.AnnexB(android).AsSpan().EndsWith(annex), "Android Annex B changed.");
        foreach (byte[] header in new byte[][] { [2,0,0,0,20], [1,0,33,0,0], [3,0,0,0,32], [1,255,255,255,255] })
        {
            try { VirtualDeviceHandler.FrameLength(1, header); throw new Exception("Invalid frame accepted."); }
            catch (InvalidDataException) { }
        }
        var nv12 = new byte[ObsCamera.FrameBytes];
        Array.Fill(nv12, (byte)128, 1280 * 720, 1280 * 360);
        nv12[0] = 235;
        var thumbnail = WindowsVirtualDevices.Thumbnail(nv12);
        Check(thumbnail.Length == 160 * 90 * 4 && thumbnail[..8].SequenceEqual(new byte[] {255,255,255,255,0,0,0,255}),
            "Unexpected preview format or color conversion.");
        var audio = new Audio();
        Check(WindowsVirtualDevices.CableId(audio) == null, "Default speaker selected.");
        Check(!WindowsVirtualDevices.OnlyRemotePlayback(audio, true),
            "Multiple outputs misreported as a single RDP endpoint.");
        audio.RemoteOnly = true;
        Check(WindowsVirtualDevices.CableId(audio) == null, "Remote playback selected instead of the cable.");
        Check(WindowsVirtualDevices.OnlyRemotePlayback(audio, true),
            "Default aliases masked the single RDP output.");
        Check(!WindowsVirtualDevices.OnlyRemotePlayback(audio, false),
            "RDP instructions shown for a local session.");
        audio.RemoteOnly = false;
        audio.Cable = true;
        Check(WindowsVirtualDevices.CableId(audio) == "1", "VB-CABLE not selected.");
        Check(!WindowsRdpAudioTrial.Result(0, audio).success, "A playback endpoint alone is not a microphone.");
        audio.CableMic = true;
        Check(WindowsRdpAudioTrial.Result(0, audio).success, "Available cable not recognized.");
        foreach (var code in new[] { 10, 11, 12, 1 })
            Check(!WindowsRdpAudioTrial.Result(code, audio).success, "Failed RDP trial reported success.");
        audio.CableMic = false;
        var camera = new Camera(android);
        string directory = Directory.CreateTempSubdirectory("qp-device-").FullName;
        try
        {
            CheckAudioDefaults(directory);
            CheckInstallers(directory);
            using var node = new QuicPunch.QuicPunch(appDataPath: directory, listeningPort: 0);
            await CheckLocalApiAsync(node, directory);
            await CheckLocalApiAsync(node, directory, temporary:true);
            using var store = new PeerStore(Path.Combine(directory, "devices.db"), watch:false);
            typeof(QuicPunch.QuicPunch).GetProperty(nameof(node.PeerStore))!.SetValue(node, store);
            using var peer = new PeerInfo().SetCertificateHash(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            using var devices = new VirtualDeviceHandler(node, () => camera, () => null) { CreateMicrophone = () => audio };
            Check(devices.IncomingSessionPolicy(peer) == false, "Untrusted peer allowed.");
            store.AddOrUpdate([IPAddress.Loopback], [4355], peer.CertHash, save:true);
            Check(devices.IncomingSessionPolicy(peer) == false, "Saving a device granted access.");
            node.TrustPeer(peer.CertHash);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            bool promoted = false;
            foreach (byte mask in new byte[] { 0, 4, 3, 1, 1, 2, 1, 2, 3 })
            {
                bool admin = store.IsAdministrator(peer.CertHash);
                using var client = new TcpClient();
                await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
                using var server = await listener.AcceptTcpClientAsync(ct);
                var stream = client.GetStream();
                await stream.WriteAsync(new byte[] { 1, mask }, ct);
                var task = devices.ServeAsync(server.GetStream(), peer, ct);
                if (mask is 0 or 4)
                {
                    await task.WaitAsync(ct);
                    Check(devices.Status.session == null, "Invalid request admitted.");
                    continue;
                }
                while (devices.Status.session == null && !task.IsCompleted) await Task.Delay(5, ct);
                var status = devices.Status;
                var s = status.session ?? throw new Exception("Missing device session.");
                var serialized = JsonSerializer.Serialize(status, SharedJson.Options);
                Check(JsonSerializer.Deserialize<VirtualDeviceStatus>(serialized, SharedJson.Options) == status, "Status contract failed.");
                if (!admin)
                {
                    Check(s.phase == "pending" && !audio.Capturing && !camera.Running, "Capture before permission.");
                    try { devices.Respond(Guid.NewGuid(), "accept"); throw new Exception("Stale grant accepted."); }
                    catch (ArgumentException) { }
                    if (!promoted && mask == 1)
                    {
                        devices.RefreshAuthorization(peer.CertHash);
                        Check(devices.Status.session?.phase == "pending", "Friend bypassed consent.");
                        store.SetProfile(peer.CertHash, PeerProfile.Administrator);
                        devices.RefreshAuthorization(peer.CertHash);
                        Check(devices.Status.session?.administrator == true, "Pending grant not applied.");
                        promoted = true;
                    }
                    else devices.Respond(s.id, mask == 3 ? "deny" : "accept");
                }
                byte[] result = new byte[1];
                await stream.ReadExactlyAsync(result, ct);
                if (mask == 3 && !admin)
                {
                    await task.WaitAsync(ct);
                    Check(result[0] == 4 && !camera.Running && !audio.Capturing, "Denial ignored.");
                    continue;
                }
                Check(result[0] == 3 && audio.Capturing == s.microphone && camera.Running == s.camera, "Wrong devices opened.");
                int received = 0;
                while (received != mask)
                {
                    byte[] header = new byte[5];
                    await stream.ReadExactlyAsync(header, ct);
                    byte[] payload = new byte[VirtualDeviceHandler.FrameLength(mask, header)];
                    await stream.ReadExactlyAsync(payload, ct);
                    received |= header[0];
                    if (header[0] == 1) Check(payload.SequenceEqual(android), "Camera frame mismatch.");
                    else
                    {
                        using var decoder = new OpusVoiceCodec();
                        Check(decoder.Decode(payload).Length == 480, "Wrong microphone frame.");
                    }
                }
                if (admin)
                {
                    Check(s.administrator, "Administrator not recognized.");
                    store.SetProfile(peer.CertHash, PeerProfile.Friend);
                    devices.RefreshAuthorization(peer.CertHash);
                }
                else if (mask == 1 && devices.Status.session?.administrator == true)
                {
                    store.SetProfile(peer.CertHash, PeerProfile.Friend);
                    devices.RefreshAuthorization(peer.CertHash);
                }
                else if (mask == 1) devices.Respond(s.id, "stop");
                else stream.Close();
                await task.WaitAsync(ct);
                Check(devices.Status.session == null && !camera.Running && !audio.Capturing, "Capture leaked.");
                if (mask == 2 || admin) store.SetProfile(peer.CertHash, PeerProfile.Administrator);
            }
            await CheckDatagramMicrophoneAsync(node, store, peer);
        }
        finally { Directory.Delete(directory, true); }
        if (OperatingSystem.IsWindows() && File.Exists(FfmpegScreenEncoder.Executable))
            await TestCameraAsync(frames);
        else if (Environment.GetEnvironmentVariable("QUICNET_TEST_OBS") == "1")
            throw new Exception("Testing DirectShow requires Windows and FFmpeg.");
    }

    // Two ends of a datagram path that loses what it is told to.
    private sealed class Datagrams(Func<int, bool> lost) : IQuicDatagramChannel
    {
        private int _sent;
        public Datagrams? Other;
        public bool IsSendEnabled => true;
        public bool IsReceiveEnabled => true;
        public ushort MaxSendDatagramLength => 1200;
        public System.Threading.Channels.Channel<byte[]> IncomingDatagrams => throw new NotSupportedException();
        public event Action<byte[]>? OnDatagramReceived;
        public event Action<IPEndPoint>? OnPeerAddressChanged { add { } remove { } }
        public bool Listening => OnDatagramReceived != null;
        public bool Send(ReadOnlySpan<byte> datagram)
        {
            if (!lost(_sent++)) Other!.OnDatagramReceived?.Invoke(datagram.ToArray());
            return true;
        }
        public void Dispose() { }
    }

    private sealed class SpeakingMicrophone : INativeAudioBackend
    {
        public Action<short[]>? Captured;
        public readonly List<short[]> Played = [];
        public string Name => "Test";
        public bool IsSupported => true;
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => [];
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => [];
        public bool StartCapture(Action<short[]> onPcmSamples, string? deviceId = null) { Captured = onPcmSamples; return true; }
        public void StopCapture() => Captured = null;
        public bool StartPlayback(string? deviceId = null) => true;
        public void StopPlayback() { }
        public void PlaySamples(short[] pcmSamples) { lock (Played) Played.Add(pcmSamples); }
        public void Dispose() { }
    }

    // The microphone starts on the stream, moves to datagrams once greeted and survives bursts of losses.
    private static async Task CheckDatagramMicrophoneAsync(QuicPunch.QuicPunch node, PeerStore store, PeerInfo peer)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        store.SetProfile(peer.CertHash, PeerProfile.Administrator);
        using var microphone = new SpeakingMicrophone();
        using var devices = new VirtualDeviceHandler(node, () => null, () => null) { CreateMicrophone = () => microphone };
        var sending = new Datagrams(n => n > 20 && n % 25 is 3 or 4 or 5);
        var receiving = new Datagrams(_ => false) { Other = sending };
        sending.Other = receiving;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var framed = new List<byte[]>();
        using var lifetime = new CancellationTokenSource();
        using var cable = new SpeakingMicrophone();
        await using var output = new WindowsVirtualDevices();
        output.StartAudio(cable, lifetime);
        receiving.OnDatagramReceived += data => { lock (framed) framed.Add(data); output.Audio(data); };
        await stream.WriteAsync(new byte[] { 1, 2 }, ct);
        var task = devices.ServeAsync(server.GetStream(), peer, ct, sending);
        byte[] result = new byte[1], header = new byte[5];
        await stream.ReadExactlyAsync(result, ct);
        Check(result[0] == 3 && sending.Listening, "The microphone did not start.");
        async Task<(byte Kind, byte[] Data)> ReadAsync()
        {
            await stream.ReadExactlyAsync(header, ct);
            var payload = new byte[VirtualDeviceHandler.FrameLength(2, header)];
            await stream.ReadExactlyAsync(payload, ct);
            return (header[0], payload);
        }
        for (int i = 0; i < 5; i++)
        {
            microphone.Captured!(OpusCodecTests.Voice(i));
            var (kind, data) = await ReadAsync();
            Check(kind == 2 && data[0] == OpusVoiceCodec.CodecOpus && framed.Count == 0, "An older receiver would not hear the microphone.");
            output.Audio(data);
        }
        receiving.Send([9]);
        microphone.Captured!(OpusCodecTests.Voice(5));
        Check((await ReadAsync()).Kind == 2, "Something other than the greeting moved the microphone.");
        receiving.Send([1]);
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 300; i++)
        {
            microphone.Captured!(OpusCodecTests.Voice(6 + i));
            if (i == 0) Check((await ReadAsync()) is (4, { Length: 0 }), "The session was not kept alive.");
            int wait = (i + 1) * 10 - (int)clock.ElapsedMilliseconds;
            if (wait > 0) await Task.Delay(wait, ct);
        }
        for (int i = 0; i < 2; i++) Check((await ReadAsync()).Kind == 4, "The session was not kept alive.");
        await Task.Delay(100, ct);
        output.Audio(new OpusVoiceCodec().Encode(new short[480]));
        int summaries, packets;
        lock (framed) { packets = framed.Count; summaries = framed.Count(p => OpusVoiceCodec.HasSummary(p)); }
        Check(packets is > 230 and < 280 && summaries > packets * 0.4 && summaries < packets * 0.6, $"Unexpected datagrams: {packets}, {summaries} with a summary.");
        var statistics = output.AudioStatistics;
        // Playback runs in real time here; the redundancy suite measures recovery with a simulated clock.
        Check(statistics.RecoveredPackets >= 10 && statistics.InvalidPackets == 0,
            $"Lost speech was not rebuilt: {statistics}");
        Check(statistics.BufferedMs < 170 && !lifetime.IsCancellationRequested, "The delay is not bounded.");
        lock (cable.Played) Check(cable.Played.Count > 250 && cable.Played.Skip(100).Take(150).Count(f => f.All(v => v == 0)) < 30, "The cable did not receive the voice.");
        devices.Respond(devices.Status.session!.id, "stop");
        await task.WaitAsync(ct);
        Check(!sending.Listening && devices.Status.session == null, "The datagram listener leaked.");
        Console.WriteLine($"PASS microphone datagrams: {packets} packets, {statistics.RecoveredPackets} lost frames rebuilt, {statistics.ConcealedPackets} concealed; older receivers stay on the stream.");
    }

    private static void CheckInstallers(string directory)
    {
        var obs = WindowsVirtualDeviceInstaller.ObsStartInfo("winget-fixture.exe");
        Check(!obs.UseShellExecute && obs.ArgumentList.SequenceEqual(new[] { "install", "--id", "OBSProject.OBSStudio",
            "--exact", "--source", "winget", "--silent", "--disable-interactivity", "--no-upgrade" }), "Unexpected OBS command.");
        var target = Path.Combine(directory, "cable");
        try { WindowsVirtualDeviceInstaller.PrepareCable([0,1,2], target); throw new Exception("Untrusted package accepted."); }
        catch (InvalidDataException) { }
        Check(!Directory.Exists(target), "Unverified package extracted.");
        // Optional offline check of the actual vendor ZIP. Never launch the installer.
        if (Environment.GetEnvironmentVariable("QUICNET_TEST_VBCABLE_ZIP") is { Length: > 0 } path)
        {
            var start = WindowsVirtualDeviceInstaller.PrepareCable(File.ReadAllBytes(path), target);
            Check(start.UseShellExecute && start.Verb == "runas" && start.WorkingDirectory == target &&
                start.FileName == Path.Combine(target, "VBCABLE_Setup_x64.exe") && File.Exists(start.FileName) &&
                File.Exists(Path.Combine(target, "vbMmeCable64_win10.inf")), "Incomplete VB-CABLE setup.");
        }
    }

    private static async Task CheckLocalApiAsync(QuicPunch.QuicPunch node, string directory, bool temporary = false)
    {
        using var voice = new VoiceCallHandler(node, new Audio());
        using var speed = new SpeedTestHandler();
        using var cts = new CancellationTokenSource();
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        int number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var server = new WebUiServer(node, new ChatHandler(), voice, speed,
            new AppPreferencesStore(Path.Combine(directory, "preferences.json")), cts, port:number, temporary:temporary);
        server.Start();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.Url) };
            client.SignIn(server);
            const string api = "api/voice/virtual-devices";
            using var support = JsonDocument.Parse(await client.GetStringAsync(api + "/support"));
            Check(support.RootElement.GetProperty("receiver").GetBoolean() == OperatingSystem.IsWindows(), "Wrong receiver platform.");
            using var preview = await client.GetAsync(api + "/preview?session=" + Guid.NewGuid());
            Check(preview.StatusCode == HttpStatusCode.NoContent && preview.Headers.CacheControl?.NoStore == true &&
                (await preview.Content.ReadAsByteArrayAsync()).Length == 0, "Inactive preview must be empty and uncacheable.");
            using var denied = await client.PostAsync(api, new StringContent("{}"));
            Check(denied.StatusCode == HttpStatusCode.Forbidden, "CSRF token not enforced.");
            using var installDenied = await client.PostAsync(api + "/install", new StringContent("{}"));
            Check(installDenied.StatusCode == HttpStatusCode.Forbidden, "Installation without CSRF token allowed.");
            using var trialDenied = await client.PostAsync(api + "/rdp-audio", new StringContent("{}"));
            Check(trialDenied.StatusCode == HttpStatusCode.Forbidden, "Missing CSRF guard for RDP.");
            client.DefaultRequestHeaders.Add("X-QuicPunch-CSRF", server.CsrfToken);
            if (temporary)
            {
                var state = support.RootElement;
                Check(state.GetProperty("cameraInstall").ValueKind == JsonValueKind.Null &&
                    state.GetProperty("microphoneInstall").ValueKind == JsonValueKind.Null, "Temporary session offered installation.");
                using var blocked = await client.PostAsync(api + "/install", new StringContent("{}"));
                Check(blocked.StatusCode == HttpStatusCode.Forbidden, "Temporary session allowed installation.");
                Check(!state.GetProperty("canTestRdpAudio").GetBoolean(), "Temporary session offered RDP changes.");
                using var trialBlocked = await client.PostAsync(api + "/rdp-audio", new StringContent("{}"));
                Check(trialBlocked.StatusCode == HttpStatusCode.Forbidden, "Temporary session allowed RDP changes.");
                return;
            }
            foreach (var body in new[] { "{}", "[]", """{"confirmed":false}""", """{"confirmed":"true"}""" })
            {
                using var trial = await client.PostAsync(api + "/rdp-audio", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
                Check(trial.StatusCode == HttpStatusCode.BadRequest, "RDP test accepted missing or invalid confirmation.");
            }
            foreach (string invalid in new[] { "{}", "[]", """{"component":"obs"}""",
                """{"component":"vbcable","confirmed":false}""", """{"component":"ffmpeg","confirmed":"true"}""",
                """{"component":"arbitrary.exe","confirmed":true}""" })
            {
                using var result = await client.PostAsync(api + "/install", new StringContent(invalid, System.Text.Encoding.UTF8, "application/json"));
                Check(result.StatusCode == HttpStatusCode.BadRequest, "Invalid installation request accepted.");
            }
            foreach (string invalid in new[] { "{}", "[]", """{"action":"accept","id":"00000000-0000-0000-0000-000000000001"}""",
                """{"action":"request","peerId":"00000000-0000-0000-0000-000000000001","camera":false,"microphone":false}""" })
            {
                using var result = await client.PostAsync(api, new StringContent(invalid, System.Text.Encoding.UTF8, "application/json"));
                Check(result.StatusCode == HttpStatusCode.BadRequest, "Invalid command accepted.");
            }
            Check(JsonSerializer.Deserialize<VirtualDeviceStatus>(await client.GetStringAsync(api), SharedJson.Options)?.session == null,
                "Unexpected device session.");
        }
        finally { server.Stop(); cts.Cancel(); }
    }

    private static async Task TestCameraAsync(byte[][] frames)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        bool directShow = Environment.GetEnvironmentVariable("QUICNET_TEST_OBS") == "1";
        string name = directShow ? "OBSVirtualCamVideo" : "QuicNetTest-" + Guid.NewGuid();
        await using var devices = new WindowsVirtualDevices();
        devices.Open(true, false, timeout, name);
        using var mapping = MemoryMappedFile.OpenExisting(name);
        using var reader = mapping.CreateViewAccessor();
        try { using var other = new ObsCamera(name); throw new Exception("Second writer allowed."); }
        catch (IOException) { }
        for (int i = 0; i < 4; i++)
            foreach (var packet in frames) await devices.VideoAsync(packet, timeout.Token);
        while (devices.LastPicture == 0) await Task.Delay(20, timeout.Token);
        Check(reader.ReadInt32(8) == 2 && reader.ReadInt32(28) == 1280 && reader.ReadInt32(32) == 720,
            "Virtual camera format or state mismatch.");
        long offset = reader.ReadInt32(12 + reader.ReadUInt32(4) % 3 * 4);
        Check(reader.ReadInt64(offset) > 0 && reader.ReadByte(offset + 32 + 1280 * 720) > 0, "Missing NV12 data.");
        if (directShow)
        {
            Check(WindowsVirtualDevices.Support().cameraError == null, "OBS or FFmpeg missing.");
            var info = new ProcessStartInfo(FfmpegScreenEncoder.Executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "-nostdin", "-loglevel", "error", "-f", "dshow", "-video_size", "1280x720",
                "-i", "video=OBS Virtual Camera", "-frames:v", "1", "-pix_fmt", "nv12", "-f", "rawvideo", "pipe:1" })
                info.ArgumentList.Add(arg);
            using var consumer = Process.Start(info)!;
            try
            {
                var errors = consumer.StandardError.ReadToEndAsync(timeout.Token);
                var image = new byte[ObsCamera.FrameBytes];
                var read = consumer.StandardOutput.BaseStream.ReadExactlyAsync(image, timeout.Token).AsTask();
                for (int i = 0; !read.IsCompleted; i++)
                {
                    await devices.VideoAsync(frames[i % frames.Length], timeout.Token);
                    await Task.Delay(33, timeout.Token);
                }
                await consumer.WaitForExitAsync(timeout.Token);
                Check(consumer.ExitCode == 0, await errors);
                await read;
                Check(image.Any(v => v > 150), "Empty DirectShow frame.");
                Console.WriteLine("DirectShow read a 1280x720 NV12 frame from OBS Virtual Camera.");
            }
            finally { if (!consumer.HasExited) consumer.Kill(); }
        }
        timeout.Cancel();
    }
}
