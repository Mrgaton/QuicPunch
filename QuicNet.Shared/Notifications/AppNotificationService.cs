using System.Collections.Concurrent;
using System.Threading.Channels;
using QuicNet.Settings;

namespace QuicNet.Notifications;

public sealed record AppNotice(string Id, string Category, string Title, string Message, string Url,
    bool Popup, bool Sound, int Volume, string Tone)
{
    public Guid? ChatPeerId { get; init; }
    /// <summary>What the notice is about. The next one with the same tag takes its place instead of piling up.</summary>
    public string? Tag { get; init; }
    /// <summary>"incoming" while a call can be answered, "missed" when nobody answered it, null for everything else.</summary>
    public string? Call { get; init; }
    /// <summary>Who the notice is about, for the interface to show the photo.</summary>
    public Guid? PeerId { get; init; }
    /// <summary>PNG with the photo of that contact, for the system. Null without a photo or when the preview is hidden.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Picture { get; init; }
}
internal sealed record NotificationTestResult(bool success, bool sent, string? reason, string message);
public sealed record NotificationPlatformStatus(bool Enabled, bool SoundEnabled, bool CanOpenSettings, bool SystemControlsSound, string Message,
    bool CanRequestPermission = false);

public sealed record LocalNetworkPermissionStatus(
    [property: System.Text.Json.Serialization.JsonPropertyName("granted")] bool Granted,
    [property: System.Text.Json.Serialization.JsonPropertyName("canRequest")] bool CanRequest,
    [property: System.Text.Json.Serialization.JsonPropertyName("canOpenSettings")] bool CanOpenSettings);

public interface IAppPlatform
{
    bool StartupSupported { get; }
    string Description { get; }
    void SetStartWithSystem(bool enabled);
    string? ElevatedStartupHelp => null;
    Task ChangeStartupAsync(bool enabled, bool elevated, bool wasElevated)
    {
        if (elevated || wasElevated) throw new InvalidDataException("Este sistema no admite el inicio con permisos adicionales.");
        SetStartWithSystem(enabled);
        return Task.CompletedTask;
    }
    Task NotifyAsync(AppNotice notice, bool desktop, CancellationToken ct);
    Task PlayRingtoneAsync(int volume, CancellationToken ct);
    Task PlayOutgoingCallToneAsync(CancellationToken ct) => Task.CompletedTask;
    TimeSpan? GetUserIdleTime() => null;
    NotificationPlatformStatus? GetNotificationStatus(string category = "system") => null;
    bool OpenNotificationSettings() => false;
    bool SupportsBatteryUsageSettings => false;
    Task<bool> OpenBatteryUsageSettingsAsync() => Task.FromResult(false);
    Task RequestNotificationPermissionAsync() => Task.FromException(new NotSupportedException("Usa los ajustes de notificaciones del sistema."));
    LocalNetworkPermissionStatus? GetLocalNetworkPermissionStatus() => null;
    Task RequestLocalNetworkPermissionAsync() => Task.FromException(new NotSupportedException("Este sistema no solicita permiso de red local."));
    bool OpenLocalNetworkPermissionSettings() => false;
    bool SupportsFirewallDiagnostics => false;
    Task<QuicNet.Networking.HostFirewallProfile[]> ReadFirewallStatusAsync(CancellationToken token) =>
        Task.FromException<QuicNet.Networking.HostFirewallProfile[]>(new PlatformNotSupportedException());
    Task<QuicNet.Networking.HostFirewallProfile[]> AllowInFirewallAsync(CancellationToken token) =>
        Task.FromException<QuicNet.Networking.HostFirewallProfile[]>(new PlatformNotSupportedException());
    /// <summary>The call with this id is over: its notice goes away, and does not appear if it was still on its way.</summary>
    void DismissNotification(string id) { }
    /// <summary>What the notice with this tag said is no longer true. A later one with the same tag is shown.</summary>
    void WithdrawNotification(string tag) { }
    /// <summary>A call started or ended, or its microphone was muted. It may come several times in a row.</summary>
    void CallsChanged() { }
    void DismissChatNotifications(Guid peerId) { }
    /// <summary>Somebody is no longer a contact: the system must not keep their name and photo.</summary>
    void ForgetContact(Guid peerId) { }
    /// <summary>Ofrece una imagen PNG a las demás aplicaciones del dispositivo.</summary>
    Task ShareImageAsync(byte[] png, string name) => Task.FromException(new NotSupportedException("Guarda la imagen para enviarla desde este sistema."));
    bool IsInBackground => false;
}

