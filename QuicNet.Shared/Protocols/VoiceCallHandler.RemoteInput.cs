using System.Text.Json;
using QuicNet.Serialization;
using QuicNet.Video;
using QuicPunch.Permissions;

namespace QuicNet.Protocols;

internal sealed record RemoteInputPacket(string action, Guid id, Guid lease = default, RemoteDesktopInput[]? inputs = null, string? reason = null,
    RemoteInputMonitor[]? monitors = null, bool clipboard = false, string? text = null, bool? keyboardAvailable = null,
    double? x = null, double? y = null, int? level = null, RemoteInputScaling? scaling = null, RemoteMouse mouse = RemoteMouse.Basic);
internal sealed record RemoteInputView(Guid id, Guid peerId, string peerName, bool incoming, bool active, bool automatic,
    bool fullKeyboard, RemoteInputMonitor[]? monitors, bool clipboardAllowed, bool clipboardEnabled, bool keyboardAvailable,
    RemoteInputScaling? scaling = null, bool stopKeys = true, RemoteMouse mouse = RemoteMouse.Basic);
internal sealed record RemoteInputStatus(long revision, RemoteInputView? session, string? message = null, bool nativeClipboard = false);
internal sealed record RemoteInputClipboard(Guid id, string text);
internal sealed record RemoteInputCursor(Guid id, double x, double y);

internal sealed partial class VoiceCallHandler
{
    internal const byte RemoteInputVersion = 5;
    private const byte FirstRemoteInputVersion = 3;
    private const byte RemoteInputExtensionsVersion = 4;
    internal const int RemoteClipboardLimit = 8192;
    private const int MaxRemoteInputPacket = 64 * 1024;
    private const int MaxRemoteEventsPerSecond = 500;
    private const int MaxRemoteMovesPerSecond = 1000;
    private static readonly TimeSpan RemoteInputRequestDuration = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RemoteInputLeaseDuration = TimeSpan.FromSeconds(25);
    private readonly object _remoteInputGate = new();
    private readonly SemaphoreSlim _remoteInputCaptureRequest = new(1, 1);
    private RemoteInputSession? _remoteInput;
    private long _remoteInputRevision;
    private long _nextIncomingRequest;
    private (VoiceCallSession Call, long Until)? _controlledSwitch;
    internal event Action<RemoteInputStatus>? RemoteInputChanged;
    internal event Action<RemoteInputClipboard>? RemoteClipboardReceived;
    internal event Action<RemoteInputCursor>? RemoteCursorReceived;
    private (IPlatformRemoteInput Device, long Generation)? _platformRemoteInput;

    private sealed class RemoteInputSession(VoiceCallSession call, Guid id, bool incoming, bool automatic, long generation = 0,
        RemoteInputArea? area = null, IRemoteInputDevice? host = null)
    {
        internal readonly VoiceCallSession Call = call;
        internal readonly Guid Id = id;
        internal readonly bool Incoming = incoming;
        // Concedido sin preguntar: se acaba en cuanto deja de estar permitido, por ejemplo al caducar el código.
        internal readonly bool Automatic = automatic;
        internal readonly long Generation = generation;
        internal readonly RemoteInputArea? Area = area;
        internal readonly IRemoteInputDevice? Host = host;
        internal bool SupportsExtensions => Call.RemoteScreenControlVersion >= RemoteInputExtensionsVersion;
        internal bool KeyboardAvailable = host?.KeyboardAvailable ?? true;
        // Told by the computer that lends its mouse. One that says nothing is an older version.
        internal RemoteMouse Mouse = host?.Mouse ?? RemoteMouse.Basic;
        internal RemoteInputMonitor[]? Monitors;
        internal bool ClipboardAllowed;
        internal bool ClipboardEnabled;
        internal long LastClipboardReceived;
        internal string? LastLocalClipboard;
        internal bool ClipboardBaseline;
        internal long NextClipboardPoll;
        internal bool ClipboardWriteInProgress;
        internal Guid Lease;
        internal long Deadline = Environment.TickCount64 + (long)RemoteInputRequestDuration.TotalMilliseconds;
        // Asking Windows for its monitors takes over a millisecond, too much for every packet of a moving pointer.
        internal long CaptureChecked = long.MinValue / 2;
        internal long RateWindow;
        internal int EventsInWindow;
        internal int MovesInWindow;
        internal (int X, int Y)? SentPointer;
        internal RemoteInputScaling? Scaling;
        internal int ChangingScale;
        internal RemoteInputView View() => new(Id, Call.Peer.Id, Call.Peer.Name ?? "Contacto", Incoming, Lease != Guid.Empty, Automatic,
            SupportsExtensions, Monitors, ClipboardAllowed,
            Call.Owner.SharesClipboard(Call) ? Call.ClipOut.Id != Guid.Empty || Call.ClipIn.Id != Guid.Empty : ClipboardEnabled, KeyboardAvailable, Scaling, Host?.StopKeys ?? true, Mouse);
    }

