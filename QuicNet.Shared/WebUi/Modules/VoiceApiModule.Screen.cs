using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using QuicNet.Protocols;
using QuicNet.Serialization;
using QuicNet.Video;
using QuicPunch.Helpers;
using PeerInfo = QuicPunch.PeerInfo;

namespace QuicNet.WebUi.Modules;

/// <summary>Screen sharing: sources, preview, start, stop and platform capture.</summary>
internal sealed partial class VoiceApiModule
{
    private async Task<bool> HandleScreenRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        var audio = _voiceHandler.AudioService;
        if (path == "/api/voice/screen-share/capabilities" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            uint encoderCodecMask = doc.RootElement.TryGetProperty("encoderCodecMask", out var encEl)
                ? encEl.GetUInt32()
                : 0u;
            uint decoderCodecMask = doc.RootElement.TryGetProperty("decoderCodecMask", out var decEl)
                ? decEl.GetUInt32()
                : 0u;

            var native = NativeVideoRuntime.Instance.Capabilities;
            await VoiceCallHandler.SetLocalScreenCodecCapabilitiesAsync(encoderCodecMask, native.decoderMask, native.hardwareMask).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage19(true, VoiceCallHandler.LocalScreenEncoderCodecMask, VoiceCallHandler.LocalScreenDecoderCodecMask) { decoderHardwarePreferenceMask = VoiceCallHandler.LocalScreenDecoderHardwarePreferenceMask }).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/preview" && req.HttpMethod == "GET")
        {
            string source = req.QueryString["source"] ?? "";
            if (!FfmpegScreenEncoder.Sources().Any(s => s.Id == source))
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage21("La fuente ya no está disponible."), 404).ConfigureAwait(false);
                return true;
            }
            byte[] image;
            try
            {
                (image, resp.ContentType) = await FfmpegScreenEncoder.PreviewAsync(source, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ArgumentException)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage21("No se puede previsualizar esta fuente. Restaura la ventana e inténtalo de nuevo."), 409).ConfigureAwait(false);
                return true;
            }
            resp.Headers["Cache-Control"] = "no-store";
            resp.ContentLength64 = image.Length;
            try
            {
                await resp.OutputStream.WriteAsync(image).ConfigureAwait(false);
            }
            catch (IOException)
            {
                WebUiServer.AbortHttpResponse(resp);
            }
            return true;
        }
        if (path == "/api/voice/screen-share/sources" && req.HttpMethod == "GET")
        {
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage22(FfmpegScreenEncoder.Sources())).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/decoder-check" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            var json = doc.RootElement;
            string codec = json.GetProperty("codec").GetString() ?? "";
            int width = json.GetProperty("width").GetInt32();
            int height = json.GetProperty("height").GetInt32();
            if (codec.Length > 128 || width < 1 || width > 7680 || height < 1 || height > 4320) throw new InvalidDataException("Invalid decoder configuration.");
            string? description = json.TryGetProperty("description", out var descriptionJson) && descriptionJson.ValueKind == JsonValueKind.String
                ? descriptionJson.GetString() : null;
            if (description != null)
            {
                if (description.Length > 65536) throw new InvalidDataException("Oversized decoder description.");
                _ = Convert.FromBase64String(description);
            }
            Guid? target = json.TryGetProperty("targetPeerId", out var t) && t.ValueKind == JsonValueKind.String ? t.GetGuid() : null;
            bool supported = await _voiceHandler.ProbeScreenDecodersAsync(new("web", 0, width, height, 0, codec, description, 0), target, CancellationToken.None).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage23(true, supported)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/platform-start" && req.HttpMethod == "POST")
        {
            var capture = WebUiServer.Instance?.PlatformScreenCapture ?? throw new NotSupportedException("No hay captura de pantalla del sistema.");
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            var options = WebUiContext.ReadJsonValue<ScreenEncoderOptions>(doc.RootElement, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
            if (options.ShareAudio && (!req.IsLocal || options.Source.StartsWith("camera:", StringComparison.Ordinal)))
                throw new ArgumentException("El audio del dispositivo se autoriza desde la pantalla compartida de QuicNet en Android.");
            var profile = await StartPlatformCaptureAsync(capture, options, expectedGeneration: ReadExpectedGeneration(doc.RootElement)).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage24(true, profile)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/native-start" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            var options = global::QuicNet.WebUi.WebUiContext.ReadJsonValue<ScreenEncoderOptions>(doc.RootElement, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new ArgumentException("Missing encoder settings.");
            options.Validate();
            if (options.ShareAudio && !req.IsLocal) throw new ArgumentException("El sonido del equipo solo se comparte desde el propio equipo.");
            if (VoiceCallHandler.ActiveCalls.IsEmpty) throw new InvalidOperationException("No active call.");
            if (options.TargetPeerId.HasValue && !VoiceCallHandler.ActiveCalls.ContainsKey(options.TargetPeerId.Value))
                throw new InvalidOperationException("The target peer has left the call.");
            long? expectedGeneration = ReadExpectedGeneration(doc.RootElement);
            NativeScreenProfile profile;
            if (options.Source == LinuxScreenPortal.Source)
            {
                if (!req.IsLocal || !LinuxScreenPortal.IsWayland)
                    throw new InvalidOperationException("Abre QuicNet en la sesión Wayland que quieres compartir.");
                if (expectedGeneration.HasValue || _voiceHandler.NativeScreenSettings?.Source == LinuxScreenPortal.Source && VoiceCallHandler.IsLocalScreenSharing)
                    throw new InvalidOperationException("Guarda los cambios y vuelve a seleccionar la fuente en el escritorio.");
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(WebUiServer.Instance?.Lifetime ?? CancellationToken.None);
                var start = new PortalStart(options.TargetPeerId, cancellation);
                if (Interlocked.CompareExchange(ref _portalStart, start, null) != null)
                    throw new InvalidOperationException("Ya hay un selector de pantalla abierto.");
                try
                {
                    profile = await _voiceHandler.StartNativeScreenAsync(options, ct: cancellation.Token).ConfigureAwait(false);
                }
                finally { Interlocked.CompareExchange(ref _portalStart, null, start); }
            }
            else
                profile = await _voiceHandler.StartNativeScreenAsync(options, expectedGeneration: expectedGeneration).ConfigureAwait(false);
            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage24(true, profile)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/start" && req.HttpMethod == "POST")
        {
            Interlocked.Increment(ref _platformGeneration);
            _voiceHandler.PlatformScreenProfile = null;
            _platformOptions = null;
            _platformTarget = null;
            if (_voiceHandler.VirtualDevices.Status.session is not { incoming: true, camera: true, phase: "starting" or "active" }
                && WebUiServer.Instance?.PlatformScreenCapture is { } platformCapture) await platformCapture.StopAsync().ConfigureAwait(false);
            await _voiceHandler.ScreenEncoder.StopAsync().ConfigureAwait(false);
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path, allowEmpty: true).ConfigureAwait(false);
            int width = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("width", out var wEl) ? wEl.GetInt32() : 1280;
            int height = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("height", out var hEl) ? hEl.GetInt32() : 720;
            byte codecId = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("codecId", out var cEl) ? cEl.GetByte() : (byte)1;
            byte fps = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("fps", out var fpsEl) ? fpsEl.GetByte() : (byte)30;
            Guid? targetPeerId = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("targetPeerId", out var targetEl) && targetEl.ValueKind == JsonValueKind.String
                ? Guid.Parse(targetEl.GetString() ?? "") : null;

            string kind = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("kind", out var kindEl) && kindEl.GetString() == "camera" ? "camera" : "screen";
            string? audioShareId = kind == "screen" && doc.RootElement.TryGetProperty("audioSessionId", out var audioSession) &&
                Guid.TryParse(audioSession.GetString(), out var audioId) ? audioId.ToString() : kind == "screen" ? _voiceHandler.SystemAudioShareId : null;
            if (_voiceHandler.SystemAudioShareId != audioShareId) await _voiceHandler.StopSystemAudioAsync().ConfigureAwait(false);
            await VoiceCallHandler.StartScreenShareAsync(width, height, codecId, fps, targetPeerId, kind).ConfigureAwait(false);
            _voiceHandler.SystemAudioShareId = audioShareId;
            BroadcastVoiceState();
            _hub.Broadcast("screen_share_started", new global::QuicNet.Serialization.VoiceApiModuleMessage8("local", "You", width, height, codecId, fps, kind));
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage33(true, true)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/audio-settings" && req.HttpMethod is "GET" or "POST")
        {
            if (req.HttpMethod == "POST")
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("bitrate", out var value) ||
                    value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int bitrate) ||
                    bitrate is < ScreenAudioFormat.MinimumBitrate or > ScreenAudioFormat.MaximumBitrate)
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage31(false,
                        $"El bitrate del audio de la pantalla debe estar entre {ScreenAudioFormat.MinimumBitrate} y {ScreenAudioFormat.MaximumBitrate} bits por segundo."), 400).ConfigureAwait(false);
                    return true;
                }
                _preferences?.Update(p => p.ScreenAudioBitrate = bitrate);
                VoiceCallHandler.ScreenAudioBitrate = bitrate;
            }
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.ScreenAudioSettingsReply(true, "opus",
                VoiceCallHandler.ScreenAudioBitrate, ScreenAudioFormat.MinimumBitrate, ScreenAudioFormat.MaximumBitrate,
                ScreenAudioFormat.DefaultBitrate, ScreenAudioFormat.Channels, ScreenAudioFormat.FrameMs)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/choices" && req.HttpMethod is "GET" or "POST")
        {
            if (req.HttpMethod == "POST")
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                string choices = doc.RootElement.GetRawText();
                if (doc.RootElement.ValueKind != JsonValueKind.Object || choices.Length > global::QuicNet.Settings.AppPreferencesStore.CallChoicesLimit)
                    throw new ArgumentException("Los ajustes de la llamada no son válidos.");
                _preferences?.Update(p => p.CallChoices = choices);
            }
            using var saved = JsonDocument.Parse(_preferences?.Snapshot().CallChoices ?? "{}");
            await WebUiContext.WriteJsonAsync(resp, saved.RootElement).ConfigureAwait(false);
            return true;
        }
        if (path is "/api/voice/screen-share/system-audio/start" or "/api/voice/screen-share/system-audio/stop" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string shareId = WebUiContext.ParseGuid(doc.RootElement, "audioSessionId").ToString();
            try
            {
                if (path.EndsWith("/start", StringComparison.Ordinal)) await _voiceHandler.StartSystemAudioAsync(shareId).ConfigureAwait(false);
                else await _voiceHandler.StopSystemAudioAsync(shareId).ConfigureAwait(false);
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage20(true)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is PlatformNotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException or TimeoutException)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage21("No se pudo compartir el audio del sistema sin incluir la llamada: " + error.Message), 409).ConfigureAwait(false);
            }
            return true;
        }
        if (path == "/api/voice/screen-share/stop" && req.HttpMethod == "POST")
        {
            using var stopBody = await WebUiContext.ReadJsonAsync(req, path, allowEmpty: true).ConfigureAwait(false);
            string? requestId = stopBody.RootElement.ValueKind == JsonValueKind.Object && stopBody.RootElement.TryGetProperty("requestId", out var request) &&
                request.ValueKind == JsonValueKind.String && Guid.TryParse(request.GetString(), out _) ? request.GetString() : null;
            await StopLocalVideoAsync(requestId).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage33(true, false)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/receive" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            bool enabled = doc.RootElement.GetProperty("enabled").GetBoolean();
            bool supported = await _voiceHandler.SetVideoReceptionAsync(peerId, enabled).ConfigureAwait(false);
            if (!enabled) await NativeVideoRuntime.Instance.StopAsync(peerId.ToString()).ConfigureAwait(false);
            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new VideoReceptionResult(true, supported)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/peer-toggle" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            bool allowed = doc.RootElement.TryGetProperty("allowed", out var aEl) && aEl.GetBoolean();
            VoiceCallHandler.SetPeerScreenShareAllowed(peerId, allowed);
            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage34(true, peerId.ToString(), allowed)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/request" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = WebUiContext.ParseGuid(doc.RootElement, "peerId");
            var reply = await _voiceHandler.RequestScreenControlAsync(peerId, "start").ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, reply).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/remote" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            var json = doc.RootElement;
            Guid peerId = WebUiContext.ParseGuid(json, "peerId");
            string action = json.GetProperty("action").GetString() ?? "";
            long revision = json.TryGetProperty("revision", out var revisionValue) ? revisionValue.GetInt64() : 0;
            var settings = json.TryGetProperty("settings", out var value) ? global::QuicNet.WebUi.WebUiContext.ReadJsonValue<ScreenTransmissionSettings>(value, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) : null;
            var reply = await _voiceHandler.RequestScreenControlAsync(peerId, action, revision, settings).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, reply).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/browser-state" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            var settings = global::QuicNet.WebUi.WebUiContext.ReadJsonValue<ScreenTransmissionSettings>(doc.RootElement.GetProperty("settings"), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new ArgumentException("Missing screen settings.");
            string[] codecs = global::QuicNet.WebUi.WebUiContext.ReadJsonValue<string[]>(doc.RootElement.GetProperty("codecs")) ?? [];
            _voiceHandler.ReportBrowserScreenSettings(settings, codecs);
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage20(true)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/screen-share/browser-result" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            bool completed = _voiceHandler.CompleteBrowserScreenUpdate(WebUiContext.ParseGuid(doc.RootElement, "requestId"), doc.RootElement.GetProperty("success").GetBoolean());
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage20(completed)).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    private static long? ReadExpectedGeneration(JsonElement request)
    {
        if (!request.TryGetProperty("expectedGeneration", out var generation)) return null;
        if (generation.ValueKind == JsonValueKind.Number && generation.TryGetInt64(out long value) && value > 0) return value;
        throw new ArgumentException("El identificador del perfil activo no es válido.");
    }

    private async Task HandleEncoderFailureAsync(string reason)
    {
        await _voiceHandler.ScreenEncoder.StopAsync().ConfigureAwait(false);
        await VoiceCallHandler.StopScreenShareAsync().ConfigureAwait(false);
        _hub.Broadcast("screen_encoder_failed", new global::QuicNet.Serialization.VoiceApiModuleMessage12(reason));
        BroadcastVoiceState();
    }

    private async Task PlatformStoppedAsync(string? reason, long generation, IPlatformScreenCapture? capture = null)
    {
        try
        {
            if (generation != Interlocked.Read(ref _platformGeneration)) return;
            var options = Interlocked.Exchange(ref _platformOptions, null);
            var owner = _platformOwner;
            _voiceHandler.PlatformScreenProfile = null;
            _platformTarget = null;
            await NativeVideoRuntime.Instance.StopAsync("local").ConfigureAwait(false);
            if (generation != Interlocked.Read(ref _platformGeneration)) return;
            await VoiceCallHandler.StopScreenShareAsync().ConfigureAwait(false);
            if (generation != Interlocked.Read(ref _platformGeneration)) return;
            _hub.Broadcast("screen_share_stopped", new global::QuicNet.Serialization.VoiceApiModuleMessage3("local", "Tú"));
            if (reason != null) _hub.Broadcast("screen_encoder_failed", new global::QuicNet.Serialization.VoiceApiModuleMessage12(reason));
            BroadcastVoiceState();
            if (options != null && capture?.StoppedByLock == true)
                await ResumeAfterUnlockAsync(capture, options, owner, generation).ConfigureAwait(false);
        }
        catch (Exception ex) { WebUiServer.LogEvent($"[SCREEN] {ex}"); }
    }

    // The system needs a new consent for every capture, so it is requested once when the user comes back to the app.
    private async Task ResumeAfterUnlockAsync(IPlatformScreenCapture capture, ScreenEncoderOptions options, PeerInfo? owner, long generation)
    {
        bool Wanted() => generation == Interlocked.Read(ref _platformGeneration) && !VoiceCallHandler.ActiveCalls.IsEmpty &&
            (!options.TargetPeerId.HasValue || VoiceCallHandler.ActiveCalls.ContainsKey(options.TargetPeerId.Value));
        if (!Wanted()) return;
        WebUiServer.Instance?.Notifications?.Publish("screen", "Pantalla en pausa",
            "Android deja de compartir al bloquear el teléfono. Abre QuicNet para continuar.", "/call.html", tag: PausedTag);
        bool returned;
        try { returned = await capture.WaitForReturnAsync(Wanted).ConfigureAwait(false); }
        finally { WebUiServer.Instance?.Notifications?.Withdraw(PausedTag); }
        if (returned)
            await StartPlatformCaptureAsync(capture, options, owner).ConfigureAwait(false);
    }

    private async Task StopPlatformCaptureAsync(long generation)
    {
        try
        {
            if (generation != Interlocked.Read(ref _platformGeneration)) return;
            if (WebUiServer.Instance?.PlatformScreenCapture is { } capture)
                await capture.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { WebUiServer.LogEvent($"[SCREEN] {ex}"); }
        finally { await PlatformStoppedAsync(null, generation).ConfigureAwait(false); }
    }

    private async Task StartRemotePlatformScreenAsync(PeerInfo peer, bool forControl, ScreenTransmissionSettings? settings,
        CancellationToken ct)
    {
        var capture = WebUiServer.Instance?.PlatformScreenCapture ?? throw new NotSupportedException("La captura del dispositivo no está disponible.");
        if (forControl && capture is not IPlatformRemoteInput { RemoteInputEnabled: true })
            throw new NotSupportedException("El contacto debe activar el servicio de accesibilidad de QuicNet para permitir el control remoto.");
        var session = VoiceCallHandler.ActiveCalls[peer.Id];
        ScreenEncoderOptions options;
        if (settings != null)
            options = VoiceCallHandler.WithProfile(new() { TargetPeerId = peer.Id }, settings);
        else
        {
            var automatic = VoiceCallHandler.AutomaticPlatformScreenCodec(capture.Encoders(), session.RemoteScreenDecoderCodecMask,
                session.RemoteScreenDecoderHardwarePreferenceMask)
                ?? throw new NotSupportedException("No hay un códec de pantalla compatible entre ambos dispositivos.");
            options = new() { Codec = automatic.Codec, Bitrate = automatic.Bitrate, Fps = 30, TargetPeerId = peer.Id };
        }
        WebUiServer.Instance?.Notifications?.Publish("screen", "Solicitud de pantalla",
            $"Abre QuicNet y autoriza la captura de pantalla solicitada por {peer.Name ?? "el otro dispositivo"}.",
            "/call.html", Convert.ToHexString(peer.CertHash), tag: RequestTag + peer.Id);
        _hub.Broadcast("screen_platform_consent", new global::QuicNet.Serialization.VoiceApiModuleMessage3(peer.Id.ToString(), peer.Name));
        try
        {
            await StartPlatformCaptureAsync(capture, options with { Source = forControl ? "remote-desktop" : "desktop" },
                peer, ct).ConfigureAwait(false);
        }
        finally { WebUiServer.Instance?.Notifications?.Withdraw(RequestTag + peer.Id); }
    }

    // A change to the running capture keeps who it is for and who asked for it.
    private async Task ConfigureRemotePlatformScreenAsync(ScreenEncoderOptions options, CancellationToken ct)
    {
        var capture = WebUiServer.Instance?.PlatformScreenCapture ?? throw new NotSupportedException("La captura del dispositivo no está disponible.");
        await StartPlatformCaptureAsync(capture, options, _platformOwner, ct).ConfigureAwait(false);
    }

    internal async Task<NativeScreenProfile> StartPlatformCaptureAsync(IPlatformScreenCapture capture, ScreenEncoderOptions options,
        PeerInfo? owner = null, CancellationToken ct = default, long? expectedGeneration = null)
    {
        options.Validate();
        if (_voiceHandler.VirtualDevices.Status.session is { incoming: true, camera: true, phase: "starting" or "active" })
            throw new InvalidOperationException("Detén primero la cámara virtual.");
        if (!await _platformStartGate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Hay otra solicitud de captura en curso.");
        long generation = 0;
        try
        {
            bool Allowed() => !VoiceCallHandler.ActiveCalls.IsEmpty &&
                (!options.TargetPeerId.HasValue || VoiceCallHandler.ActiveCalls.ContainsKey(options.TargetPeerId.Value)) &&
                (owner == null || VoiceCallHandler.ActiveCalls.TryGetValue(owner.Id, out var call) && call.IsScreenShareAllowed &&
                    _voiceHandler.Allows(owner, QuicPunch.Permissions.PermissionCatalog.ScreenView));

            if (!Allowed()) throw new UnauthorizedAccessException("La llamada ha terminado o la solicitud ya no tiene permiso.");
            CheckGeneration();
            int stopQueued = 0;
            NativeScreenProfile? activeProfile = null;
            bool Current() => generation == Interlocked.Read(ref _platformGeneration);
            PlatformScreenAudio? audio = options.ShareAudio ? new(
                packet => Current() && Allowed() ? VoiceCallHandler.SendScreenAudioAsync(packet) : Task.CompletedTask,
                error =>
                {
                    if (Current()) _hub.Broadcast("screen_audio_error", new global::QuicNet.Serialization.VoiceApiModuleMessage21(error));
                }) : null;
            var profile = await capture.StartAsync(options, async packet =>
            {
                if (generation != Interlocked.Read(ref _platformGeneration)) return;
                if (!Allowed())
                {
                    // Stop outside the encoder pump, which the capture service joins during teardown.
                    if (Interlocked.Exchange(ref stopQueued, 1) == 0)
                        _ = Task.Run(() => StopPlatformCaptureAsync(generation));
                    return;
                }
                await VoiceCallHandler.SendScreenFrameAsync(packet).ConfigureAwait(false);
                NativeVideoRuntime.Instance.Enqueue(Guid.Empty, options.CodecId, packet);
            }, reason => { _ = PlatformStoppedAsync(reason, generation, capture); }, async () =>
            {
                ct.ThrowIfCancellationRequested();
                if (!Allowed()) throw new UnauthorizedAccessException("La llamada ha terminado o la solicitud ya no tiene permiso.");
                CheckGeneration();
                generation = Interlocked.Increment(ref _platformGeneration);
                await _voiceHandler.StopSystemAudioAsync().ConfigureAwait(false);
                await _voiceHandler.ScreenEncoder.StopAsync().ConfigureAwait(false);
            }, next =>
            {
                if (generation != Interlocked.Read(ref _platformGeneration) || activeProfile == null ||
                    !_voiceHandler.TryUpdatePlatformScreenProfile(activeProfile, next)) return;
                activeProfile = next;
                BroadcastVoiceState();
            }, audio, ct).ConfigureAwait(false);
            await _voiceHandler.ProbeScreenDecodersAsync(profile, options.TargetPeerId, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (generation != Interlocked.Read(ref _platformGeneration)) throw new OperationCanceledException("Captura cancelada.");
            if (!Allowed()) throw new UnauthorizedAccessException("La llamada ha terminado o la solicitud ya no tiene permiso.");
            string kind = options.Source.StartsWith("camera:", StringComparison.Ordinal) ? "camera" : "screen";
            await VoiceCallHandler.StartScreenShareAsync(profile.Width, profile.Height, profile.CodecId, (byte)profile.Fps, options.TargetPeerId, kind).ConfigureAwait(false);
            _platformTarget = options.TargetPeerId;
            _platformOptions = options;
            _platformOwner = owner;
            _voiceHandler.PlatformScreenProfile = activeProfile = profile;
            _voiceHandler.SetPlatformRemoteInput(capture as IPlatformRemoteInput, profile.Generation);
            _hub.Broadcast("screen_share_started", new global::QuicNet.Serialization.VoiceApiModuleMessage2("local",
                kind == "camera" ? "Tú · Cámara" : "Tú · Pantalla", profile.Width, profile.Height, profile.CodecId, profile.Fps) { kind = kind });
            BroadcastVoiceState();
            capture.Resume();
            return profile;

            void CheckGeneration()
            {
                if (expectedGeneration.HasValue && _voiceHandler.PlatformScreenProfile?.Generation != expectedGeneration.Value)
                    throw new InvalidOperationException("La transmisión activa ha cambiado. Revisa el perfil actual.");
            }
        }
        catch
        {
            if (generation != 0) await StopPlatformCaptureAsync(generation).ConfigureAwait(false);
            throw;
        }
        finally { _platformStartGate.Release(); }
    }
}
