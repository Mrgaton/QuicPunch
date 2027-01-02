// The clipboard of a connection: text copied from now on, one flow per direction. It needs the consent of both computers,
// because reading what is copied and changing what is going to be pasted are different permissions.
using System.Text;
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Permissions;

namespace QuicNet.Protocols;

/// <param name="sending">"off", "waiting" or "active"; the same for "receiving".</param>
/// <param name="sendReason">Why the last thing copied, or the last attempt, did not leave. Ready to be shown, like "reason".</param>
/// <param name="unavailable">Why the other computer cannot take part, or null.</param>
/// <param name="manual">The other device only sends what somebody chooses there.</param>
internal sealed record ClipboardShareStatus(string sending, bool sendAutomatic, string? sendReason, string receiving, bool receiveAutomatic,
    string? reason, string? unavailable, bool manual);

internal sealed partial class VoiceCallHandler
{
    private const string ClipboardShare = "clipboard";
    private const int ClipPartBytes = 16 * 1024, MaxClipPacket = 32 * 1024;
    private static readonly Guid ClipboardReadRequestId = Guid.Parse("5f0c8a52-8f6b-4f7e-9d1c-2a6c1be0a7d3");
    private static readonly Guid ClipboardWriteRequestId = Guid.Parse("e2d94a0e-31c7-4b0a-8a55-7c9b6f1d4e18");
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly TimeSpan ClipboardAnswer = TimeSpan.FromSeconds(2);
    internal TimeSpan ClipboardInterval { get; set; } = TimeSpan.FromMilliseconds(OperatingSystem.IsWindows() ? 500 : 1000);

    internal sealed class ClipFlow(bool sending)
    {
        internal readonly bool Sending = sending;
        internal readonly ShareQuestion Question = new();
        // The same in both computers. Waiting for the answer of the other one while it has a value and is not active.
        internal Guid Id;
        internal volatile bool Active;
        internal string? Reason;
        internal string State => Active ? "active" : Id != Guid.Empty ? "waiting" : "off";
        internal string Capability => Sending ? PermissionCatalog.ClipboardRead : PermissionCatalog.ClipboardWrite;
    }

    public sealed partial class VoiceCallSession
    {
        internal readonly ClipFlow ClipOut = new(true), ClipIn = new(false);
        internal ShareIntents Intents => _shares;
        /// <summary>Null when its version does not know this kind.</summary>
        internal volatile string? RemoteClipboard;
        internal ShareGrant ClipGrant(ClipFlow flow) => flow.Sending ? _shares.ClipOut : _shares.ClipIn;
        internal void SetClipGrant(ClipFlow flow, ShareGrant grant) { if (flow.Sending) _shares.ClipOut = grant; else _shares.ClipIn = grant; }
        // What of this clipboard is already accounted for. Null until the first reading, which is never sent.
        internal long? ClipSeen { get => _shares.ClipSeen; set => _shares.ClipSeen = value; }
        // The last text that went in either direction: neither comes back.
        internal bool KnowsText(string text) => SameText(text, _shares.ClipKnown);
        internal string? ClipOutgoing;
        internal int ClipPumping;
        // Only the reader of the connection touches these.
        internal MemoryStream? ClipParts;
        internal int ClipNext, ClipTotal;
    }

    private IRemoteSessionClipboard? _clipboard;
    private readonly SemaphoreSlim _clipAccess = new(1, 1), _clipWake = new(0, 1);
    private (VoiceCallSession Session, string Text, int Attempts)? _clipIncoming;
    private bool _clipRunning;

    /// <summary>The clipboard of the system, or null while nothing can use it.</summary>
    internal IRemoteSessionClipboard? RemoteSessionClipboard
    {
        get => Volatile.Read(ref _clipboard);
        set
        {
            lock (_shareGate)
            {
                // Another window counts from the beginning: what it finds there was not copied now.
                foreach (var intents in KnownIntents()) intents.ClipSeen = null;
                Volatile.Write(ref _clipboard, value);
            }
            foreach (var session in ActiveCalls.Values)
                if (session.Owner == this) _ = SendHelloAsync(session);
            WakeClipboard();
            ChangeShares();
        }
    }

    private IEnumerable<ShareIntents> KnownIntents() =>
        _shareIntents.Values.Concat(ActiveCalls.Values.Where(session => session.Owner == this).Select(session => session.Intents));

    /// <summary>A flow starts with a permission, without asking here. The text says which.</summary>
    internal event Action<PeerInfo, string>? ClipboardTaken;

