using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using QuicPunch;
using QuicPunch.Multiplexer;
using QuicNet.Protocols;
using QuicNet.Video;
using QuicConnection = QuicPunch.QuicConnection;
using NativeQuicConnection = System.Net.Quic.QuicConnection;

namespace QuicPunchTests.Tests;

public static class ScreenShareTests
{
    private static X509Certificate2 GenerateTestCert()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=ScreenShareNode", ecdsa, HashAlgorithmName.SHA256);
        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
    }

    // Interfaces that do not send the choice keep allowing the request, and a kept 96 kbps was the old default, not a choice.
    private static void TestStoredChoices()
    {
        static ScreenEncoderOptions Read(string json)
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return QuicNet.WebUi.WebUiContext.ReadJsonValue<ScreenEncoderOptions>(document.RootElement,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        }
        if (!Read("{\"source\":\"desktop\"}").AllowControl) throw new Exception("Remote control was disabled by an interface that does not know the choice.");
        if (Read("{\"source\":\"desktop\",\"allowControl\":false}").AllowControl) throw new Exception("Disabling remote control was ignored.");

        string path = Path.Combine(Path.GetTempPath(), "quicnet-choices-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"ScreenAudioBitrate\":96000}");
            if (new QuicNet.Settings.AppPreferencesStore(path).Snapshot().ScreenAudioBitrate != 128_000) throw new Exception("The old default bitrate was kept.");
            File.WriteAllText(path, "{\"ScreenAudioBitrate\":96000,\"MediaDefaultsVersion\":1}");
            if (new QuicNet.Settings.AppPreferencesStore(path).Snapshot().ScreenAudioBitrate != 96_000) throw new Exception("A chosen bitrate was replaced.");
        }
        finally { File.Delete(path); }
    }

    public static async Task RunAsync()
    {
        TestDecoderProbeContracts();
        TestRemoteDesktopInputValidation();
        TestStoredChoices();
        await ScreenPreviewTransportTests.RunAsync();
        if (!VoiceCallHandler.ActiveCalls.IsEmpty) throw new Exception("Screen test requires isolated call state.");
        try
        {
            await VoiceCallHandler.StartScreenShareAsync(kind: "camera");
            throw new Exception("Video started without a call.");
        }
        catch (InvalidOperationException) { }
        if (VoiceCallHandler.IsLocalScreenSharing) throw new Exception("Rejected video start changed sharing state.");
        // Initialize the application's OpenSSL MsQuic before System.Net.Quic loads its backend.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(QuicPunchConnection).TypeHandle);
        Console.WriteLine("==================================================");
        Console.WriteLine("     SCREEN SHARING PROTOCOL VERIFICATION TESTS    ");
        Console.WriteLine("==================================================");

        await Test_ScreenShare_FramingAndStreamingAsync();

        Console.WriteLine("==================================================");
        Console.WriteLine("     ALL SCREEN SHARING TESTS PASSED!             ");
        Console.WriteLine("==================================================");
    }

    private static void TestDecoderProbeContracts()
    {
        var request = Guid.NewGuid();
        var reply = new QuicNet.Serialization.ScreenDecoderProbeReplyMessage(request, true,
            new("hvc1.1.6.L120.90", 1920, 1080, "prefer-software", "GPU rechazada; CPU aceptada."));
        var json = System.Text.Json.JsonSerializer.Serialize(reply, QuicNet.Serialization.SharedJson.Options);
        var parsed = System.Text.Json.JsonSerializer.Deserialize<QuicNet.Serialization.ScreenDecoderProbeReplyMessage>(json, QuicNet.Serialization.SharedJson.Options);
        if (parsed != reply) throw new Exception("Decoder diagnostics did not survive the generated JSON contract.");
        // Old receivers send only the two original fields. Their replies remain valid.
        var legacy = System.Text.Json.JsonSerializer.Deserialize<QuicNet.Serialization.ScreenDecoderProbeReplyMessage>(
            "{\"requestId\":\"" + request + "\",\"supported\":true}", QuicNet.Serialization.SharedJson.Options);
        if (legacy?.requestId != request || legacy.supported != true || legacy.diagnostic != null)
            throw new Exception("Legacy decoder replies must not require diagnostics.");
    }

    private static void TestRemoteDesktopInputValidation()
    {
        var click = new RemoteDesktopInput("down", .25, .75, 0);
        var text = new RemoteDesktopInput("text", text: "móvil 🌍");
        if (!WindowsRemoteInput.IsValid(click) || !WindowsRemoteInput.IsValid(text) ||
            !WindowsRemoteInput.IsValid(new("keydown", key: "KeyA")) ||
            !WindowsRemoteInput.IsValid(new("keyup", key: "ControlLeft")) ||
            WindowsRemoteInput.IsValid(click with { x = double.NaN }) ||
            WindowsRemoteInput.IsValid(click with { y = -0.1 }) ||
            !WindowsRemoteInput.IsValid(click with { button = 4 }) || WindowsRemoteInput.IsValid(click with { button = 5 }) ||
            !WindowsRemoteInput.IsValid(new("move", relative: true, dx: -40)) || WindowsRemoteInput.IsValid(new("move", relative: true)) ||
            WindowsRemoteInput.IsValid(new("move", relative: true, dx: 5000)) || !WindowsRemoteInput.IsValid(new("down", -1, relative: true)) ||
            WindowsRemoteInput.IsValid(new("text", text: "line\nbreak")) ||
            WindowsRemoteInput.IsValid(new("key", key: "Ctrl+Alt+F12")) ||
            WindowsRemoteInput.IsValid(new("keydown", key: "F25")))
            throw new Exception("Remote input validation did not enforce the input shape.");
    }

    private static async Task Test_ScreenShare_FramingAndStreamingAsync()
    {
        Console.Write("[TEST] VoiceCallHandler screen sharing framing and frame delivery... ");

        using var serverCert = GenerateTestCert();
        using var clientCert = GenerateTestCert();

        using var setupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var nativePair = await Fixtures.NativeBridgePair.CreateAsync(setupDeadline.Token);
        var serverQuicConn = nativePair.Server;
        var clientQuicConn = nativePair.Client;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var dummyQcc = new QuicPunch.QuicPunch(cts.Token) { PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

        using var handlerServer = new VoiceCallHandler(dummyQcc, new QuicPunch.Audio.NullAudioBackend());
        using var handlerClient = new VoiceCallHandler(dummyQcc, new QuicPunch.Audio.NullAudioBackend());

        var serverPeer = new PeerInfo { Name = "Bob (Viewer)" }.SetCertificateHash(QuicPunch.Helpers.Sha3Crypto.Hash256(serverCert.GetPublicKey()));
        var clientPeer = new PeerInfo { Name = "Alice (Screen Sharer)" }.SetCertificateHash(QuicPunch.Helpers.Sha3Crypto.Hash256(clientCert.GetPublicKey()));

        var serverMux = new QuicPeerMultiplexer(
            serverQuicConn,
            clientPeer,
            isServer: true,
            protocolLookup: id => id == handlerServer.ProtocolId ? handlerServer : null,
            accessCheck: _ => true
        );

        var clientMux = new QuicPeerMultiplexer(
            clientQuicConn,
            serverPeer,
            isServer: false,
            protocolLookup: id => id == handlerClient.ProtocolId ? handlerClient : null,
            accessCheck: _ => true
        );

        await serverMux.StartAsync();
        await clientMux.StartAsync();

        var tcsStarted = new TaskCompletionSource<(int width, int height, byte codecId, byte fps)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcsFrame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcsAudio = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcsStopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        handlerServer.OnScreenShareStarted += (peer, w, h, c, f) => tcsStarted.TrySetResult((w, h, c, f));
        handlerServer.OnScreenFrameReceived += (peer, codecId, data) => tcsFrame.TrySetResult(data);
        handlerServer.OnScreenAudioReceived += (peer, data) => tcsAudio.TrySetResult(data);
        handlerServer.OnScreenShareStopped += (peer) => tcsStopped.TrySetResult(true);

        // Open virtual session for VoiceCallHandler from client to server
        var clientSessionConn = await clientMux.OpenVirtualSessionAsync(handlerClient.ProtocolId);
        var clientAppStream = await clientSessionConn.OpenOutboundStreamAsync(QuicPunch.QuicStreamType.Bidirectional);

        using var clientHandlerCts = new CancellationTokenSource();
        _ = Task.Run(() => handlerClient.HandleAsync(clientSessionConn, clientAppStream, serverPeer, clientHandlerCts.Token));

        // Wait for both sides to register active call session
        for (int i = 0; i < 50 && (!VoiceCallHandler.ActiveCalls.ContainsKey(serverPeer.Id) || !VoiceCallHandler.ActiveCalls.ContainsKey(clientPeer.Id)); i++)
        {
            await Task.Delay(50);
        }

        // The optional tail preserves the legacy masks/control byte and bounds GPU hints to supported codecs.
        await VoiceCallHandler.SetLocalScreenCodecCapabilitiesAsync(2, 2, 34);
        for (int i = 0; i < 50 && VoiceCallHandler.ActiveCalls.Values.Any(s => s.RemoteScreenDecoderHardwarePreferenceMask != 2); i++) await Task.Delay(20);
        if (VoiceCallHandler.ActiveCalls.Values.Any(s => !s.RemoteScreenCapabilitiesReceived || s.RemoteScreenDecoderHardwarePreferenceMask != 2 || s.RemoteScreenControlVersion != VoiceCallHandler.VideoReceptionVersion))
            throw new Exception("Receiver GPU preferences did not survive the capability frame.");
        await VoiceCallHandler.SetLocalScreenCodecCapabilitiesAsync(2, 0);
        for (int i = 0; i < 50 && VoiceCallHandler.ActiveCalls.Values.Any(s => s.RemoteScreenDecoderHardwarePreferenceMask != null || s.RemoteScreenDecoderCodecMask != 0); i++) await Task.Delay(20);
        if (VoiceCallHandler.ActiveCalls.Values.Any(s => !s.RemoteScreenCapabilitiesReceived || s.RemoteScreenDecoderHardwarePreferenceMask != null || s.RemoteScreenDecoderCodecMask != 0))
            throw new Exception("Legacy/no-decoder report retained stale GPU support or became unknown.");

        // 1. Trigger Screen Share Start from Alice (client) with H.264 (codecId=1) at 60 FPS
        await VoiceCallHandler.StartScreenShareAsync(1920, 1080, codecId: 1, fps: 60);
        var (recvW, recvH, recvCodec, recvFps) = await tcsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (recvW != 1920 || recvH != 1080 || recvCodec != 1 || recvFps != 60)
            throw new Exception($"Expected 1920x1080 codec 1 at 60fps, got {recvW}x{recvH} codec {recvCodec} at {recvFps}fps");

        // 2. Send dummy JPEG video frame
        byte[] dummyJpeg = new byte[1024];
        dummyJpeg[0] = 0xFF; dummyJpeg[1] = 0xD8; // JPEG SOI marker
        dummyJpeg[^2] = 0xFF; dummyJpeg[^1] = 0xD9; // JPEG EOI marker
        Random.Shared.NextBytes(dummyJpeg.AsSpan(2, 1020));

        await VoiceCallHandler.SendScreenFrameAsync(dummyJpeg);
        byte[] recvFrame = await tcsFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (recvFrame.Length != dummyJpeg.Length || recvFrame[0] != 0xFF || recvFrame[1] != 0xD8)
            throw new Exception("Received frame corrupted or size mismatch!");

        // 3. Captured PCM crosses the network as Opus and arrives as PCM of the same duration.
        byte[] dummyPcm = ScreenAudioTests.Tone(960); // 20ms @ 48kHz mono Int16
        for (int i = 0; i < 50 && VoiceCallHandler.ActiveCalls.Values.Any(s => !s.SupportsOpusScreenAudio); i++) await Task.Delay(20);
        if (VoiceCallHandler.ActiveCalls.Values.Any(s => !s.SupportsOpusScreenAudio))
            throw new Exception("Peers did not announce Opus screen audio.");
        await VoiceCallHandler.SendScreenAudioAsync(dummyPcm);
        byte[] recvAudio = await tcsAudio.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (recvAudio.Length != dummyPcm.Length || recvAudio.SequenceEqual(dummyPcm))
            throw new Exception("Screen audio did not go through the Opus encoder and decoder.");

        // An older peer never announces Opus: it gets no audio instead of raw PCM.
        int legacyAudio = 0;
        void CountLegacy(PeerInfo _, byte[] __) => Interlocked.Increment(ref legacyAudio);
        handlerServer.OnScreenAudioReceived += CountLegacy;
        var viewer = VoiceCallHandler.ActiveCalls[serverPeer.Id];
        var other = VoiceCallHandler.ActiveCalls[clientPeer.Id];
        // Each side tells the other its part of the delay, and only to a version that understands it.
        var known = viewer.NativeVideoCapabilities;
        handlerClient.PlatformScreenProfile = new("fixture", 1, 1920, 1080, 60, "avc1", null, 7);
        viewer.NativeVideoCapabilities = new(true, "fixture", 2, 2, [], receiveReportVersion: 1);
        await viewer.SendScreenTimingAsync();
        await Task.Delay(150);
        if (other.ReceivedScreenTiming != null) throw new Exception("An older viewer received the delay message.");
        viewer.NativeVideoCapabilities = viewer.NativeVideoCapabilities with { timingReportVersion = 1 };
        await viewer.SendScreenTimingAsync();
        for (int i = 0; i < 100 && other.ReceivedScreenTiming == null; i++) await Task.Delay(20);
        if (other.ReceivedScreenTiming is not { generation: 7, networkMs: >= 0 }) throw new Exception("The delay of the sender did not arrive.");
        (viewer.NativeVideoCapabilities, handlerClient.PlatformScreenProfile) = (known, null);
        viewer.SupportsOpusScreenAudio = other.SupportsOpusScreenAudio = false;
        await VoiceCallHandler.SendScreenAudioAsync(dummyPcm);
        await Task.Delay(300);
        handlerServer.OnScreenAudioReceived -= CountLegacy;
        viewer.SupportsOpusScreenAudio = other.SupportsOpusScreenAudio = true;
        if (legacyAudio != 0) throw new Exception("Audio was sent to a peer that cannot decode Opus.");

        var previousStream = other.RemoteVideo!.streamId;
        if (!await handlerServer.SetVideoReceptionAsync(clientPeer.Id, false))
            throw new Exception("Video subscription capability was not negotiated.");
        for (int i = 0; i < 100 && viewer.PeerReceivesVideo; i++) await Task.Delay(20);
        if (viewer.PeerReceivesVideo || other.IsRemoteScreenSharing || !viewer.IsScreenShareAllowed ||
            !other.PeerReceivesVideo || !VoiceCallHandler.IsLocalScreenSharing)
            throw new Exception("Leaving a video changed the wrong direction or the sender's permission.");
        await viewer.DrainMediaAsync();
        var sent = viewer.VideoNetworkCounts;
        await VoiceCallHandler.SendScreenFrameAsync(dummyJpeg);
        await VoiceCallHandler.SendScreenAudioAsync(dummyPcm);
        await viewer.DrainMediaAsync();
        if (sent != viewer.VideoNetworkCounts) throw new Exception("Video still sent after unsubscribe.");
        if (other.UnwatchedVideo != "screen") throw new Exception("Leaving a video hid that it was still being shared.");
        int announced = 0, watched = 0;
        void CountAnnounced(PeerInfo _) => Interlocked.Increment(ref announced);
        void CountWatched(PeerInfo _, int __, int ___, byte ____, byte _____) => Interlocked.Increment(ref watched);
        handlerServer.OnUnwatchedVideoChanged += CountAnnounced;
        handlerServer.OnScreenShareStarted += CountWatched;
        VoiceCallHandler.SetPeerScreenShareAllowed(serverPeer.Id, false);
        for (int i = 0; i < 100 && Volatile.Read(ref announced) < 1; i++) await Task.Delay(20);
        if (other.UnwatchedVideo != null) throw new Exception("An ended video is still announced.");
        VoiceCallHandler.SetPeerScreenShareAllowed(serverPeer.Id, true);
        for (int i = 0; i < 100 && Volatile.Read(ref announced) < 2; i++) await Task.Delay(20);
        handlerServer.OnUnwatchedVideoChanged -= CountAnnounced;
        handlerServer.OnScreenShareStarted -= CountWatched;
        if (other.UnwatchedVideo != "screen" || watched != 0 || other.RemoteVideo != null)
            throw new Exception("A new video was not announced to someone who is not watching, or it was opened.");
        viewer.IsScreenShareAllowed = false;
        await handlerServer.SetVideoReceptionAsync(clientPeer.Id, true);
        for (int i = 0; i < 100 && !viewer.PeerReceivesVideo; i++) await Task.Delay(20);
        if (!viewer.PeerReceivesVideo || viewer.IsScreenShareAllowed || other.IsRemoteScreenSharing)
            throw new Exception("Resuming bypassed the sender's permission.");
        VoiceCallHandler.SetPeerScreenShareAllowed(serverPeer.Id, true);
        for (int i = 0; i < 100 && !other.IsRemoteScreenSharing; i++) await Task.Delay(20);
        if (!other.IsRemoteScreenSharing || other.RemoteVideo!.streamId == previousStream)
            throw new Exception("Resuming did not create a fresh stream.");
        other.RemoteScreenControlVersion = VoiceCallHandler.RemoteInputVersion;
        if (await handlerServer.SetVideoReceptionAsync(clientPeer.Id, false) || other.IsRemoteScreenSharing)
            throw new Exception("Legacy video pause should report local suppression only.");
        await handlerServer.SetVideoReceptionAsync(clientPeer.Id, true);
        if (!other.IsRemoteScreenSharing) throw new Exception("Legacy video could not resume locally.");
        other.RemoteScreenControlVersion = VoiceCallHandler.VideoReceptionVersion;

        // A receiver veto must not prevent the sender from announcing/encoding.
        // Both sessions reject video first, then one becomes compatible.
        foreach (var call in VoiceCallHandler.ActiveCalls.Values) call.IsScreenDecoderApproved = false;
        var unsupportedStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var compatibleFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var incompatibleAudio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool incompatibleVideoReceived = false;
        handlerServer.OnScreenShareStarted += (_, _, _, codec, _) => { if (codec == 5) unsupportedStart.TrySetResult(); };
        handlerClient.OnScreenFrameReceived += (_, _, _) => compatibleFrame.TrySetResult();
        handlerServer.OnScreenFrameReceived += (_, _, _) => incompatibleVideoReceived = true;
        handlerServer.OnScreenAudioReceived += (_, _) => incompatibleAudio.TrySetResult();
        await VoiceCallHandler.StartScreenShareAsync(1920, 1080, codecId: 5, fps: 60);
        await unsupportedStart.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!VoiceCallHandler.IsLocalScreenSharing || VoiceCallHandler.LocalScreenCodecId != 5)
            throw new Exception("An incompatible receiver stopped or changed the selected codec.");
        VoiceCallHandler.ActiveCalls[clientPeer.Id].IsScreenDecoderApproved = true;
        await VoiceCallHandler.SendScreenFrameAsync(dummyJpeg);
        await VoiceCallHandler.SendScreenAudioAsync(dummyPcm);
        await compatibleFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await incompatibleAudio.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (incompatibleVideoReceived) throw new Exception("Undecodable video was sent to the incompatible receiver.");
        foreach (var call in VoiceCallHandler.ActiveCalls.Values) call.IsScreenDecoderApproved = true;

        await TestRemoteScreenControlsAsync(dummyQcc, handlerServer, handlerClient, serverPeer, clientPeer);

        // 4. Trigger Screen Share Stop
        var cameraStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        handlerServer.OnScreenShareStarted += (peer, _, _, _, _) => cameraStarted.TrySetResult(VoiceCallHandler.ActiveCalls[peer.Id].RemoteVideoKind);
        await VoiceCallHandler.StartScreenShareAsync(640, 480, 1, 30, kind: "camera");
        if (await cameraStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)) != "camera") throw new Exception("Camera source kind was lost across QUIC.");
        var decoderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDecoder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int decoderCalls = 0;
        Task SlowDecoder(PeerInfo _, byte codec, byte[] data)
        { Interlocked.Increment(ref decoderCalls); decoderEntered.TrySetResult(); return releaseDecoder.Task; }
        handlerServer.OnScreenFrameReceivedAsync += SlowDecoder;
        try
        {
            await VoiceCallHandler.SendScreenFrameAsync(dummyJpeg);
            await decoderEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(350);
            for (int i = 0; i < 16; i++) await VoiceCallHandler.SendScreenFrameAsync(dummyJpeg);
            await Task.Delay(300);
            if (decoderCalls != 1) throw new Exception("A stalled decoder accumulated media callbacks after expiry.");
            await VoiceCallHandler.StopScreenShareAsync().WaitAsync(TimeSpan.FromSeconds(2));
            await tcsStopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { releaseDecoder.TrySetResult(); handlerServer.OnScreenFrameReceivedAsync -= SlowDecoder; }
        bool stopped = await tcsStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!stopped)
            throw new Exception("Did not receive ScreenShareStopped!");

        // Cleanup
        handlerServer.Hangup(clientPeer.Id);
        handlerClient.Hangup(serverPeer.Id);
        clientHandlerCts.Cancel();

        try { await serverMux.DisposeAsync(); } catch { }
        try { await clientMux.DisposeAsync(); } catch { }

        Console.WriteLine("PASSED");
    }

    private static async Task TestRemoteScreenControlsAsync(QuicPunch.QuicPunch qcc, VoiceCallHandler emitter,
        VoiceCallHandler viewer, PeerInfo emitterPeer, PeerInfo viewerPeer)
    {
        string directory = Path.Combine(Path.GetTempPath(), "qp_screen_control_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var store = new QuicPunch.Helpers.PeerStore(Path.Combine(directory, "peers.db"), watch: false);
        typeof(QuicPunch.QuicPunch).GetProperty(nameof(qcc.PeerStore))!.SetValue(qcc, store);
        try
        {
            var hash = viewerPeer.CertHash;
            store.AddOrUpdate([IPAddress.Loopback], [4333], hash, save: true);
            store.AddOrUpdate([IPAddress.Loopback], [4334], emitterPeer.CertHash, save: true);
            qcc.TrustPeer(hash);
            qcc.TrustPeer(emitterPeer.CertHash);
            emitter.ReportBrowserScreenSettings(new(), ["h264", "vp9"]);
            var caps = await viewer.RequestScreenControlAsync(emitterPeer.Id, "capabilities");
            if (!caps.Success || caps.Capabilities?.Backend != "browser" || !caps.Capabilities.Codecs.Contains("vp9") || caps.Capabilities.CanConfigure)
                throw new Exception("Emitter did not report its own capabilities and permission state.");
            var denied = await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", caps.Capabilities.Revision, new());
            if (denied.Code != "Denied") throw new Exception("Friend changed remote screen settings without permission.");
            store.Permissions.SetContactRule(hash, QuicPunch.Permissions.PermissionCatalog.ScreenConfigure, QuicPunch.Permissions.PermissionEffect.Allow);
            caps = await viewer.RequestScreenControlAsync(emitterPeer.Id, "capabilities");
            if (caps.Capabilities is not { CanConfigure: true, AdministersScreen: false })
                throw new Exception("An individual screen permission must not imply administrator access.");
            store.Permissions.SetContactRule(hash, QuicPunch.Permissions.PermissionCatalog.ScreenConfigure, null);
            store.GrantAdministrator(hash);
            var refusedInput = new TaskCompletionSource<RemoteInputStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewer.RemoteInputChanged += status =>
            {
                if (status.message != null) refusedInput.TrySetResult(status);
            };
            await viewer.RequestRemoteInputAsync(emitterPeer.Id);
            var refusal = await refusedInput.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (refusal.session != null || emitter.GetRemoteInputStatus().session != null)
                throw new Exception("Administrator obtained a remote-input session for a browser capture.");
            try
            {
                await viewer.ForwardRemoteInputAsync(Guid.NewGuid(), [new("text", text: "test")]);
                throw new Exception("Input was forwarded without an active grant.");
            }
            catch (ArgumentException) { }
            try
            {
                await viewer.SendRemoteClipboardAsync(Guid.NewGuid(), "text");
                throw new Exception("Clipboard text was sent without an active grant and opt-in.");
            }
            catch (ArgumentException) { }
            caps = await viewer.RequestScreenControlAsync(emitterPeer.Id, "capabilities");
            if (caps.Capabilities is not { CanConfigure: true, AdministersScreen: true })
                throw new Exception("Administrator cannot configure remote transmission.");
            var settings = new ScreenTransmissionSettings("vp9", 1280, 720, 30, 4_000_000);
            var conflict = await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", caps.Capabilities.Revision - 1, settings);
            if (conflict.Code != "Conflict") throw new Exception("Stale configuration overwrote the emitter's settings.");
            var unsupported = await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", caps.Capabilities.Revision,
                settings with { Codec = "hevc" });
            if (unsupported.Code != "Unsupported") throw new Exception("Unavailable codec was accepted.");
            bool acceptBrowserUpdate = true;
            emitter.OnBrowserScreenSettingsRequested += (senderId, requestId, requested) =>
            {
                _ = Task.Run(async () =>
                {
                    if (acceptBrowserUpdate)
                    {
                        await VoiceCallHandler.StartScreenShareAsync(requested.Width, requested.Height,
                            requested.Codec == "vp9" ? (byte)3 : (byte)1, (byte)requested.Fps);
                        emitter.ReportBrowserScreenSettings(requested, ["h264", "vp9"]);
                    }
                    emitter.CompleteBrowserScreenUpdate(requestId, acceptBrowserUpdate);
                });
            };
            var updated = await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", caps.Capabilities.Revision, settings);
            if (!updated.Success || updated.Capabilities!.Current != settings || updated.Capabilities.Revision <= caps.Capabilities.Revision)
                throw new Exception("Remote configuration was not acknowledged with the applied settings.");
            acceptBrowserUpdate = false;
            var failed = await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", updated.Capabilities.Revision, settings with { Fps = 60 });
            if (failed.Success || failed.Code != "Failed") throw new Exception("A failed browser update was reported as applied.");
            // Admin session approval is also reusable for applications outside QuicNet's built-in GUID map.
            if (!await qcc.AuthorizeIncomingSessionAsync(viewerPeer, Guid.NewGuid(), QuicPunch.QuicPunch.TransportType.Wan, CancellationToken.None))
                throw new Exception("Administrator required interactive application approval.");
            store.RevokeAdministrator(hash);
            denied = await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", updated.Capabilities.Revision, settings);
            if (denied.Code != "Denied") throw new Exception("Existing call retained revoked administrator rights.");
            await VoiceCallHandler.StopScreenShareAsync();
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            emitter.OnScreenShareRequested += (_, _) => asked.TrySetResult();
            emitter.GetPlatformScreenCapture = () => new TestPlatformCapture();
            int platformRequests = 0;
            emitter.StartRemotePlatformScreen = (peer, forControl, chosen, ct) =>
            {
                if (peer.Id != viewerPeer.Id || forControl || chosen != null || !ct.CanBeCanceled)
                    throw new Exception("Platform request lost the caller identity or call lifetime.");
                platformRequests++;
                return Task.FromException(new UnauthorizedAccessException("Android rechazó la captura."));
            };
            store.Permissions.SetContactRule(hash, QuicPunch.Permissions.PermissionCatalog.Voice, QuicPunch.Permissions.PermissionEffect.Allow);
            var request = await viewer.RequestScreenControlAsync(emitterPeer.Id, "start");
            if (request.Code != "ConsentRequired" || !asked.Task.IsCompleted || platformRequests != 0)
                throw new Exception("Automatic call approval granted automatic screen sharing.");
            store.GrantAdministrator(hash);
            request = await viewer.RequestScreenControlAsync(emitterPeer.Id, "start");
            if (request.Code != "Denied" || platformRequests != 1 || VoiceCallHandler.IsLocalScreenSharing)
                throw new Exception("Administrator did not reach platform capture or platform denial was ignored.");
            emitter.StartRemotePlatformScreen = (_, _, _, _) =>
                VoiceCallHandler.StartScreenShareAsync(720, 1280, 1, 30, viewerPeer.Id);
            request = await viewer.RequestScreenControlAsync(emitterPeer.Id, "start");
            if (!request.Success || VoiceCallHandler.LocalScreenTargetPeerId != viewerPeer.Id)
                throw new Exception("Authorized platform capture did not start a targeted transmission.");
            if (OperatingSystem.IsWindows() && !QuicNet.Video.DisplayWake.Held)
                throw new Exception("The monitors could turn off while the screen is being sent.");
            var platformStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewer.OnScreenShareStopped += peer =>
            {
                if (peer.Id == emitterPeer.Id) platformStopped.TrySetResult();
            };
            await VoiceCallHandler.StopScreenShareAsync();
            await platformStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (QuicNet.Video.DisplayWake.Held) throw new Exception("The monitors stayed forced on after sharing ended.");
            await TestRemotePlatformSettingsAsync(emitter, viewer, emitterPeer, viewerPeer);
            await TestRemoteInputConsentAsync(emitter, viewer, emitterPeer, viewerPeer, store);
            await TestVirtualScreenAsync(emitter, viewer, emitterPeer, viewerPeer, store);
        }
        finally
        {
            emitter.GetPlatformScreenCapture = null;
            emitter.StartRemotePlatformScreen = null;
            emitter.ConfigureRemotePlatformScreen = null;
            emitter.GetPlatformScreenOptions = null;
            typeof(QuicPunch.QuicPunch).GetProperty(nameof(qcc.PeerStore))!.SetValue(qcc, null);
            store.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    // The viewer asks for a screen with its shape: install, move there, keep the control and go back. The driver is a fake
    // that returns the main monitor, so nothing changes in this computer. Needs a Windows desktop that can be captured.
    private static async Task TestVirtualScreenAsync(VoiceCallHandler emitter, VoiceCallHandler viewer,
        PeerInfo emitterPeer, PeerInfo viewerPeer, QuicPunch.Helpers.PeerStore store)
    {
        if (!OperatingSystem.IsWindows() || ScreenCaptureInventory.Displays().FirstOrDefault(display => display.Primary) is not { } primary) return;
        var before = VirtualScreen.Shared;
        var driver = new VirtualScreenTests.FakeDriver { Current = "missing", Source = "display:" + primary.Id };
        VirtualScreen.Shared = new(driver);
        // Whoever uses this computer during the test must not take part in it.
        Action? somebody = null;
        var watch = emitter.WatchLocalPresence;
        emitter.WatchLocalPresence = noticed => { somebody = noticed; return null; };
        string? told = null;
        void Listen(RemoteInputStatus status) => told = status.message ?? told;
        viewer.RemoteInputChanged += Listen;
        emitter.GetPlatformScreenCapture = null;
        emitter.StartRemotePlatformScreen = null;
        emitter.SetPlatformRemoteInput(null, 0);
        emitter.PlatformScreenProfile = null;
        void Rule(string capability, QuicPunch.Permissions.PermissionEffect? effect) => store.Permissions.SetContactRule(viewerPeer.CertHash, capability, effect);
        async Task<ScreenControlCapabilities> Capabilities() =>
            (await viewer.RequestScreenControlAsync(emitterPeer.Id, "capabilities")).Capabilities ?? throw new Exception("The computer did not answer.");
        async Task<ScreenControlReply> Move(string source)
        {
            var caps = await Capabilities();
            return await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", caps.Revision, caps.Current with { Width = 1920, Height = 1080, Source = source });
        }
        async Task Until(Func<Task<bool>> condition, string message, int seconds = 5)
        {
            for (long end = Environment.TickCount64 + seconds * 1000; Environment.TickCount64 < end;) { if (await condition()) return; await Task.Delay(50); }
            throw new Exception(message);
        }
        Task Controlled(string message) => Until(() => Task.FromResult(viewer.GetRemoteInputStatus().session is { active: true } &&
            emitter.GetRemoteInputStatus().session is { active: true }), message);
        try
        {
            await VoiceCallHandler.StopScreenShareAsync();
            await Until(() => Task.FromResult(viewer.GetRemoteInputStatus().session == null && emitter.GetRemoteInputStatus().session == null), "The previous control did not end.");
            Rule(QuicPunch.Permissions.PermissionCatalog.ScreenView, QuicPunch.Permissions.PermissionEffect.Allow);
            Rule(QuicPunch.Permissions.PermissionCatalog.ScreenConfigure, QuicPunch.Permissions.PermissionEffect.Allow);
            var started = await viewer.RequestScreenControlAsync(emitterPeer.Id, "start");
            if (!started.Success) throw new Exception("The screen could not be captured: " + started.Error);
            if ((await Capabilities()).VirtualScreen != null) throw new Exception("A computer that cannot ask offered the installation.");
            var asked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            emitter.ConfirmVirtualScreen = (name, _) => { asked.TrySetResult(name); return Task.FromResult(true); };
            if ((await Capabilities()).VirtualScreen != "missing") throw new Exception("The installation was not offered.");
            if ((await Move("virtual:1080x2400")).Success || driver.Calls.Count != 0) throw new Exception("A screen that is not installed was used.");

            Rule(QuicPunch.Permissions.PermissionCatalog.ScreenConfigure, null);
            if ((await viewer.RequestScreenControlAsync(emitterPeer.Id, "install-virtual-screen")).Code != "Denied" || asked.Task.IsCompleted)
                throw new Exception("Somebody without permission opened a question on the computer.");
            Rule(QuicPunch.Permissions.PermissionCatalog.ScreenConfigure, QuicPunch.Permissions.PermissionEffect.Allow);
            if (!(await viewer.RequestScreenControlAsync(emitterPeer.Id, "install-virtual-screen")).Success) throw new Exception("The installation was refused.");
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(async () => (await Capabilities()).VirtualScreen == "ready", "The viewer does not know that it is installed.");

            // Accepted once by a person. The next pictures belong to the same control.
            await Task.Delay(5000);
            await viewer.RequestRemoteInputAsync(emitterPeer.Id);
            await Until(() => Task.FromResult(emitter.GetRemoteInputStatus().session is { incoming: true, active: false }), "The person was not asked.");
            await emitter.RespondRemoteInputAsync(emitter.GetRemoteInputStatus().session!.id, true, confirmed: true);
            await Controlled("The control did not start.");
            driver.Calls.Clear();
            foreach (string shape in new[] { "virtual:1080x2400", "virtual:2400x1080" })
            {
                var moved = await Move(shape);
                if (!moved.Success || moved.Capabilities?.Current.Source != shape || driver.Calls[^1] != shape)
                    throw new Exception($"The desktop did not move to {shape}: {moved.Error}");
                await Until(() => Task.FromResult(viewer.GetRemoteInputStatus().session == null), "The control of the previous picture did not end.");
                await viewer.RequestRemoteInputAsync(emitterPeer.Id);
                await Controlled("The control was asked again after changing the screen from it.");
            }
            if (driver.Calls.Count != 2) throw new Exception("The monitors came back while turning the device.");
            if (!(await Move("desktop")).Success || driver.Calls[^1] != "restore before") throw new Exception("The monitors did not come back.");

            // Somebody sits at the computer: its monitors come back, the control ends and the contact goes on watching.
            async Task Restored(string message, long since, int limit)
            {
                string expected = VoiceCallHandler.DefaultScreenSource(ScreenCaptureInventory.Displays()), state = "";
                // The monitors do not wait for the next capture, which takes several seconds to agree on a codec here.
                await Until(() => Task.FromResult(!VirtualScreen.Shared.Shown && driver.Calls[^1] == "restore before"), message);
                long restored = Environment.TickCount64 - since;
                if (restored > limit) throw new Exception($"{message} They took {restored} ms.");
                try
                {
                    await Until(async () =>
                    {
                        string? source = (await Capabilities()).Current.Source;
                        state = $"shown {VirtualScreen.Shared.Shown}, last {driver.Calls[^1]}, sharing {VoiceCallHandler.IsLocalScreenSharing} {source}, expected {expected}";
                        return !VirtualScreen.Shared.Shown && driver.Calls[^1] == "restore before" && VoiceCallHandler.IsLocalScreenSharing && source == expected;
                    }, message, 20);
                }
                catch (Exception ex) { throw new Exception($"{ex.Message} ({state})"); }
                if (viewer.GetRemoteInputStatus().session != null || emitter.GetRemoteInputStatus().session != null) throw new Exception("The control went on after " + message);
            }
            if (!(await Move("virtual:1080x2400")).Success) throw new Exception("The screen could not be used again.");
            await Until(() => Task.FromResult(viewer.GetRemoteInputStatus().session == null), "The control of the previous picture did not end.");
            await viewer.RequestRemoteInputAsync(emitterPeer.Id);
            await Until(() => Task.FromResult(emitter.GetRemoteInputStatus().session != null), "The control was not requested.");
            if (emitter.GetRemoteInputStatus().session is { active: false } pending) await emitter.RespondRemoteInputAsync(pending.id, true, confirmed: true);
            await Controlled("The control did not start.");
            somebody!();
            await Task.Delay(300);
            if (!VirtualScreen.Shared.Shown) throw new Exception("The devices that reconnect with the monitors were taken for a person.");
            await Task.Delay(1500);
            long noticed = Environment.TickCount64;
            somebody();
            await Restored("The person at the computer was left without monitors.", noticed, 3000);
            if (told?.Contains("monitores") != true) throw new Exception("The viewer was not told why: " + told);

            // The viewer is still connected and does not show anything: nobody is looking.
            var call = VoiceCallHandler.ActiveCalls[viewerPeer.Id];
            var (capabilities, silence) = (call.NativeVideoCapabilities, emitter.ViewerSilence);
            call.NativeVideoCapabilities = new(true, "fixture", 0, 0, [], receiveReportVersion: 1);
            emitter.ViewerSilence = TimeSpan.FromSeconds(3);
            try
            {
                if (!(await Move("virtual:1080x2400")).Success) throw new Exception("The screen could not be used again.");
                await Task.Delay(1000);
                if (!VirtualScreen.Shared.Shown) throw new Exception("The viewer was given up too soon.");
                await Restored("A frozen viewer kept the monitors off.", Environment.TickCount64, 5000);
            }
            finally { (call.NativeVideoCapabilities, emitter.ViewerSilence) = (capabilities, silence); }

            // The chosen preset of the encoder arrives, and the one in use is reported when nobody chooses.
            var tuned = await Capabilities();
            if (tuned.EncoderPresets?[tuned.Current.Encoder].Contains(tuned.Current.EncoderPreset!) != true) throw new Exception("The preset in use was not reported.");
            string preset = tuned.EncoderPresets[tuned.Current.Encoder][1];
            var applied = await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", tuned.Revision,
                tuned.Current with { Width = 1920, Height = 1080, EncoderPreset = preset });
            if (!applied.Success || applied.Capabilities?.Current.EncoderPreset != preset) throw new Exception("The preset did not reach the encoder: " + applied.Error);

            if (!(await Move("virtual:1080x2400")).Success) throw new Exception("The screen could not be used again.");
            await emitter.ScreenEncoder.StopAsync();
            if (driver.Calls[^1] != "restore before" || VirtualScreen.Shared.Shown) throw new Exception("The end of the capture left the monitors off.");
        }
        finally
        {
            await emitter.ScreenEncoder.StopAsync();
            await VoiceCallHandler.StopScreenShareAsync();
            emitter.ConfirmVirtualScreen = null;
            emitter.WatchLocalPresence = watch;
            viewer.RemoteInputChanged -= Listen;
            VirtualScreen.Shared = before;
            Rule(QuicPunch.Permissions.PermissionCatalog.ScreenView, null);
            Rule(QuicPunch.Permissions.PermissionCatalog.ScreenConfigure, null);
        }
    }

    // An administrator chooses the codec of a phone, before it shares and while it does.
    private static async Task TestRemotePlatformSettingsAsync(VoiceCallHandler emitter, VoiceCallHandler viewer,
        PeerInfo emitterPeer, PeerInfo viewerPeer)
    {
        ScreenEncoderCapability[] phone = new TestPlatformCapture().Encoders();
        if (VoiceCallHandler.AutomaticPlatformScreenCodec(phone, (1u << 1) | (1u << 5), 1u << 5)?.Codec != "hevc" ||
            VoiceCallHandler.AutomaticPlatformScreenCodec(phone, 0, null)?.Codec != "h264")
            throw new Exception("A phone did not prefer the efficient codec that both graphics chips handle.");

        ScreenEncoderOptions? running = null;
        async Task Apply(ScreenEncoderOptions options)
        {
            await VoiceCallHandler.StartScreenShareAsync(options.Width, options.Height, options.CodecId, (byte)options.Fps, viewerPeer.Id);
            running = options;
            emitter.PlatformScreenProfile = new("fixture", options.CodecId, options.Height, options.Width, options.Fps, "fixture", null, 1);
        }
        emitter.GetPlatformScreenOptions = () => running;
        emitter.ConfigureRemotePlatformScreen = (options, _) => Apply(options);
        emitter.StartRemotePlatformScreen = (peer, _, chosen, _) =>
            Apply(VoiceCallHandler.WithProfile(new() { TargetPeerId = peer.Id, Source = "desktop" }, chosen!));

        var caps = (await viewer.RequestScreenControlAsync(emitterPeer.Id, "capabilities")).Capabilities!;
        if (caps is not { Backend: "platform", Sharing: false, CanStart: true, CanConfigure: true, Displays.Length: 1 } ||
            !caps.Codecs.Contains("hevc") || caps.Codecs.Contains("av1"))
            throw new Exception("An administrator was not offered the codecs of the phone before it shares.");
        var chosen = new ScreenTransmissionSettings("hevc", 1280, 720, 30, 4_000_000, "auto", "balanced", "vbr", 23, 0, 100, "desktop");
        var started = await viewer.RequestScreenControlAsync(emitterPeer.Id, "start", caps.Revision, chosen);
        if (!started.Success || running?.Codec != "hevc")
            throw new Exception("The phone did not start with the chosen codec: " + started.Error);

        caps = (await viewer.RequestScreenControlAsync(emitterPeer.Id, "capabilities")).Capabilities!;
        if (caps is not { Sharing: true, CanConfigure: true, AdministersScreen: true, HeightLimit: 720 } || caps.Current.Codec != "hevc")
            throw new Exception("An administrator cannot configure the running capture of a phone.");
        var updated = await viewer.RequestScreenControlAsync(emitterPeer.Id, "configure", caps.Revision,
            chosen with { Codec = "h264", Fps = 60, Source = null });
        if (!updated.Success || running is not { Codec: "h264", Fps: 60, Source: "desktop" } || running.TargetPeerId != viewerPeer.Id ||
            updated.Capabilities!.Current.Codec != "h264")
            throw new Exception("A change to the capture of a phone was not applied: " + updated.Error);

        emitter.PlatformScreenProfile = null;
        running = null;
        await VoiceCallHandler.StopScreenShareAsync();
    }

    // The computer is locked in the middle of a control: the same session goes on in the lock screen, and comes back. The
    // viewer does not know, so any earlier version can do it.
    private static async Task TestSecureDesktopAsync(VoiceCallHandler emitter, VoiceCallHandler viewer, Guid control, TestPlatformCapture platform)
    {
        var desktop = new SecureDesktopTests.FakeDesktop();
        emitter.ConnectSecureDesktop = async ct =>
        {
            var (client, server) = await SecureDesktopTests.PipesAsync();
            _ = Task.Run(() => new SecureDesktopSession(server, desktop).RunAsync(CancellationToken.None));
            return client;
        };
        try
        {
            SecureDesktopReader? Open(string codec = "h264") => emitter.ScreenEncoder.OpenSecureDesktop!(SecureDesktopTests.Options with { Codec = codec }, codec + "_nvenc", 1);
            try { Open("av1"); throw new Exception("An unsupported format was accepted."); } catch (IOException) { }

            int frames = 0;
            var reading = Open()!.ReadAsync(_ => { frames++; return Task.CompletedTask; }, CancellationToken.None);
            Task Press() => viewer.ForwardRemoteInputAsync(control, [new("key", key: "Enter")]);
            await SecureDesktopTests.Until(() => { if (reading.IsFaulted) reading.GetAwaiter().GetResult(); return frames > 0; }, "The lock screen did not arrive.");
            int plain = platform.Inputs;
            await Press(); await Press(); await Press();
            await SecureDesktopTests.Until(() => desktop.Input.Count == 3, "The keyboard did not reach the lock screen.");
            if (platform.Inputs != plain) throw new Exception("The input of the lock screen was also applied to the desktop.");

            desktop.Finished = true;
            try { await reading.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("The lock screen did not end."); }
            catch (SecureDesktopEndedException error) when (error.End == SecureDesktopEnd.Unlocked) { }
            await Press();
            await SecureDesktopTests.Until(() => platform.Inputs == plain + 1, "The control did not go back to the ordinary desktop.");
            if (emitter.GetRemoteInputStatus().session?.active != true) throw new Exception("Unlocking the computer ended the control.");
        }
        finally { emitter.ConnectSecureDesktop = null; }
    }

    // Accepting a control once, in front of the computer, does not include its lock screen.
    private static async Task TestSecureDesktopStopAsync(VoiceCallHandler emitter, VoiceCallHandler viewer, PeerInfo viewerPeer, QuicPunch.Helpers.PeerStore store)
    {
        var desktop = new SecureDesktopTests.FakeDesktop { StopRequested = true };
        emitter.ConnectSecureDesktop = async ct =>
        {
            var (client, server) = await SecureDesktopTests.PipesAsync();
            _ = Task.Run(() => new SecureDesktopSession(server, desktop).RunAsync(CancellationToken.None));
            return client;
        };
        try
        {
            SecureDesktopReader? Open() => emitter.ScreenEncoder.OpenSecureDesktop!(SecureDesktopTests.Options with { TargetPeerId = viewerPeer.Id }, "h264_nvenc", 1);
            if (Open() != null) throw new Exception("A friend reached the lock screen without permission.");
            store.GrantAdministrator(viewerPeer.CertHash);
            try { await Open()!.ReadAsync(_ => Task.CompletedTask, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("The stop keys were ignored."); }
            catch (SecureDesktopEndedException error) when (error.End == SecureDesktopEnd.Stopped) { }
            await SecureDesktopTests.Until(() => viewer.GetRemoteInputStatus().session == null, "The stop keys did not end the control.");
            try { Open(); throw new InvalidOperationException("The lock screen came back after being stopped."); } catch (IOException) { }
        }
        finally { emitter.ConnectSecureDesktop = null; store.RevokeAdministrator(viewerPeer.CertHash); }
    }

    private static async Task TestRemoteInputConsentAsync(VoiceCallHandler emitter, VoiceCallHandler viewer,
        PeerInfo emitterPeer, PeerInfo viewerPeer, QuicPunch.Helpers.PeerStore store)
    {
        var platform = new TestPlatformCapture();
        emitter.StartRemotePlatformScreen = async (peer, forControl, _, _) =>
        {
            if (!forControl || peer.Id != viewerPeer.Id)
                throw new Exception("A remote-control request did not request targeted full-screen capture.");
            await VoiceCallHandler.StartScreenShareAsync(720, 1280, 1, 30, peer.Id);
            emitter.SetPlatformRemoteInput(platform, 1);
        };

        var active = new TaskCompletionSource<RemoteInputView>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.RemoteInputChanged += status =>
        {
            if (status.session is { active: true } session) active.TrySetResult(session);
        };
        bool neededPrompt = false;
        emitter.RemoteInputChanged += status => neededPrompt |= status.session is { incoming: true, active: false };
        try
        {
            await viewer.RequestRemoteInputWithCaptureAsync(emitterPeer.Id);
            var session = await active.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (neededPrompt || session.clipboardAllowed ||
                emitter.GetRemoteInputStatus().session is not { active: true, automatic: true, clipboardAllowed: false })
                throw new Exception("Administrator was not granted input automatically with clipboard disabled.");
            await viewer.ForwardRemoteInputAsync(session.id, [new("key", key: "Enter")]);
            await platform.Input.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await TestSecureDesktopAsync(emitter, viewer, session.id, platform);

            async Task<RemoteInputScaling?> Scaling(Func<RemoteInputScaling?, bool> expected)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (true)
                {
                    var scaling = viewer.GetRemoteInputStatus().session?.scaling;
                    if (expected(scaling)) return scaling;
                    await Task.Delay(20, limit.Token);
                }
            }
            if ((await Scaling(value => value != null))!.percents?.SequenceEqual([100, 150, 175]) != true)
                throw new Exception("The sizes of the controlled computer were not offered.");
            await viewer.SetRemoteScaleAsync(session.id, 2);
            await Scaling(value => value?.level == 2);
            if (platform.Scale != 2) throw new Exception("The chosen size was not applied.");
            try { await viewer.SetRemoteScaleAsync(session.id, 3); throw new Exception("An unknown size was accepted."); }
            catch (ArgumentException) { }

            store.RevokeAdministrator(viewerPeer.CertHash);
            await platform.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (emitter.GetRemoteInputStatus().session != null)
                throw new Exception("An administrator retained automatic control after demotion.");

            // The host intentionally rate-limits new requests.
            await Task.Delay(5000);
            var pending = new TaskCompletionSource<RemoteInputView>(TaskCreationOptions.RunContinuationsAsynchronously);
            emitter.RemoteInputChanged += status =>
            {
                if (status.session is { incoming: true, active: false } waiting) pending.TrySetResult(waiting);
            };
            await viewer.RequestRemoteInputAsync(emitterPeer.Id);
            var manual = await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await emitter.RespondRemoteInputAsync(manual.id, true, confirmed: false);
                throw new Exception("A friend received control without explicit confirmation.");
            }
            catch (ArgumentException) { }
            var scaleReads = platform.ScaleReads;
            await emitter.RespondRemoteInputAsync(manual.id, true, confirmed: true);
            if (emitter.GetRemoteInputStatus().session is not { active: true, automatic: false })
                throw new Exception("An explicitly confirmed friend was denied control.");
            await Task.Delay(300);
            if (platform.ScaleReads != scaleReads || viewer.GetRemoteInputStatus().session?.scaling != null)
                throw new Exception("A friend without permission for the screen was offered its size.");
            await TestSecureDesktopStopAsync(emitter, viewer, viewerPeer, store);

            // Allowing the clipboard with the control needs no other question, and both end together.
            TestClipboard controlled = new(), controller = new();
            emitter.RemoteSessionClipboard = controlled;
            viewer.RemoteSessionClipboard = controller;
            emitter.ClipboardInterval = viewer.ClipboardInterval = TimeSpan.FromMilliseconds(40);
            async Task Until(Func<bool> ready, string message)
            {
                for (int i = 0; i < 250 && !ready(); i++) await Task.Delay(20);
                if (!ready()) throw new Exception(message);
            }
            QuicNet.Protocols.ClipboardShareStatus Shared(VoiceCallHandler side, PeerInfo peer) =>
                side.GetShareStatus().peers.Single(item => item.peerId == peer.Id.ToString()).clipboard;
            await Until(() => Shared(viewer, emitterPeer).unavailable == null && Shared(emitter, viewerPeer).unavailable == null, "The clipboard was not offered.");
            await Task.Delay(5000);
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await viewer.RequestRemoteInputAsync(emitterPeer.Id);
            manual = await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await emitter.RespondRemoteInputAsync(manual.id, true, confirmed: true, clipboard: true);
            await Until(() => viewer.GetRemoteInputStatus().session is { active: true, clipboardAllowed: true, clipboardEnabled: false }, "The clipboard was not allowed with the control.");
            await viewer.SetRemoteClipboardAsync(manual.id, true);
            await Until(() => Shared(viewer, emitterPeer) is { sending: "active", receiving: "active" } && viewer.GetRemoteInputStatus().session?.clipboardEnabled == true,
                "The button of the control did not share the clipboard.");
            await Task.Delay(150);
            controlled.Copy("del controlado");
            await Until(() => controller.Text == "del controlado", "The controlled computer does not send what it copies.");
            controller.Copy("del que controla");
            await Until(() => controlled.Text == "del que controla", "The controlled computer does not receive what is copied.");
            emitter.StopRemoteInput(manual.id);
            await Until(() => Shared(viewer, emitterPeer) is { sending: "off", receiving: "off" } && Shared(emitter, viewerPeer) is { sending: "off", receiving: "off" },
                "The clipboard that was allowed for the control survived it.");
        }
        finally
        {
            if (emitter.GetRemoteInputStatus().session is { } session) emitter.StopRemoteInput(session.id);
            emitter.SetPlatformRemoteInput(null, 0);
            await VoiceCallHandler.StopScreenShareAsync();
        }
    }

    private sealed class TestClipboard : IRemoteSessionClipboard
    {
        private volatile ClipboardContent _content = new(1, "antes");
        public string? Text => _content.Text;
        public void Copy(string text) => _content = new(_content.Sequence + 1, text);
        public Task<ClipboardContent?> ReadAsync(long known) => Task.FromResult<ClipboardContent?>(_content);
        public Task<long?> WriteAsync(string text, Func<bool> permitted)
        {
            if (permitted()) Copy(text);
            return Task.FromResult<long?>(_content.Sequence);
        }
    }

    private sealed class TestPlatformCapture : IPlatformScreenCapture, IPlatformRemoteInput
    {
        public TaskCompletionSource Input { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RemoteInputArea? RemoteInputArea => new(0, 0, 720, 1280);
        public int Scale, ScaleReads, Inputs;
        public ScreenEncoderCapability[] Encoders() =>
            [new("h264_mediacodec", "h264", true, null), new("hevc_mediacodec", "hevc", true, null), new("av1_mediacodec", "av1", false, null)];
        public IRemoteInputDevice CreateRemoteInputDevice() => new TestInputDevice(this);
        public Task<NativeScreenProfile> StartAsync(ScreenEncoderOptions options, Func<byte[], Task> output,
            Action<string?> stopped, CancellationToken ct = default) => throw new NotSupportedException();
        public void Resume() { }
        public Task StopAsync() => Task.CompletedTask;

        private sealed class TestInputDevice(TestPlatformCapture platform) : IRemoteInputDevice, IRemoteDisplayScale
        {
            public IRemoteDisplayScale DisplayScale => this;
            RemoteInputScaling? IRemoteDisplayScale.Read()
            {
                // Windows does not know the sizes of a screen that has just appeared.
                return Interlocked.Increment(ref platform.ScaleReads) <= 2 ? null : new(platform.Scale, 3, [100, 150, 175]);
            }
            bool IRemoteDisplayScale.Apply(int level, Func<bool> permitted)
            {
                if (!permitted()) return false;
                platform.Scale = level;
                return true;
            }
            public void Apply(RemoteInputArea area, RemoteDesktopInput input) { Interlocked.Increment(ref platform.Inputs); platform.Input.TrySetResult(); }
            public void Release() { }
            public void Dispose() => platform.Disposed.TrySetResult();
        }
    }
}
