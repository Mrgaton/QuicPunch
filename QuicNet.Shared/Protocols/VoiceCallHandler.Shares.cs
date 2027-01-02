// What a connection carries besides the voice and the picture, one flow per kind and direction: who sends it, who asked
// for it and the messages that agree on it. Here, the sound of the computer without its screen; the clipboard has its own file.
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using QuicNet.Serialization;
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Permissions;
using QuicPunch.Helpers;

namespace QuicNet.Protocols;

/// <param name="kinds">What the sender of a "hello" can share: "available", or why not ("screen", "unsupported").</param>
/// <param name="epoch">Of the media that belongs to this flow; 0 when nothing is being sent.</param>
/// <param name="revision">States may be written out of order. The highest one is the current one.</param>
internal sealed record SharePacket(string action, string? kind = null, Guid id = default, string? status = null,
    string? reason = null, int version = 0, uint epoch = 0, long revision = 0, Dictionary<string, string>? kinds = null,
    byte[]? data = null, int part = 0, int parts = 0);

/// <param name="sending">"off", "active" or "screen" when it goes with the picture.</param>
/// <param name="automatic">It started because the contact has the permission, without asking here.</param>
/// <param name="receiving">"off", "waiting" or "active".</param>
/// <param name="reason">Why the last attempt to receive it did not work, ready to be shown.</param>
internal sealed record SoundShareStatus(string sending, bool automatic, string receiving, string? reason, string? unavailable, float volume);
internal sealed record PeerShareStatus(string peerId, string peerName, bool supported, SoundShareStatus audio, ClipboardShareStatus clipboard);
/// <param name="audioUnavailable">Why this computer cannot send its sound, or null. The same for its clipboard.</param>
/// <param name="clipboardManual">This device only sends what somebody chooses here.</param>
internal sealed record ShareStatus(long revision, string? audioUnavailable, string? clipboardUnavailable, bool clipboardManual, PeerShareStatus[] peers);

internal sealed partial class VoiceCallHandler
{
    public const byte FrameTypeShare = 0x33;
    private const int ShareVersion = 1, MaxSharePacket = 4096;
    private const string AudioShare = "audio";
    // Separates the epochs of this flow from those of the picture, which can be running at the same time.
    private const uint SoundEpochFlag = 0x8000_0000;
    private static readonly Guid SoundRequestId = Guid.Parse("c0b8f6b1-6a0e-4a86-9a7b-3f0b5a4de201");
    private static readonly TimeSpan ShareRequestRepeat = TimeSpan.FromSeconds(10);
    internal TimeSpan ShareRequestTimeout { get; set; } = TimeSpan.FromSeconds(45);

    // Its own encoder: the one of the screen may be fed by the browser or by Android at the same time.
    private static readonly ScreenAudioEncoder SoundOutput = new();
    private static readonly QuicPunch.Audio.RecentAudioFrames RecentSound = new();

    /// <summary>Who started a flow, which decides what ends it. Control is what was allowed with the mouse and the keyboard.</summary>
    internal enum ShareGrant { None, Local, Asked, Automatic, Control }
    // Transport recovery keeps the logical call, and with it what was being sent. A new call starts with nothing.
    internal sealed class ShareIntents
    {
        internal volatile ShareGrant Sound, ClipOut, ClipIn;
        internal long? ClipSeen;
        internal string? ClipKnown;
    }
    private readonly ConcurrentDictionary<(Guid Peer, Guid Call), ShareIntents> _shareIntents = new();
    private readonly object _shareGate = new();
    private long _shareRevision;

    /// <summary>What a contact has asked the person at this computer.</summary>
    internal sealed class ShareQuestion
    {
        internal CancellationTokenSource? Pending;
        internal Guid Id;
        internal long Next;
        /// <summary>The person here did by itself what was being asked.</summary>
        internal volatile bool Answered;
    }

