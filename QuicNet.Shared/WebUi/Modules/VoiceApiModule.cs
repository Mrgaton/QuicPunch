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

internal sealed class VoiceApiModule : IDisposable
{
    private readonly VoiceCallHandler _voiceHandler;
    private readonly WebUiWebSocketHub _hub;

    private long _lastLocalMeterTick;
    private long _platformGeneration;
    private readonly SemaphoreSlim _platformStartGate = new(1, 1);
    private Guid? _platformTarget;
    private ScreenEncoderOptions? _platformOptions;
    private sealed record PortalStart(Guid? Target, CancellationTokenSource Cancellation);
    private PortalStart? _portalStart;

    private void CancelPortalStart(Guid? endedPeer = null)
    {
        var start = Volatile.Read(ref _portalStart);
        if (start == null || endedPeer.HasValue && !VoiceCallHandler.ActiveCalls.IsEmpty && start.Target != endedPeer)
            return;
        try { start.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }
    private readonly ConcurrentDictionary<Guid, long> _lastPeerMeterTicks = new();
    private readonly ConcurrentDictionary<Guid, LogicalVoiceCall> _logicalCalls = new();

    public ConcurrentQueue<(string PeerId, string SignalType)> CallSignals { get; } = new();

    public VoiceApiModule(VoiceCallHandler voiceHandler, WebUiWebSocketHub hub)
    {
        _voiceHandler = voiceHandler;
        _hub = hub;
        _voiceHandler.SessionStateChanged += UpdateLogicalCall;
        _voiceHandler.RemoteInputChanged += status => _hub.Broadcast("remote_input_state", status);
        _voiceHandler.VirtualDevices.Changed += status =>
        {
            _hub.Broadcast("virtual_devices", status);
            if (status.session is { incoming: true } s && (s.phase == "pending" || s.administrator && s.phase == "starting"))
            {
                string devices = s.camera && s.microphone ? "la cámara y el micrófono" : s.camera ? "la cámara" : "el micrófono";
                WebUiServer.Instance?.Notifications?.Publish("screen", "Dispositivos virtuales",
                    $"{s.peerName} solicita {devices}. Abre QuicNet para gestionar el acceso.", "/call.html");
            }
        };
        _voiceHandler.RemoteClipboardReceived += item => _hub.Broadcast("remote_input_clipboard", item);
        _voiceHandler.AudioService.OnDeviceStateChanged += BroadcastVoiceState;
        _voiceHandler.SystemAudioCaptureFailed += (shareId, message) => _hub.Broadcast("screen_audio_error", new global::QuicNet.Serialization.VoiceApiModuleMessage21(message) { audioSessionId = shareId });
        _voiceHandler.OnBrowserScreenSettingsRequested += (peerId, requestId, settings) =>
            _hub.Broadcast("screen_settings_request", new global::QuicNet.Serialization.VoiceApiModuleMessage1(peerId, requestId, settings));
        _voiceHandler.OnLocalNativeScreenFrame += (codec, packet) => { NativeVideoRuntime.Instance.Enqueue(Guid.Empty, codec, packet); return Task.CompletedTask; };
        _voiceHandler.GetPlatformScreenCapture = () => WebUiServer.Instance?.PlatformScreenCapture;
        _voiceHandler.StartRemotePlatformScreen = StartRemotePlatformScreenAsync;
        NativeVideoRuntime.Instance.CapabilitiesChanged += BroadcastNativeCapabilities;
        NativeVideoRuntime.Instance.StateChanged += BroadcastNativeVideoState;
        NativeVideoRuntime.Instance.KeyFrameNeeded += RequestNativeVideoKeyFrame;
        _voiceHandler.OnScreenReception += BroadcastScreenReception;
        _voiceHandler.OnLocalScreenControlChanged += () =>
        {
            if (_voiceHandler.ScreenEncoder.Profile is { } profile)
                _hub.Broadcast("screen_share_started", new global::QuicNet.Serialization.VoiceApiModuleMessage2("local", "You", profile.Width, profile.Height, profile.CodecId, profile.Fps));
            else if (!VoiceCallHandler.IsLocalScreenSharing)
                _hub.Broadcast("screen_share_stopped", new global::QuicNet.Serialization.VoiceApiModuleMessage3("local", "You"));
            BroadcastVoiceState();
        };
        _voiceHandler.OnScreenDecoderProbe += (peer, config) => { _ = _voiceHandler.ReplyNativeDecoderProbeAsync(peer, config); };
        _voiceHandler.OnScreenDecoderDiagnostic += (peer, config) => _hub.Broadcast("screen_decoder_diagnostic", new global::QuicNet.Serialization.VoiceApiModuleMessage4(peer.Id, config));
        _voiceHandler.ScreenEncoder.Failed += reason =>
        {
            _ = HandleEncoderFailureAsync(reason);
        };

        _voiceHandler.OnCallEstablished += peer =>
        {
            if (_logicalCalls.TryGetValue(peer.Id, out var call))
                _logicalCalls.TryUpdate(peer.Id, call with { reconnecting = false, peerName = peer.Name }, call);
            WebUiServer.Instance?.Notifications?.StopOutgoingTone();
            WebUiServer.ClearPeerPetitions(peer.Id);
            CallSignals.Enqueue((peer.Id.ToString(), "call-established"));
            WebUiServer.LogEvent($"[VOICE] Call established with {peer.Name}");
            _hub.Broadcast("voice_signal", new global::QuicNet.Serialization.VoiceApiModuleMessage5(peer.Id.ToString(), "call-established"));
            BroadcastVoiceState();
            WebUiServer.BroadcastStatusUpdate();
        };

        _voiceHandler.OnCallEnded += peer =>
        {
            CancelPortalStart(peer.Id);
            _ = NativeVideoRuntime.Instance.StopAsync(peer.Id.ToString());
            if (_voiceHandler.PlatformScreenProfile != null && (VoiceCallHandler.ActiveCalls.IsEmpty || _platformTarget == peer.Id))
                _ = StopPlatformCaptureAsync(Interlocked.Read(ref _platformGeneration));
            if (!VoiceCallHandler.IsLocalScreenSharing)
                _hub.Broadcast("screen_share_stopped", new global::QuicNet.Serialization.VoiceApiModuleMessage3("local", "You"));
            string peerId = peer.Id.ToString();
            CallSignals.Enqueue((peerId, "call-ended"));
            WebUiServer.LogEvent($"[VOICE] Call ended with {peer.Name}");
            _hub.Broadcast("voice_signal", new global::QuicNet.Serialization.VoiceApiModuleMessage5(peerId, "call-ended"));
            BroadcastVoiceState();
            WebUiServer.BroadcastStatusUpdate();
        };

        _voiceHandler.AudioService.OnLocalAudioLevel += level =>
        {
            long now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_lastLocalMeterTick, now).TotalMilliseconds >= 75)
            {
                _lastLocalMeterTick = now;
                _hub.BroadcastMetric("voice_vad", "local", new global::QuicNet.Serialization.VoiceApiModuleMessage6(true, level, level > 0.08f));
            }
        };

