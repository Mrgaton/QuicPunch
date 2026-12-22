using QuicPunch.Helpers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Settings;
using QuicNet.Updates;
using QuicNet.WebUi;

namespace QuicNet;

internal static class ReleaseSmokeTest
{

    public static async Task RunAsync()
    {
        string data = Path.Combine(Path.GetTempPath(), "QuicNet-release-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        try
        {
            _ = UpdateManifest.ReadPublicKey();
            PeerStore.VerifyAotJsonContract();
            VerifyNativeQuicProvenance();
            if (OperatingSystem.IsLinux() && !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            {
                var resources = typeof(NativeAssetBundle).Assembly.GetManifestResourceNames();
                foreach (string media in new[] { "libnettt_media.so", "libavcodec.so.62", "libavutil.so.60", "libswscale.so.9", "libnuma.so.1", "quicnet-screencast", "ffmpeg" })
                    if (!resources.Contains("QuicNet.Native." + media))
                        throw new InvalidDataException("Falta un componente multimedia en el BIN: " + media);
            }
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() &&
                typeof(NativeAssetBundle).Assembly.GetManifestResourceNames().Contains("QuicNet.Native.libnettt_media.so"))
            {
                using var probes=typeof(QuicNet.Video.NativeVideoRuntime).Assembly.GetManifestResourceStream("QuicNet.NativeVideo.Probes.json")!;
                var fixtures=JsonSerializer.Deserialize(probes,QuicNet.Video.NativeVideoJsonContext.Default.NativeVideoFixtureArray)!;
                foreach(var fixture in fixtures)
                {
                    var result=QuicNet.Video.NativeVideoRuntime.Probe(fixture,false,0,null);
                    if(!result.Success)throw new InvalidOperationException("Native FFmpeg "+fixture.codec+": "+result.Error);
                }
                Console.WriteLine("Verified native FFmpeg H.264, HEVC, VP9 and AV1 decoding from the isolated release.");
            }
            Console.WriteLine($"Verified {QuicNet.Serialization.AotContractValidation.Run()} generated JSON contracts.");
            if (!MsQuicNativeLoader.IsCustomLibraryLoaded) throw new InvalidOperationException("QUIC no disponible.");
            await VerifyQuicConfigurationAsync();
            // Prove that the actual AOT binary can sanitize a legacy Tor certificate
            // without replacing the signing identity pinned by existing contacts.
            using var legacyTorEcdh = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            using var legacyTorCert = CertManager.GenerateIdentityCertificate("legacy-private-host", "legacy-private-user", legacyTorEcdh);
            File.WriteAllBytes(Path.Combine(data, "tor_peerCert.pfx"), legacyTorCert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx));
            File.WriteAllBytes(Path.Combine(data, "tor_ecdhKey.key"), legacyTorEcdh.ExportPkcs8PrivateKey());
            await using var node = new QuicPunch.QuicPunch(appDataPath: data) { WanEnabled = false, EnableUpnp = false };
            var migratedTorCertificate = node.TorCertManager.PeerCertificate;
            if (node.TorCurrentPeer.Name != CertManager.TorDisplayName(migratedTorCertificate) ||
                migratedTorCertificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false) != CertManager.TorPseudonym(migratedTorCertificate) ||
                migratedTorCertificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.UpnName, false) != "" ||
                !migratedTorCertificate.GetPublicKey().AsSpan().SequenceEqual(legacyTorCert.GetPublicKey()))
                throw new InvalidOperationException("La migración privada de identidad Tor no conservó las claves o expuso un nombre real.");
            Console.WriteLine("Verified Tor identity metadata migration with unchanged signing key.");
            // Android release disables reflection; Native AOT must exercise the same explicit metadata path.
            node.CurrentPeer.Addresses = [IPAddress.Parse("198.51.100.31")];
            node.CurrentPeer.PortArray = [45678];
            node.InvalidateTokenCache();
            string announcement = node.Discovery.GetWanNostrDiscoveryPayload()
                ?? throw new InvalidOperationException("WAN discovery announcement serialization failed.");
            using (var discoveryJson = JsonDocument.Parse(announcement))
            {
                if (!discoveryJson.RootElement.TryGetProperty("wan", out var endpoint) || string.IsNullOrWhiteSpace(endpoint.GetString()))
                    throw new InvalidOperationException("WAN discovery announcement contains no endpoint token.");
            }
            Console.WriteLine("Verified generated WAN discovery announcement JSON.");
            node.ReputationFilter?.Dispose(); node.ReputationFilter = null;
            if (OperatingSystem.IsWindows()) using (var output = new QuicPunch.Audio.WindowsWaveAudioBackend())
            {
                // Never route release tests to VR headsets or their virtual endpoints.
                var device = output.GetOutputDevices().FirstOrDefault(d => !d.IsDefault &&
                    !new[] { "Quest", "Oculus", "Virtual", "Headset" }.Any(name => d.Name.Contains(name, StringComparison.OrdinalIgnoreCase)));
                if (device != null)
                {
                    if (!output.StartPlayback(device.Id)) throw new InvalidOperationException(output.PlaybackError);
                    for (int i = 0; i < 3; i++) output.PlaySamples(new short[960]);
                    // The backend adds its initial 10 ms scheduling guard before the three buffers.
                    if (output.SubmittedPlaybackFrames != 4)
                        throw new InvalidOperationException("La salida WinMM descarta los primeros buffers de audio.");
                    using var audioTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    while (output.CompletedPlaybackFrames < 4) await Task.Delay(10, audioTimeout.Token);
                    Console.WriteLine("Verified native audio output: first buffers queued and completed (silence).");
                }
            }
            using var voice = new VoiceCallHandler(node);
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            {
                if (typeof(NativeAssetBundle).Assembly.GetManifestResourceNames()
                    .Any(name => name.Equals("QuicNet.Native.ffmpeg.exe", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("FFmpeg debe instalarse por separado, no incluirse en el EXE AOT.");
                if (OperatingSystem.IsLinux() && (QuicNet.Video.LinuxFfmpegPackage.Bundled is not { } bundled ||
                    await QuicNet.Video.FfmpegInstallation.ProbeAsync(bundled, CancellationToken.None) == null))
                    throw new InvalidOperationException("El FFmpeg incluido en el BIN no se puede ejecutar.");
                var installation = await QuicNet.Video.FfmpegInstallation.GetStatusAsync(true, CancellationToken.None);
                Console.WriteLine(installation.installed ? "Verified external FFmpeg detection." : "Verified optional FFmpeg: installation guidance available.");
            }
            using var speed = new SpeedTestHandler();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var updater = new AutoUpdateService(data, "win-x64", (_, _, _) => Task.FromResult(false));
            // Obtain an ephemeral available loopback port without disturbing the running app.
            var reservation = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
            var server = new WebUiServer(node, new ChatHandler(), null, voice, speed,
                new AppPreferencesStore(Path.Combine(data, "settings.json")), cts, port: port) { Updates = updater };
            server.Start();
            try
            {
                using var http = new HttpClient();
                http.DefaultRequestHeaders.Add(WebUiServer.AccessHeader, server.AccessKey);
                using (var startup = JsonDocument.Parse(await http.GetStringAsync(server.Url + "api/app/preferences", cts.Token)))
                {
                    if (startup.RootElement.GetProperty("settings").GetProperty("elevatedStartup").GetBoolean())
                        throw new InvalidDataException("El inicio con permisos adicionales debe ser opcional.");
                }
                foreach (string route in new[] { "", "api/status", "api/capabilities", "api/updates", "api/profile", "api/voice/state", "api/voice/devices", "api/speedtest/status", "api/onboarding", "onboarding.html?privacy=embedded", "privacy.html" })
                {
                    string body = await http.GetStringAsync(server.Url + route, cts.Token);
                    if (route.StartsWith("api/")) { if (body.Length == 0) throw new InvalidDataException(route + " returned no JSON: " + string.Join(" | ", WebUiServer.EventLogs)); using var document = JsonDocument.Parse(body); }
                    else if (!body.Contains("<!doctype html>", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("HTML incompleto: " + route + " => " + body[..Math.Min(body.Length, 1500)] + " LOG: " + string.Join(" | ", WebUiServer.EventLogs));
                }
                if (OperatingSystem.IsWindows())
                {
                    string room = await http.GetStringAsync(server.Url + "call.html", cts.Token);
                    using var support = JsonDocument.Parse(await http.GetStringAsync(server.Url + "api/voice/virtual-devices/support", cts.Token));
                    if (!room.Contains("id=\"virtualDeviceOpen\"") || !room.Contains("/virtual-devices.js") ||
                        !room.Contains("id=\"virtualCameraInstall\"") || !room.Contains("id=\"virtualMicrophoneInstall\"") ||
                        !room.Contains("\"virtualDevices\":{\"available\":true") || !support.RootElement.GetProperty("receiver").GetBoolean() ||
                        !(await http.GetStringAsync(server.Url + "virtual-devices.js", cts.Token)).Contains("virtualDevicePicker"))
                        throw new InvalidDataException("La sala de llamadas no ofrece los dispositivos virtuales en Windows.");
                    Console.WriteLine("Verified embedded Windows virtual device controls and support API.");
                }
                using (var media = JsonDocument.Parse(await http.GetStringAsync(server.Url + "api/voice/media-capabilities?refresh=1", cts.Token)))
                {
                    var ffmpeg = media.RootElement.GetProperty("ffmpeg");
                    if (ffmpeg.GetProperty("platform").GetString() != (OperatingSystem.IsLinux() ? "linux" : "windows") ||
                        (!ffmpeg.GetProperty("installed").GetBoolean() && ffmpeg.GetProperty("options").GetArrayLength() == 0))
                        throw new InvalidDataException("AOT media API must expose external FFmpeg detection or installation guidance.");
                    if (OperatingSystem.IsLinux() && !ffmpeg.GetProperty("installed").GetBoolean())
                        throw new InvalidDataException("La distribución de Linux debe compartir pantalla sin instalar FFmpeg.");
                    if (OperatingSystem.IsLinux() && QuicNet.Video.FfmpegScreenEncoder.CaptureAvailable)
                    {
                        if (!media.RootElement.GetProperty("nativeCaptureAvailable").GetBoolean())
                            throw new InvalidDataException("FFmpeg está disponible, pero ningún codificador funciona.");
                        byte[] preview = await http.GetByteArrayAsync(server.Url + "api/voice/screen-share/preview?source=desktop", cts.Token);
                        if (preview is not [0xFF, 0xD8, ..]) throw new InvalidDataException("La captura X11 no produjo una imagen.");
                        Console.WriteLine($"Verified X11 screen capture with {ffmpeg.GetProperty("executable").GetString()}.");
                    }
                }
                Console.WriteLine("Verified AOT FFmpeg installation API.");
                string html = await http.GetStringAsync(server.Url, cts.Token);
                if (!html.Contains("id=\"updateVersion\"")) throw new InvalidDataException("Missing embedded application UI.");
                foreach (System.Text.RegularExpressions.Match script in System.Text.RegularExpressions.Regex.Matches(html, "<script[^>]+src=\"(/[^\"]+)\""))
                {
                    string path = script.Groups[1].Value;
                    using var resource = await http.GetAsync(new Uri(new Uri(server.Url), path), cts.Token);
                    resource.EnsureSuccessStatusCode();
                    if (!(resource.Content.Headers.ContentType?.MediaType?.Contains("javascript") ?? false))
                        throw new InvalidDataException("Missing published UI script: " + path);
                }
                Console.WriteLine("Verified every published application script.");
                string csrf = System.Text.RegularExpressions.Regex.Match(html, "const csrf=\\\"([0-9A-F]+)\\\"").Groups[1].Value;
                if (csrf.Length != 64) throw new InvalidDataException("Missing UI CSRF bootstrap.");
                http.DefaultRequestHeaders.Add("X-QuicPunch-CSRF", csrf);
                using (var privacy = JsonDocument.Parse(await http.GetStringAsync(server.Url + "api/onboarding", cts.Token)))
                {
                    int version = privacy.RootElement.GetProperty("privacyVersion").GetInt32();
                    using var declined = await http.PostAsync(server.Url + "api/onboarding",
                        new StringContent($$"""{"privacyVersion":{{version}},"sendErrorReports":false}""",
                            System.Text.Encoding.UTF8, "application/json"), cts.Token);
                    declined.EnsureSuccessStatusCode();
                    using var choice = JsonDocument.Parse(await declined.Content.ReadAsStringAsync(cts.Token));
                    if (!privacy.RootElement.GetProperty("reportsPending").GetBoolean() ||
                        choice.RootElement.GetProperty("sendErrorReports").ValueKind != JsonValueKind.False ||
                        !choice.RootElement.GetProperty("wanDiscoveryPending").GetBoolean())
                        throw new InvalidDataException("Privacy decisions are missing or coupled in the published build.");
                }
                Console.WriteLine("Verified AOT privacy notice and independent choices.");
                foreach (var action in new[] { ("api/profile", "{\"displayName\":\"Release Profile\"}"), ("api/updates/automatic", "{\"enabled\":false}") })
                {
                    using var response = await http.PostAsync(server.Url + action.Item1, new StringContent(action.Item2, System.Text.Encoding.UTF8, "application/json"), cts.Token);
                    response.EnsureSuccessStatusCode();
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
                }
                byte[] avatarWasm = await http.GetByteArrayAsync(server.Url + "vendor/avif/codec/enc/avif_enc.wasm", cts.Token);
                if (avatarWasm.Length < 8 || !avatarWasm.AsSpan(0, 4).SequenceEqual(new byte[] { 0, 97, 115, 109 }))
                    throw new InvalidDataException("The single-file app does not contain the AVIF encoder WASM.");
                string avatarWorker = await http.GetStringAsync(server.Url + "avatar-encode-worker.js", cts.Token);
                if (!avatarWorker.Contains("speed: animated ? 6 : 5", StringComparison.Ordinal)) throw new InvalidDataException("AVIF must retain the configured encoding speeds (6 for animations, 5 for stills).");
                Console.WriteLine("Verified AOT profile API and offline AVIF encoder assets.");
                using var socket = new System.Net.WebSockets.ClientWebSocket();
                socket.Options.SetRequestHeader(WebUiServer.AccessHeader, server.AccessKey);
                await socket.ConnectAsync(new Uri(server.Url.Replace("http://", "ws://") + "ws?csrf=" + csrf), cts.Token);
                ReadOnlyMemory<byte> liveRequest = """{"type":"live_request","id":1,"refresh":true}"""u8.ToArray();
                await socket.SendAsync(liveRequest, System.Net.WebSockets.WebSocketMessageType.Text, true, cts.Token);
                foreach (string expectedType in new[] { "ws_connected", "live_updates" })
                {
                    using var payload = new MemoryStream();
                    var buffer = new byte[65536];
                    System.Net.WebSockets.WebSocketReceiveResult frame;
                    do { frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token); payload.Write(buffer, 0, frame.Count); } while (!frame.EndOfMessage);
                    using var json = JsonDocument.Parse(payload.ToArray());
                    var message = json.RootElement;
                    if (message.GetProperty("type").GetString() != expectedType)
                        throw new InvalidDataException("Unexpected WebSocket message while waiting for " + expectedType);
                    if (expectedType == "live_updates" && (message.GetProperty("id").GetInt32() != 1 ||
                        !message.GetProperty("events").EnumerateArray().Any(item =>
                            item.GetProperty("type").GetString() == "status_updated" && item.GetProperty("data").TryGetProperty("node", out _))))
                        throw new InvalidDataException("WebSocket live update did not include the requested status snapshot.");
                }
                await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "release check", cts.Token);
            }
            finally { server.Stop(); }
            Console.WriteLine("Release smoke test passed: native assets, QUIC, SQLite, identity, preferences, embedded UI and update API.");
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }

    private static void VerifyNativeQuicProvenance()
    {
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return;

        var assembly = typeof(NativeAssetBundle).Assembly;
        using var manifest = assembly.GetManifestResourceStream("QuicNet.NativeProvenance.json")
            ?? throw new InvalidDataException("Native QUIC provenance is missing from the release.");
        using var document = JsonDocument.Parse(manifest);
        var metadata = document.RootElement;
        string rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        string[] expected = OperatingSystem.IsWindows() ? ["msquic.dll", "qp_transport.dll"] : ["libmsquic.so", "libqp_transport.so"];
        var files = metadata.GetProperty("files").EnumerateArray()
            .ToDictionary(file => file.GetProperty("name").GetString()!, file => file.GetProperty("sha256").GetString());
        if (metadata.GetProperty("abi").GetInt32() != 2 ||
            metadata.GetProperty("tlsGroups").GetString() != "X25519MLKEM768" ||
            metadata.GetProperty("rid").GetString() != rid || !expected.ToHashSet().SetEquals(files.Keys))
            throw new InvalidDataException("Native QUIC provenance does not describe the expected libraries for " + rid);

        foreach (var (name, sha256) in files)
        {
            using var library = assembly.GetManifestResourceStream("QuicNet.Native." + name)
                ?? throw new InvalidDataException("Native release asset is missing: " + name);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(library)), sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Native release asset differs from its provenance: " + name);
        }
        Console.WriteLine($"Verified embedded QUIC provenance for {rid}.");
    }
    internal static async Task VerifyQuicConfigurationAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var certificate = PqIdentity.Ephemeral();
        byte[] pin = certificate.Pin;
        using var reservation = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        reservation.Dispose();
        await using var serverNative = QuicPunch.MsQuicBridgeTransport.Create(certificate, pin);
        serverNative.Listen(port);
        await using var clientNative = QuicPunch.MsQuicBridgeTransport.Create(certificate, pin, new IPEndPoint(IPAddress.Loopback, port));
        clientNative.Connect(new IPEndPoint(IPAddress.Loopback, port), 0);
        await Task.WhenAll(serverNative.WaitConnectedAsync(stop.Token), clientNative.WaitConnectedAsync(stop.Token));
        await using var server = QuicPunch.QuicConnection.FromTransport(serverNative);
        await using var client = QuicPunch.QuicConnection.FromTransport(clientNative);
        if (clientNative.NegotiatedTlsGroup != 4588 || serverNative.NegotiatedTlsGroup != 4588)
            throw new InvalidOperationException("The published native transport must negotiate hybrid TLS on both peers.");
        if (!client.TryGetCongestionControl(out var clientCc) || clientCc != QuicCongestionAlgorithm.Bbr ||
            !MsQuicTuner.TryGetCongestionControl(server, out var serverCc) || serverCc != QuicCongestionAlgorithm.Bbr ||
            !MsQuicTuner.TryApplyOptimalTuning(server))
            throw new InvalidOperationException("AOT must start both native controllers with BBR and apply runtime tuning successfully.");
        var receive = server.AcceptInboundStreamAsync(stop.Token);
        await using var output = await client.OpenOutboundStreamAsync(QuicPunch.QuicStreamType.Bidirectional, stop.Token);
        await output.WriteAsync(new byte[] { 42 }, stop.Token);
        await using var input = await receive;
        byte[] data = new byte[1];
        await input.ReadExactlyAsync(data, stop.Token);
        if (data[0] != 42) throw new InvalidDataException("Native AOT QUIC stream transfer failed.");
        var serverDatagrams = server.DatagramChannel ?? throw new InvalidOperationException("Missing native server datagram channel.");
        var clientDatagrams = client.DatagramChannel ?? throw new InvalidOperationException("AOT client datagram callback was not attached.");
        if (!clientDatagrams.Send(new byte[] { 43 })) throw new InvalidOperationException("AOT client cannot send QUIC datagrams.");
        var incomingDatagram = await serverDatagrams.IncomingDatagrams.Reader.ReadAsync(stop.Token);
        if (incomingDatagram.Length != 1 || incomingDatagram[0] != 43)
            throw new InvalidDataException("AOT server datagram callback did not deliver its payload.");
        if (!serverDatagrams.Send(new byte[] { 44 })) throw new InvalidOperationException("AOT server cannot send QUIC datagrams.");
        incomingDatagram = await clientDatagrams.IncomingDatagrams.Reader.ReadAsync(stop.Token);
        if (incomingDatagram.Length != 1 || incomingDatagram[0] != 44)
            throw new InvalidDataException("AOT client datagram callback did not deliver its payload.");
        Console.WriteLine("Verified native QUIC handshake: BBR on both ends, runtime tuning, stream transfer and bidirectional datagrams.");
    }

}
