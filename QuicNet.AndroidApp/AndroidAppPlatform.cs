using Android.App;
using Android.Content;
using Android.Media;
using QuicNet.Notifications;
using QuicNet.Settings;

namespace QuicNet.AndroidApp;

internal sealed class AndroidAppPlatform(Context context) : IAppPlatform
{
    private readonly object _noticeGate = new();
    private readonly Dictionary<string, DateTime> _dismissed = new();
    public bool IsInBackground => MainActivity.Foreground == null;
    private static string ChatTag(Guid peerId) => $"chat:{peerId}";

    public void DismissChatNotifications(Guid peerId)
    {
        lock (_noticeGate)
        {
            var manager = Manager;
            manager.Cancel(ChatTag(peerId), 0);
            // Older builds used a separate notification tag for every message and file offer.
            string messagePrefix = $"message:{peerId}:";
            string offerPrefix = $"file-offer:{peerId}:";
            foreach (var active in manager.GetActiveNotifications() ?? [])
            {
                if (active.Tag is { } tag && (tag.StartsWith(messagePrefix, StringComparison.OrdinalIgnoreCase) ||
                    tag.StartsWith(offerPrefix, StringComparison.OrdinalIgnoreCase)))
                    manager.Cancel(tag, active.Id);
            }
        }
    }

    public void DismissNotification(string id)
    {
        lock (_noticeGate)
        {
            PruneDismissed();
            if (_dismissed.Count >= 256) _dismissed.Remove(_dismissed.MinBy(x => x.Value).Key);
            _dismissed[id] = DateTime.UtcNow; Manager.Cancel(id, 0);
        }
    }

    public void WithdrawNotification(string tag) { lock (_noticeGate) Manager.Cancel(tag, 0); }

    public void ForgetContact(Guid peerId) { lock (_noticeGate) AndroidNoticePhoto.Forget(context, peerId); }

    public void CallsChanged() => (context as AndroidConnectionService)?.CallsChanged();