        _voiceHandler.AudioService.OnPeerAudioLevel += (peerId, level) =>
        {
            long now = Stopwatch.GetTimestamp();
            long last = _lastPeerMeterTicks.TryGetValue(peerId, out var tick) ? tick : 0;
            if (last == 0 || Stopwatch.GetElapsedTime(last, now).TotalMilliseconds >= 75)
            {
                _lastPeerMeterTicks[peerId] = now;
                _hub.BroadcastMetric("voice_vad", peerId.ToString(),
                    new global::QuicNet.Serialization.VoiceApiModuleMessage7(false, peerId.ToString(), level, level > 0.08f));
            }
        };

        _voiceHandler.OnScreenShareStarted += (peer, width, height, codecId, fps) =>
        {
            var kind = VoiceCallHandler.ActiveCalls.TryGetValue(peer.Id, out var session) ? session.RemoteVideoKind : "screen";
            WebUiServer.Instance?.Notifications?.Publish("screen", peer.Name ?? "Vídeo", kind == "camera" ? "Ha activado su cámara." : "Ha empezado a compartir su pantalla.", "/call.html", Convert.ToHexString(peer.CertHash));
            WebUiServer.LogEvent($"[VOICE] {peer.Name} started {kind} video ({width}x{height}, codec: {codecId}, {fps} fps)");
            _hub.Broadcast("screen_share_started", new global::QuicNet.Serialization.VoiceApiModuleMessage8(peer.Id.ToString(), peer.Name, width, height, codecId, fps, kind));
        };

        _voiceHandler.OnScreenShareStopped += peer =>
        {
            _ = NativeVideoRuntime.Instance.StopAsync(peer.Id.ToString());
            WebUiServer.LogEvent($"[VOICE] {peer.Name} stopped screen sharing");
            _hub.Broadcast("screen_share_stopped", new global::QuicNet.Serialization.VoiceApiModuleMessage3(peer.Id.ToString(), peer.Name));
        };
        _voiceHandler.OnScreenShareRequested += (peer, forControl) =>
        {
            WebUiServer.LogEvent($"[VOICE] {peer.Name} requested local screen sharing.");
            _hub.Broadcast("screen_share_request", new global::QuicNet.Serialization.VoiceApiModuleMessage3(peer.Id.ToString(), peer.Name) { forControl = forControl });
        };
        _voiceHandler.OnScreenShareRequestDenied += peer =>
            _hub.Broadcast("screen_share_request_denied", new global::QuicNet.Serialization.VoiceApiModuleMessage3(peer.Id.ToString(), peer.Name));

