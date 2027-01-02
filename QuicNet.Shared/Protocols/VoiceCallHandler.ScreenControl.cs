using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Permissions;

namespace QuicNet.Protocols;

internal sealed record ScreenTransmissionSettings(string Codec = "h264", int Width = 1920, int Height = 1080,
    int Fps = 60, int Bitrate = 12_000_000, string Encoder = "auto", string Preset = "balanced",
    string RateControl = "cbr", int Quality = 23, int KeyFrameIntervalMs = 1000, int BufferMs = 50,
    string? Source = null, string? EncoderPreset = null, bool AutomaticFps = false);
internal sealed record ScreenControlRequest(Guid RequestId, string Action, long Revision = 0, ScreenTransmissionSettings? Settings = null);
/// <param name="MaxFps">What this person can follow: the rate of their screen, or less when they have fallen behind. Null if unknown.</param>
internal sealed record ScreenControlReceiver(string Name, bool IsRequester, uint? HardwareMask, uint? SoftwareMask, int? MaxFps = null);
internal sealed record ScreenControlCapabilities(int Version, long Revision, string Backend, bool Sharing,
    bool CanStart, bool CanConfigure, string[] Codecs, string[] Encoders, int[] Heights, int[] FrameRates,
    int MinBitrate, int MaxBitrate, ScreenTransmissionSettings Current, string[] Presets, string[] RateControls,
    int MinQuality, int MaxQuality, int MinKeyFrameIntervalMs, int MaxKeyFrameIntervalMs, int MinBufferMs, int MaxBufferMs,
    ScreenControlReceiver[]? Receivers = null, bool AdministersScreen = false,
    ScreenCaptureSource[]? Displays = null, int? HeightLimit = null, string? ControlIssue = null,
    string? VirtualScreen = null, Dictionary<string, string[]>? EncoderPresets = null,
    Dictionary<string, double>? EncoderPixelRates = null);
internal sealed record ScreenControlReply(Guid RequestId, bool Success, string Code, string? Error = null,
    ScreenControlCapabilities? Capabilities = null);

internal sealed partial class VoiceCallHandler
{
    // A capture that starts takes a few seconds, fallbacks included. The person waiting must get an answer either way.
    private static readonly TimeSpan NativeCaptureBudget = TimeSpan.FromSeconds(40);
    private const string DesktopLockedMessage = "El equipo está bloqueado o esperando una confirmación de Windows. Desbloquéalo para ver su pantalla o activa en él «Iniciar con permisos adicionales».";
    private static readonly JsonSerializerOptions ScreenControlJson = new() { PropertyNameCaseInsensitive = true };
    private readonly ConcurrentDictionary<(Guid Peer, Guid Request), TaskCompletionSource<ScreenControlReply>> _screenReplies = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<bool>> _browserUpdates = new();
    private readonly SemaphoreSlim _screenChangeGate = new(1, 1);
    private readonly SemaphoreSlim _screenControlSlots = new(4, 4);
    private readonly SemaphoreSlim _screenBusySlots = new(8, 8);
    // Nobody is asked before answering what can be done. The person waiting for a dialog must not wait for a consent either.
    private static readonly TimeSpan ScreenCapabilitiesTimeout = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<Guid, DateTime> _screenConsentRequests = new();
    private readonly CancellationTokenSource _screenControlLifetime = new();
    private readonly object _screenSettingsLock = new();
    private ScreenEncoderOptions? _nativeScreenOptions;
    private ScreenTransmissionSettings _browserScreenSettings = new();
    private string[] _browserScreenCodecs = [];
    private DateTime _browserScreenReportedAt;
    private long _screenSettingsRevision = 1;
    private PeerInfo? _remoteCaptureOwner;
    private int _remoteCaptureRevocationQueued;
    public event Action<Guid, Guid, ScreenTransmissionSettings>? OnBrowserScreenSettingsRequested;
    public event Action? OnLocalScreenControlChanged;
    public event Func<byte, byte[], Task>? OnLocalNativeScreenFrame;
    internal Func<IPlatformScreenCapture?>? GetPlatformScreenCapture { get; set; }
    private NativeScreenProfile? _platformScreenProfile;
    internal NativeScreenProfile? PlatformScreenProfile
    {
        get => Volatile.Read(ref _platformScreenProfile);
        set { Volatile.Write(ref _platformScreenProfile, value); lock (_screenSettingsLock) _screenSettingsRevision++; }
    }
    internal bool TryUpdatePlatformScreenProfile(NativeScreenProfile previous, NativeScreenProfile next) =>
        ReferenceEquals(Interlocked.CompareExchange(ref _platformScreenProfile, next, previous), previous);
    public ScreenEncoderOptions? NativeScreenSettings { get { lock (_screenSettingsLock) return _nativeScreenOptions; } }

    internal bool Allows(PeerInfo peer, string capability) => _qcc.Allows(peer, capability);