    internal event Action? SharesChanged;
    /// <summary>A contact asks for something that needs this permission, and afterwards that the question is over.</summary>
    internal event Action<PeerInfo, string, bool>? ShareAsked;
    /// <summary>A contact starts listening to this computer with its permission, without asking here.</summary>
    internal event Action<PeerInfo>? SoundTaken;
    /// <summary>A contact starts sending the sound of its computer without having been asked for it.</summary>
    internal event Action<PeerInfo>? SoundOffered;
    /// <summary>Sound that was being sent has stopped for a reason that nobody here chose.</summary>
    internal event Action<PeerInfo, string>? SoundInterrupted;
    /// <summary>Whether a window can play sound in step with the picture. Without one, this process plays it.</summary>
    internal Func<bool>? HasPlaybackWindow { get; set; }
    internal Func<Func<byte[], Task>, Task<ISystemAudioCapture>> StartSoundCapture { get; set; } = SystemAudioCapture.StartAsync;
    internal Func<bool> SoundCaptureSupported { get; set; } = () => SystemAudioCapture.IsSupported;

    private string LocalSoundAvailability => SoundCaptureSupported() ? "available" : GetPlatformScreenCapture?.Invoke() != null ? "screen" : "unsupported";

    public sealed partial class VoiceCallSession
    {
        private readonly ShareIntents _shares;
        private uint _soundEpochs, _soundSequence, _receivedSound;
        private AudioRun _soundRun;
        private ScreenAudioDecoder? _soundDecoder;
        internal VoiceCallHandler Owner => _owner;
        /// <summary>0 until the contact says what it can share; older versions never do.</summary>
        internal int RemoteShareVersion;
        internal volatile string RemoteSound = "unsupported";
        internal uint SoundEpoch, RemoteSoundEpoch, EndedSoundEpoch;
        internal long RemoteShareRevision;
        internal Guid SoundRequest;
        internal string? SoundReason;
        internal readonly ShareQuestion SoundQuestion = new();
        private ShareGrant SoundGrantValue { get => _shares.Sound; set => _shares.Sound = value; }
        internal bool SoundWanted => SoundGrantValue != ShareGrant.None;
        internal bool SoundAutomatic => SoundGrantValue == ShareGrant.Automatic;
        internal bool SoundByContact => SoundGrantValue is ShareGrant.Asked or ShareGrant.Automatic;
        internal void WantSound(bool byContact, bool automatic) =>
            SoundGrantValue = !byContact ? ShareGrant.Local : automatic ? ShareGrant.Automatic : ShareGrant.Asked;
        internal void ForgetSound() => SoundGrantValue = ShareGrant.None;

        internal void BeginSound()
        {
            lock (_mediaGate)
            {
                _soundSequence = 0; _soundRun = default;
                Volatile.Write(ref SoundEpoch, SoundEpochFlag | ++_soundEpochs);
            }
        }

        internal bool BeginRemoteSound(uint epoch)
        {
            lock (_mediaGate)
            {
                if ((epoch & SoundEpochFlag) == 0 || epoch <= EndedSoundEpoch || epoch == RemoteSoundEpoch) return false;
                _receivedSound = 0;
                _soundDecoder?.Reset();
                Volatile.Write(ref RemoteSoundEpoch, epoch);
                return true;
            }
        }

        internal void EndRemoteSound()
        {
            lock (_mediaGate)
            {
                if (RemoteSoundEpoch != 0) Volatile.Write(ref EndedSoundEpoch, RemoteSoundEpoch);
                Volatile.Write(ref RemoteSoundEpoch, 0);
            }
        }

        internal bool AcceptSound(uint sequence, uint epoch)
        {
            lock (_mediaGate)
            {
                if (epoch != RemoteSoundEpoch || sequence <= _receivedSound) return false;
                _receivedSound = sequence;
                return true;
            }
        }

        internal byte[] DecodeSound(byte[] packet) => LazyInitializer.EnsureInitialized(ref _soundDecoder, () => new()).Decode(packet);