        _voiceHandler.OnScreenFrameReceivedAsync += (peer, codecId, frameData) =>
        {
            NativeVideoRuntime.Instance.Enqueue(peer.Id, codecId, frameData);
            return Task.CompletedTask;
        };

        _voiceHandler.OnScreenAudioReceived += (peer, audioData) =>
        {
            // Binary screen audio chunk forwarding directly to UI clients: Tag 0x04, PeerId, AudioData
            _hub.BroadcastBinaryScreenAudio(peer.Id, audioData);
        };

        _voiceHandler.OnScreenCodecCapabilitiesReceived += (peer, encoderCodecMask, decoderCodecMask) =>
        {
            _hub.Broadcast("screen_codec_capabilities", new global::QuicNet.Serialization.VoiceApiModuleMessage9(peer.Id.ToString(), peer.Name, encoderCodecMask, decoderCodecMask) { decoderHardwarePreferenceMask = VoiceCallHandler.ActiveCalls.TryGetValue(peer.Id, out var session) ? session.RemoteScreenDecoderHardwarePreferenceMask : null, capabilitiesReceived = session?.RemoteScreenCapabilitiesReceived == true });
            BroadcastVoiceState();
        };
    }

    public void Dispose()
    {
        _voiceHandler.SessionStateChanged -= UpdateLogicalCall;
        NativeVideoRuntime.Instance.CapabilitiesChanged -= BroadcastNativeCapabilities;
        NativeVideoRuntime.Instance.StateChanged -= BroadcastNativeVideoState;
        NativeVideoRuntime.Instance.KeyFrameNeeded -= RequestNativeVideoKeyFrame;
        _voiceHandler.OnScreenReception -= BroadcastScreenReception;
    }

    private void BroadcastNativeCapabilities(NativeVideoCapabilities capabilities)
    {
        _ = _voiceHandler.PublishNativeVideoCapabilitiesAsync();
        _hub.Broadcast("native_video_capabilities", capabilities);
    }

    private void BroadcastNativeVideoState(NativeVideoState state)
    {
        _hub.BroadcastMetric("native_video_state", state.peerId, state);
        _ = _voiceHandler.ReportScreenReceptionAsync(state);
    }

    private void BroadcastScreenReception(ScreenReceptionStatus status) =>
        _hub.BroadcastMetric("screen_reception", status.peerId, status);

    private void UpdateLogicalCall(global::QuicPunch.SessionStateChange change)
    {
        if (change.ProtocolId != _voiceHandler.ProtocolId) return;
        if (change.State == global::QuicPunch.SessionState.Connected)
        {
            _logicalCalls[change.PeerId] = new(change.PeerId.ToString(), change.SessionId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), false);
            return;
        }
        if (!_logicalCalls.TryGetValue(change.PeerId, out var call) || call.sessionId != change.SessionId) return;
        if (change.State == global::QuicPunch.SessionState.Closed)
        {
            if (_logicalCalls.TryRemove(new KeyValuePair<Guid, LogicalVoiceCall>(change.PeerId, call))) BroadcastVoiceState();
        }
        else if (change.State == global::QuicPunch.SessionState.Reconnecting &&
            !call.reconnecting && _logicalCalls.TryUpdate(change.PeerId, call with { reconnecting = true }, call))
        {
            BroadcastVoiceState();
        }
    }

    private void RequestNativeVideoKeyFrame(Guid peer)
    {
        if (peer == Guid.Empty) _voiceHandler.RequestLocalVideoKeyFrame();
        else _ = _voiceHandler.RequestRemoteVideoKeyFrameAsync(peer);
    }

    private void BroadcastVoiceState()
    {
        var audio = _voiceHandler.AudioService;
        var activeCalls = VoiceCallHandler.ActiveCalls.Values.Select(c => new global::QuicNet.Serialization.VoiceApiModuleMessage10(c.Peer.Id.ToString(), c.Peer.Name ?? "Peer", audio.GetPeerVolume(c.Peer.Id), audio.GetPeerMuted(c.Peer.Id), c.IsOutboundMuted, c.IsScreenShareAllowed, c.RemoteScreenEncoderCodecMask, c.RemoteScreenDecoderCodecMask) { startedAtUnixMs = new DateTimeOffset(c.StartedAtUtc).ToUnixTimeMilliseconds(), screenDecoderHardwarePreferenceMask = c.RemoteScreenDecoderHardwarePreferenceMask, screenCapabilitiesReceived = c.RemoteScreenCapabilitiesReceived }).ToList();

        var profile = _voiceHandler.ScreenEncoder.Profile ?? _voiceHandler.PlatformScreenProfile;
        _hub.Broadcast("voice_state", new global::QuicNet.Serialization.VoiceApiModuleMessage11(audio.IsMuted, audio.IsDeafened, audio.MasterVolume, audio.IsTestLoopback, audio.CurrentInputDeviceId ?? "default", audio.CurrentOutputDeviceId ?? "default", audio.BackendName, audio.IsCaptureRunning && audio.CaptureError == null, audio.IsPlaybackRunning && audio.PlaybackError == null, audio.CaptureError, audio.PlaybackError, _voiceHandler.AudioService.Bitrate, _voiceHandler.RequestedBitrate, VoiceCallHandler.IsLocalScreenSharing, profile != null, VoiceCallHandler.LocalScreenTargetPeerId, profile, NativeScreenSettings, activeCalls) { logicalCalls = _logicalCalls.Values.ToArray() });
    }

    private ScreenEncoderOptions? NativeScreenSettings => _voiceHandler.PlatformScreenProfile != null ? _platformOptions : _voiceHandler.NativeScreenSettings;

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

    private async Task PlatformStoppedAsync(string? reason, long generation)
    {
        try
        {
            if (generation != Interlocked.Read(ref _platformGeneration)) return;
            _voiceHandler.PlatformScreenProfile = null;
            _platformOptions = null;
            _platformTarget = null;
            await NativeVideoRuntime.Instance.StopAsync("local").ConfigureAwait(false);
            if (generation != Interlocked.Read(ref _platformGeneration)) return;
            await VoiceCallHandler.StopScreenShareAsync().ConfigureAwait(false);
            if (generation != Interlocked.Read(ref _platformGeneration)) return;
            _hub.Broadcast("screen_share_stopped", new global::QuicNet.Serialization.VoiceApiModuleMessage3("local", "Tú"));
            if (reason != null) _hub.Broadcast("screen_encoder_failed", new global::QuicNet.Serialization.VoiceApiModuleMessage12(reason));
            BroadcastVoiceState();
        }
        catch (Exception ex) { WebUiServer.LogEvent($"[SCREEN] {ex}"); }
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

    private async Task StartRemotePlatformScreenAsync(PeerInfo peer, bool forControl, CancellationToken ct)
    {
        var capture = WebUiServer.Instance?.PlatformScreenCapture ?? throw new NotSupportedException("La captura del dispositivo no está disponible.");
        if (forControl && capture is not IPlatformRemoteInput { RemoteInputEnabled: true })
            throw new NotSupportedException("El contacto debe activar el servicio de accesibilidad de QuicNet para permitir el control remoto.");
        var session = VoiceCallHandler.ActiveCalls[peer.Id];
        uint receiverMask = session.RemoteScreenDecoderCodecMask;
        var codec = capture.Encoders().FirstOrDefault(e => e.Available &&
            (receiverMask == 0 || (receiverMask & (1u << ScreenEncoderOptions.CodecIdFor(e.Codec))) != 0))?.Codec;
        if (codec == null) throw new NotSupportedException("No hay un códec de pantalla compatible entre ambos dispositivos.");
        WebUiServer.Instance?.Notifications?.Publish("screen", "Solicitud de pantalla",
            $"Abre QuicNet y autoriza la captura de pantalla solicitada por {peer.Name ?? "el otro dispositivo"}.",
            "/call.html", Convert.ToHexString(peer.CertHash));
        _hub.Broadcast("screen_platform_consent", new global::QuicNet.Serialization.VoiceApiModuleMessage3(peer.Id.ToString(), peer.Name));
        await StartPlatformCaptureAsync(capture, new()
        {
            Codec = codec, Fps = 30, TargetPeerId = peer.Id, Source = forControl ? "remote-desktop" : "desktop"
        }, peer, ct).ConfigureAwait(false);
    }

    private async Task<NativeScreenProfile> StartPlatformCaptureAsync(IPlatformScreenCapture capture, ScreenEncoderOptions options,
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
                    _voiceHandler.HasScreenPermission(owner, "screen-share-request"));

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
            }, reason => { _ = PlatformStoppedAsync(reason, generation); }, async () =>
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

    public async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp)
    {
        var audio = _voiceHandler.AudioService;

        if (path is "/api/voice/virtual-devices" or "/api/voice/virtual-devices/support" or "/api/voice/virtual-devices/install")
        {
            if (!req.IsLocal)
            {
                await WebUiContext.WriteJsonAsync(resp, new VoiceApiModuleMessage21("Gestiona los dispositivos desde la aplicación local."), 403);
                return true;
            }
            if (path.EndsWith("/install", StringComparison.Ordinal))
            {
                if (req.HttpMethod != "POST") return false;
                using var doc = await WebUiContext.ReadJsonAsync(req, path);
                var json = doc.RootElement;
                if (json.ValueKind != JsonValueKind.Object ||
                    !json.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind != JsonValueKind.True ||
                    !json.TryGetProperty("component", out var component) || component.ValueKind != JsonValueKind.String ||
                    component.GetString() is not ("obs" or "ffmpeg" or "vbcable"))
                    throw new InvalidDataException("Confirma el componente que quieres instalar.");
                var result = await WindowsVirtualDeviceInstaller.InstallAsync(component.GetString()!,
                    WebUiServer.Instance?.Lifetime ?? CancellationToken.None).ConfigureAwait(false);
                await WebUiContext.WriteJsonAsync(resp, result);
                return true;
            }
            if (path.EndsWith("/support", StringComparison.Ordinal))
            {
                if (req.HttpMethod != "GET") return false;
                var support = WindowsVirtualDevices.Support();
                if (WebUiServer.Instance?.IsTemporary == true)
                    support = support with { cameraInstall = null, microphoneInstall = null };
                await WebUiContext.WriteJsonAsync(resp, support);
                return true;
            }
            var devices = _voiceHandler.VirtualDevices;
            if (req.HttpMethod == "POST")
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path);
                var json = doc.RootElement;
                try
                {
                    switch (json.GetProperty("action").GetString())
                    {
                        case "request":
                            devices.Request(WebUiContext.ParseGuid(json, "peerId"), json.GetProperty("camera").GetBoolean(),
                                json.GetProperty("microphone").GetBoolean());
                            break;
                        case "accept" or "deny" or "stop":
                            devices.Respond(WebUiContext.ParseGuid(json, "id"), json.GetProperty("action").GetString()!);
                            break;
                        default: throw new InvalidDataException("Acción de dispositivo desconocida.");
                    }
                }
                catch (ArgumentException error) { throw new InvalidDataException(error.Message, error); }
                catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException)
                {
                    throw new InvalidDataException("Solicitud de dispositivos inválida.", error);
                }
            }
            else if (req.HttpMethod != "GET") return false;
            await WebUiContext.WriteJsonAsync(resp, devices.Status);
            return true;
        }

        if (path == "/api/voice/remote-input/accessibility" && req.HttpMethod == "POST")
        {
            if (WebUiServer.Instance?.PlatformScreenCapture is not IPlatformRemoteInput platform || !platform.OpenRemoteInputSettings())
                throw new ArgumentException("Abre QuicNet en Android para configurar la accesibilidad.");
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage20(true)).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/voice/remote-input")
        {
            if (req.HttpMethod == "POST")
            {
                using var doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
                var json = doc.RootElement;
                switch (json.GetProperty("action").GetString())
                {
                    case "request":
                        await _voiceHandler.RequestRemoteInputAsync(WebUiContext.ParseGuid(json, "peerId")).ConfigureAwait(false);
                        break;
                    case "request-with-capture":
                        await _voiceHandler.RequestRemoteInputWithCaptureAsync(WebUiContext.ParseGuid(json, "peerId")).ConfigureAwait(false);
                        break;
                    case "accept":
                    case "decline":
                        await _voiceHandler.RespondRemoteInputAsync(WebUiContext.ParseGuid(json, "id"),
                            json.GetProperty("action").GetString() == "accept",
                            json.TryGetProperty("confirmed", out var confirmed) && confirmed.ValueKind == JsonValueKind.True,
                            json.TryGetProperty("clipboard", out var clipboard) && clipboard.ValueKind == JsonValueKind.True).ConfigureAwait(false);
                        break;
                    case "stop":
                        _voiceHandler.StopRemoteInput(WebUiContext.ParseGuid(json, "id"));
                        break;
                    case "renew":
                        await _voiceHandler.ForwardRemoteInputAsync(WebUiContext.ParseGuid(json, "id"), null).ConfigureAwait(false);
                        break;
                    case "input":
                        var inputs = WebUiContext.ReadJsonValue<RemoteDesktopInput[]>(json.GetProperty("inputs"))
                            ?? throw new ArgumentException("Faltan las entradas remotas.");
                        await _voiceHandler.ForwardRemoteInputAsync(WebUiContext.ParseGuid(json, "id"), inputs).ConfigureAwait(false);
                        break;
                    case "clipboard-toggle":
                        await _voiceHandler.SetRemoteClipboardAsync(WebUiContext.ParseGuid(json, "id"),
                            json.GetProperty("enabled").GetBoolean()).ConfigureAwait(false);
                        break;
                    case "clipboard":
                        await _voiceHandler.SendRemoteClipboardAsync(WebUiContext.ParseGuid(json, "id"),
                            json.GetProperty("text").GetString() ?? "").ConfigureAwait(false);
                        break;
                    case "clipboard-send-local":
                        await _voiceHandler.SendLocalClipboardAsync(WebUiContext.ParseGuid(json, "id")).ConfigureAwait(false);
                        break;
                    default: throw new ArgumentException("Acción de control remoto desconocida.");
                }
            }
            else if (req.HttpMethod != "GET") return false;
            await WebUiContext.WriteJsonAsync(resp, _voiceHandler.GetRemoteInputStatus()).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/voice/cameras" && req.HttpMethod == "GET")
        {
            var cameras = WebUiServer.Instance?.PlatformScreenCapture?.Cameras() ?? await FfmpegScreenEncoder.CamerasAsync().ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp,cameras).ConfigureAwait(false);return true;
        }
        if (path == "/api/voice/native-video" && req.HttpMethod == "GET")
        {
            if (req.QueryString["refresh"] == "1") await NativeVideoRuntime.Instance.DetectAsync().ConfigureAwait(false);
            else await NativeVideoRuntime.Instance.EnsureCapabilitiesAsync().ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, new QuicNet.Serialization.NativeVideoSnapshot(NativeVideoRuntime.Instance.Capabilities,
                VoiceCallHandler.ActiveCalls.Values.Select(s => new NativeVideoPeerCapabilities(s.Peer.Id.ToString(), s.Peer.Name,
                    s.NativeVideoCapabilities, s.VerifiedProfiles, s.ScreenReception)).ToArray(),
                NativeVideoRuntime.Instance.States, _voiceHandler.ScreenEncoder.Statistics ?? WebUiServer.Instance?.PlatformScreenCapture?.Statistics,
                VoiceCallHandler.ActiveCalls.Values.Select(s => s.ScreenTransport).ToArray(),
                _voiceHandler.ScreenEncoder.Profile ?? _voiceHandler.PlatformScreenProfile)).ConfigureAwait(false);
            return true;
        }
        if (path == "/api/voice/native-video/playback" && req.HttpMethod == "POST")
        {
            using var doc=await WebUiContext.ReadJsonAsync(req,path).ConfigureAwait(false);
            var options=doc.RootElement.Deserialize(NativeVideoJsonContext.Default.NativePlaybackOptions) ?? throw new ArgumentException("Missing playback options.");
            if (NativeVideoRuntime.Instance.Configure(options)) _ = VoiceCallHandler.BroadcastScreenCodecCapabilitiesAsync();
            await WebUiContext.WriteJsonAsync(resp,new QuicNet.Serialization.VoiceApiModuleMessage20(true)).ConfigureAwait(false);return true;
        }
        if (path == "/api/voice/native-video/layout" && req.HttpMethod == "POST")
        {
            using var doc = await WebUiContext.ReadJsonAsync(req,path).ConfigureAwait(false);
            var layout = doc.RootElement.Deserialize<NativeVideoLayout>(NativeVideoJsonContext.Default.NativeVideoLayout) ?? throw new ArgumentException("Missing layout.");
            if (layout.peerId != "local" && (!Guid.TryParse(layout.peerId,out var videoPeer) || !VoiceCallHandler.ActiveCalls.ContainsKey(videoPeer))) throw new ArgumentException("No active video peer.");
            await NativeVideoRuntime.Instance.LayoutAsync(layout).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp,new QuicNet.Serialization.VoiceApiModuleMessage20(true)).ConfigureAwait(false);return true;
        }

        if (path == "/api/voice/state" && req.HttpMethod == "GET")
        {
            var activeCalls = VoiceCallHandler.ActiveCalls.Values.Select(c => new global::QuicNet.Serialization.VoiceApiModuleMessage13(c.Peer.Id.ToString(), c.Peer.Name ?? "Peer", _voiceHandler.AudioService.GetPeerBufferedAudioMs(c.Peer.Id), audio.GetPeerVolume(c.Peer.Id), audio.GetPeerMuted(c.Peer.Id), c.IsOutboundMuted, c.IsRemoteScreenSharing, c.IsScreenShareAllowed, c.RemoteScreenEncoderCodecMask, c.RemoteScreenDecoderCodecMask) { startedAtUnixMs = new DateTimeOffset(c.StartedAtUtc).ToUnixTimeMilliseconds(), screenDecoderHardwarePreferenceMask = c.RemoteScreenDecoderHardwarePreferenceMask, screenCapabilitiesReceived = c.RemoteScreenCapabilitiesReceived }).ToList();

            var profile = _voiceHandler.ScreenEncoder.Profile ?? _voiceHandler.PlatformScreenProfile;
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage14(audio.IsMuted, audio.IsDeafened, audio.MasterVolume, audio.IsTestLoopback, audio.CurrentInputDeviceId ?? "default", audio.CurrentOutputDeviceId ?? "default", audio.BackendName, audio.IsCaptureRunning && audio.CaptureError == null, audio.IsPlaybackRunning && audio.PlaybackError == null, audio.CaptureError, audio.PlaybackError, _voiceHandler.AudioService.Bitrate, _voiceHandler.RequestedBitrate, VoiceCallHandler.IsLocalScreenSharing, profile != null, VoiceCallHandler.LocalScreenTargetPeerId, profile, NativeScreenSettings, activeCalls) { logicalCalls = _logicalCalls.Values.ToArray() }).ConfigureAwait(false);
            return true;
        }

        if (path == "/api/voice/devices" && req.HttpMethod == "GET")
        {
            var inputs = audio.GetInputDevices().Select(d => new global::QuicNet.Serialization.VoiceApiModuleMessage15(d.Id, d.Name, d.IsDefault)).ToList();
            var outputs = audio.GetOutputDevices().Select(d => new global::QuicNet.Serialization.VoiceApiModuleMessage15(d.Id, d.Name, d.IsDefault)).ToList();

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage16(inputs, outputs, audio.CurrentInputDeviceId ?? "default", audio.CurrentOutputDeviceId ?? "default")).ConfigureAwait(false);
            return true;
        }

        if (path is "/api/voice/ffmpeg/install" or "/api/voice/ffmpeg/choose" && req.HttpMethod == "POST")
        {
            if (!req.IsLocal)
            {
                await WebUiContext.WriteJsonAsync(resp, new FfmpegInstallResult(false, "Abre QuicNet en el equipo local para instalar FFmpeg."), 403).ConfigureAwait(false);
                return true;
            }
            var server = WebUiServer.Instance;
            var token = server?.Lifetime ?? CancellationToken.None;
            FfmpegInstallResult result;
            if (path.EndsWith("/choose", StringComparison.Ordinal))
            {
                if (!LinuxFfmpegPackage.IsSupported || server?.FfmpegExecutablePicker is not { } pick)
                    result = new(false, "Abre la ventana de QuicNet en Linux para elegir el archivo.");
                else if (await pick().ConfigureAwait(false) is { } executable)
                    result = await LinuxFfmpegPackage.SelectAsync(executable, token).ConfigureAwait(false);
                else
                    result = new(true, "No se seleccionó ningún archivo.");
            }
            else
                result = LinuxFfmpegPackage.IsSupported
                    ? await LinuxFfmpegPackage.InstallAsync(token).ConfigureAwait(false)
                    : await FfmpegInstallation.InstallWithWinGetAsync(token).ConfigureAwait(false);
            await WebUiContext.WriteJsonAsync(resp, result).ConfigureAwait(false);
            return true;
        }

        if (path is "/api/voice/media-capabilities" or "/api/voice/screen-share/gpu-codecs" && req.HttpMethod == "GET")
        {
            bool refresh = req.QueryString["refresh"] == "1";
            var lifetime = WebUiServer.Instance?.Lifetime ?? CancellationToken.None;
            var ffmpeg = await FfmpegInstallation.GetStatusAsync(refresh, lifetime).ConfigureAwait(false);
            bool wayland = LinuxScreenPortal.IsWayland;
            string? captureError = wayland ? await LinuxScreenPortal.CheckAsync(refresh, lifetime).ConfigureAwait(false) : null;
            bool portal = wayland && captureError == null;
            if (ffmpeg.platform == "linux")
            {
                bool x11 = !wayland && FfmpegScreenEncoder.CaptureAvailable;
                ffmpeg = ffmpeg with {
                    nativeCaptureSupported = x11 || portal,
                    captureBackend = wayland ? "wayland" : x11 ? "x11" : null,
                    captureError = captureError,
                    canInstallForUser = LinuxFfmpegPackage.IsSupported && (x11 || portal) && ffmpeg.executable != LinuxFfmpegPackage.Executable
                };
            }
            ffmpeg = ffmpeg with
            {
                canInstallForUser = req.IsLocal && ffmpeg.canInstallForUser,
                canChooseExecutable = req.IsLocal && ffmpeg.platform == "linux" && ffmpeg.nativeCaptureSupported &&
                    WebUiServer.Instance?.FfmpegExecutablePicker != null
            };
            var platformCapture = WebUiServer.Instance?.PlatformScreenCapture;
            var nativeEncoders = platformCapture?.Encoders() ?? (ffmpeg.installed
                ? await _voiceHandler.ScreenEncoder.CapabilitiesAsync(lifetime, refresh, portal).ConfigureAwait(false) : []);
            var displays = ScreenCaptureInventory.Displays();
            var encoders = new List<object>
            {
                new global::QuicNet.Serialization.VoiceApiModuleMessage17("h264", "H.264 / AVC", (bool?)null, (int?)null, "4-12 Mbps", "FFmpeg verifica la recepción con vídeo de muestra y anuncia el resultado a los participantes."),
                new global::QuicNet.Serialization.VoiceApiModuleMessage17("hevc", "H.265 / HEVC", (bool?)null, (int?)null, "4-12 Mbps", "FFmpeg verifica la recepción con vídeo de muestra y anuncia el resultado a los participantes."),
                new global::QuicNet.Serialization.VoiceApiModuleMessage17("vp9", "VP9", (bool?)null, (int?)null, "4-12 Mbps", "FFmpeg verifica la recepción con vídeo de muestra y anuncia el resultado a los participantes."),
                new global::QuicNet.Serialization.VoiceApiModuleMessage17("av1", "AV1", (bool?)null, (int?)null, "3-10 Mbps", "FFmpeg verifica la recepción con vídeo de muestra y anuncia el resultado a los participantes.")
            };

            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage18("FFmpeg nativo · GPU / CPU", (platformCapture != null || ffmpeg.nativeCaptureSupported) && nativeEncoders.Any(e => e.Available), nativeEncoders, FfmpegScreenEncoder.Sources(displays), displays, new[] { 15, 24, 30, 60, 90, 120, 144 }, new[] { 360, 480, 720, 1080, 1440, 2160 }, 7680, 4320, audio.BackendName, (bool?)null, (int?)null, 30000000, encoders, ffmpeg)).ConfigureAwait(false);
            return true;
        }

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
            byte[] jpeg;
            try
            {
                jpeg = await FfmpegScreenEncoder.PreviewAsync(source, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ArgumentException)
            {
                await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage21("No se puede previsualizar esta fuente. Restaura la ventana e inténtalo de nuevo."), 409).ConfigureAwait(false);
                return true;
            }
            resp.ContentType = "image/jpeg";
            resp.Headers["Cache-Control"] = "no-store";
            resp.ContentLength64 = jpeg.Length;
            try
            {
                await resp.OutputStream.WriteAsync(jpeg).ConfigureAwait(false);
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

        if (path == "/api/voice/device" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            string type = doc.RootElement.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "" : "";
            string deviceId = doc.RootElement.TryGetProperty("deviceId", out var idEl) ? idEl.GetString() ?? "default" : "default";

            bool open = !VoiceCallHandler.ActiveCalls.IsEmpty || audio.IsTestLoopback;
            bool input = type.Equals("input", StringComparison.OrdinalIgnoreCase);
            if (!input && !type.Equals("output", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Selecciona un tipo de dispositivo de audio válido.");
            string? error = input ? audio.SetInputDevice(deviceId, open) : audio.SetOutputDevice(deviceId, open);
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
            audio.IsTestLoopback = enabled;
            if (enabled && (!audio.IsCaptureRunning || !audio.IsPlaybackRunning))
            {
                audio.Start(audio.CurrentInputDeviceId, audio.CurrentOutputDeviceId);
            }
            else if (!enabled && VoiceCallHandler.ActiveCalls.IsEmpty)
            {
                audio.Stop();
            }

            string? error = enabled ? audio.CaptureError ?? audio.PlaybackError : null;
            if (error != null) { audio.IsTestLoopback = false; if (VoiceCallHandler.ActiveCalls.IsEmpty) audio.Stop(); }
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

        if (path == "/api/voice/codec-settings" && req.HttpMethod == "POST")
        {
            using JsonDocument doc = await WebUiContext.ReadJsonAsync(req, path).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("bitrate", out var brEl))
            {
                if (brEl.ValueKind != JsonValueKind.Number || !brEl.TryGetInt32(out int newBitrate) ||
                    newBitrate is < OpusVoiceCodec.MinimumBitrate or > OpusVoiceCodec.MaximumBitrate)
                {
                    await WebUiContext.WriteJsonAsync(resp,
                        new global::QuicNet.Serialization.VoiceApiModuleMessage31(false, $"Voice bitrate must be between {OpusVoiceCodec.MinimumBitrate} and {OpusVoiceCodec.MaximumBitrate} bps."), 400).ConfigureAwait(false);
                    return true;
                }
                _voiceHandler.RequestedBitrate = newBitrate;
                QuicPunch.QuicPunchLog.Info($"[VOICE] Requested microphone bitrate set to {newBitrate} bps via WebUI.");
            }

            BroadcastVoiceState();
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage32(true, _voiceHandler.AudioService.Bitrate, _voiceHandler.RequestedBitrate)).ConfigureAwait(false);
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
            CancelPortalStart();
            await NativeVideoRuntime.Instance.StopAsync("local").ConfigureAwait(false);
            using var stopBody = await WebUiContext.ReadJsonAsync(req, path, allowEmpty: true).ConfigureAwait(false);
            string? requestId = stopBody.RootElement.ValueKind == JsonValueKind.Object && stopBody.RootElement.TryGetProperty("requestId", out var request) &&
                request.ValueKind == JsonValueKind.String && Guid.TryParse(request.GetString(), out _) ? request.GetString() : null;
            Interlocked.Increment(ref _platformGeneration);
            _voiceHandler.PlatformScreenProfile = null;
            _platformTarget = null;
            if (_voiceHandler.VirtualDevices.Status.session is not { incoming: true, camera: true, phase: "starting" or "active" }
                && WebUiServer.Instance?.PlatformScreenCapture is { } platformCapture) await platformCapture.StopAsync().ConfigureAwait(false);
            await _voiceHandler.ScreenEncoder.StopAsync().ConfigureAwait(false);
            await VoiceCallHandler.StopScreenShareAsync().ConfigureAwait(false);
            BroadcastVoiceState();
            _hub.Broadcast("screen_share_stopped", new global::QuicNet.Serialization.VoiceApiModuleMessage3("local", "You") { requestId = requestId });
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.VoiceApiModuleMessage33(true, false)).ConfigureAwait(false);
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
}