    private string LocalClipboardAvailability => RemoteSessionClipboard is { } clipboard ? clipboard.CanWatch ? "available" : "manual"
        : OperatingSystem.IsLinux() ? "window" : "unsupported";

    private static bool ClipboardWorks(string? availability) => availability is "available" or "manual";

    private static string? ClipboardUnavailable(string? availability, string? name = null) => availability switch
    {
        "available" or "manual" => null,
        "window" => name == null ? "Abre la ventana de QuicNet para compartir el portapapeles." : $"{name} tiene que abrir la ventana de QuicNet para compartir el portapapeles.",
        null => $"{name} tiene que actualizar QuicNet para compartir el portapapeles.",
        _ => name == null ? "Este equipo no puede compartir su portapapeles." : $"El equipo de {name} no puede compartir su portapapeles."
    };

    private static ClipboardShareStatus ClipboardStatus(VoiceCallSession session, string name) => new(session.ClipOut.State,
        session.ClipGrant(session.ClipOut) == ShareGrant.Automatic, session.ClipOut.Reason, session.ClipIn.State,
        session.ClipGrant(session.ClipIn) == ShareGrant.Automatic, session.ClipIn.Reason,
        ClipboardUnavailable(session.RemoteClipboard, name), session.RemoteClipboard == "manual");

    /// <summary>What is copied here reaches somebody.</summary>
    internal bool SendsClipboard => ActiveCalls.Values.Any(session => session.Owner == this && session.ClipOut.Active);

    private VoiceCallSession ClipboardSession(Guid peerId)
    {
        if (!ActiveCalls.TryGetValue(peerId, out var session) || session.Owner != this) throw new ArgumentException("La llamada ha terminado.");
        if ((ClipboardUnavailable(LocalClipboardAvailability) ?? ClipboardUnavailable(session.RemoteClipboard, session.Peer.Name ?? "Tu contacto")) is { } issue)
            throw new ArgumentException(issue);
        return session;
    }