    private void PruneDismissed()
    {
        foreach (var old in _dismissed.Where(x => DateTime.UtcNow - x.Value > TimeSpan.FromMinutes(2)).Select(x => x.Key).ToArray()) _dismissed.Remove(old);
    }
    public bool StartupSupported => true;
    public bool SupportsBatteryUsageSettings => true;
    public string Description => "Para recibir llamadas tras reiniciar, activa ambas opciones y permite las notificaciones. QuicNet se conecta tras desbloquear el móvil. Abre la app para usar el micrófono. Si los avisos se retrasan, revisa las restricciones de batería.";
    internal static string DataRoot(Context context) => context.FilesDir?.AbsolutePath ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "QuicPunchV17");

    internal static AppPreferences Preferences(Context context) =>
        new AppPreferencesStore(Path.Combine(AppProfile.Resolve(DataRoot(context)).Directory, AppPreferencesStore.FileName)).Snapshot();
    public void SetStartWithSystem(bool enabled) { /* The boot receiver reads the saved preference before starting. */ }
    private NotificationManager Manager => (NotificationManager)context.GetSystemService(Context.NotificationService)!;
    private AudioManager Audio => (AudioManager)context.GetSystemService(Context.AudioService)!;
    private static string ChannelId(string category) => "quicnet-v2-" + category;
    private NotificationChannel EnsureChannel(string category, bool quiet = false)
    {
        string id = ChannelId(category) + (quiet ? "-quiet" : "");
        if (Manager.GetNotificationChannel(id) is { } existing) return existing;
        string name = category switch { "messages" => "Mensajes", "calls" => "Llamadas", "files" => "Archivos", "screen" => "Pantalla compartida", _ => "Avisos de QuicNet" };
        // Preserve explicit blocking/importance from the previous silent channels.
        var legacy = Manager.GetNotificationChannel("quicnet-" + category);
        var importance = legacy is { } && (legacy.Importance < NotificationImportance.Default || legacy.HasUserSetImportance)
            ? legacy.Importance : category == "calls" ? NotificationImportance.High : NotificationImportance.Default;
        var channel = new NotificationChannel(id, name + (quiet ? " · sin sonido" : ""), quiet && category != "calls" ? NotificationImportance.Low : importance);
        if (quiet) channel.SetSound(null, null);
        else
        {
            // Resource names, rather than generated numeric IDs, survive APK upgrades.
            var uri = Android.Net.Uri.Parse($"android.resource://{context.PackageName}/raw/notice_{category}");
            channel.SetSound(uri, new AudioAttributes.Builder()!.SetUsage(category == "calls" ? AudioUsageKind.NotificationRingtone : AudioUsageKind.Notification)!.SetContentType(AudioContentType.Sonification)!.Build());
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && legacy?.HasUserSetSound == true)
                channel.SetSound(legacy.Sound, legacy.AudioAttributes);
        }
        channel.EnableVibration(!quiet);
        if (!quiet) channel.SetVibrationPattern(category == "calls" ? [0, 300, 180, 300] : [0, 80, 70, 80]);
        channel.LockscreenVisibility = NotificationVisibility.Private;
        Manager.CreateNotificationChannel(channel);
        return Manager.GetNotificationChannel(id)!;
    }
    public NotificationPlatformStatus GetNotificationStatus(string category = "system")
    {
        var channel = EnsureChannel(category);
        bool enabled = Manager.AreNotificationsEnabled() && channel.Importance != NotificationImportance.None;
        bool sound = enabled && channel.Importance >= NotificationImportance.Default && channel.Sound != null &&
            Audio.RingerMode == RingerMode.Normal && Manager.CurrentInterruptionFilter == InterruptionFilter.All &&
            Audio.GetStreamVolume(category == "calls" ? Android.Media.Stream.Ring : Android.Media.Stream.Notification) > 0;
        bool canRequest = MainActivity.Foreground?.CanRequestNotificationPermission == true;
        string message = canRequest ? "Permite los avisos de Android para recibir mensajes y llamadas de QuicNet fuera de la app." :
            !enabled ? "Android tiene bloqueadas estas notificaciones. Actívalas en los ajustes del sistema." :
            !sound ? "Los avisos están permitidos, pero Android está silenciando el sonido. Revisa el modo silencio, No molestar, el volumen y el canal." :
            OperatingSystem.IsAndroidVersionAtLeast(34) && !Manager.CanUseFullScreenIntent() ?
                "Los avisos están permitidos, pero Android no deja que una llamada encienda la pantalla con el móvil bloqueado. Actívalo en «Notificaciones a pantalla completa», en los ajustes de la aplicación." :
            "Android permite estos avisos y su sonido. Puedes cambiar el tono y la vibración de cada categoría en sus ajustes.";
        return new(enabled, sound, true, true, message, canRequest);
    }
    public Task RequestNotificationPermissionAsync() => MainActivity.Foreground?.RequestNotificationPermissionAsync() ??
        Task.FromException(new InvalidOperationException("Abre QuicNet para permitir los avisos de Android."));
    public bool OpenNotificationSettings()
    {
        if (MainActivity.Foreground is not { } activity) return false;
        activity.RunOnUiThread(() => activity.StartActivity(new Intent(Android.Provider.Settings.ActionAppNotificationSettings)
            .PutExtra(Android.Provider.Settings.ExtraAppPackage, context.PackageName)));
        return true;
    }

    public Task ShareImageAsync(byte[] png, string name)
    {
        if (MainActivity.Foreground is not { IsFinishing: false, IsDestroyed: false } activity)
            throw new InvalidOperationException("Abre QuicNet para compartir la imagen.");
        // Una sola copia privada, que se reemplaza cada vez. Las demás aplicaciones solo la leen con el permiso del envío.
        string directory = Path.Combine(context.CacheDir!.AbsolutePath, "shared"), path = Path.Combine(directory, Path.GetFileName(name));
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(path, png);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(() =>
        {
            Android.Net.Uri? uri = null;
            try
            {
                uri = ChatAttachmentProvider.Grant(path, name, "image/png");
                var send = new Intent(Intent.ActionSend).SetType("image/png").PutExtra(Intent.ExtraStream, uri)
                    .AddFlags(ActivityFlags.GrantReadUriPermission);
                send.ClipData = ClipData.NewRawUri(name, uri);
                activity.StartActivity(Intent.CreateChooser(send, "Compartir mi código"));
                completion.SetResult();
            }
            catch (Exception ex)
            {
                if (uri != null) ChatAttachmentProvider.Revoke(uri);
                completion.SetException(new IOException("No se pudo compartir la imagen. Vuelve a QuicNet e inténtalo de nuevo.", ex));
            }
        });
        return completion.Task;
    }

    public Task<bool> OpenBatteryUsageSettingsAsync()
    {
        if (MainActivity.Foreground is not { } activity) return Task.FromResult(false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(() =>
        {
            if (MainActivity.Foreground != activity)
            {
                completion.SetResult(false);
                return;
            }

            try
            {
                using var intent = new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings,
                    Android.Net.Uri.FromParts("package", context.PackageName, null));
                activity.StartActivity(intent);
                completion.SetResult(true);
            }
            catch (ActivityNotFoundException) { completion.SetResult(false); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        return completion.Task;
    }

    internal const string LocalNetworkPermission = "android.permission.ACCESS_LOCAL_NETWORK";

    internal static bool HasLocalNetworkAccess(Context context) => !OperatingSystem.IsAndroidVersionAtLeast(37) ||
        context.CheckSelfPermission(LocalNetworkPermission) == Android.Content.PM.Permission.Granted;

    public LocalNetworkPermissionStatus? GetLocalNetworkPermissionStatus() => OperatingSystem.IsAndroidVersionAtLeast(37)
        ? new(HasLocalNetworkAccess(context), MainActivity.Foreground?.CanRequestLocalNetworkPermission == true, MainActivity.Foreground != null)
        : null;

    public Task RequestLocalNetworkPermissionAsync() => MainActivity.Foreground?.RequestLocalNetworkPermissionAsync() ??
        Task.FromException(new InvalidOperationException("Abre QuicNet para permitir el acceso a la red local."));

    public bool OpenLocalNetworkPermissionSettings()
    {
        if (MainActivity.Foreground is not { } activity) return false;
        activity.RunOnUiThread(() => activity.StartActivity(new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings,
            Android.Net.Uri.FromParts("package", context.PackageName, null))));
        return true;
    }

    public async Task PlayRingtoneAsync(int volume, CancellationToken ct)
    {
        if (volume <= 0) return;
        var status = GetNotificationStatus("calls");
        var channel = EnsureChannel("calls");
        if (!status.Enabled || channel.Importance < NotificationImportance.Default ||
            Manager.CurrentInterruptionFilter != InterruptionFilter.All || Audio.RingerMode == RingerMode.Silent) return;
        Android.OS.Vibrator? vibrator = null;
        if (channel.ShouldVibrate())
        {
            vibrator = OperatingSystem.IsAndroidVersionAtLeast(31)
                ? ((Android.OS.VibratorManager?)context.GetSystemService(Context.VibratorManagerService))?.DefaultVibrator
#pragma warning disable CA1422
                : (Android.OS.Vibrator?)context.GetSystemService(Context.VibratorService);
#pragma warning restore CA1422
        }
        ct.ThrowIfCancellationRequested();
        using var vibrationStop = ct.Register(() => vibrator?.Cancel());
        try
        {
            if (vibrator?.HasVibrator == true)
            {
                var effect = Android.OS.VibrationEffect.CreateWaveform([0, 300, 180, 300, 1220], 0)!; // Until the melody ends.
                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                    vibrator.Vibrate(effect, new Android.OS.VibrationAttributes.Builder()!.SetUsage((int)Android.OS.VibrationAttributesUsageType.Ringtone)!.Build()!);
                else
#pragma warning disable CA1422
                    vibrator.Vibrate(effect, new AudioAttributes.Builder()!.SetUsage(AudioUsageKind.NotificationRingtone)!.Build()!);
#pragma warning restore CA1422
            }
            if (!status.SoundEnabled) { await Task.Delay(NotificationAudio.RingtoneDurationMs, ct); return; }
            string path = Path.Combine(context.CacheDir!.AbsolutePath, $"ring-v3-{volume}.wav");
            if (!File.Exists(path)) await File.WriteAllBytesAsync(path, NotificationAudio.Ringtone(volume), ct);
            await PlayAsync(path, channel.Sound, volume, AudioUsageKind.NotificationRingtone, ct);
        }
        finally { vibrator?.Cancel(); }
    }
    public async Task PlayOutgoingCallToneAsync(CancellationToken ct)
    {
        string path = Path.Combine(context.CacheDir!.AbsolutePath, "outgoing-v3.wav");
        if (!File.Exists(path)) await File.WriteAllBytesAsync(path, NotificationAudio.OutgoingCallTone(), CancellationToken.None);
        await PlayAsync(path, null, 100, AudioUsageKind.AssistanceSonification, ct);
    }

    public async Task NotifyAsync(AppNotice notice, bool desktop, CancellationToken ct)
    {
        var manager = Manager;
        if (!manager.AreNotificationsEnabled()) return;
        var channel = EnsureChannel(notice.Category);
        if (channel.Importance == NotificationImportance.None) return;
        if (desktop && notice.Popup)
        {
            string tag = notice.ChatPeerId is Guid peerId ? ChatTag(peerId) : notice.Tag ?? notice.Id;
            var intent = new Intent(context, typeof(MainActivity)).PutExtra("quicnetRoute", notice.Url).AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            // Each chat keeps its own entry and PendingIntent, even when a new message replaces its preview.
            intent.SetData(Android.Net.Uri.Parse("quicnet://notice/" + Uri.EscapeDataString(tag)));
            var open = PendingIntent.GetActivity(context, 0, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            string selectedChannel = (notice.Sound ? channel.Id : EnsureChannel(notice.Category, quiet: true).Id)!;
            var builder = new Notification.Builder(context, selectedChannel).SetContentTitle(notice.Title).SetContentText(notice.Message)
                .SetVisibility(NotificationVisibility.Private)
                .SetSmallIcon(Resource.Drawable.ic_stat_quicnet).SetAutoCancel(true).SetContentIntent(open)
                .SetOnlyAlertOnce(!notice.Sound).SetTimeoutAfter(notice.Call == "incoming" ? 120000 : 0)
                .SetCategory(notice.Category switch
                {
                    "calls" => notice.Call == "missed" && OperatingSystem.IsAndroidVersionAtLeast(31) ? Notification.CategoryMissedCall : Notification.CategoryCall,
                    "messages" => Notification.CategoryMessage,
                    _ => Notification.CategoryEvent
                });
            var photo = AndroidNoticePhoto.Load(notice);
            if (notice.Call != "incoming" || !AndroidCallNotification.TryConfigure(context, builder, notice, photo))
            {
                if (notice.ChatPeerId is not Guid chat || notice.PeerId == null || !AndroidNoticePhoto.TryUseConversation(context, builder, notice, chat, intent, photo))
                {
                    builder.SetStyle(new Notification.BigTextStyle().BigText(notice.Message));
                    if (photo != null) builder.SetLargeIcon(photo);
                }
            }
            lock (_noticeGate)
            {
                PruneDismissed();
                if (_dismissed.ContainsKey(notice.Id) || ct.IsCancellationRequested) return;
                try { manager.Notify(tag, 0, builder.Build()); }
                catch (Java.Lang.RuntimeException ex) when (notice.Call == "incoming" && OperatingSystem.IsAndroidVersionAtLeast(31))
                {
                    // A call that can be answered matters more than how it looks.
                    Android.Util.Log.Warn("QuicNet", "[CALL NOTICE] " + ex.Message);
                    AndroidCallNotification.UsePlainButtons(context, builder, notice);
                    manager.Notify(tag, 0, builder.Build());
                }
            }
            return; // Android owns background audio/vibration, including DND and channel settings.
        }
        if (!notice.Sound || !GetNotificationStatus(notice.Category).SoundEnabled) return;
        string path = Path.Combine(context.CacheDir!.AbsolutePath, $"notification-v4-{notice.Category}-{notice.Tone}-{notice.Volume}.wav");
        if (!File.Exists(path)) await File.WriteAllBytesAsync(path, NotificationAudio.Wave(notice.Tone, notice.Volume, notice.Category), ct);
        await PlayAsync(path, channel.Sound, notice.Volume, AudioUsageKind.Notification, ct);
    }
    private async Task PlayAsync(string path, Android.Net.Uri? selectedSound, int volume, AudioUsageKind usage, CancellationToken ct)
    {
        using var player = new MediaPlayer();
        player.SetAudioAttributes(new AudioAttributes.Builder()!.SetUsage(usage)!.SetContentType(AudioContentType.Sonification)!.Build());
        if (selectedSound != null && !selectedSound.ToString()!.StartsWith($"android.resource://{context.PackageName}/raw/notice_", StringComparison.Ordinal))
        { player.SetDataSource(context, selectedSound); player.SetVolume(volume / 100f, volume / 100f); }
        else player.SetDataSource(path);
        player.Prepare();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Completion += (_, _) => done.TrySetResult();
        player.Error += (_, args) => { args.Handled = true; done.TrySetException(new IOException("Android no pudo reproducir el aviso.")); };
        ct.ThrowIfCancellationRequested(); player.Start();
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); } finally { player.Stop(); }
    }
}

[BroadcastReceiver(Enabled = true, Exported = true, Name = InstalledComponents.Prefix + "AppBootReceiver")]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public sealed class AppBootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent?.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced)) return;
        try
        {
            var preferences = AndroidAppPlatform.Preferences(context);
            if (!preferences.OnboardingCompleted || !preferences.StartWithSystem) return;
            // connectedDevice is allowed at boot; never request microphone service from a receiver.
            context.StartForegroundService(new Intent(context, typeof(AndroidConnectionService)).PutExtra("fromBoot", true));
        }
        catch (Exception ex) { Android.Util.Log.Warn("QuicNet", "No se pudo iniciar al arrancar: " + ex.Message); }
    }
}