    internal RemoteInputStatus GetRemoteInputStatus()
    {
        lock (_remoteInputGate) return new(_remoteInputRevision, _remoteInput?.View(), nativeClipboard: WatchedClipboard != null);
    }

    private IRemoteSessionClipboard? WatchedClipboard => RemoteSessionClipboard is { CanWatch: true } clipboard ? clipboard : null;

    private void PublishRemoteInput(string? message = null)
    {
        _remoteInputRevision++;
        ScreenController = _remoteInput is { Incoming: true } control && control.Lease != Guid.Empty ? control.Call : null;
        NativeVideoRuntime.Instance.SetControlledPeer(_remoteInput is { Incoming: false } session && session.Lease != Guid.Empty ? session.Call.Peer.Id : null);
        RemoteInputChanged?.Invoke(new(_remoteInputRevision, _remoteInput?.View(), message, WatchedClipboard != null));
    }

    private bool IsCurrentInputCall(VoiceCallSession call) => ActiveCalls.TryGetValue(call.Peer.Id, out var current) &&
        ReferenceEquals(current, call) && _qcc.IsTrustedPeer(call.Peer);

    /// <summary>Alguien está manejando ahora mismo el ratón y el teclado de este equipo.</summary>
    internal bool IsControlledRemotely
    {
        get { lock (_remoteInputGate) return _remoteInput is { Incoming: true } session && session.Lease != Guid.Empty; }
    }

    /// <summary>The call that is controlling this computer, whose picture has to be as recent as possible.</summary>
    internal VoiceCallSession? ScreenController { get => Volatile.Read(ref _screenController); private set => Volatile.Write(ref _screenController, value); }
    private VoiceCallSession? _screenController;

    internal void SetPlatformRemoteInput(IPlatformRemoteInput? device, long generation)
    {
        lock (_remoteInputGate) _platformRemoteInput = device == null ? null : (device, generation);
    }

    private (long Generation, RemoteInputArea Area, string Source, Func<IRemoteInputDevice?> Create)? GetRemoteInputCapture(VoiceCallSession call)
    {
        if (!IsLocalScreenSharing || LocalVideoKind != "screen" || !CanReceiveLocalScreen(call)) return null;
        if (_platformRemoteInput is { } platform && platform.Device.RemoteInputArea is { } platformArea)
            return (PlatformScreenProfile?.Generation ?? platform.Generation, platformArea, "platform", platform.Device.CreateRemoteInputDevice);
        if (ScreenEncoder.Profile is not { } profile || NativeScreenSettings is not { AllowControl: true } options) return null;
        string source = VirtualScreen.Shared.Resolve(options.Source);
        if (WindowsRemoteInput.CaptureArea(source) is { } area)
            return (profile.Generation, area, source, () => new WindowsRemoteInput(source));
        return LinuxRemoteInput.Find(source, ScreenEncoder) is { } linux ? (profile.Generation, linux.Area, source, linux.Create) : null;
    }

    // Changing the picture ends the control of the old one. Whoever changes it while controlling gets the new one without
    // asking again: the person who accepted may be in front of a monitor that this change has just turned off.
    private void KeepControlThroughSwitch(VoiceCallSession call)
    {
        lock (_remoteInputGate)
            if (_remoteInput is { Incoming: true } session && session.Call == call && session.Lease != Guid.Empty && RemoteInputAvailable(session))
                _controlledSwitch = (call, Environment.TickCount64 + 30_000);
    }