internal sealed partial class AppNotificationService : IDisposable
{
    private static readonly TimeSpan PresenceTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan QueueTimeout = TimeSpan.FromSeconds(10);
    private sealed record ClientPresence(bool Focused, Guid? ChatPeerId, long? Sequence, DateTimeOffset Updated);
    private sealed record QueuedNotice(AppNotice Notice, string? Hash, DateTimeOffset Created, long ChatOpenVersion, bool Seen);

    private readonly AppPreferencesStore _preferences;
    private readonly Action<AppNotice> _broadcast;
    private readonly Channel<QueuedNotice> _queue = Channel.CreateBounded<QueuedNotice>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly Task _ringer;
    private readonly SemaphoreSlim _ringChanged = new(0, 1);
    private bool _ringFocused;
    private readonly SemaphoreSlim _callSound = new(1, 1);
    private readonly object _outgoingGate = new();
    private CancellationTokenSource? _outgoingTone;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new();
    private readonly object _presenceGate = new();
    private readonly Dictionary<string, ClientPresence> _clients = new();
    private readonly Dictionary<Guid, (long Version, DateTimeOffset Opened)> _lastChatOpen = new();
    private long _chatOpenVersion;
    public IAppPlatform? Platform { get; set; }
    /// <summary>The file with the photo of a contact.</summary>
    internal Func<Guid, string?>? PictureOf { get; set; }

    private static Guid? PeerOf(string? certHash) =>
        certHash is { Length: 64 } ? new Guid(System.IO.Hashing.XxHash128.Hash(Convert.FromHexString(certHash))) : null;
    private AppNotice WithPicture(AppNotice notice, NotificationPreferences settings, string? certHash) =>
        settings.Preview && PeerOf(certHash) is { } peer ? notice with { PeerId = peer, Picture = PictureOf?.Invoke(peer) } : notice;
    public AppNotificationService(AppPreferencesStore preferences, Action<AppNotice> broadcast)
    {
        _preferences = preferences; _broadcast = broadcast;
        _preferences.Changed += RingChanged;
        _worker = RunAsync(); _ringer = RingAsync();
    }

    private void RingChanged()
    {
        try { _ringChanged.Release(); } catch (SemaphoreFullException) { }
        if (!OutgoingToneEnabled) StopOutgoingTone();
    }

    internal bool OutgoingToneEnabled => _preferences.Snapshot().OutgoingCallTone;

    internal void SetOutgoingTone(bool enabled) => _preferences.Update(settings => settings.OutgoingCallTone = enabled);

    internal void StopOutgoingTone()
    {
        lock (_outgoingGate) _outgoingTone?.Cancel();
    }

    internal async Task<bool> PlayOutgoingToneAsync(bool preview, CancellationToken ct)
    {
        if (Platform is not { } platform || !CanPlay()) return false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        lock (_outgoingGate)
        {
            if (_outgoingTone != null) return false;
            _outgoingTone = lifetime;
        }
        lifetime.CancelAfter(TimeSpan.FromSeconds(24));
        try
        {
            do
            {
                await _callSound.WaitAsync(lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (!CanPlay()) return false;
                    await platform.PlayOutgoingCallToneAsync(lifetime.Token).ConfigureAwait(false);
                }
                finally { _callSound.Release(); }
                if (!preview) await Task.Delay(TimeSpan.FromSeconds(5), lifetime.Token).ConfigureAwait(false);
            } while (!preview);
            return true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex) when (!preview) { ReportFailure("Reproducir tono de llamada saliente", ex); return false; }
        finally { lock (_outgoingGate) _outgoingTone = null; }

        bool CanPlay() => _ringingCalls.IsEmpty && QuicNet.Protocols.VoiceCallHandler.ActiveCalls.IsEmpty &&
            (preview || (OutgoingToneEnabled && !_preferences.Snapshot().Notifications.IsQuiet(DateTimeOffset.Now)));
    }