    /// <summary>The person here wants to send what is copied here, or to receive what is copied there. The other computer decides.</summary>
    internal async Task AskClipboardAsync(Guid peerId, bool sending)
    {
        var session = ClipboardSession(peerId);
        var flow = sending ? session.ClipOut : session.ClipIn;
        Guid id = Guid.NewGuid();
        lock (_shareGate)
        {
            if (flow.Active || flow.Id != Guid.Empty) return;
            // The contact was waiting for exactly this.
            flow.Question.Answered = flow.Question.Pending != null;
            if (!flow.Question.Answered)
            {
                flow.Id = id;
                flow.Reason = null;
                session.SetClipGrant(flow, ShareGrant.None);
            }
        }
        if (flow.Question.Answered) { CancelQuestion(flow.Question); return; }
        ChangeClipboard(session);
        await SendShareAsync(session, new(sending ? "offer" : "request", ClipboardShare, id)).ConfigureAwait(false);
        _ = ExpireAsync();

        async Task ExpireAsync()
        {
            try { await Task.Delay(ShareRequestTimeout + TimeSpan.FromSeconds(5), session.CancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            RefuseClipboard(session, flow, id, $"{session.Peer.Name} no ha contestado.");
        }
    }

    private void RefuseClipboard(VoiceCallSession session, ClipFlow flow, Guid id, string? reason)
    {
        lock (_shareGate)
        {
            if (flow.Active || flow.Id != id || id == Guid.Empty) return;
            flow.Id = Guid.Empty;
            flow.Reason = reason;
            session.SetClipGrant(flow, ShareGrant.None);
        }
        ChangeClipboard(session);
    }

    /// <summary>Also withdraws a request that nobody has answered.</summary>
    internal Task StopClipboardAsync(Guid peerId, bool sending) =>
        ActiveCalls.TryGetValue(peerId, out var session) && session.Owner == this
            ? StopClipboardAsync(session, sending ? session.ClipOut : session.ClipIn) : Task.CompletedTask;

    internal async Task StopAllClipboardAsync()
    {
        foreach (var session in ActiveCalls.Values.Where(session => session.Owner == this).ToArray())
            await StopClipboardAsync(session, session.ClipOut).ConfigureAwait(false);
    }

    private async Task StopClipboardAsync(VoiceCallSession session, ClipFlow flow, string? reason = null, ShareGrant? only = null)
    {
        Guid id;
        lock (_shareGate)
        {
            if (only.HasValue && session.ClipGrant(flow) != only) return;
            id = flow.Id;
            if (!EndClipboard(session, flow, null)) return;
        }
        ChangeClipboard(session);
        if (id != Guid.Empty) await SendShareAsync(session, new("stop", ClipboardShare, id, reason: reason)).ConfigureAwait(false);
    }

    // Under the lock. False if there was nothing to end or to forget.
    private static bool EndClipboard(VoiceCallSession session, ClipFlow flow, string? reason)
    {
        bool something = flow.Id != Guid.Empty || flow.Reason != null || session.ClipGrant(flow) != ShareGrant.None;
        flow.Active = false;
        flow.Id = Guid.Empty;
        flow.Reason = reason;
        session.SetClipGrant(flow, ShareGrant.None);
        if (flow.Sending) Volatile.Write(ref session.ClipOutgoing, null);
        return something;
    }

    private bool ClipboardPermitted(VoiceCallSession session, ClipFlow flow)
    {
        var grant = session.ClipGrant(flow);
        if (grant == ShareGrant.Local) return true;
        var permission = _qcc.Permission(session.Peer, flow.Capability);
        return grant != ShareGrant.None && !permission.Blocked && (grant != ShareGrant.Automatic || permission.Allowed);
    }

    private void RefreshClipboard(VoiceCallSession session)
    {
        foreach (var flow in new[] { session.ClipOut, session.ClipIn })
            if (flow.Active && !ClipboardPermitted(session, flow)) _ = Task.Run(() => StopClipboardAsync(session, flow, "revoked"));
    }

    // False when the call, the request or the permission ended in the meantime.
    private bool ActivateClipboard(VoiceCallSession session, ClipFlow flow, Guid id, ShareGrant grant, bool resumed = false)
    {
        lock (_shareGate)
        {
            if (!IsCurrentCall(session)) return false;
            var before = session.ClipGrant(flow);
            session.SetClipGrant(flow, grant);
            if (!ClipboardPermitted(session, flow)) { session.SetClipGrant(flow, before); return false; }
            flow.Id = id;
            flow.Reason = null;
            if (flow.Sending && !resumed) { session.ClipSeen = null; session.Intents.ClipKnown = null; }
            flow.Active = true;
        }
        ChangeClipboard(session);
        WakeClipboard();
        return true;
    }

    private void ReceiveClipboard(VoiceCallSession session, SharePacket packet)
    {
        if (packet.id == Guid.Empty || session.RemoteClipboard == null) return;
        string name = session.Peer.Name ?? "Tu contacto";
        switch (packet.action)
        {
            // The contact asks for what is copied here, or offers what it copies.
            case "request" or "offer":
                _ = AnswerClipboardAsync(session, packet.action == "request" ? session.ClipOut : session.ClipIn, packet);
                break;
            case "reply" when new[] { session.ClipOut, session.ClipIn }.FirstOrDefault(flow => !flow.Active && flow.Id == packet.id) is { } flow:
                var grant = session.ClipGrant(flow);
                if (packet.status == "active")
                {
                    bool resumed = grant != ShareGrant.None;
                    if (!ActivateClipboard(session, flow, packet.id, resumed ? grant : ShareGrant.Local, resumed)) _ = StopClipboardAsync(session, flow, "revoked");
                }
                else if (packet.status != "waiting")
                    RefuseClipboard(session, flow, packet.id, packet.status switch
                    {
                        "denied" when grant != ShareGrant.None => null, // It was being resumed and the other side had already ended it.
                        "denied" when packet.reason == "timeout" => $"{name} no ha contestado.",
                        "denied" => flow.Sending ? $"{name} no permite cambiar su portapapeles." : $"{name} no permite leer su portapapeles.",
                        "busy" => "Espera unos segundos antes de volver a pedirlo.",
                        "unavailable" => ClipboardUnavailable(packet.reason ?? "unsupported", name),
                        _ => $"{name} no ha podido compartir el portapapeles."
                    });
                break;
            case "stop":
                foreach (var flow in new[] { session.ClipOut, session.ClipIn })
                {
                    if (flow.Question.Id == packet.id) CancelQuestion(flow.Question);
                    lock (_shareGate)
                    {
                        if (flow.Id != packet.id) continue;
                        EndClipboard(session, flow, packet.reason == "revoked" ? $"{name} ha retirado el permiso." : flow.Sending ? $"{name} ha dejado de recibirlo." : null);
                    }
                    ChangeClipboard(session);
                }
                break;
            case "content": ReceiveClipboardPart(session, packet); break;
        }
    }

    private async Task AnswerClipboardAsync(VoiceCallSession session, ClipFlow flow, SharePacket packet)
    {
        Guid id = packet.id;
        try
        {
            if (await DecideClipboardAsync(session, flow, packet).ConfigureAwait(false) is not { } answer) return;
            await SendShareAsync(session, new("reply", ClipboardShare, answer.Id, answer.Status, answer.Reason)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[SHARE] The clipboard could not be shared with {session.Peer.Name}: {ex.Message}");
            await SendShareAsync(session, new("reply", ClipboardShare, id, "failed")).ConfigureAwait(false);
        }
    }

    // Null when the request was withdrawn or the call ended: nobody is waiting for the answer.
    private async Task<(Guid Id, string Status, string? Reason)?> DecideClipboardAsync(VoiceCallSession session, ClipFlow flow, SharePacket packet)
    {
        var peer = session.Peer;
        Guid id = packet.id;
        var permission = _qcc.Permission(peer, flow.Capability);
        Guid mine;
        bool running;
        ShareGrant given;
        lock (_shareGate) (mine, running, given) = (flow.Id, flow.Active, session.ClipGrant(flow));
        // Both asked for the same thing at once: both agree, and both choose the same identifier.
        if (mine != Guid.Empty)
            return ActivateClipboard(session, flow, mine.CompareTo(id) > 0 ? mine : id, given != ShareGrant.None ? given : ShareGrant.Local, resumed: running || given != ShareGrant.None)
                ? (id, "active", null) : (id, "denied", null);
        if (permission.Denied) return (id, "denied", null);
        if (!ClipboardWorks(LocalClipboardAvailability)) return (id, "unavailable", LocalClipboardAvailability);
        if (packet.status == "resume")
            return given != ShareGrant.None && ActivateClipboard(session, flow, id, given, resumed: true) ? (id, "active", null) : (id, "denied", null);
        if (ControlAllowsClipboard(session)) return ActivateClipboard(session, flow, id, ShareGrant.Control) ? (id, "active", null) : (id, "denied", null);
        if (permission.Allowed)
        {
            if (!ActivateClipboard(session, flow, id, ShareGrant.Automatic)) return (id, "denied", null);
            ClipboardTaken?.Invoke(peer, flow.Sending ? "Recibe lo que copies en este equipo, con el permiso que le diste."
                : "Lo que copie en su equipo se puede pegar en este, con el permiso que le diste.");
            return (id, "active", null);
        }
        string? answer = await AskPersonAsync(session, flow.Question, flow.Capability, ClipboardShare, id,
            flow.Sending ? ClipboardReadRequestId : ClipboardWriteRequestId, "Portapapeles", flow.Sending
                ? "Quiere recibir el texto que copies a partir de ahora. Lo que ya tenías copiado no se envía."
                : "Quiere que lo que copie en su equipo se pueda pegar en este. Sustituye lo que tengas copiado.").ConfigureAwait(false);
        return answer switch
        {
            null => null,
            "accepted" => ActivateClipboard(session, flow, id, flow.Question.Answered ? ShareGrant.Local : ShareGrant.Asked) ? (id, "active", null) : (id, "denied", null),
            "timeout" => (id, "denied", "timeout"),
            _ => (id, answer, null)
        };
    }

    // The sender brings back what this call was sending before its connection was recovered.
    private async Task ResumeClipboardAsync(VoiceCallSession session)
    {
        var flow = session.ClipOut;
        Guid id = Guid.NewGuid();
        lock (_shareGate)
        {
            if (flow.Active || flow.Id != Guid.Empty || session.ClipGrant(flow) == ShareGrant.None) return;
            if (!ClipboardPermitted(session, flow)) { session.SetClipGrant(flow, ShareGrant.None); return; }
            flow.Id = id;
        }
        ChangeClipboard(session);
        await SendShareAsync(session, new("offer", ClipboardShare, id, "resume")).ConfigureAwait(false);
    }

    private void ChangeClipboard(VoiceCallSession session)
    {
        ChangeShares();
        ControlClipboardChanged(session);
    }

    // ---- Reading and writing the clipboard of this computer, one thing at a time ----

    private void WakeClipboard()
    {
        lock (_shareGate)
        {
            if (!_clipRunning && ActiveCalls.Values.Any(UsesClipboard)) { _clipRunning = true; _ = Task.Run(RunClipboardAsync); }
            else if (_clipWake.CurrentCount == 0) _clipWake.Release();
        }
    }

    private bool UsesClipboard(VoiceCallSession session) => session.Owner == this && (session.ClipOut.Active || session.ClipIn.Active);

    private async Task RunClipboardAsync()
    {
        while (true)
        {
            lock (_shareGate)
                if (!ActiveCalls.Values.Any(UsesClipboard)) { _clipRunning = false; _clipIncoming = null; return; }
            try
            {
                await WriteIncomingClipboardAsync().ConfigureAwait(false);
                await SendCopiedAsync().ConfigureAwait(false);
            }
            catch (Exception ex) { QuicPunchLog.Recovered("The shared clipboard", ex); }
            await _clipWake.WaitAsync(ClipboardInterval).ConfigureAwait(false);
        }
    }

    // A program that does not answer keeps the clipboard busy: nobody else asks for it until it does.
    private async Task<T?> UseClipboardAsync<T>(Func<IRemoteSessionClipboard, Task<T?>> use)
    {
        if (RemoteSessionClipboard is not { } clipboard || !await _clipAccess.WaitAsync(ClipboardAnswer).ConfigureAwait(false)) return default;
        Task<T?> work;
        try { work = use(clipboard); }
        catch { _clipAccess.Release(); throw; }
        _ = work.ContinueWith(_ => _clipAccess.Release(), TaskScheduler.Default);
        try { return await work.WaitAsync(ClipboardAnswer).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException) { return default; }
    }

    private async Task SendCopiedAsync()
    {
        if (RemoteSessionClipboard is not { CanWatch: true }) return;
        var sessions = ActiveCalls.Values.Where(session => session.Owner == this && session.ClipOut.Active).ToArray();
        foreach (var session in sessions) RefreshClipboard(session);
        if (sessions.Length == 0) return;
        long? known = sessions[0].ClipSeen;
        if (sessions.Any(session => session.ClipSeen != known)) known = null;
        if (await UseClipboardAsync(clipboard => clipboard.ReadAsync(known ?? -1)).ConfigureAwait(false) is not { } copied) return;
        foreach (var session in sessions) SendCopied(session, copied, byHand: false);
    }

    // Null when it goes, or why it does not.
    private string? SendCopied(VoiceCallSession session, ClipboardContent copied, bool byHand)
    {
        string? issue = copied.Private ? "Lo último que has copiado está marcado como privado y no se ha enviado."
            : copied.TooLarge ? "Lo último que has copiado pasa de 1 MB y no se ha enviado."
            : byHand && copied.Text == null ? "No hay texto copiado." : null;
        bool noted;
        lock (_shareGate)
        {
            if (!session.ClipOut.Active) return "Este contacto ya no recibe lo que copias.";
            bool first = session.ClipSeen == null;
            if (!byHand && session.ClipSeen == copied.Sequence) return null;
            session.ClipSeen = copied.Sequence;
            // What was there before sharing stays here.
            if (!byHand && first) return null;
            noted = session.ClipOut.Reason != issue;
            session.ClipOut.Reason = issue;
            if (issue == null && copied.Text is { } text && !text.Contains('\0') && (byHand || !session.KnowsText(text))) QueueText(session, text);
        }
        if (noted) ChangeClipboard(session);
        return issue;
    }

    /// <summary>What is copied right now, because the person here chooses to send it.</summary>
    internal async Task SendCopiedNowAsync(Guid peerId)
    {
        var session = ClipboardSession(peerId);
        if (!session.ClipOut.Active) throw new ArgumentException("Este contacto no recibe lo que copias.");
        var copied = await UseClipboardAsync(clipboard => clipboard.ReadAsync()).ConfigureAwait(false)
            ?? throw new ArgumentException("El portapapeles está ocupado. Inténtalo otra vez.");
        if (SendCopied(session, copied, byHand: true) is { } issue) throw new ArgumentException(issue);
    }

    // Text that a page has read by itself, during a remote control.
    private void SendText(VoiceCallSession session, string text)
    {
        lock (_shareGate)
            if (session.ClipOut.Active && !session.KnowsText(text)) QueueText(session, text);
    }

    // GTK gives back the lines of Windows with its own ending. It is still the text that arrived.
    private static bool SameText(string? text, string? known) =>
        text == known || text != null && known != null && text.ReplaceLineEndings("\n") == known.ReplaceLineEndings("\n");

    // Under the lock. Only the last text matters: a slow connection does not delay the others nor store copies.
    private void QueueText(VoiceCallSession session, string text)
    {
        session.Intents.ClipKnown = text;
        Volatile.Write(ref session.ClipOutgoing, text);
        if (Interlocked.Exchange(ref session.ClipPumping, 1) == 0) _ = Task.Run(() => PumpTextAsync(session));
    }

    private async Task PumpTextAsync(VoiceCallSession session)
    {
        var flow = session.ClipOut;
        try
        {
            while (Interlocked.Exchange(ref session.ClipOutgoing, null) is { } text)
            {
                byte[] data = Encoding.UTF8.GetBytes(text);
                int parts = (data.Length + ClipPartBytes - 1) / ClipPartBytes;
                Guid id = flow.Id;
                // In parts, so that the voice that shares this connection is not left waiting.
                for (int part = 0; part < parts && Volatile.Read(ref session.ClipOutgoing) == null; part++)
                {
                    if (!flow.Active || flow.Id != id || !IsCurrentCall(session)) break;
                    if (!ClipboardPermitted(session, flow)) { RefreshClipboard(session); break; }
                    byte[] piece = data.AsSpan(part * ClipPartBytes, Math.Min(ClipPartBytes, data.Length - part * ClipPartBytes)).ToArray();
                    await SendShareAsync(session, new("content", ClipboardShare, id, data: piece, part: part, parts: parts)).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Volatile.Write(ref session.ClipPumping, 0);
            if (Volatile.Read(ref session.ClipOutgoing) != null && Interlocked.Exchange(ref session.ClipPumping, 1) == 0) _ = Task.Run(() => PumpTextAsync(session));
        }
    }

    private void ReceiveClipboardPart(VoiceCallSession session, SharePacket packet)
    {
        var flow = session.ClipIn;
        if (!flow.Active || flow.Id != packet.id || packet.data is not { Length: > 0 and <= ClipPartBytes } data ||
            packet.parts is < 1 or > ClipboardContent.MaxBytes / ClipPartBytes) return;
        if (!ClipboardPermitted(session, flow)) { RefreshClipboard(session); return; }
        if (packet.part == 0) { session.ClipParts = new(); session.ClipNext = 0; session.ClipTotal = packet.parts; }
        if (session.ClipParts is not { } received || packet.part != session.ClipNext || packet.parts != session.ClipTotal) { session.ClipParts = null; return; }
        received.Write(data);
        if (++session.ClipNext < session.ClipTotal) return;
        session.ClipParts = null;
        string text;
        try { text = StrictUtf8.GetString(received.GetBuffer(), 0, (int)received.Length); }
        catch (DecoderFallbackException) { return; }
        if (text.Contains('\0')) return;
        lock (_shareGate) _clipIncoming = (session, text, 0);
        WakeClipboard();
    }

    private async Task WriteIncomingClipboardAsync()
    {
        (VoiceCallSession Session, string Text, int Attempts) incoming;
        lock (_shareGate)
        {
            // Without a window to write it, the last text waits for one.
            if (_clipIncoming is not { } next || _clipboard == null) return;
            incoming = next;
            _clipIncoming = null;
        }
        var (session, text, attempts) = incoming;
        bool Permitted() => IsCurrentCall(session) && session.ClipIn.Active && ClipboardPermitted(session, session.ClipIn);
        if (!Permitted()) return;
        // Also if the system answers too late: this text must never look like something copied here.
        lock (_shareGate) foreach (var intents in KnownIntents()) intents.ClipKnown = text;
        long? sequence = await UseClipboardAsync(clipboard => clipboard.WriteAsync(text, Permitted)).ConfigureAwait(false);
        if (sequence.HasValue) ClipboardWritten(text, sequence.Value);
        else if (Permitted())
            lock (_shareGate)
            {
                // Another program had it open. A newer text, if there is one, has taken its place.
                if (attempts < 10) _clipIncoming ??= (session, text, attempts + 1);
                else session.ClipIn.Reason = "No se ha podido cambiar el portapapeles de este equipo.";
            }
    }

    // What arrives from one contact was not copied here: it goes neither back nor to the others.
    private void ClipboardWritten(string text, long sequence)
    {
        lock (_shareGate)
            foreach (var intents in KnownIntents()) { intents.ClipSeen = sequence; intents.ClipKnown = text; }
        lock (_remoteInputGate)
            if (_remoteInput is { } control) { control.LastLocalClipboard = text; control.ClipboardBaseline = true; }
    }
}
