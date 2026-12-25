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

/// <summary>State, devices, volumes, tones and call control.</summary>
internal sealed partial class VoiceApiModule
{
    private async Task<bool> HandleAudioRouteAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        var audio = _voiceHandler.AudioService;
        if (path == "/api/voice/state" && req.HttpMethod == "GET")
        {
            var activeCalls = VoiceCallHandler.ActiveCalls.Values.Select(c => new global::QuicNet.Serialization.VoiceApiModuleMessage13(c.Peer.Id.ToString(), c.Peer.Name ?? "Peer", _voiceHandler.AudioService.GetPeerBufferedAudioMs(c.Peer.Id), audio.GetPeerVolume(c.Peer.Id), audio.GetPeerMuted(c.Peer.Id), c.IsOutboundMuted, c.IsRemoteScreenSharing, c.IsScreenShareAllowed, c.RemoteScreenEncoderCodecMask, c.RemoteScreenDecoderCodecMask) { startedAtUnixMs = new DateTimeOffset(c.StartedAtUtc).ToUnixTimeMilliseconds(), screenDecoderHardwarePreferenceMask = c.RemoteScreenDecoderHardwarePreferenceMask, screenCapabilitiesReceived = c.RemoteScreenCapabilitiesReceived, screenAudioSupported = c.SupportsOpusScreenAudio, receiveVideo = c.ReceiveVideo, remoteVideo = c.ReceiveVideo ? c.RemoteVideo : null, network = c.Network }).ToList();

            var profile = _voiceHandler.ScreenEncoder.Profile ?? _voiceHandler.PlatformScreenProfile;
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage14(audio.IsMuted, audio.IsDeafened, audio.MasterVolume, audio.IsTestLoopback, audio.CurrentInputDeviceId ?? "default", audio.CurrentOutputDeviceId ?? "default", audio.BackendName, audio.IsCaptureRunning && audio.CaptureError == null, audio.IsPlaybackRunning && audio.PlaybackError == null, audio.CaptureError, audio.PlaybackError, _voiceHandler.AudioService.Bitrate, _voiceHandler.RequestedBitrate, VoiceCallHandler.IsLocalScreenSharing, profile != null, VoiceCallHandler.LocalScreenTargetPeerId, profile, NativeScreenSettings, activeCalls) { logicalCalls = _logicalCalls.Values.ToArray(), echoCancellation = audio.EchoCancellation }).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/devices" && req.HttpMethod == "GET")
        {
            var inputs = audio.GetInputDevices().Select(d => new global::QuicNet.Serialization.VoiceApiModuleMessage15(d.Id, d.Name, d.IsDefault)).ToList();
            var outputs = audio.GetOutputDevices().Select(d => new global::QuicNet.Serialization.VoiceApiModuleMessage15(d.Id, d.Name, d.IsDefault)).ToList();

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage16(inputs, outputs, audio.CurrentInputDeviceId ?? "default", audio.CurrentOutputDeviceId ?? "default")).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/device" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string type = doc.RootElement.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "" : "";
            string deviceId = doc.RootElement.TryGetProperty("deviceId", out var idEl) ? idEl.GetString() ?? "default" : "default";

