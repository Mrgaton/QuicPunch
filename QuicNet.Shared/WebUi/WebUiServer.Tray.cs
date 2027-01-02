// Estado y acciones del menú de la bandeja: lo que se puede hacer sin abrir la ventana, con las reglas de la interfaz.
using QuicNet.Protocols;
using QuicPunch;

namespace QuicNet.WebUi;

internal sealed record TrayContact(Guid Id, string Name, int Unread = 0);
internal sealed record TrayCall(Guid Id, string Name, bool Reconnecting = false);
internal sealed record TrayState
{
    /// <summary>Until the first setup is finished there is nothing to offer besides opening the window.</summary>
    public bool Ready { get; init; }
    public (Guid RequestId, string Name)[] IncomingCalls { get; init; } = [];
    public TrayCall[] OutgoingCalls { get; init; } = [];
    public TrayCall[] Calls { get; init; } = [];
    public bool Muted { get; init; }
    public bool Deafened { get; init; }
    /// <summary>"screen", "camera" or null when nothing is being sent.</summary>
    public string? SharedVideo { get; init; }
    /// <summary>Somebody hears this computer, with or without its screen.</summary>
    public bool SharedSound { get; init; }
    /// <summary>Somebody receives what is copied here.</summary>
    public bool SharedClipboard { get; init; }
    public TrayContact[] Unread { get; init; } = [];
    public TrayContact[] Connected { get; init; } = [];
    public bool DoNotDisturb { get; init; }
    public DateTimeOffset? DoNotDisturbUntil { get; init; }
    public string? UpdateStage { get; init; }
    public string? UpdateVersion { get; init; }
}

public sealed partial class WebUiServer
{
    internal TrayState ReadTrayState()
    {
        if (_qcc == null || _preferences?.Snapshot() is not { OnboardingCompleted: true } preferences) return new();
        var trusted = _qcc.AvailablePeers.Values.Where(_qcc.IsTrustedPeer).ToDictionary(peer => peer.Id, ContactName);
        // Quien escribió puede no estar conectado ahora.
        var known = new Dictionary<Guid, string>(trusted);
        foreach (var saved in _qcc.PeerStore?.SavedPeers ?? [])
            if (_qcc.IsTrustedPeer(saved.CertHash))
                known.TryAdd(new Guid(System.IO.Hashing.XxHash128.Hash(saved.CertHash)),
                    string.IsNullOrWhiteSpace(saved.Name) ? "Un contacto" : saved.Name);
        string Name(Guid id, string? fallback = null) => known.GetValueOrDefault(id) ?? fallback ?? "Un contacto";

        List<TrayContact> unread = [];
        try
        {
            foreach (var (peer, count) in _chatModule?.LoadUnread() ?? [])
                if (Guid.TryParse(peer, out var id) && known.TryGetValue(id, out var name)) unread.Add(new(id, name, count));
        }
        catch (Exception ex) { QuicPunchLog.Recovered("Unread messages not available for the tray menu", ex); }

        var audio = _voiceHandler?.AudioService;
        var notifications = preferences.Notifications;
        var update = Updates?.Status;
        return new()
        {
            Ready = true,
            IncomingCalls = PendingPetitions.Values.Where(item => item.ProtocolId == _voiceHandler?.ProtocolId)
                .Select(item => (item.RequestId, Name(item.PeerId, item.PeerName))).ToArray(),
            OutgoingCalls = _peerModule?.OutgoingCalls().Select(id => new TrayCall(id, Name(id))).ToArray() ?? [],
            Calls = _voiceModule?.CurrentCalls().Select(call => new TrayCall(call.Id, Name(call.Id, call.Name), call.Reconnecting)).ToArray() ?? [],
            Muted = audio?.IsMuted == true,
            Deafened = audio?.IsDeafened == true,
            SharedVideo = VoiceCallHandler.IsLocalScreenSharing ? VoiceCallHandler.LocalVideoKind : null,
            SharedSound = _voiceModule?.SendsSound == true,
            SharedClipboard = _voiceModule?.SendsClipboard == true,
            Unread = unread.ToArray(),
            Connected = trusted.Where(peer => _qcc.TryGetPeerMultiplexer(peer.Key, out var mux) && mux is { IsDisposed: false })
                .Select(peer => new TrayContact(peer.Key, peer.Value)).OrderBy(peer => peer.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            DoNotDisturb = notifications.DoNotDisturb && (notifications.DoNotDisturbUntil is not { } until || DateTimeOffset.Now < until),
            DoNotDisturbUntil = notifications.DoNotDisturbUntil,
            UpdateStage = update?.Stage,
            // With a pinned version, what can be installed is that one, not the newest.
            UpdateVersion = update?.PinnedVersion ?? update?.LatestVersion
        };
    }

    internal static void AnswerCall(Guid requestId, bool accept)
    {
        if (PendingCall(requestId) is not { } call || !TryRespondToCall(call, accept))
            throw new InvalidOperationException("La llamada ya ha terminado.");
    }

    internal void StartCall(Guid peerId) => _peerModule?.StartCall(peerId);
    internal void EndCall(Guid peerId) => _voiceModule?.EndCall(peerId);
    internal void SetMuted(bool muted) => _voiceModule?.SetMuted(muted);
    internal void SetDeafened(bool deafened) => _voiceModule?.SetDeafened(deafened);
    internal Task StopLocalVideoAsync() => _voiceModule?.StopLocalVideoAsync() ?? Task.CompletedTask;
    internal Task StopLocalSoundAsync() => _voiceModule?.StopSoundAsync() ?? Task.CompletedTask;
    internal Task StopLocalClipboardAsync() => _voiceModule?.StopClipboardAsync() ?? Task.CompletedTask;
    internal Task SetDoNotDisturbAsync(bool enabled, DateTimeOffset? until) =>
        _appSettingsModule?.SetDoNotDisturbAsync(enabled, until) ?? Task.CompletedTask;
}