    /// <param name="moving">For the events of a pointer: the monitors may have been checked a moment ago.</param>
    private bool RemoteInputAvailable(RemoteInputSession session, bool moving = false)
    {
        if (!IsCurrentInputCall(session.Call) || Environment.TickCount64 >= session.Deadline) return false;
        if (!session.Incoming) return session.Call.IsRemoteScreenSharing && session.Call.RemoteVideoKind == "screen";
        var permission = _qcc.Permission(session.Call.Peer, PermissionCatalog.Input);
        if (permission.Blocked || session.Automatic && !permission.Allowed) return false;
        long now = Environment.TickCount64;
        if (moving && now - session.CaptureChecked < 400)
            return IsLocalScreenSharing && LocalVideoKind == "screen" && CanReceiveLocalScreen(session.Call) &&
                (_platformRemoteInput != null || ScreenEncoder.Profile?.Generation == session.Generation && NativeScreenSettings is { AllowControl: true });
        var capture = GetRemoteInputCapture(session.Call);
        if (!capture.HasValue || capture.Value.Generation != session.Generation || capture.Value.Area != session.Area) return false;
        session.CaptureChecked = now;
        return true;
    }

    internal async Task RequestRemoteInputWithCaptureAsync(Guid peerId)
    {
        if (!await _remoteInputCaptureRequest.WaitAsync(0).ConfigureAwait(false))
            throw new ArgumentException("Ya se está preparando una solicitud de control remoto.");
        try { await PrepareRemoteInputAsync(peerId).ConfigureAwait(false); }
        finally { _remoteInputCaptureRequest.Release(); }
    }

    private async Task PrepareRemoteInputAsync(Guid peerId)
    {
        if (!ActiveCalls.TryGetValue(peerId, out var call) || !IsCurrentInputCall(call))
            throw new ArgumentException("Inicia una llamada con el contacto para solicitar el control remoto.");
        if (!(call.RemoteScreenControlVersion >= FirstRemoteInputVersion))
            throw new ArgumentException("El contacto necesita una versión compatible con el control remoto.");
        lock (_remoteInputGate)
        {
            if (_remoteInput != null) throw new ArgumentException("Ya hay una solicitud o sesión de control remoto.");
        }
        if (!call.IsRemoteScreenSharing || call.RemoteVideoKind != "screen")
        {
            if (call.RemoteScreenControlVersion < RemoteInputVersion)
                throw new ArgumentException("Pide al contacto que comparta su pantalla o que actualice QuicNet.");
            var reply = await RequestScreenControlAsync(peerId, "start-control", ct: call.CancellationToken).ConfigureAwait(false);
            if (!reply.Success) throw new ArgumentException(reply.Error ?? "El contacto no pudo iniciar la captura.");
        }
        await RequestRemoteInputAsync(peerId, call).ConfigureAwait(false);
    }

    internal async Task RequestRemoteInputAsync(Guid peerId, VoiceCallSession? expectedCall = null)
    {
        RemoteInputSession session;
        lock (_remoteInputGate)
        {
            if (_remoteInput != null) throw new ArgumentException("Ya hay una solicitud o sesión de control remoto.");
            if (!ActiveCalls.TryGetValue(peerId, out var call) || expectedCall != null && call != expectedCall || !IsCurrentInputCall(call) ||
                !call.IsRemoteScreenSharing || call.RemoteVideoKind != "screen")
                throw new ArgumentException("El contacto debe estar compartiendo su pantalla en esta llamada.");
            if (!(call.RemoteScreenControlVersion >= FirstRemoteInputVersion))
                throw new ArgumentException("El contacto necesita una versión compatible con el control remoto.");
            session = _remoteInput = new(call, Guid.NewGuid(), false, false);
            PublishRemoteInput();
        }
        _ = WatchRemoteInputAsync(session);
        await SendRemoteInputAsync(session.Call, new("request", session.Id)).ConfigureAwait(false);
    }