        internal Task SendSoundAsync(byte[] framed, byte[][] previous)
        {
            byte[] packet = AddCopies(ref _soundRun, framed, previous, ScreenAudioCopies, ScreenAudioDecoder.MaximumPacketBytes, ScreenAudioFormat.FrameMs);
            return Connection.IsNativeQuic ? SendMediaAsync(FrameTypeScreenShareOpusAudio, packet, sound: true)
                : SendFrameAsync(FrameTypeScreenShareOpusAudio, packet);
        }
    }

    private static bool IsCurrentCall(VoiceCallSession session) =>
        ActiveCalls.TryGetValue(session.Peer.Id, out var current) && ReferenceEquals(current, session);

    private VoiceCallSession ShareSession(Guid peerId)
    {
        if (!ActiveCalls.TryGetValue(peerId, out var session) || session.Owner != this) throw new ArgumentException("La llamada ha terminado.");
        if (session.RemoteShareVersion == 0)
            throw new ArgumentException($"{session.Peer.Name} tiene que actualizar QuicNet para compartir el sonido del equipo.");
        return session;
    }

    private void ChangeShares()
    {
        Interlocked.Increment(ref _shareRevision);
        SharesChanged?.Invoke();
    }

    private static string? SoundUnavailable(string availability, string? name = null) => availability switch
    {
        "available" => null,
        "screen" => name == null ? "En este dispositivo el sonido solo se puede compartir junto con la pantalla."
            : $"El dispositivo de {name} solo puede enviar su sonido junto con la pantalla. Pide que la comparta.",
        _ => name == null ? "Este equipo no permite separar su sonido de la voz de la llamada."
            : $"El equipo de {name} no puede separar su sonido de la voz de la llamada."
    };

    internal ShareStatus GetShareStatus()
    {
        var peers = ActiveCalls.Values.Where(session => session.Owner == this).Select(session =>
        {
            string name = session.Peer.Name ?? "Contacto";
            string sending = session.SoundEpoch != 0 ? "active" : ScreenSoundReaches(session) ? "screen" : "off";
            string receiving = session.RemoteSoundEpoch != 0 ? "active" : session.SoundRequest != Guid.Empty ? "waiting" : "off";
            bool supported = session.RemoteShareVersion > 0;
            return new PeerShareStatus(session.Peer.Id.ToString(), name, supported, new(sending, session.SoundAutomatic, receiving,
                session.SoundReason, supported ? SoundUnavailable(session.RemoteSound, name) : null, AudioService.GetSoundVolume(session.Peer.Id)),
                ClipboardStatus(session, name));
        }).ToArray();
        return new(Interlocked.Read(ref _shareRevision), SoundUnavailable(LocalSoundAvailability), ClipboardUnavailable(LocalClipboardAvailability),
            LocalClipboardAvailability == "manual", peers);
    }

    /// <summary>True when somebody hears this computer, with or without its screen.</summary>
    internal bool SendsSound => ActiveCalls.Values.Any(session => session.Owner == this && (session.SoundEpoch != 0 || ScreenSoundReaches(session)));

    private bool ScreenSoundReaches(VoiceCallSession session) => IsLocalScreenSharing && session.SupportsOpusScreenAudio && CanReceiveLocalScreen(session) &&
        (_screenAudioShare != null || PlatformScreenProfile != null && GetPlatformScreenOptions?.Invoke()?.ShareAudio == true);

    /// <summary>The person at this computer sends its sound. It needs nobody's permission.</summary>
    internal async Task StartSoundAsync(Guid peerId)
    {
        var session = ShareSession(peerId);
        await SendSoundToAsync(session, byContact: false, automatic: false).ConfigureAwait(false);
        CancelQuestion(session.SoundQuestion); // Whoever was waiting for an answer already has it.
    }

    internal async Task StopSoundAsync(Guid peerId)
    {
        if (!ActiveCalls.TryGetValue(peerId, out var session) || session.Owner != this) return;
        if (session.SoundEpoch != 0) await StopSoundToAsync(session).ConfigureAwait(false);
        else if (_screenAudioShare != null && ScreenSoundReaches(session)) await StopSystemAudioAsync().ConfigureAwait(false);
        else if (ScreenSoundReaches(session)) throw new ArgumentException("Este sonido va con la pantalla. Deja de compartirla para cortarlo.");
    }

