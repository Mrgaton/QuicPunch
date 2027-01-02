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

internal sealed partial class VoiceApiModule : IDisposable
{
    private readonly VoiceCallHandler _voiceHandler;
    private readonly QuicNet.Settings.AppPreferencesStore? _preferences;
    private readonly SemaphoreSlim _deviceSwitch = new(1, 1);
    private readonly WebUiWebSocketHub _hub;

    private long _testRevision;
    private long _lastLocalMeterTick;
    private long _platformGeneration;
    private readonly SemaphoreSlim _platformStartGate = new(1, 1);
    private Guid? _platformTarget;
    private ScreenEncoderOptions? _platformOptions;
    private PeerInfo? _platformOwner; // Who asked for the capture remotely; null when the user started it.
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
    private readonly VideoNews _videoNews = new();

    public ConcurrentQueue<(string PeerId, string SignalType)> CallSignals { get; } = new();

    public VoiceApiModule(VoiceCallHandler voiceHandler, WebUiWebSocketHub hub, QuicNet.Settings.AppPreferencesStore? preferences = null)
    {
        _voiceHandler = voiceHandler;
        _preferences = preferences;
        if (preferences != null)
        {
            var saved = preferences.Snapshot();
            voiceHandler.RequestedBitrate = saved.VoiceBitrate;
            voiceHandler.AudioService.SetEchoCancellation(saved.EchoCancellation);
            VoiceCallHandler.ScreenAudioBitrate = saved.ScreenAudioBitrate;
            VoiceCallHandler.VoiceRedundancy = saved.VoiceRedundancy;
            VoiceCallHandler.ScreenAudioRedundancy = saved.ScreenAudioRedundancy;
            VoiceCallHandler.VideoRedundancy = saved.VideoRedundancy;
        }
        _hub = hub;
        _voiceHandler.SessionStateChanged += UpdateLogicalCall;
        _hub.ForwardRemoteInput = ForwardRemoteInputAsync;
        _hub.MoveVideoCursor = MoveVideoCursor;
        _voiceHandler.RemoteInputChanged += status => _hub.Broadcast("remote_input_state", status);
        _voiceHandler.VirtualDevices.Changed += status =>
        {
            _hub.Broadcast("virtual_devices", status);
            AnnounceDevices(status.session is { incoming: true } waiting && (waiting.phase == "pending" || waiting.automatic && waiting.phase == "starting") ? waiting.id : null);
            if (status.session is { incoming: true } s && (s.phase == "pending" || s.automatic && s.phase == "starting"))
            {
                string devices = s.camera && s.microphone ? "la cámara y el micrófono" : s.camera ? "la cámara" : "el micrófono";
                WebUiServer.Instance?.Notifications?.Publish("screen", "Dispositivos virtuales",
                    s.automatic
                        ? $"Acceso automático de {s.peerName} a {devices}. Abre QuicNet para iniciar la captura o detenerla."
                        : $"{s.peerName} solicita {devices}. Abre QuicNet para gestionar el acceso.", "/call.html",
                    id: $"devices:{s.id}:{s.phase}", tag: DevicesTag + s.id);
            }
        };
        ConnectShares();
        _voiceHandler.RemoteCursorReceived += item => _hub.Broadcast("remote_input_cursor", item);
        _voiceHandler.RemoteClipboardReceived += item => _hub.Broadcast("remote_input_clipboard", item);
        _voiceHandler.AudioService.OnDeviceStateChanged += BroadcastVoiceState;
        _voiceHandler.SystemAudioCaptureFailed += (shareId, message) => _hub.Broadcast("screen_audio_error", new global::QuicNet.Serialization.VoiceApiModuleMessage21(message) { audioSessionId = shareId });
        _voiceHandler.OnBrowserScreenSettingsRequested += (peerId, requestId, settings) =>
            _hub.Broadcast("screen_settings_request", new global::QuicNet.Serialization.VoiceApiModuleMessage1(peerId, requestId, settings));
        _voiceHandler.OnLocalNativeScreenFrame += (codec, packet) => { NativeVideoRuntime.Instance.Enqueue(Guid.Empty, codec, packet); return Task.CompletedTask; };
        _voiceHandler.GetPlatformScreenCapture = () => WebUiServer.Instance?.PlatformScreenCapture;
        _voiceHandler.StartRemotePlatformScreen = StartRemotePlatformScreenAsync;
        _voiceHandler.ConfigureRemotePlatformScreen = ConfigureRemotePlatformScreenAsync;
        _voiceHandler.GetPlatformScreenOptions = () => _platformOptions;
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
            WebUiServer.ClearPeerPetitions(peer.Id, _voiceHandler.ProtocolId);
            CallSignals.Enqueue((peer.Id.ToString(), "call-established"));
            WebUiServer.LogEvent($"[VOICE] Call established with {peer.Name}");
            _hub.Broadcast("voice_signal", new global::QuicNet.Serialization.VoiceApiModuleMessage5(peer.Id.ToString(), "call-established"));
            BroadcastVoiceState();
            WebUiServer.BroadcastStatusUpdate();
        };