    public void ReportBrowserScreenSettings(ScreenTransmissionSettings settings, string[] codecs)
    {
        ValidateScreenSettings(settings);
        lock (_screenSettingsLock)
        {
            var supported = codecs.Where(c => c is "h264" or "hevc" or "vp9" or "av1").Distinct().Order().ToArray();
            if (_browserScreenSettings != settings || !_browserScreenCodecs.SequenceEqual(supported)) _screenSettingsRevision++;
            _browserScreenSettings = settings;
            _browserScreenCodecs = supported;
            _browserScreenReportedAt = DateTime.UtcNow;
        }
    }

    internal static void ValidateScreenSettings(ScreenTransmissionSettings settings)
    {
        if (settings.Codec is not ("h264" or "hevc" or "vp9" or "av1") ||
            settings.Width is < 128 or > 7680 || settings.Height is < 128 or > 4320 ||
            settings.Width % 2 != 0 || settings.Height % 2 != 0 || settings.Fps is < 5 or > 144 ||
            settings.Bitrate is < 500_000 or > 100_000_000 || settings.Quality is < 0 or > 51 ||
            !ScreenEncoderOptions.ValidKeyFrameInterval(settings.KeyFrameIntervalMs) || settings.BufferMs is < 16 or > 250 ||
            settings.Preset is not ("speed" or "balanced" or "quality") || !ScreenEncoderOptions.RateControls.Contains(settings.RateControl))
            throw new ArgumentException("Invalid screen transmission settings.");
        if (settings.EncoderPreset is { Length: > 0 } preset && !ScreenEncoderOptions.PresetsFor(settings.Encoder).Contains(preset))
            throw new ArgumentException("Preset is not supported by the selected encoder.");
    }

    public bool CompleteBrowserScreenUpdate(Guid requestId, bool success) =>
        _browserUpdates.TryGetValue(requestId, out var completion) && completion.TrySetResult(success);

    public async Task<ScreenControlReply> RequestScreenControlAsync(Guid peerId, string action,
        long revision = 0, ScreenTransmissionSettings? settings = null, CancellationToken ct = default)
    {
        if (!ActiveCalls.TryGetValue(peerId, out var session)) throw new InvalidOperationException("No active call with this peer.");
        if (action is not ("capabilities" or "start" or "start-control" or "configure" or InstallVirtualScreenAction)) throw new ArgumentException("Unknown screen action.");
        if (session.RemoteScreenControlVersion == 0)
        {
            if (action != "start" || settings != null) throw new InvalidOperationException("Actualiza la aplicación del emisor para modificar su transmisión.");
            await session.SendFrameAsync(FrameTypeScreenShareRequest, ct: ct).ConfigureAwait(false);
            return new(Guid.NewGuid(), true, "Requested");
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.CancellationToken, _screenControlLifetime.Token);
        linked.CancelAfter(IsScreenStartAction(action) ? global::QuicPunch.QuicPunch.SessionConsentTimeout + TimeSpan.FromSeconds(10)
            : action == "capabilities" ? ScreenCapabilitiesTimeout : TimeSpan.FromSeconds(70));
        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource<ScreenControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _screenReplies[(peerId, id)] = completion;
        bool video = IsScreenStartAction(action) || action == "configure", answered = false;
        if (video) session.BeginVideoRequest();
        try
        {
            await session.SendFrameAsync(FrameTypeScreenControlRequest,
                JsonSerializer.SerializeToUtf8Bytes(new ScreenControlRequest(id, action, revision, settings), QuicNet.Serialization.SharedJson.Options), linked.Token).ConfigureAwait(false);
            var reply = await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            answered = reply.Success;
            return reply;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !session.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("El peer no respondió al control de pantalla; puede necesitar actualizar su aplicación.");
        }
        finally
        {
            _screenReplies.TryRemove((peerId, id), out _);
            if (video) session.EndVideoRequest(answered);
        }
    }

    private void ReceiveScreenControlReply(PeerInfo peer, byte[] payload)
    {
        if (payload.Length > 16_384) return;
        try
        {
            var reply = JsonSerializer.Deserialize<ScreenControlReply>(payload, QuicNet.Serialization.SharedJson.WithOptions(ScreenControlJson));
            if (reply != null && _screenReplies.TryGetValue((peer.Id, reply.RequestId), out var completion)) completion.TrySetResult(reply);
        }
        catch (JsonException) { }
    }

