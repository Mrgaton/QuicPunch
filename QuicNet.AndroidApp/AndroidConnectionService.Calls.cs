// Aviso permanente del servicio: "QuicNet activo" o, durante una llamada, con quién se habla y cómo silenciar o colgar.
using Android.App;
using Android.Content;
using Android.Graphics.Drawables;

namespace QuicNet.AndroidApp;

public sealed partial class AndroidConnectionService
{
    /// <summary>The conversation in progress. Since is on the clock of SystemClock.ElapsedRealtime.</summary>
    internal sealed record OngoingCall(string Name, bool Muted, bool Reconnecting, long Since);

    private const int ServiceNotice = 5071;
    private const string HangUpAction = "org.quicpunch.androidprobe.HANG_UP";
    private const string MuteAction = "org.quicpunch.androidprobe.MUTE";
    private static OngoingCall? _currentCall;
    private readonly object _callGate = new();
    private int _callUpdate;
    private volatile bool _plainCallNotice;

    internal static OngoingCall? CurrentCall => Volatile.Read(ref _currentCall);
    internal static event Action? CurrentCallChanged;

    /// <summary>Several changes in a row are read once, outside the thread that reports them.</summary>
    internal void CallsChanged()
    {
        if (Interlocked.Exchange(ref _callUpdate, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                lock (_callGate)
                {
                    Volatile.Write(ref _callUpdate, 0);
                    if (Volatile.Read(ref _destroyed)) return;
                    var previous = CurrentCall;
                    var state = _server?.ReadTrayState();
                    var now = state?.Calls is { Length: > 0 } calls
                        ? new OngoingCall(calls.Length == 1 ? calls[0].Name : $"{calls[0].Name} y {calls.Length - 1} más", state.Muted,
                            calls.All(call => call.Reconnecting), previous?.Since ?? Android.OS.SystemClock.ElapsedRealtime())
                        : null;
                    if (now == previous) return;
                    Volatile.Write(ref _currentCall, now);
                    ShowServiceNotice(now);
                    // Android may destroy the service meanwhile, without waiting for this.
                    if (Volatile.Read(ref _destroyed))
                    {
                        Volatile.Write(ref _currentCall, null);
                        ((NotificationManager)GetSystemService(NotificationService)!).Cancel(ServiceNotice);
                    }
                }
                CurrentCallChanged?.Invoke();
            }
            catch (Exception ex) { Android.Util.Log.Warn("QuicNet", "[CALL NOTICE] " + ex.Message); }
        });
    }

    private void ShowServiceNotice(OngoingCall? call)
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        WithCallDesign(call, () => manager.Notify(ServiceNotice, BuildServiceNotice(call)));
    }

    private void ShowInForeground(Android.Content.PM.ForegroundService type)
    {
        var call = CurrentCall;
        WithCallDesign(call, () => StartForeground(ServiceNotice, BuildServiceNotice(call), type));
        // The call may have changed between reading it and showing it.
        if (CurrentCall is var latest && latest != call) ShowServiceNotice(latest);
    }

    // A maker's version of Android may refuse the call design. The same buttons work without it, and the service must not stop for that.
    private void WithCallDesign(OngoingCall? call, Action show)
    {
        try { show(); }
        catch (Java.Lang.IllegalArgumentException) when (call != null && !_plainCallNotice)
        {
            _plainCallNotice = true;
            show();
        }
    }

    private Notification BuildServiceNotice(OngoingCall? call)
    {
        const PendingIntentFlags flags = PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable;
        var target = new Intent(this, typeof(MainActivity));
        if (call != null) target.PutExtra("quicnetRoute", "/call.html").SetData(Android.Net.Uri.Parse("quicnet://ongoing-call"));
        var builder = new Notification.Builder(this, ChannelId).SetOngoing(true)
            .SetContentIntent(PendingIntent.GetActivity(this, 0, target, flags));
        if (call == null)
            return builder.SetContentTitle("QuicNet activo").SetContentText("Pulsa para abrir QuicNet.")
                .SetSmallIcon(Resource.Drawable.ic_stat_quicnet)
                .AddAction(Action(Android.Resource.Drawable.IcMenuCloseClearCancel, "Desconectar", StopAction, 1)).Build();

        builder.SetContentTitle(call.Name)
            .SetContentText(call.Reconnecting ? "Reconectando la llamada…" : call.Muted ? "En llamada · micrófono silenciado" : "En llamada")
            .SetSmallIcon(Resource.Drawable.ic_call_answer).SetCategory(Notification.CategoryCall)
            .SetVisibility(NotificationVisibility.Private).SetOnlyAlertOnce(true)
            .SetShowWhen(true).SetUsesChronometer(true)
            .SetWhen(Java.Lang.JavaSystem.CurrentTimeMillis() - (Android.OS.SystemClock.ElapsedRealtime() - call.Since));
        builder.AddAction(Action(Resource.Drawable.ic_call_microphone, call.Muted ? "Activar micrófono" : "Silenciar", MuteAction, 3));
        if (!_plainCallNotice && OperatingSystem.IsAndroidVersionAtLeast(31))
            builder.SetStyle(Notification.CallStyle.ForOngoingCall(new Person.Builder().SetName(call.Name)!.Build(), Service(HangUpAction, 2)));
        else builder.AddAction(Action(Resource.Drawable.ic_call_decline, "Colgar", HangUpAction, 2));
        return builder.Build();

        PendingIntent Service(string action, int request) =>
            PendingIntent.GetService(this, request, new Intent(this, typeof(AndroidConnectionService)).SetAction(action), flags)!;
        Notification.Action Action(int icon, string text, string action, int request) =>
            new Notification.Action.Builder(Icon.CreateWithResource(this, icon), text, Service(action, request)).Build();
    }

    private bool RunCallAction(string? action)
    {
        if (action is not (HangUpAction or MuteAction)) return false;
        if (_server is { } server)
            _ = Task.Run(() =>
            {
                try
                {
                    if (action == HangUpAction) HangUp();
                    else server.SetMuted(!server.ReadTrayState().Muted);
                }
                catch (Exception ex) { QuicNet.Diagnostics.CoreErrorReporter.Report("Acción de la llamada", ex); }
            });
        return true;
    }

    /// <summary>Leaves every call in progress.</summary>
    internal static void HangUp()
    {
        if (QuicNet.WebUi.WebUiServer.Instance is not { } server) return;
        foreach (var call in server.ReadTrayState().Calls) server.EndCall(call.Id);
    }

    private static void ForgetCall()
    {
        if (Interlocked.Exchange(ref _currentCall, null) != null) CurrentCallChanged?.Invoke();
    }
}