            bool test = type == "test-output";
            bool input = type.Equals("input", StringComparison.OrdinalIgnoreCase);
            if (!test && !input && !type.Equals("output", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Selecciona un tipo de dispositivo de audio válido.");
            long started = Stopwatch.GetTimestamp();
            var operation = Guid.NewGuid().ToString("N")[..8];
            string? error;
            if (!await _deviceSwitch.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false))
                error = "Otro cambio de audio sigue en curso. Vuelve a intentarlo en unos segundos.";
            else
            {
                // A timed-out driver still owns its buffers. Only that worker can release the gate.
                var transition = Task.Run(async () =>
                {
                    try
                    {
                        QuicPunch.QuicPunchLog.Info($"[AUDIO] {operation} {(test ? "test" : input ? "input" : "output")} wait={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms");
                        if (test) return await audio.TestOutputAsync().ConfigureAwait(false);
                        bool open = !VoiceCallHandler.ActiveCalls.IsEmpty || audio.IsTestLoopback;
                        return input ? audio.SetInputDevice(deviceId, open) : audio.SetOutputDevice(deviceId, open);
                    }
                    catch (Exception ex) { return ex.Message; }
                    finally
                    {
                        _deviceSwitch.Release();
                        QuicPunch.QuicPunchLog.Info($"[AUDIO] {operation} done={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms");
                    }
                });
                try { error = await transition.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false); }
                catch (TimeoutException) { error = "El dispositivo no responde. Comprueba la conexión e inténtalo de nuevo."; }
            }
            string current = (input ? audio.CurrentInputDeviceId : audio.CurrentOutputDeviceId) ?? "default";
            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage25(error == null, type, current, error), error == null ? 200 : 409).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/mute" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            bool muted = doc.RootElement.TryGetProperty("muted", out var mutedEl) ? mutedEl.GetBoolean() : !audio.IsMuted;
            audio.IsMuted = muted;
            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage26(true, audio.IsMuted)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/deafen" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            bool deafened = doc.RootElement.TryGetProperty("deafened", out var deafenedEl) ? deafenedEl.GetBoolean() : !audio.IsDeafened;
            audio.IsDeafened = deafened;
            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage27(true, audio.IsDeafened)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/volume" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("masterVolume", out var masterEl))
            {
                audio.MasterVolume = (float)masterEl.GetDouble();
            }

            if (doc.RootElement.TryGetProperty("peerId", out var peerIdEl))
            {
                if (Guid.TryParse(peerIdEl.GetString(), out Guid pId))
                {
                    if (doc.RootElement.TryGetProperty("volume", out var volEl))
                    {
                        audio.SetPeerVolume(pId, (float)volEl.GetDouble());
                    }
                    if (doc.RootElement.TryGetProperty("muted", out var pMutedEl))
                    {
                        audio.SetPeerMuted(pId, pMutedEl.GetBoolean());
                    }
                    if (doc.RootElement.TryGetProperty("outboundMuted", out var outMutedEl))
                    {
                        if (VoiceCallHandler.ActiveCalls.TryGetValue(pId, out var session))
                        {
                            session.IsOutboundMuted = outMutedEl.GetBoolean();
                        }
                    }
                }
            }

            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage28(true, audio.MasterVolume)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/test-mic" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path, allowEmpty: true).ConfigureAwait(false);
            bool enabled = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("enabled", out var enEl)
                ? enEl.GetBoolean()
                : !audio.IsTestLoopback;

            if (enabled && !VoiceCallHandler.ActiveCalls.IsEmpty)
            {
                await WebUiContext.WriteJsonAsync(resp, new VoiceApiModuleMessage29(false, false,
                    "La prueba con retorno de audio está disponible fuera de una llamada."), 409).ConfigureAwait(false);
                return true;
            }
            long revision = Interlocked.Increment(ref _testRevision);
            string? error = null;
            audio.IsTestLoopback = enabled;
            bool Requested() => Interlocked.Read(ref _testRevision) == revision &&
                audio.IsTestLoopback && VoiceCallHandler.ActiveCalls.IsEmpty;
            if (enabled && (!audio.IsCaptureRunning || !audio.IsPlaybackRunning || audio.CaptureError != null || audio.PlaybackError != null))
            {
                var start = Task.Run(() => audio.StartWhen(audio.CurrentInputDeviceId, audio.CurrentOutputDeviceId, Requested));
                try
                {
                    await start.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                    if (Requested()) error = audio.CaptureError ?? audio.PlaybackError;
                }
                catch (TimeoutException) { error = "El dispositivo no responde. Se ha cancelado la prueba."; }
                catch (Exception ex) { error = ex.Message; }
                if (error != null && Interlocked.Read(ref _testRevision) == revision) audio.IsTestLoopback = false;
            }
            if (!audio.IsTestLoopback && VoiceCallHandler.ActiveCalls.IsEmpty)
            {
                var stopping = audio.StopIfIdleAsync(() => VoiceCallHandler.ActiveCalls.IsEmpty);
                try { await stopping.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                catch (TimeoutException) { error ??= "El sistema aún está cerrando el dispositivo de audio."; }
            }
            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage29(error == null, audio.IsTestLoopback, error), error == null ? 200 : 409).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/outgoing-tone" && WebUiServer.Instance?.Notifications is { } notifications)
        {
            bool played = false;
            if (req.HttpMethod == "POST")
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    notifications.SetOutgoingTone(enabled.GetBoolean());
                if (doc.RootElement.TryGetProperty("preview", out var preview) && preview.ValueKind == JsonValueKind.True)
                    played = await notifications.PlayOutgoingToneAsync(preview: true, CancellationToken.None).ConfigureAwait(false);
            }
            await WebUiContext.WriteJsonAsync(resp, new OutgoingCallToneSettings(notifications.OutgoingToneEnabled, played)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice-hangup" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            Guid peerId = doc.RootElement.TryGetProperty("peerId", out var idEl) && Guid.TryParse(idEl.GetString(), out var id)
                ? id
                : Guid.Empty;

            Guid? attemptId = null;
            if (doc.RootElement.TryGetProperty("attemptId", out var attempt) && attempt.ValueKind != JsonValueKind.Null)
                attemptId = attempt.ValueKind == JsonValueKind.String && Guid.TryParse(attempt.GetString(), out var parsed) ? parsed : Guid.Empty;
            bool cancelled = peerId != Guid.Empty && WebUiServer.CancelPendingConnection(peerId, _voiceHandler.ProtocolId, attemptId);
            bool hungUp = attemptId.HasValue ? cancelled : peerId != Guid.Empty && _voiceHandler.Hangup(peerId);
            if (!attemptId.HasValue && peerId != Guid.Empty) _logicalCalls.TryRemove(peerId, out _);
            BroadcastVoiceState();
            WebUiServer.BroadcastStatusUpdate();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage30(true, hungUp)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/redundancy" && req.HttpMethod is "GET" or "POST")
        {
            if (req.HttpMethod == "POST")
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                if (!TryReadRedundancy(doc.RootElement, "voice", out var voice) ||
                    !TryReadRedundancy(doc.RootElement, "screenAudio", out var screenAudio) ||
                    !TryReadRedundancy(doc.RootElement, "video", out var video))
                {
                    await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage31(false,
                        "La protección ante pérdidas debe ser off, auto, medium o high."), 400).ConfigureAwait(false);
                    return true;
                }
                _preferences?.Update(p =>
                {
                    p.VoiceRedundancy = voice ?? p.VoiceRedundancy;
                    p.ScreenAudioRedundancy = screenAudio ?? p.ScreenAudioRedundancy;
                    p.VideoRedundancy = video ?? p.VideoRedundancy;
                });
                VoiceCallHandler.VoiceRedundancy = voice ?? VoiceCallHandler.VoiceRedundancy;
                VoiceCallHandler.ScreenAudioRedundancy = screenAudio ?? VoiceCallHandler.ScreenAudioRedundancy;
                VoiceCallHandler.VideoRedundancy = video ?? VoiceCallHandler.VideoRedundancy;
                BroadcastVoiceState();
            }
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.RedundancySettingsReply(true,
                VoiceCallHandler.VoiceRedundancy.ToString(), VoiceCallHandler.ScreenAudioRedundancy.ToString(),
                VoiceCallHandler.VideoRedundancy.ToString())).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/codec-settings" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("echoCancellation", out var echo))
            {
                if (echo.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("Elige si quitar el eco y el ruido.");
                bool enabled = echo.GetBoolean();
                if (!await _deviceSwitch.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false))
                    throw new InvalidOperationException("Otro cambio de audio sigue en curso. Vuelve a intentarlo en unos segundos.");
                _preferences?.Update(p => p.EchoCancellation = enabled);
                // During a call this reopens the microphone, and a driver can take its time.
                _ = Task.Run(() =>
                {
                    try { audio.SetEchoCancellation(enabled); }
                    finally { _deviceSwitch.Release(); }
                    BroadcastVoiceState();
                });
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage32(true, audio.Bitrate, _voiceHandler.RequestedBitrate, enabled)).ConfigureAwait(false);
                return true;
            }
            if (doc.RootElement.TryGetProperty("bitrate", out var brEl))
            {
                if (brEl.ValueKind != JsonValueKind.Number || !brEl.TryGetInt32(out int newBitrate) ||
                    newBitrate is < OpusVoiceCodec.MinimumBitrate or > OpusVoiceCodec.MaximumBitrate)
                {
                    await WebUiContext.WriteJsonAsync(resp,
                        new global::QuicNet.Serialization.VoiceApiModuleMessage31(false, $"Voice bitrate must be between {OpusVoiceCodec.MinimumBitrate} and {OpusVoiceCodec.MaximumBitrate} bps."), 400).ConfigureAwait(false);
                    return true;
                }
                _preferences?.Update(p => p.VoiceBitrate = newBitrate);
                _voiceHandler.RequestedBitrate = newBitrate;
                QuicPunch.QuicPunchLog.Info($"[VOICE] Requested microphone bitrate set to {newBitrate} bps via WebUI.");
            }

            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage32(true, _voiceHandler.AudioService.Bitrate, _voiceHandler.RequestedBitrate, audio.EchoCancellation)).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    /// <summary>A missing medium keeps its current setting; an unknown name rejects the request.</summary>
    private static bool TryReadRedundancy(JsonElement request, string medium, out RedundancyMode? mode)
    {
        mode = null;
        if (request.ValueKind != JsonValueKind.Object) return false;
        if (!request.TryGetProperty(medium, out var value)) return true;
        string? name = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        foreach (var known in Enum.GetValues<RedundancyMode>())
            if (known.ToString() == name) { mode = known; return true; }
        return false;
    }
}