        _voiceHandler.OnCallEnded += peer =>
        {
            CancelPortalStart(peer.Id);
            _videoNews.Stopped(peer.Id);
            _ = NativeVideoRuntime.Instance.StopAsync(peer.Id.ToString());
            if (_voiceHandler.PlatformScreenProfile != null && (VoiceCallHandler.ActiveCalls.IsEmpty || _platformTarget == peer.Id))
                _ = StopPlatformCaptureAsync(Interlocked.Read(ref _platformGeneration));
            if (!VoiceCallHandler.IsLocalScreenSharing)
                _hub.Broadcast("screen_share_stopped", new global::QuicNet.Serialization.VoiceApiModuleMessage3("local", "You"));
            if (_logicalCalls.TryGetValue(peer.Id,out var intent) && intent.reconnecting)
            {
                BroadcastVoiceState();
                return;
            }
            _videoNews.Forget(peer.Id);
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
            if (_videoNews.Started(peer.Id, kind, session?.RequestingVideo == true))
                WebUiServer.Instance?.Notifications?.Publish("screen", peer.Name ?? "Vídeo", kind == "camera" ? "Ha activado su cámara." : "Ha empezado a compartir su pantalla.", "/call.html", Convert.ToHexString(peer.CertHash));
            WebUiServer.LogEvent($"[VOICE] {peer.Name} started {kind} video ({width}x{height}, codec: {codecId}, {fps} fps)");
            _hub.Broadcast("screen_share_started", new global::QuicNet.Serialization.VoiceApiModuleMessage8(peer.Id.ToString(), peer.Name, width, height, codecId, fps, kind, session?.RemoteVideo?.streamId));
        };

        _voiceHandler.OnScreenShareStopped += peer =>
        {
            _videoNews.Stopped(peer.Id);
            _ = NativeVideoRuntime.Instance.StopAsync(peer.Id.ToString());
            WebUiServer.LogEvent($"[VOICE] {peer.Name} stopped screen sharing");
            _hub.Broadcast("screen_share_stopped", new global::QuicNet.Serialization.VoiceApiModuleMessage3(peer.Id.ToString(), peer.Name));
        };
        _voiceHandler.OnUnwatchedVideoChanged += _ => BroadcastVoiceState();
        WithdrawFinishedNotices();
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
        var activeCalls = VoiceCallHandler.ActiveCalls.Values.Select(c => new global::QuicNet.Serialization.VoiceApiModuleMessage10(c.Peer.Id.ToString(), c.Peer.Name ?? "Peer", audio.GetPeerVolume(c.Peer.Id), audio.GetPeerMuted(c.Peer.Id), c.IsOutboundMuted, c.IsScreenShareAllowed, c.RemoteScreenEncoderCodecMask, c.RemoteScreenDecoderCodecMask) { startedAtUnixMs = new DateTimeOffset(c.StartedAtUtc).ToUnixTimeMilliseconds(), screenDecoderHardwarePreferenceMask = c.RemoteScreenDecoderHardwarePreferenceMask, screenCapabilitiesReceived = c.RemoteScreenCapabilitiesReceived, screenAudioSupported = c.SupportsOpusScreenAudio, receiveVideo = c.ReceiveVideo, remoteVideo = c.ReceiveVideo ? c.RemoteVideo : null, unwatchedVideo = c.UnwatchedVideo, network = c.Network }).ToList();

        var profile = _voiceHandler.ScreenEncoder.Profile ?? _voiceHandler.PlatformScreenProfile;
        _hub.Broadcast("voice_state", new global::QuicNet.Serialization.VoiceApiModuleMessage11(audio.IsMuted, audio.IsDeafened, audio.MasterVolume, audio.IsTestLoopback, audio.CurrentInputDeviceId ?? "default", audio.CurrentOutputDeviceId ?? "default", audio.BackendName, audio.IsCaptureRunning && audio.CaptureError == null, audio.IsPlaybackRunning && audio.PlaybackError == null, audio.CaptureError, audio.PlaybackError, _voiceHandler.AudioService.Bitrate, _voiceHandler.RequestedBitrate, VoiceCallHandler.IsLocalScreenSharing, profile != null, VoiceCallHandler.LocalScreenTargetPeerId, profile, NativeScreenSettings, activeCalls) { logicalCalls = _logicalCalls.Values.ToArray() });
        WebUiServer.Instance?.AppPlatform?.CallsChanged();
    }

    private ScreenEncoderOptions? NativeScreenSettings => _voiceHandler.PlatformScreenProfile != null ? _platformOptions : _voiceHandler.NativeScreenSettings;

    public async Task<bool> HandleRequestAsync(string path, HttpListenerRequest req, HttpListenerResponse resp) =>
        await HandleAudioRouteAsync(path, req, resp).ConfigureAwait(false) ||
        await HandleScreenRouteAsync(path, req, resp).ConfigureAwait(false) ||
        await HandleMediaRouteAsync(path, req, resp).ConfigureAwait(false) ||
        await HandleRemoteInputRouteAsync(path, req, resp).ConfigureAwait(false) ||
        await HandleSharesRouteAsync(path, req, resp).ConfigureAwait(false) ||
        await HandleVirtualDevicesRouteAsync(path, req, resp).ConfigureAwait(false);
}