    internal async Task RespondRemoteInputAsync(Guid id, bool allow, bool confirmed, bool clipboard = false)
    {
        RemoteInputSession session;
        RemoteInputPacket reply;
        lock (_remoteInputGate)
        {
            if (_remoteInput is not { Incoming: true } current || current.Id != id || current.Lease != Guid.Empty)
                throw new ArgumentException("Esta solicitud ya no está pendiente.");
            session = current;
            if (!allow)
            {
                ClearRemoteInput(session);
                reply = new("end", id, reason: "declined");
            }
            else
            {
                if (!confirmed)
                    throw new ArgumentException("Confirma que quieres compartir el ratón y el teclado.");
                if (!RemoteInputAvailable(session)) throw new ArgumentException("La solicitud o la captura ya no está disponible.");
                session.ClipboardAllowed = session.SupportsExtensions && clipboard;
                reply = GrantRemoteInput(session);
                PublishRemoteInput();
            }
        }
        await SendRemoteInputAsync(session.Call, reply).ConfigureAwait(false);
        if (allow) _ = Task.Run(() => ReportScaleAsync(session));
    }

    internal void StopRemoteInput(Guid id) => EndRemoteInput(id: id);

    private void EndRemoteInput(VoiceCallSession? call = null, bool? incoming = null, Guid? id = null, string? reason = null)
    {
        RemoteInputSession session;
        lock (_remoteInputGate)
        {
            if (_remoteInput is not { } current || call != null && current.Call != call ||
                incoming.HasValue && current.Incoming != incoming || id.HasValue && current.Id != id) return;
            session = current;
            ClearRemoteInput(session);
        }
        _ = SendRemoteInputAsync(session.Call, new("end", session.Id, reason: reason));
    }

    private void ClearRemoteInput(RemoteInputSession session, string? message = null)
    {
        _remoteInput = null;
        session.Host?.Dispose();
        if (session.Incoming) _secureDesktop?.Reader.ReleaseInput();
        if (session.ClipboardAllowed) EndControlClipboard(session.Call);
        PublishRemoteInput(message);
    }

    // With a contact that knows the clipboard of the connection, the buttons of the control only start and stop that one.
    // What follows is for older versions and for a page without the clipboard of its system.
    private bool SharesClipboard(VoiceCallSession call) => ClipboardWorks(LocalClipboardAvailability) && ClipboardWorks(call.RemoteClipboard);

    private bool ControlAllowsClipboard(VoiceCallSession call)
    {
        lock (_remoteInputGate) return _remoteInput is { Incoming: true, ClipboardAllowed: true } session && session.Call == call &&
            session.Lease != Guid.Empty && RemoteInputAvailable(session);
    }

    private void EndControlClipboard(VoiceCallSession call) => _ = Task.Run(async () =>
    {
        await StopClipboardAsync(call, call.ClipOut, only: ShareGrant.Control).ConfigureAwait(false);
        await StopClipboardAsync(call, call.ClipIn, only: ShareGrant.Control).ConfigureAwait(false);
    });

    private void ControlClipboardChanged(VoiceCallSession call)
    {
        lock (_remoteInputGate) if (_remoteInput is { } session && session.Call == call && session.Lease != Guid.Empty && SharesClipboard(call)) PublishRemoteInput();
    }

    private async Task SetControlClipboardAsync(VoiceCallSession call, bool enabled)
    {
        foreach (bool sending in new[] { true, false })
            await (enabled ? AskClipboardAsync(call.Peer.Id, sending) : StopClipboardAsync(call.Peer.Id, sending)).ConfigureAwait(false);
    }

    internal async Task SetRemoteClipboardAsync(Guid id, bool enabled)
    {
        VoiceCallSession call;
        RemoteInputPacket packet;
        bool shares, incoming;
        lock (_remoteInputGate)
        {
            if (_remoteInput is not { } session || session.Id != id || session.Lease == Guid.Empty ||
                !session.SupportsExtensions || !RemoteInputAvailable(session))
                throw new ArgumentException("El portapapeles remoto no está disponible.");
            shares = SharesClipboard(session.Call);
            incoming = session.Incoming;
            if (shares && !incoming && enabled && !session.ClipboardAllowed) throw new ArgumentException("El otro equipo no ha permitido el portapapeles.");
            if (session.Incoming)
            {
                session.ClipboardAllowed = enabled;
                if (!enabled) session.ClipboardEnabled = false;
            }
            else session.ClipboardEnabled = enabled && session.ClipboardAllowed && !shares;
            if (!session.ClipboardAllowed || !session.ClipboardEnabled) session.ClipboardBaseline = false;
            call = session.Call;
            packet = new("clipboard-setting", id, session.Lease, clipboard: session.Incoming ? session.ClipboardAllowed : session.ClipboardEnabled);
            PublishRemoteInput();
        }
        if (!shares || incoming) await SendRemoteInputAsync(call, packet).ConfigureAwait(false);
        if (shares && (!incoming || !enabled)) await SetControlClipboardAsync(call, enabled).ConfigureAwait(false);
    }