    private async Task ProcessScreenControlFrameAsync(VoiceCallSession session, byte[] payload)
    {
        if (!await _screenControlSlots.WaitAsync(0).ConfigureAwait(false))
        {
            await RefuseScreenControlAsync(session, payload).ConfigureAwait(false);
            return;
        }
        try
        {
            if (payload.Length > 16_384) return;
            var request = JsonSerializer.Deserialize<ScreenControlRequest>(payload, QuicNet.Serialization.SharedJson.WithOptions(ScreenControlJson));
            if (request == null || request.RequestId == Guid.Empty) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.CancellationToken, _screenControlLifetime.Token);
            timeout.CancelAfter(IsScreenStartAction(request.Action) ? global::QuicPunch.QuicPunch.SessionConsentTimeout + TimeSpan.FromSeconds(5)
                : request.Action == "capabilities" ? ScreenCapabilitiesTimeout : TimeSpan.FromSeconds(65));
            var reply = await ProcessScreenControlRequestAsync(session.Peer, request, timeout.Token).ConfigureAwait(false);
            await session.SendFrameAsync(FrameTypeScreenControlReply, JsonSerializer.SerializeToUtf8Bytes(reply, QuicNet.Serialization.SharedJson.Options), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { QuicPunchLog.Info($"[SCREEN CONTROL] {ex.Message}"); }
        finally { _screenControlSlots.Release(); }
    }

    // Without an answer the other side waits until its own timeout. Past these few replies, requests are dropped.
    private async Task RefuseScreenControlAsync(VoiceCallSession session, byte[] payload)
    {
        if (payload.Length > 16_384 || !await _screenBusySlots.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var request = JsonSerializer.Deserialize<ScreenControlRequest>(payload, QuicNet.Serialization.SharedJson.WithOptions(ScreenControlJson));
            if (request == null || request.RequestId == Guid.Empty) return;
            var reply = new ScreenControlReply(request.RequestId, false, "Busy", "El otro dispositivo está atendiendo otras peticiones. Vuelve a intentarlo.");
            await session.SendFrameAsync(FrameTypeScreenControlReply, JsonSerializer.SerializeToUtf8Bytes(reply, QuicNet.Serialization.SharedJson.Options)).ConfigureAwait(false);
        }
        catch (Exception ex) { QuicPunchLog.Info($"[SCREEN CONTROL] {ex.Message}"); }
        finally { _screenBusySlots.Release(); }
    }

    private async Task ProcessLegacyScreenRequestAsync(VoiceCallSession session)
    {
        try
        {
            var reply = await ProcessScreenControlRequestAsync(session.Peer,
                new(Guid.NewGuid(), "start"), session.CancellationToken).ConfigureAwait(false);
            if (!reply.Success && reply.Code != "ConsentRequired") await session.SendFrameAsync(FrameTypeScreenShareRequestDenied).ConfigureAwait(false);
        }
        catch (Exception ex) { QuicPunchLog.Info($"[SCREEN CONTROL] {ex.Message}"); }
    }

    private static bool IsScreenStartAction(string action) => action is "start" or "start-control";

    internal async Task<ScreenControlReply> ProcessScreenControlRequestAsync(PeerInfo peer, ScreenControlRequest request, CancellationToken ct)
    {
        ScreenControlReply Denied(string code, string message) => new(request.RequestId, false, code, message);
        if (!_qcc.IsTrustedPeer(peer)) return Denied("Denied", "Peer is not trusted.");
        if (!ActiveCalls.TryGetValue(peer.Id, out var session)) return Denied("Denied", "The call has ended.");
        if (request.Action == "capabilities")
            return new(request.RequestId, true, "Completed", Capabilities: await GetScreenControlCapabilitiesAsync(peer, ct).ConfigureAwait(false));
        if (request.Action == InstallVirtualScreenAction) return RequestVirtualScreen(peer, session, request);
        bool start = IsScreenStartAction(request.Action);
        bool forControl = request.Action == "start-control";
        if (!start && request.Action != "configure") return Denied("Unsupported", "Unknown screen action.");
        if (start && !session.IsScreenShareAllowed)
            return Denied("Denied", "El emisor ha desactivado el vídeo para esta llamada.");
        if (start && (_qcc.Permission(peer, PermissionCatalog.ScreenView).Denied || forControl && _qcc.Permission(peer, PermissionCatalog.Input).Denied))
            return Denied("Denied", forControl ? "El contacto no permite que controles su equipo." : "El contacto no permite que le pidas su pantalla.");
        if (start && !Allows(peer, PermissionCatalog.ScreenView))
        {
            var now = DateTime.UtcNow;
            if (!_screenConsentRequests.TryGetValue(peer.Id, out var last) || now - last > TimeSpan.FromSeconds(10))
            {
                _screenConsentRequests[peer.Id] = now;
                OnScreenShareRequested?.Invoke(peer, forControl);
            }
            return Denied("ConsentRequired", forControl
                ? "Cuando el contacto comparta una pantalla compatible, vuelve a solicitar el control desde el visor."
                : "La otra persona debe aceptar compartir su pantalla.");
        }
        if (request.Action == "configure" && !Allows(peer, PermissionCatalog.ScreenConfigure))
            return Denied("Denied", "No tienes permiso para cambiar esta transmisión.");
        if (!await _screenChangeGate.WaitAsync(0, ct).ConfigureAwait(false)) return Denied("Busy", "Hay otro cambio de transmisión en curso.");
        try
        {
            using var capture = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (start)
            {
                await DisplayWake.WakeAsync(ct).ConfigureAwait(false);
                // Only Windows: a phone or a Wayland desktop waits here for a person to accept.
                if (OperatingSystem.IsWindows()) capture.CancelAfter(NativeCaptureBudget);
            }
            if (start && request.Settings is { } initial)
            {
                if (IsLocalScreenSharing || !Allows(peer, PermissionCatalog.ScreenConfigure))
                    return Denied("Conflict", "La captura o los permisos han cambiado. Vuelve a solicitar la pantalla.");
                var caps = await GetScreenControlCapabilitiesAsync(peer, ct).ConfigureAwait(false);
                if (request.Revision != caps.Revision || initial.Source == null || !OfferedProfile(caps, initial))
                    return Denied("Conflict", "La pantalla o el perfil ya no están disponibles.");
                if (!Allows(peer, PermissionCatalog.ScreenView) || !Allows(peer, PermissionCatalog.ScreenConfigure) || !session.IsScreenShareAllowed)
                    return Denied("Denied", "Ya no tienes permiso para solicitar esta pantalla.");
                if (forControl && !ScreenShape.IsVirtual(initial.Source) && WindowsRemoteInput.CaptureArea(initial.Source) == null && X11RemoteInput.CaptureArea(initial.Source) == null)
                    return Denied("Unsupported", "La pantalla seleccionada no admite control remoto.");
                if (caps.Backend == "platform")
                {
                    if (StartRemotePlatformScreen == null) return Denied("Unsupported", "La captura del dispositivo no está disponible.");
                    await StartRemotePlatformScreen(peer, forControl, initial, ct).ConfigureAwait(false);
                }
                else await StartNativeScreenCoreAsync(WithProfile(new() { TargetPeerId = peer.Id }, initial), peer, capture.Token).ConfigureAwait(false);
            }
            else if (start && IsLocalScreenSharing)
            {
                if (LocalVideoKind != "screen") return Denied("Busy", "El otro dispositivo tiene la cámara activa.");
                if (!CanReceiveLocalScreen(session)) return Denied("Denied", "La captura actual está dirigida a otro destinatario.");
                await NotifySessionScreenShareStartAsync(session).ConfigureAwait(false);
            }
            else if (start)
            {
                if (GetPlatformScreenCapture?.Invoke() != null && StartRemotePlatformScreen is { } startPlatform)
                {
                    await startPlatform(peer, forControl, null, ct).ConfigureAwait(false);
                    return new(request.RequestId, true, "Completed");
                }
                if (!FfmpegScreenEncoder.CaptureAvailable)
                {
                    if (forControl && !LinuxRemoteInput.WaylandSupported)
                        return Denied("Unsupported", "El contacto necesita una captura nativa compatible con el control remoto.");
                    OnScreenShareRequested?.Invoke(peer, forControl);
                    return Denied("ConsentRequired", forControl
                        ? "Cuando el contacto comparta una pantalla compatible, vuelve a solicitar el control desde el visor."
                        : "El otro dispositivo debe elegir la pantalla que quiere compartir.");
                }
                if (!Allows(peer, PermissionCatalog.ScreenView)) return Denied("Denied", "Permission revoked.");
                string source = DefaultScreenSource(ScreenCaptureInventory.Displays());
                if (forControl && WindowsRemoteInput.CaptureArea(source) == null && X11RemoteInput.CaptureArea(source) == null)
                    return Denied("Unsupported", "El contacto necesita un escritorio compatible con el control remoto.");
                var codecs = AutomaticScreenCodecs(await ScreenEncoder.CapabilitiesAsync(capture.Token).ConfigureAwait(false),
                    session.RemoteScreenDecoderCodecMask, session.RemoteScreenDecoderHardwarePreferenceMask);
                if (codecs.Length == 0) return Denied("Unsupported", "No hay un códec de pantalla compatible con el receptor.");
                if (!Allows(peer, PermissionCatalog.ScreenView)) return Denied("Denied", "Permission revoked.");
                for (int i = 0; ; i++)
                {
                    var (codec, bitrate) = codecs[i];
                    try
                    {
                        await StartNativeScreenCoreAsync(new() { Codec = codec, Bitrate = bitrate, Source = source,
                            TargetPeerId = peer.Id }, peer, capture.Token).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex) when (i + 1 < codecs.Length && ex is not (OperationCanceledException or UnauthorizedAccessException))
                    {
                        QuicPunchLog.Info($"[SCREEN CONTROL] {codec} could not start: {ex.Message}");
                    }
                }
            }
            else
            {
                if (!IsLocalScreenSharing || !CanReceiveLocalScreen(session)) return Denied("Denied", "No accessible screen transmission is active.");
                var caps = await GetScreenControlCapabilitiesAsync(peer, ct).ConfigureAwait(false);
                if (request.Revision != caps.Revision) return Denied("Conflict", "Los ajustes han cambiado. Vuelve a consultarlos.");
                var settings = request.Settings ?? throw new ArgumentException("Missing settings.");
                if (!OfferedProfile(caps, settings))
                    return Denied("Unsupported", "El emisor no ofrece estos ajustes.");
                if (settings.Source != null && !Allows(peer, PermissionCatalog.ScreenView))
                    return Denied("Denied", "Ya no tienes permiso para cambiar de pantalla.");
                if (!Allows(peer, PermissionCatalog.ScreenConfigure)) return Denied("Denied", "Permission revoked.");
                if (caps.Backend == "platform")
                {
                    if (GetPlatformScreenOptions?.Invoke() is not { } running || ConfigureRemotePlatformScreen == null)
                        return Denied("Unsupported", "La captura del dispositivo no admite cambios ahora.");
                    await ConfigureRemotePlatformScreen(WithProfile(running, settings), ct).ConfigureAwait(false);
                }
                else if (ScreenEncoder.Profile != null && _nativeScreenOptions != null)
                {
                    var previous = _nativeScreenOptions;
                    KeepControlThroughSwitch(session);
                    await ReplaceNativeScreenAsync(previous, WithProfile(previous, settings), _remoteCaptureOwner, ct).ConfigureAwait(false);
                }
                else
                {
                    if (OnBrowserScreenSettingsRequested == null) return Denied("Unsupported", "La interfaz de captura no está disponible.");
                    var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _browserUpdates[request.RequestId] = completion;
                    try
                    {
                        OnBrowserScreenSettingsRequested.Invoke(peer.Id, request.RequestId, settings);
                        if (!await completion.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false))
                            return Denied("Failed", "El navegador no pudo aplicar el perfil o el receptor no admite el códec.");
                    }
                    finally { _browserUpdates.TryRemove(request.RequestId, out _); }
                }
            }
            return new(request.RequestId, true, "Completed", Capabilities: request.Action == "configure"
                ? await GetScreenControlCapabilitiesAsync(peer, ct).ConfigureAwait(false) : null);
        }
        catch (UnauthorizedAccessException ex) { return Denied("Denied", ex.Message); }
        catch (OperationCanceledException) when (start && !ct.IsCancellationRequested && !session.CancellationToken.IsCancellationRequested)
        {
            QuicPunchLog.Info($"[SCREEN CONTROL] {request.Action}: the capture did not start within {NativeCaptureBudget.TotalSeconds:0} s.");
            return Denied("Failed", DisplayWake.DesktopLocked ? DesktopLockedMessage
                : "El otro equipo no ha conseguido capturar su pantalla. Comprueba que sus monitores estén encendidos y vuelve a intentarlo.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            QuicPunchLog.Info($"[SCREEN CONTROL] {request.Action}: {ex.Message}");
            // When the guard can show the lock screen, its own reason says more.
            return Denied("Failed", start && DisplayWake.DesktopLocked ? _secureRefused?.Reason ?? DesktopLockedMessage : ex.Message);
        }
        finally { _screenChangeGate.Release(); }
    }

    // One monitor fills the picture. Several of them side by side would share the size of one and could not be read.
    internal static string DefaultScreenSource(IReadOnlyList<CaptureDisplay> displays) =>
        displays.Count > 1 && displays.FirstOrDefault(display => display.Primary) is { } primary ? "display:" + primary.Id : "desktop";

    /// <summary>
    /// The codecs to try for a screen nobody has configured, with the bitrate each needs for the same picture. The most
    /// efficient one that both graphics cards handle goes first; H.264 is the one that any computer can take.
    /// </summary>
    internal static (string Codec, int Bitrate)[] AutomaticScreenCodecs(IReadOnlyCollection<ScreenEncoderCapability> encoders,
        uint receiverMask, uint? receiverHardware)
    {
        bool Decodes(string codec) => receiverMask == 0 ? codec == "h264" : (receiverMask & (1u << ScreenEncoderOptions.CodecIdFor(codec))) != 0;
        bool Accelerated(string codec) => ((receiverHardware ?? 0) & (1u << ScreenEncoderOptions.CodecIdFor(codec))) != 0;
        var byEfficiency = new[] { ("av1", 8_000_000), ("hevc", 10_000_000), ("h264", 12_000_000) };
        var hardware = byEfficiency.Where(item => Decodes(item.Item1) && Accelerated(item.Item1) &&
            encoders.Any(encoder => encoder.Codec == item.Item1 && encoder.Available && encoder.Hardware));
        var compatible = new[] { ("h264", 12_000_000), ("hevc", 10_000_000), ("vp9", 10_000_000), ("av1", 8_000_000) }
            .Where(item => Decodes(item.Item1));
        return hardware.Concat(compatible.Take(1)).Distinct().ToArray();
    }

    private static bool OfferedProfile(ScreenControlCapabilities caps, ScreenTransmissionSettings settings)
    {
        ValidateScreenSettings(settings);
        return caps.Codecs.Contains(settings.Codec) && caps.Encoders.Contains(settings.Encoder) &&
            caps.Heights.Contains(settings.Height) && caps.FrameRates.Contains(settings.Fps) &&
            settings.Width == settings.Height * 16 / 9 && settings.Bitrate <= caps.MaxBitrate &&
            (settings.Source == null || caps.VirtualScreen == "ready" && ScreenShape.TryParse(settings.Source, out _) || caps.Displays?.Any(display => display.Id == settings.Source) == true);
    }

    internal static ScreenEncoderOptions WithProfile(ScreenEncoderOptions previous, ScreenTransmissionSettings settings) =>
        previous with { Source = settings.Source ?? previous.Source, Codec = settings.Codec, Width = settings.Width,
            Height = settings.Height, Fps = settings.Fps, Bitrate = settings.Bitrate, Encoder = settings.Encoder,
            Preset = settings.Preset, EncoderPreset = settings.EncoderPreset, RateControl = settings.RateControl, Quality = settings.Quality,
            KeyFrameIntervalMs = settings.KeyFrameIntervalMs, BufferMs = settings.BufferMs, AutomaticFps = settings.AutomaticFps };

    private async Task<ScreenControlCapabilities> GetScreenControlCapabilitiesAsync(PeerInfo peer, CancellationToken ct)
    {
        var platform = GetPlatformScreenCapture?.Invoke();
        bool native = ScreenEncoder.Profile != null || platform == null && !IsLocalScreenSharing && FfmpegScreenEncoder.CaptureAvailable;
        ActiveCalls.TryGetValue(peer.Id, out var session);
        if (platform != null && !native) return PlatformScreenCapabilities(peer, session, platform);
        uint receiverMask = session?.RemoteScreenDecoderCodecMask ?? 0;
        var encoders = native ? (await ScreenEncoder.MeasuredCapabilitiesAsync(ct).ConfigureAwait(false)).Where(e => e.Available &&
            (receiverMask == 0 || (receiverMask & (1u << ScreenEncoderOptions.CodecIdFor(e.Codec))) != 0)).ToArray() : [];
        lock (_screenSettingsLock)
        {
            var options = IsLocalScreenSharing && _nativeScreenOptions != null ? _nativeScreenOptions : new ScreenEncoderOptions();
            var current = native ? new ScreenTransmissionSettings(options.Codec, options.Width, options.Height, options.Fps,
                options.Bitrate, options.Encoder, options.Preset, options.RateControl, options.Quality, options.KeyFrameIntervalMs, options.BufferMs) : _browserScreenSettings;
            if (native && ScreenEncoder.Profile is { } profile) current = current with { Width = profile.Width, Height = profile.Height, Fps = profile.Fps, Encoder = profile.Encoder };
            // The real one, also when nobody chose it. An older viewer sends it back with the rest, or only knows the level.
            if (native && current.Encoder != "auto") current = current with { EncoderPreset = options.PresetFor(current.Encoder) };
            if (!native && IsLocalScreenSharing)
                current = current with { Width = LocalScreenWidth, Height = LocalScreenHeight, Fps = LocalScreenFps };
            var codecs = native ? encoders.Select(e => e.Codec).Distinct().ToArray() :
                DateTime.UtcNow - _browserScreenReportedAt < TimeSpan.FromSeconds(30) ? _browserScreenCodecs : [];
            bool accessible = !IsLocalScreenSharing || session != null && CanReceiveLocalScreen(session);
            bool canConfigure = accessible && Allows(peer, PermissionCatalog.ScreenConfigure);
            // Only a private capture started for this contact can switch sources.
            // Never widen a locally selected window, camera or group transmission.
            bool chooseDisplay = native && canConfigure && session is { IsScreenShareAllowed: true } &&
                Allows(peer, PermissionCatalog.ScreenView) &&
                (!IsLocalScreenSharing || LocalVideoKind == "screen" && _remoteCaptureOwner?.Id == peer.Id &&
                    options.TargetPeerId == peer.Id && (options.Source == "desktop" || ScreenShape.IsVirtual(options.Source) || options.Source.StartsWith("display:", StringComparison.Ordinal)));
            ScreenCaptureSource[]? displays = null;
            if (chooseDisplay)
            {
                var monitors = VirtualScreen.Shared.Displays();
                displays = [new("desktop", "Todas las pantallas",
                        monitors.Count == 0 ? null : monitors.Max(d => d.X + d.Width) - monitors.Min(d => d.X),
                        monitors.Count == 0 ? null : monitors.Max(d => d.Y + d.Height) - monitors.Min(d => d.Y),
                        monitors is [{ RefreshRate: > 0 } only] ? only.RefreshRate : null),
                    .. monitors.Take(16).Select((d, i) => new ScreenCaptureSource("display:" + d.Id,
                        $"Pantalla {i + 1}" + (d.Primary ? " · principal" : ""), d.Width, d.Height, d.RefreshRate > 0 ? d.RefreshRate : null))];
                current = current with { Source = IsLocalScreenSharing ? options.Source : DefaultScreenSource(monitors) };
            }
            // This view belongs to the active transmission. Private or unrelated
            // calls are outside its audience, even for an authorized controller.
            ScreenControlReceiver[]? receivers = canConfigure && IsLocalScreenSharing ? ScreenControlReceivers(peer) : null;
            return new(1, _screenSettingsRevision, native ? "native" : "browser", IsLocalScreenSharing && accessible,
                Allows(peer, PermissionCatalog.ScreenView), canConfigure, codecs,
                native ? encoders.Select(e => e.Id).ToArray() : ["auto"],
                native ? [720, 1080, 1440, 2160, 4320] : [720, 1080, 1440, 2160],
                native ? [5, 10, 15, 24, 30, 60, 120, 144] : [15, 24, 30, 60, 120, 144], 500_000, native ? 100_000_000 : 30_000_000, current,
                native ? ["speed", "balanced", "quality"] : [], native ? ScreenEncoderOptions.RateControls : [],
                0, 51, 0, 5000, 16, 250, receivers,
                AdministersScreen: canConfigure && IsLocalScreenSharing && LocalVideoKind == "screen" &&
                    session != null && Allows(peer, PermissionCatalog.ScreenView), Displays: displays, HeightLimit: native ? options.Height : null,
                ControlIssue: session == null ? null : RemoteControlIssue(session, platform),
                VirtualScreen: chooseDisplay ? OfferedVirtualScreen : null,
                EncoderPresets: native ? encoders.DistinctBy(e => e.Id).ToDictionary(e => e.Id, e => e.Presets) : null,
                EncoderPixelRates: native ? encoders.Where(e => e.PixelRate > 0).DistinctBy(e => e.Id).ToDictionary(e => e.Id, e => e.PixelRate!.Value) : null);
        }
    }

    // This view belongs to the active transmission. Private or unrelated
    // calls are outside its audience, even for an authorized controller.
    private ScreenControlReceiver[] ScreenControlReceivers(PeerInfo requester) => ActiveCalls.Values
        .Where(CanReceiveLocalScreen).OrderByDescending(call => call.Peer.Id == requester.Id).Take(32)
        .Select(call =>
        {
            var nativeCapabilities = call.NativeVideoCapabilities;
            string name = call.Peer.Name ?? "Contacto";
            uint? software = nativeCapabilities?.available == true
                ? nativeCapabilities.decoders.Aggregate(0u, (mask, decoder) => decoder.software == true ? mask | (1u << decoder.codecId) : mask)
                : null;
            return new ScreenControlReceiver(name[..Math.Min(64, name.Length)], call.Peer.Id == requester.Id,
                call.RemoteScreenDecoderHardwarePreferenceMask, software,
                call.ComfortableFps ?? (nativeCapabilities?.displayFps is > 0 and var display ? display : null));
        }).ToArray();

    /// <summary>
    /// Why this peer could not control the screen now, or null when a request can be made: "disabled" (turned off by the
    /// person who shares), "accessibility" (Android service off), "source" (a window, a camera or one app) or "platform".
    /// It only explains: the request itself is always checked again.
    /// </summary>
    private string? RemoteControlIssue(VoiceCallSession session, IPlatformScreenCapture? platform)
    {
        if (platform != null)
        {
            if (platform is not IPlatformRemoteInput input) return "platform";
            if (!input.RemoteInputEnabled) return "accessibility";
            return IsLocalScreenSharing && GetRemoteInputCapture(session) == null ? "source" : null;
        }
        if (WindowsRemoteInput.CaptureArea("desktop") == null && !LinuxRemoteInput.DesktopSupported) return "platform";
        if (!IsLocalScreenSharing || GetRemoteInputCapture(session) != null) return null;
        return NativeScreenSettings?.AllowControl == false ? "disabled" : "source";
    }

    public async Task<NativeScreenProfile> StartNativeScreenAsync(ScreenEncoderOptions options, PeerInfo? remoteOwner = null,
        CancellationToken ct = default, long? expectedGeneration = null)
    {
        if (!await _screenChangeGate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Hay otro cambio de transmisión en curso.");
        try
        {
            if (expectedGeneration.HasValue && ScreenEncoder.Profile?.Generation != expectedGeneration.Value)
                throw new InvalidOperationException("La transmisión activa ha cambiado. Revisa el perfil actual.");
            options.Validate();
            var previous = ScreenEncoder.Profile != null ? NativeScreenSettings : null;
            if (previous != null && previous.Source == options.Source && previous.TargetPeerId == options.TargetPeerId)
                return await ReplaceNativeScreenAsync(previous, options, remoteOwner ?? _remoteCaptureOwner, ct).ConfigureAwait(false);
            return await StartNativeScreenCoreAsync(options, remoteOwner, ct).ConfigureAwait(false);
        }
        finally { _screenChangeGate.Release(); }
    }

    private async Task<NativeScreenProfile> ReplaceNativeScreenAsync(ScreenEncoderOptions previous, ScreenEncoderOptions next,
        PeerInfo? owner, CancellationToken ct)
    {
        try { return await StartNativeScreenCoreAsync(next, owner, ct).ConfigureAwait(false); }
        catch
        {
            // A request can end while the encoder is being replaced. Restore
            // with the handler lifetime so a live call keeps its last profile.
            try { await StartNativeScreenCoreAsync(previous, owner, _screenControlLifetime.Token).ConfigureAwait(false); }
            catch
            {
                await StopScreenShareAsync().ConfigureAwait(false);
                OnLocalScreenControlChanged?.Invoke();
            }
            throw;
        }
    }

    private async Task<NativeScreenProfile> StartNativeScreenCoreAsync(ScreenEncoderOptions options, PeerInfo? remoteOwner, CancellationToken ct)
    {
        await StopSystemAudioAsync().ConfigureAwait(false);
        options.Validate();
        if (ActiveCalls.IsEmpty || options.TargetPeerId.HasValue && !ActiveCalls.ContainsKey(options.TargetPeerId.Value))
            throw new InvalidOperationException("The target call has ended.");
        var flow = new ScreenFlow(options.Bitrate, options.Fps, options.BufferMs, AdaptiveScreenViewers, () => ScreenController != null, options.AutomaticFps);
        ScreenEncoder.Ready = () =>
        {
            bool ready = flow.Ready();
            ScreenEncoder.SetRealtimeRate(flow.Rate.Bitrate, flow.Rate.Fps, flow.Rate.BufferMs);
            return ready;
        };
        var profile = await ScreenEncoder.StartAsync(options, async config =>
        {
            if (ActiveCalls.IsEmpty || options.TargetPeerId.HasValue && !ActiveCalls.ContainsKey(options.TargetPeerId.Value)) return false;
            if (remoteOwner != null && !Allows(remoteOwner, PermissionCatalog.ScreenView)) return false;
            // Reception is advisory per peer; it must never veto local encoding.
            await ProbeScreenDecodersAsync(config, options.TargetPeerId, ct).ConfigureAwait(false);
            if (ActiveCalls.IsEmpty || options.TargetPeerId.HasValue && !ActiveCalls.ContainsKey(options.TargetPeerId.Value)) return false;
            if (remoteOwner != null && !Allows(remoteOwner, PermissionCatalog.ScreenView)) return false;
            await StartScreenShareAsync(config.Width, config.Height, config.CodecId, (byte)config.Fps, options.TargetPeerId, options.Source.StartsWith("camera:", StringComparison.Ordinal) ? "camera" : "screen").ConfigureAwait(false);
            return true;
        }, async (codecId, packet) =>
        {
            if (remoteOwner != null && !Allows(remoteOwner, PermissionCatalog.ScreenView))
            {
                await StopScreenShareAsync().ConfigureAwait(false);
                var revokedGeneration = ScreenEncoder.Profile?.Generation;
                if (Interlocked.Exchange(ref _remoteCaptureRevocationQueued, 1) == 0)
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _screenChangeGate.WaitAsync(_screenControlLifetime.Token).ConfigureAwait(false);
                            try
                            {
                                if (_remoteCaptureOwner == remoteOwner && ScreenEncoder.Profile?.Generation == revokedGeneration)
                                {
                                    await ScreenEncoder.StopAsync().ConfigureAwait(false);
                                    OnLocalScreenControlChanged?.Invoke();
                                }
                            }
                            finally { _screenChangeGate.Release(); }
                        }
                        catch (Exception ex) { QuicPunchLog.Info($"[SCREEN CONTROL] {ex.Message}"); }
                    });
                return;
            }
            await SendScreenFrameAsync(packet).ConfigureAwait(false);
            if (OnLocalNativeScreenFrame != null) await OnLocalNativeScreenFrame.Invoke(codecId, packet).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        lock (_screenSettingsLock) { _nativeScreenOptions = options; _remoteCaptureOwner = remoteOwner; _screenSettingsRevision++; _remoteCaptureRevocationQueued = 0; }
        if (ScreenShape.IsVirtual(options.Source)) GuardVirtualScreen();
        // The sound follows the picture through every profile change. Only the person at this computer can authorize it.
        if (options.ShareAudio && remoteOwner == null && LocalVideoKind == "screen") await ShareSystemAudioAsync().ConfigureAwait(false);
        OnLocalScreenControlChanged?.Invoke();
        return profile;
    }

    private void DisposeScreenControl()
    {
        _screenControlLifetime.Cancel();
        foreach (var pending in _screenReplies.Values) pending.TrySetCanceled();
        foreach (var pending in _browserUpdates.Values) pending.TrySetCanceled();
        _screenReplies.Clear();
        _browserUpdates.Clear();
    }
}