    internal async Task StopAllSoundAsync()
    {
        foreach (var session in ActiveCalls.Values.Where(session => session.Owner == this && session.SoundEpoch != 0).ToArray())
            await StopSoundToAsync(session).ConfigureAwait(false);
        if (_screenAudioShare != null) await StopSystemAudioAsync().ConfigureAwait(false);
    }

    internal async Task RequestSoundAsync(Guid peerId)
    {
        var session = ShareSession(peerId);
        if (SoundUnavailable(session.RemoteSound, session.Peer.Name ?? "tu contacto") is { } issue) throw new ArgumentException(issue);
        Guid id = Guid.NewGuid();
        lock (_shareGate)
        {
            if (session.RemoteSoundEpoch != 0 || session.SoundRequest != Guid.Empty) return;
            session.SoundRequest = id;
            session.SoundReason = null;
        }
        ChangeShares();
        await SendShareAsync(session, new("request", AudioShare, id)).ConfigureAwait(false);
        _ = ExpireAsync();

        async Task ExpireAsync()
        {
            try { await Task.Delay(ShareRequestTimeout + TimeSpan.FromSeconds(5), session.CancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            FinishSoundRequest(session, id, $"{session.Peer.Name} no ha contestado.");
        }
    }

    /// <summary>Also withdraws a request that nobody has answered.</summary>
    internal async Task StopReceivingSoundAsync(Guid peerId)
    {
        if (!ActiveCalls.TryGetValue(peerId, out var session) || session.Owner != this) return;
        lock (_shareGate)
        {
            if (session.RemoteSoundEpoch == 0 && session.SoundRequest == Guid.Empty && session.SoundReason == null) return;
            session.SoundRequest = Guid.Empty;
            session.SoundReason = null;
            session.EndRemoteSound();
        }
        AudioService.StopSound(peerId);
        await SendShareAsync(session, new("stop", AudioShare)).ConfigureAwait(false);
        ChangeShares();
    }

    private bool FinishSoundRequest(VoiceCallSession session, Guid id, string? reason)
    {
        lock (_shareGate)
        {
            if (session.SoundRequest == Guid.Empty || session.SoundRequest != id) return false;
            session.SoundRequest = Guid.Empty;
            session.SoundReason = reason;
        }
        ChangeShares();
        return true;
    }

    private async Task SendSoundToAsync(VoiceCallSession session, bool byContact, bool automatic)
    {
        if (SoundUnavailable(LocalSoundAvailability) is { } issue) throw new ArgumentException(issue);
        await _screenAudioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await EnsureSoundCaptureAsync().ConfigureAwait(false);
            lock (_shareGate)
            {
                // The call or the permission may have ended while the capture was starting.
                if (!IsCurrentCall(session)) throw new ArgumentException("La llamada ha terminado.");
                if (byContact && _qcc.Permission(session.Peer, PermissionCatalog.AudioListen) is var permission && (permission.Blocked || automatic && !permission.Allowed))
                    throw new UnauthorizedAccessException("El permiso se ha retirado.");
                if (session.SoundEpoch == 0) session.BeginSound();
                // What the person here started does not end with a permission that it never used.
                if (!byContact || !session.SoundWanted || session.SoundByContact) session.WantSound(byContact, automatic);
            }
        }
        finally
        {
            await DropSoundCaptureAsync().ConfigureAwait(false);
            _screenAudioGate.Release();
        }
        await SendSoundStateAsync(session).ConfigureAwait(false);
        ChangeShares();
    }

    private async Task StopSoundToAsync(VoiceCallSession session, string? reason = null)
    {
        lock (_shareGate)
        {
            if (session.SoundEpoch == 0 && !session.SoundWanted) return;
            session.ForgetSound();
            Volatile.Write(ref session.SoundEpoch, 0);
        }
        await SendSoundStateAsync(session, reason).ConfigureAwait(false);
        ChangeShares();
        await ReleaseSoundCaptureAsync().ConfigureAwait(false);
    }

    private Task SendSoundStateAsync(VoiceCallSession session, string? reason = null)
    {
        SharePacket packet;
        lock (_shareGate) packet = new("state", AudioShare, reason: reason, epoch: session.SoundEpoch, revision: Interlocked.Increment(ref _shareRevision));
        return SendShareAsync(session, packet);
    }

    private static Task SendShareAsync(VoiceCallSession session, SharePacket packet) =>
        session.SendFrameAsync(FrameTypeShare, JsonSerializer.SerializeToUtf8Bytes(packet, SharedJson.Options));

    private async Task SendShareHelloAsync(VoiceCallSession session)
    {
        try
        {
            using var check = CancellationTokenSource.CreateLinkedTokenSource(session.CancellationToken);
            check.CancelAfter(TimeSpan.FromSeconds(10));
            await SystemAudioCapture.CheckAsync(false, check.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { QuicPunchLog.Recovered("The sound of this computer could not be checked", ex); }
        await SendHelloAsync(session).ConfigureAwait(false);
    }

    // Sent again when something of this changes.
    private Task SendHelloAsync(VoiceCallSession session) => SendShareAsync(session, new("hello", version: ShareVersion,
        kinds: new() { [AudioShare] = LocalSoundAvailability, [ClipboardShare] = LocalClipboardAvailability }));

    private bool SoundPermitted(VoiceCallSession session)
    {
        if (!session.SoundByContact) return true;
        var permission = _qcc.Permission(session.Peer, PermissionCatalog.AudioListen);
        return !permission.Blocked && (!session.SoundAutomatic || permission.Allowed);
    }

    /// <summary>Stops what a contact could hear only by a permission that has just been withdrawn.</summary>
    internal void RefreshShares()
    {
        foreach (var session in ActiveCalls.Values)
        {
            if (session.Owner != this) continue;
            if (session.SoundEpoch != 0 && !SoundPermitted(session)) _ = Task.Run(() => StopSoundToAsync(session, "revoked"));
            RefreshClipboard(session);
        }
    }

    /// <summary>Takes the same stereo PCM16 as the sound of a screen and sends it to whoever listens without one.</summary>
    private async Task SendSoundAsync(byte[] pcm)
    {
        var listeners = ActiveCalls.Values.Where(session => session.Owner == this && Volatile.Read(ref session.SoundEpoch) != 0).ToList();
        if (listeners.Count == 0) return;
        if (listeners.RemoveAll(session => !SoundPermitted(session)) > 0) RefreshShares();
        if (listeners.Count == 0) return;
        foreach (byte[] packet in SoundOutput.Encode(pcm))
        {
            byte[][] previous;
            lock (RecentSound) { previous = RecentSound.Snapshot(); RecentSound.Add(packet); }
            foreach (var session in listeners) await session.SendSoundAsync(packet, previous).ConfigureAwait(false);
        }
    }

    private void DeliverSound(VoiceCallSession session, byte[] payload)
    {
        if (!IsCurrentCall(session)) return;
        byte[] pcm = session.DecodeSound(payload);
        if (pcm.Length == 0) return;
        // With the picture on screen, the window plays it in step with the video and with the volume of that video.
        if (session.IsRemoteScreenSharing && session.ReceiveVideo && session.RemoteVideoKind == "screen" && HasPlaybackWindow?.Invoke() == true)
        {
            AudioService.StopSound(session.Peer.Id);
            OnScreenAudioReceived?.Invoke(session.Peer, pcm);
        }
        else AudioService.EnqueueSound(session.Peer.Id, pcm);
    }

    private void ReceiveShare(VoiceCallSession session, byte[] payload)
    {
        if (payload.Length > MaxClipPacket) return;
        SharePacket? packet;
        try { packet = JsonSerializer.Deserialize<SharePacket>(payload, SharedJson.Options); }
        catch (JsonException) { return; }
        if (packet == null || payload.Length > MaxSharePacket && packet.action != "content" || !IsCurrentCall(session)) return;
        if (packet.action == "hello")
        {
            bool first = session.RemoteShareVersion == 0;
            session.RemoteSound = packet.kinds?.GetValueOrDefault(AudioShare) is "available" or "screen" ? packet.kinds[AudioShare] : "unsupported";
            session.RemoteShareVersion = Math.Max(1, packet.version);
            session.RemoteClipboard = packet.kinds?.GetValueOrDefault(ClipboardShare) is { } clipboard
                ? clipboard is "available" or "manual" or "window" ? clipboard : "unsupported" : null;
            if (first && session.SoundWanted) _ = ResumeSoundAsync(session);
            if (first) _ = ResumeClipboardAsync(session);
            ChangeClipboard(session);
            return;
        }
        if (packet.kind == ClipboardShare) { ReceiveClipboard(session, packet); return; }
        if (packet.kind != AudioShare || session.RemoteShareVersion == 0) return;
        switch (packet.action)
        {
            case "request" when packet.id != Guid.Empty: _ = AnswerSoundRequestAsync(session, packet.id); break;
            case "reply": ReceiveSoundReply(session, packet); break;
            case "state": ReceiveSoundState(session, packet); break;
            case "stop":
                CancelQuestion(session.SoundQuestion);
                _ = StopSoundToAsync(session);
                break;
        }
    }

    private void ReceiveSoundReply(VoiceCallSession session, SharePacket packet)
    {
        string name = session.Peer.Name ?? "Tu contacto";
        string? reason = packet.status switch
        {
            "waiting" or "active" => null,
            "denied" => packet.reason == "timeout" ? $"{name} no ha contestado." : $"{name} no permite oír el sonido de su equipo.",
            "busy" => "Espera unos segundos antes de volver a pedirlo.",
            "unavailable" => SoundUnavailable(packet.reason ?? "unsupported", name) ?? $"El equipo de {name} no ha podido capturar su sonido.",
            _ => $"{name} no ha podido compartir el sonido."
        };
        // The state that comes with "active" ends the request by itself.
        if (reason != null) FinishSoundRequest(session, packet.id, reason);
    }

    private void ReceiveSoundState(VoiceCallSession session, SharePacket packet)
    {
        bool offered = false;
        lock (_shareGate)
        {
            if (packet.revision <= session.RemoteShareRevision) return;
            session.RemoteShareRevision = packet.revision;
            if (packet.epoch != 0)
            {
                if (!session.BeginRemoteSound(packet.epoch)) return;
                offered = session.SoundRequest == Guid.Empty;
                session.SoundRequest = Guid.Empty;
                session.SoundReason = null;
            }
            else
            {
                if (session.RemoteSoundEpoch == 0) return;
                session.EndRemoteSound();
                session.SoundReason = packet.reason switch
                {
                    "revoked" => $"{session.Peer.Name} ha retirado el permiso.",
                    "failed" => $"El equipo de {session.Peer.Name} ha dejado de capturar su sonido.",
                    _ => null
                };
            }
        }
        AudioService.StopSound(session.Peer.Id);
        ChangeShares();
        if (offered) SoundOffered?.Invoke(session.Peer);
    }

    private async Task AnswerSoundRequestAsync(VoiceCallSession session, Guid id)
    {
        var peer = session.Peer;
        try
        {
            var reply = await DecideSoundRequestAsync(session, id).ConfigureAwait(false);
            if (reply is not { } answer) return;
            await SendShareAsync(session, new("reply", AudioShare, id, answer.Status, answer.Reason)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[SHARE] The sound could not be shared with {peer.Name}: {ex.Message}");
            await SendShareAsync(session, new("reply", AudioShare, id, ex is UnauthorizedAccessException ? "denied" : "unavailable", "available")).ConfigureAwait(false);
        }
    }

    // Null when the request was withdrawn or the call ended: nobody is waiting for the answer.
    private async Task<(string Status, string? Reason)?> DecideSoundRequestAsync(VoiceCallSession session, Guid id)
    {
        var peer = session.Peer;
        if (session.SoundEpoch != 0) { await SendSoundStateAsync(session).ConfigureAwait(false); return ("active", null); }
        var permission = _qcc.Permission(peer, PermissionCatalog.AudioListen);
        if (permission.Denied) return ("denied", null);
        if (LocalSoundAvailability is var availability && availability != "available") return ("unavailable", availability);
        if (permission.Allowed)
        {
            await SendSoundToAsync(session, byContact: true, automatic: true).ConfigureAwait(false);
            SoundTaken?.Invoke(peer);
            return ("active", null);
        }

        string? answer = await AskPersonAsync(session, session.SoundQuestion, PermissionCatalog.AudioListen, AudioShare, id, SoundRequestId, "Sonido del equipo",
            "Quiere oír lo que suena en este equipo. Tu micrófono no cambia.").ConfigureAwait(false);
        if (session.SoundEpoch != 0) return ("active", null);
        if (answer == null) return null;
        if (answer != "accepted") return answer == "timeout" ? ("denied", "timeout") : (answer, null);
        await SendSoundToAsync(session, byContact: true, automatic: false).ConfigureAwait(false);
        return ("active", null);
    }

    /// <summary>"accepted", "denied", "timeout" or "busy". Null when it was withdrawn or the call ended.</summary>
    private async Task<string?> AskPersonAsync(VoiceCallSession session, ShareQuestion question, string capability, string kind, Guid id,
        Guid protocol, string title, string detail)
    {
        var peer = session.Peer;
        if (!peer.TryGetCertificateHash(out var pin)) return "denied";
        using var ask = CancellationTokenSource.CreateLinkedTokenSource(session.CancellationToken);
        lock (_shareGate)
        {
            if (question.Pending != null || Environment.TickCount64 < question.Next) return "busy";
            question.Pending = ask;
            question.Id = id;
            question.Answered = false;
        }
        long started = Environment.TickCount64;
        try
        {
            await SendShareAsync(session, new("reply", kind, id, "waiting")).ConfigureAwait(false);
            ShareAsked?.Invoke(peer, capability, true);
            var request = new HandshakeRequest(Guid.NewGuid(), protocol, peer.ActiveEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0), peer.Id, pin, peer.ActiveTransport)
            { Capability = capability, Title = title, Detail = detail };
            var decision = await _qcc.Manager.WaitForDecisionAsync(request, ShareRequestTimeout, true, ask.Token).ConfigureAwait(false);
            if (question.Answered) return "accepted";
            if (ask.IsCancellationRequested) return null;
            return decision.Accepted ? "accepted" : Environment.TickCount64 - started >= ShareRequestTimeout.TotalMilliseconds - 500 ? "timeout" : "denied";
        }
        finally
        {
            ShareAsked?.Invoke(peer, capability, false);
            lock (_shareGate)
            {
                question.Pending = null;
                question.Id = Guid.Empty;
                question.Next = Environment.TickCount64 + (long)ShareRequestRepeat.TotalMilliseconds;
            }
        }
    }

    private void CancelQuestion(ShareQuestion question)
    {
        // Under the same lock that removes it, so it cannot have been disposed of yet.
        CancellationTokenSource? pending;
        lock (_shareGate) pending = question.Pending;
        try { pending?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task ResumeSoundAsync(VoiceCallSession session)
    {
        try
        {
            if (!SoundPermitted(session)) { session.ForgetSound(); ChangeShares(); return; }
            await SendSoundToAsync(session, session.SoundByContact, session.SoundAutomatic).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!IsCurrentCall(session)) return; // The next connection of this call tries again.
            session.ForgetSound();
            ChangeShares();
            SoundInterrupted?.Invoke(session.Peer, ex.Message);
        }
    }

    private void ForgetShares(SessionStateChange change)
    {
        if (change.ProtocolId == ProtocolId && change.State == SessionState.Closed) _shareIntents.TryRemove((change.PeerId, change.SessionId), out _);
    }
}