    private async Task RingAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (_ringingCalls.IsEmpty) { await _ringChanged.WaitAsync(_stop.Token); continue; }
                _ringChanged.Wait(0);
                using var cycle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var changed = _ringChanged.WaitAsync(cycle.Token);
                var sound = RingCycleAsync(cycle.Token);
                await Task.WhenAny(changed, sound);
                cycle.Cancel();
                try { await Task.WhenAll(changed, sound); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { ReportFailure("Reproducir tono de llamada", ex); await Task.Delay(1000, _stop.Token); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RingCycleAsync(CancellationToken ct)
    {
        var settings = _preferences.Snapshot().Notifications;
        bool focused = IsFocused();
        Volatile.Write(ref _ringFocused, focused);
        await ShowRingingCallsAsync(settings, focused).ConfigureAwait(false);
        var notice = _ringingCalls.Values.Select(call => Decide(settings, "calls", "", "", "/call.html", call.Hash,
            focused, DateTimeOffset.Now, "")).FirstOrDefault(value => value?.Sound == true);
        if (notice != null && Platform is { } platform)
        {
            await _callSound.WaitAsync(ct).ConfigureAwait(false);
            try { await platform.PlayRingtoneAsync(notice.Volume, ct).ConfigureAwait(false); }
            finally { _callSound.Release(); }
            await Task.Delay(500, ct); // The melody already ends in silence.
        }
        else await Task.Delay(500, ct);
    }

    internal void Presence(string client, bool focused, Guid? chatPeerId = null, long? sequence = null)
    {
        if (client.Length > 64) return;
        bool ringAgain;
        lock (_presenceGate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in _clients.Where(pair => now - pair.Value.Updated >= PresenceTimeout).Select(pair => pair.Key).ToArray())
                _clients.Remove(expired);
            foreach (var expired in _lastChatOpen.Where(pair => now - pair.Value.Opened >= QueueTimeout).Select(pair => pair.Key).ToArray())
                _lastChatOpen.Remove(expired);

            var previous = _clients.GetValueOrDefault(client);
            if (sequence is long next && previous?.Sequence >= next) return;
            var activeChat = focused && Platform?.IsInBackground != true ? chatPeerId : null;
            _clients[client] = new(focused, activeChat, sequence, now);
            if (activeChat is Guid peerId && previous?.ChatPeerId != peerId)
            {
                _lastChatOpen[peerId] = (++_chatOpenVersion, now);
                DismissChat(peerId);
            }
            // The page repeats its presence every few seconds. Only a real change may start the melody again.
            ringAgain = IsFocused(now) != Volatile.Read(ref _ringFocused);
        }
        if (ringAgain) RingChanged();
    }

    internal void ClearChatPresence()
    {
        lock (_presenceGate)
        {
            foreach (var client in _clients.Where(pair => pair.Value.ChatPeerId != null).ToArray())
                _clients[client.Key] = client.Value with { ChatPeerId = null };
        }
    }

    private void DismissChat(Guid peerId)
    {
        try { Platform?.DismissChatNotifications(peerId); }
        catch (Exception ex) { ReportFailure("Retirar notificación de chat", ex); }
    }

    private bool IsFocused()
    {
        lock (_presenceGate) return IsFocused(DateTimeOffset.UtcNow);
    }

    private bool IsFocused(DateTimeOffset now) => Platform?.IsInBackground != true &&
        _clients.Values.Any(client => client.Focused && now - client.Updated < PresenceTimeout);

    private bool IsChatOpen(Guid peerId, DateTimeOffset now) => Platform?.IsInBackground != true &&
        _clients.Values.Any(client => client.ChatPeerId == peerId && now - client.Updated < PresenceTimeout);

    internal bool AllowsInApp(string category, string? certHash)
    {
        var settings = _preferences.Snapshot().Notifications;
        bool focused = IsFocused();
        return settings.InApp && Decide(settings, category, "", "", "/", certHash, focused, DateTimeOffset.Now, "")?.Popup == true;
    }

    internal async Task<NotificationTestResult> TestNotificationAsync()
    {
        var settings = _preferences.Snapshot().Notifications;
        var now = DateTimeOffset.Now;
        bool focused = IsFocused();
        NotificationTestResult Blocked(string reason, string message) => new(true, false, reason, message);
        if (settings.DoNotDisturb && (settings.DoNotDisturbUntil == null || now < settings.DoNotDisturbUntil))
            return Blocked("do_not_disturb", "Estás en modo No molestar. Los avisos y las llamadas están silenciados. Desactívalo para probar una notificación.");
        if (!settings.Enabled) return Blocked("disabled", "Las notificaciones están desactivadas. Actívalas para enviar la prueba.");
        if (settings.IsQuiet(now)) return Blocked("quiet_hours", "Estás dentro del horario silencioso. Desactívalo para probar una notificación.");
        if (focused && !settings.WhileFocused) return Blocked("focused", "Los avisos están silenciados mientras usas QuicNet. Activa «Avisar mientras uso la aplicación» para probarlos aquí.");
        var platform = Platform;
        var system = platform?.GetNotificationStatus();
        if (system is { Enabled: false } blocked && (settings.Desktop || settings.Sound))
            return Blocked("system_blocked", blocked.Message);
        var notice = Decide(settings, "system", "QuicNet", "Así recibirás tus notificaciones.", "/settings.html", null, focused, now, "test");
        if (notice == null) return Blocked("feature_disabled", "Los avisos de la aplicación están desactivados en «Por función».");
        bool local = settings.InApp && notice.Popup;
        bool desktop = settings.Desktop && notice.Popup && platform != null;
        bool sound = notice.Sound && platform != null && system?.SoundEnabled != false;
        string whySilent = settings.Volume == 0 ? "El volumen está a cero." :
            !settings.Sound ? "El sonido está desactivado." :
            !notice.Sound ? "La regla de avisos de la aplicación silencia el sonido." :
            platform == null ? "No hay salida de sonido del sistema." :
            "El sistema ha silenciado este canal.";
        if (!local && !desktop && !sound)
            return Blocked("no_delivery", "No hay ventanas activas. " + whySilent);
        notice = notice with { Id = Guid.NewGuid().ToString("N"), Sound = sound };
        if (local) _broadcast(notice);
        string popup = local ? "Aviso enviado a QuicNet." : "Sin ventana en QuicNet.";
        if (desktop || sound)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(QueueTimeout);
            try
            {
                await platform!.NotifyAsync(notice, desktop, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string failure = ex is OperationCanceledException ? "El sistema no confirmó la entrega a tiempo."
                    : "Falló el envío al sistema. Comprueba los permisos y la salida de sonido.";
                return new(true, false, "delivery_failed", popup + " " + failure);
            }
        }
        string window = desktop ? "Aviso enviado al sistema." : "Sin ventana del sistema.";
        return new(true, true, null, $"{popup} {window} " +
            (sound ? "Sonido solicitado al sistema." : "Sin sonido. " + whySilent));
    }

    internal static AppNotice? Decide(NotificationPreferences settings, string category, string title,
        string message, string url, string? certHash, bool focused, DateTimeOffset now, string id)
    {
        if (!NotificationPreferences.Categories.Contains(category) || settings.IsQuiet(now, focused)) return null;
        var feature = settings.Features.GetValueOrDefault(category) ?? new();
        var contact = certHash == null ? new NotificationRule() :
            settings.Contacts.GetValueOrDefault(certHash.ToUpperInvariant())?.Resolve(settings.ContactDefaults) ?? settings.ContactDefaults;
        if (!feature.Enabled || !contact.Enabled) return null;
        return new(id, category, settings.Preview ? title : "QuicNet", settings.Preview ? message : "Tienes una nueva notificación.", url,
            feature.Popup && contact.Popup, settings.Sound && feature.Sound && contact.Sound && settings.Volume > 0, settings.Volume, settings.Tone);
    }
    /// <returns>False when the notice is a repeat or the user's settings silence it.</returns>
    /// <param name="tag">What the notice is about; see <see cref="AppNotice.Tag"/>. The video of a contact has its own.</param>
    public bool Publish(string category, string title, string message, string url = "/", string? certHash = null, string? id = null,
        bool playSound = true, Guid? chatPeerId = null, string? tag = null, string? call = null)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var old in _seen.Where(p => now - p.Value > TimeSpan.FromMinutes(2))) _seen.TryRemove(old.Key, out _);
        if (id != null && !_seen.TryAdd(id, now)) return false;
        if (tag == null && chatPeerId == null && category == "screen" && certHash != null) tag = VideoTag(certHash);
        var settings = _preferences.Snapshot().Notifications;
        lock (_presenceGate)
        {
            if (chatPeerId is Guid peerId && IsChatOpen(peerId, now)) return false;
            bool focused = IsFocused(now);
            var notice = Decide(settings, category, title, message, url, certHash, focused, now.ToLocalTime(), id ?? Guid.NewGuid().ToString("N"));
            if (notice == null) return false;
            notice = notice with { ChatPeerId = chatPeerId, Tag = tag, Call = call, PeerId = settings.Preview ? PeerOf(certHash) : null };
            // Last, so that a notice without sound does not silence the next one.
            notice = notice with { Sound = notice.Sound && playSound && MaySound(chatPeerId?.ToString() ?? tag, chatPeerId != null, now) };
            bool seen = settings.InApp && notice.Popup && focused;
            if (settings.InApp && notice.Popup) _broadcast(notice);
            // Whoever has QuicNet in front reads it there: a second copy from the system adds nothing.
            if ((settings.Desktop && notice.Popup && !seen) || notice.Sound)
                _queue.Writer.TryWrite(new(notice, certHash, now, _chatOpenVersion, seen));
        }
        return true;
    }
    private async Task RunAsync()
    {
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(_stop.Token))
                try
                {
                    var current = _preferences.Snapshot().Notifications;
                    Task delivery;
                    lock (_presenceGate)
                    {
                        var now = DateTimeOffset.UtcNow;
                        if (now - item.Created >= QueueTimeout || IsWithdrawn(item.Notice.Tag, item.Created)) continue;
                        if (item.Notice.ChatPeerId is Guid peerId &&
                            (IsChatOpen(peerId, now) || _lastChatOpen.GetValueOrDefault(peerId).Version > item.ChatOpenVersion)) continue;
                        var notice = Decide(current, item.Notice.Category, item.Notice.Title, item.Notice.Message, item.Notice.Url,
                            item.Hash, IsFocused(now), now.ToLocalTime(), item.Notice.Id);
                        if (notice == null || Platform is not { } platform) continue;
                        delivery = platform.NotifyAsync(WithPicture(notice, current, item.Hash) with
                        {
                            ChatPeerId = item.Notice.ChatPeerId, Tag = item.Notice.Tag, Call = item.Notice.Call,
                            Sound = notice.Sound && item.Notice.Sound
                        }, current.Desktop && !item.Seen, _stop.Token);
                    }
                    await delivery;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception ex) { ReportFailure("Enviar notificación", ex); }
        }
        catch (OperationCanceledException) { }
    }
    private static void ReportFailure(string area, Exception error)
    {
        Diagnostics.CoreErrorReporter.Report(area, error);
        WebUi.WebUiServer.LogEvent($"[NOTIFICATIONS] {area}: {error.Message}");
    }

    public void Dispose() { _preferences.Changed -= RingChanged; _queue.Writer.TryComplete(); _stop.Cancel(); }
}