    internal async Task SendRemoteClipboardAsync(Guid id, string text)
    {
        if (!ValidClipboard(text)) throw new ArgumentException("El portapapeles admite hasta 8192 caracteres de texto.");
        VoiceCallSession call;
        RemoteInputPacket packet;
        lock (_remoteInputGate)
        {
            if (_remoteInput is { } control && control.Id == id && SharesClipboard(control.Call) && control.Call.ClipOut.Active)
            {
                SendText(control.Call, text);
                return;
            }
            if (_remoteInput is not { ClipboardAllowed: true, ClipboardEnabled: true } session || session.Id != id ||
                session.Lease == Guid.Empty || !RemoteInputAvailable(session))
                throw new ArgumentException("Ambos participantes deben activar el portapapeles.");
            call = session.Call;
            packet = new("clipboard", id, session.Lease, text: text);
        }
        await SendRemoteInputAsync(call, packet).ConfigureAwait(false);
    }

    internal async Task SendLocalClipboardAsync(Guid id)
    {
        var clipboard = WatchedClipboard ?? throw new ArgumentException("El portapapeles del sistema no está disponible.");
        Guid? sharing = null;
        lock (_remoteInputGate)
            if (_remoteInput is { } control && control.Id == id && SharesClipboard(control.Call)) sharing = control.Call.Peer.Id;
        if (sharing is { } peer) { await SendCopiedNowAsync(peer).ConfigureAwait(false); return; }
        lock (_remoteInputGate)
        {
            if (_remoteInput is not { } session || session.Id != id || !ClipboardSessionCurrent(session))
                throw new ArgumentException("Ambos participantes deben activar el portapapeles.");
        }
        string? text;
        try { text = (await clipboard.ReadAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))?.Text; }
        catch (TimeoutException) { throw new ArgumentException("El portapapeles no respondió."); }
        if (string.IsNullOrEmpty(text)) throw new ArgumentException("No hay texto que enviar en el portapapeles.");
        await SendRemoteClipboardAsync(id, text).ConfigureAwait(false);
    }

    private static bool ValidClipboard(string? text) => text is { Length: > 0 and <= RemoteClipboardLimit } && !text.Contains('\0');

    internal async Task ForwardRemoteInputAsync(Guid id, RemoteDesktopInput[]? inputs)
    {
        if (inputs != null && !ValidRemoteInputs(inputs)) throw new ArgumentException("Entrada remota inválida.");
        RemoteInputSession session;
        RemoteInputPacket packet;
        lock (_remoteInputGate)
        {
            if (_remoteInput is not { Incoming: false } current || current.Id != id ||
                current.Lease == Guid.Empty || !RemoteInputAvailable(current))
                throw new ArgumentException("La sesión de control remoto ya no está activa.");
            if (!current.SupportsExtensions && inputs?.Any(input => input.kind is "keydown" or "keyup") == true)
                throw new ArgumentException("El contacto necesita actualizar QuicNet para usar el teclado completo.");
            if (inputs?.Any(input => input.Needs > current.Mouse) == true)
                throw new ArgumentException("El equipo del contacto no admite esta función del ratón.");
            session = current;
            packet = new(inputs == null ? "heartbeat" : "input", id, session.Lease, inputs);
        }
        await SendRemoteInputAsync(session.Call, packet).ConfigureAwait(false);
    }

    private static bool ValidRemoteInputs(RemoteDesktopInput[]? inputs) =>
        inputs is { Length: > 0 and <= 16 } && inputs.All(WindowsRemoteInput.IsValid);

    private async Task ReceiveRemoteInputAsync(VoiceCallSession call, byte[] payload)
    {
        if (payload.Length > MaxRemoteInputPacket || !(call.RemoteScreenControlVersion >= FirstRemoteInputVersion)) return;
        RemoteInputPacket? packet;
        try { packet = JsonSerializer.Deserialize<RemoteInputPacket>(payload, SharedJson.Options); }
        catch (JsonException) { return; }
        if (packet == null || packet.id == Guid.Empty) return;

        RemoteInputPacket? reply = null;
        RemoteInputSession? watch = null;
        lock (_remoteInputGate)
        {
            if (!IsCurrentInputCall(call)) return;
            if (packet.action == "request")
            {
                if (_remoteInput?.Call == call && _remoteInput.Id == packet.id) return;
                var permission = _qcc.Permission(call.Peer, PermissionCatalog.Input);
                bool resumed = _controlledSwitch is { } last && last.Call == call && Environment.TickCount64 < last.Until;
                if (resumed && _remoteInput is { Incoming: true } replaced && replaced.Call == call && !RemoteInputAvailable(replaced)) ClearRemoteInput(replaced);
                if (permission.Denied) reply = new("end", packet.id, reason: "declined");
                else if (_remoteInput != null || !resumed && Environment.TickCount64 < _nextIncomingRequest)
                    reply = new("end", packet.id, reason: "busy");
                else if (GetRemoteInputCapture(call) is not { } capture || capture.Create() is not { } host)
                    reply = new("end", packet.id, reason: "unsupported");
                else
                {
                    _nextIncomingRequest = Environment.TickCount64 + 5_000;
                    _controlledSwitch = null;
                    watch = _remoteInput = new(call, packet.id, true, permission.Allowed, capture.Generation, capture.Area, host)
                    { Monitors = CaptureMonitors(capture.Source, capture.Area) };
                    if (watch.Automatic || resumed)
                    {
                        if (!RemoteInputAvailable(watch))
                        {
                            ClearRemoteInput(watch);
                            watch = null;
                            reply = new("end", packet.id, reason: "unsupported");
                        }
                        else reply = GrantRemoteInput(watch);
                    }
                    if (watch != null) PublishRemoteInput();
                }
            }
            else if (_remoteInput is { } session && session.Call == call && session.Id == packet.id)
            {
                if (packet.action == "end")
                {
                    ClearRemoteInput(session, session.Incoming ? null : packet.reason switch
                    {
                        "unsupported" => "El contacto debe compartir una pantalla compatible con el control remoto.",
                        "declined" => "El contacto ha rechazado la solicitud de control.",
                        "busy" => "El contacto ya tiene una solicitud o sesión de control.",
                        "local" => "Alguien está usando ese equipo, así que sus monitores se han vuelto a encender. Puedes seguir viéndolo y pedir el control otra vez.",
                        _ => null
                    });
                }
                else if (!RemoteInputAvailable(session, moving: packet.action == "input"))
                {
                    ClearRemoteInput(session);
                    reply = new("end", packet.id);
                }
                else if (packet.action == "allow" && !session.Incoming && session.Lease == Guid.Empty && packet.lease != Guid.Empty)
                {
                    session.Lease = packet.lease;
                    session.KeyboardAvailable = packet.keyboardAvailable != false;
                    session.Mouse = (RemoteMouse)Math.Clamp((int)packet.mouse, (int)RemoteMouse.Basic, (int)RemoteMouse.Captured);
                    if (session.SupportsExtensions)
                    {
                        session.ClipboardAllowed = packet.clipboard;
                        session.Monitors = packet.monitors?.Take(16).Where(ValidMonitor).ToArray();
                    }
                    RenewRemoteInputLease(session);
                    PublishRemoteInput();
                }
                else if (session.Lease != Guid.Empty && session.Lease == packet.lease)
                {
                    if (packet.action == "heartbeat")
                    {
                        RenewRemoteInputLease(session);
                        if (session.Incoming)
                        {
                            ViewerSeen(call);
                            reply = new("heartbeat", session.Id, session.Lease);
                        }
                    }
                    else if (packet.action == "cursor" && !session.Incoming && packet is { x: >= 0 and <= 1, y: >= 0 and <= 1 })
                        RemoteCursorReceived?.Invoke(new(session.Id, packet.x.Value, packet.y.Value));
                    else if (packet.action == "scale") ReceiveScale(session, packet);
                    else if (packet.action == "clipboard-setting" && session.SupportsExtensions)
                    {
                        if (session.Incoming) session.ClipboardEnabled = session.ClipboardAllowed && packet.clipboard;
                        else
                        {
                            session.ClipboardAllowed = packet.clipboard;
                            if (!packet.clipboard) session.ClipboardEnabled = false;
                        }
                        if (!session.ClipboardAllowed || !session.ClipboardEnabled) session.ClipboardBaseline = false;
                        PublishRemoteInput();
                    }
                    else if (packet.action == "clipboard" && session.ClipboardAllowed && session.ClipboardEnabled && !session.ClipboardWriteInProgress &&
                        ValidClipboard(packet.text) && Environment.TickCount64 - session.LastClipboardReceived >= 300)
                    {
                        session.LastClipboardReceived = Environment.TickCount64;
                        if (WatchedClipboard is { } clipboard)
                        {
                            session.ClipboardWriteInProgress = true;
                            _ = Task.Run(() => WriteLocalClipboardAsync(session, clipboard, packet.text!));
                        }
                        else RemoteClipboardReceived?.Invoke(new(session.Id, packet.text!));
                    }
                    else if (packet.action == "input" && session.Incoming && ValidRemoteInputs(packet.inputs))
                    {
                        long now = Environment.TickCount64;
                        if (now - session.RateWindow >= 1000) { session.RateWindow = now; session.EventsInWindow = session.MovesInWindow = 0; }
                        // Every event carries its own position, so a surplus move can be dropped. Late packets
                        // arriving together are no reason to end the control.
                        session.EventsInWindow += packet.inputs!.Count(input => input.kind != "move");
                        if (session.EventsInWindow > MaxRemoteEventsPerSecond)
                        {
                            ClearRemoteInput(session);
                            reply = new("end", packet.id);
                        }
                        else
                        {
                            ApplyRemoteInputs(session, packet.inputs!.Where(input => input.Needs <= session.Mouse &&
                                (input.kind != "move" || ++session.MovesInWindow <= MaxRemoteMovesPerSecond)).ToArray());
                        }
                    }
                }
            }
        }
        if (watch != null) _ = WatchRemoteInputAsync(watch);
        if (reply != null) await SendRemoteInputAsync(call, reply).ConfigureAwait(false);
        if (watch != null && reply?.action == "allow") _ = Task.Run(() => ReportScaleAsync(watch));
    }

    private static RemoteInputPacket GrantRemoteInput(RemoteInputSession session)
    {
        session.Lease = Guid.NewGuid();
        RenewRemoteInputLease(session);
        return new("allow", session.Id, session.Lease, monitors: session.SupportsExtensions ? session.Monitors : null,
            clipboard: session.ClipboardAllowed, keyboardAvailable: session.KeyboardAvailable, mouse: session.Mouse);
    }

    private static void RenewRemoteInputLease(RemoteInputSession session) =>
        session.Deadline = Environment.TickCount64 + (long)RemoteInputLeaseDuration.TotalMilliseconds;

    private async Task WatchRemoteInputAsync(RemoteInputSession session)
    {
        if (session.Incoming) _ = ReportPointerAsync(session);
        while (true)
        {
            await Task.Delay(session.Incoming ? 200 : 1000).ConfigureAwait(false);
            bool ended, emergencyStop;
            lock (_remoteInputGate)
            {
                if (_remoteInput != session) return;
                emergencyStop = session.Lease != Guid.Empty && session.Host?.StopRequested == true;
                ended = emergencyStop || !RemoteInputAvailable(session);
                if (ended) ClearRemoteInput(session, session.Lease == Guid.Empty ? "La solicitud de control ha caducado." : null);
            }
            if (ended)
            {
                // Whoever stops it from here also wants to see this computer.
                if (emergencyStop) Volatile.Write(ref _localPresence, 1);
                await SendRemoteInputAsync(session.Call, new("end", session.Id)).ConfigureAwait(false);
                return;
            }
            if (WatchedClipboard is { } clipboard)
                await PollLocalClipboardAsync(session, clipboard).ConfigureAwait(false);
        }
    }

    // Whoever controls this computer draws its pointer. Someone here may move the mouse, or the system may keep it from
    // reaching a point, so the viewer is told where it really is. Older versions ignore this action.
    private async Task ReportPointerAsync(RemoteInputSession session)
    {
        while (true)
        {
            await Task.Delay(100).ConfigureAwait(false);
            RemoteInputPacket packet;
            lock (_remoteInputGate)
            {
                if (_remoteInput != session) return;
                if (session.Lease == Guid.Empty || session.Area is not { } area || session.Host?.Pointer is not { } pointer ||
                    pointer == session.SentPointer) continue;
                double x = (pointer.X - area.X + .5) / area.Width, y = (pointer.Y - area.Y + .5) / area.Height;
                if (x is < 0 or > 1 || y is < 0 or > 1) continue;
                session.SentPointer = pointer;
                packet = new("cursor", session.Id, session.Lease, x: x, y: y);
            }
            await SendRemoteInputAsync(session.Call, packet).ConfigureAwait(false);
        }
    }

    private bool ClipboardSessionCurrent(RemoteInputSession session) => ReferenceEquals(_remoteInput, session) &&
        session.Lease != Guid.Empty && session.ClipboardAllowed && session.ClipboardEnabled && RemoteInputAvailable(session);

    private async Task WriteLocalClipboardAsync(RemoteInputSession session, IRemoteSessionClipboard clipboard, string text)
    {
        bool Permitted() { lock (_remoteInputGate) return ClipboardSessionCurrent(session); }
        bool written = false;
        try
        {
            long? sequence = await clipboard.WriteAsync(text, Permitted).ConfigureAwait(false);
            written = sequence.HasValue;
            if (written) ClipboardWritten(text, sequence!.Value);
        }
        catch (Exception ex) { global::QuicPunch.QuicPunchLog.Recovered("Remote clipboard not written", ex); }
        lock (_remoteInputGate)
        {
            session.ClipboardWriteInProgress = false;
            if (!ClipboardSessionCurrent(session)) return;
            if (written) { session.LastLocalClipboard = text; session.ClipboardBaseline = true; }
            else RemoteClipboardReceived?.Invoke(new(session.Id, text));
        }
    }

    private async Task PollLocalClipboardAsync(RemoteInputSession session, IRemoteSessionClipboard clipboard)
    {
        lock (_remoteInputGate)
        {
            long now = Environment.TickCount64;
            if (now < session.NextClipboardPoll || session.ClipboardWriteInProgress || !ClipboardSessionCurrent(session)) return;
            session.NextClipboardPoll = now + 1000;
        }
        string? text;
        try
        {
            if (await clipboard.ReadAsync().WaitAsync(TimeSpan.FromMilliseconds(700)).ConfigureAwait(false) is not { } copied) return;
            text = copied.Text;
        }
        catch (Exception) { return; }
        lock (_remoteInputGate)
        {
            if (!ClipboardSessionCurrent(session) || session.ClipboardWriteInProgress) return;
            if (!session.ClipboardBaseline)
            {
                session.LastLocalClipboard = text;
                session.ClipboardBaseline = true;
                return;
            }
            if (!ValidClipboard(text) || SameText(text, session.LastLocalClipboard)) return;
            session.LastLocalClipboard = text;
        }
        try { await SendRemoteClipboardAsync(session.Id, text!).ConfigureAwait(false); }
        catch (ArgumentException) { }
    }

    private static bool ValidMonitor(RemoteInputMonitor? monitor) => monitor is { name.Length: > 0 and <= 128,
        x: >= 0 and < 1, y: >= 0 and < 1, width: > 0 and <= 1, height: > 0 and <= 1 } &&
        monitor.x + monitor.width <= 1.000001 && monitor.y + monitor.height <= 1.000001;

    private static RemoteInputMonitor[]? CaptureMonitors(string source, RemoteInputArea area)
    {
        if (source != "desktop") return null;
        return ScreenCaptureInventory.Displays().Take(16).Select((display, index) => new RemoteInputMonitor(
            $"Pantalla {index + 1}", (double)(display.X - area.X) / area.Width, (double)(display.Y - area.Y) / area.Height,
            (double)display.Width / area.Width, (double)display.Height / area.Height)).Where(ValidMonitor).ToArray();
    }

    private static async Task SendRemoteInputAsync(VoiceCallSession call, RemoteInputPacket packet)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await call.SendFrameAsync(FrameTypeRemoteInput, JsonSerializer.SerializeToUtf8Bytes(packet, SharedJson.Options),
                timeout.Token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
    }
}
