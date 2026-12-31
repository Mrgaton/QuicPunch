// Pantalla de llamada entrante: enciende el móvil y aparece sobre el bloqueo con quién llama, Colgar y Contestar.
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using QuicNet.WebUi;

namespace QuicNet.AndroidApp;

/// <summary>Android opens it from the call notification when the phone is locked or its screen is off.</summary>
[Activity(Name = InstalledComponents.Prefix + "IncomingCallActivity", Exported = false, ShowWhenLocked = true, TurnScreenOn = true,
    ExcludeFromRecents = true, TaskAffinity = "", LaunchMode = LaunchMode.SingleTop, Theme = "@android:style/Theme.Material.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout |
        ConfigChanges.KeyboardHidden | ConfigChanges.UiMode)]
public sealed class IncomingCallActivity : Activity
{
    internal const string CallerName = "quicnetCaller";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    // The last one that arrived is on the screen. The others appear again when it ends.
    private readonly List<(WebUiServer.PendingPetitionItem Call, string Name)> _ringing = [];
    private string? _answered;
    private bool _talking, _leaving;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_incoming_call);
        VolumeControlStream = Android.Media.Stream.Ring;
        FindViewById(Resource.Id.call_decline)!.Click += (_, _) => Decline();
        FindViewById(Resource.Id.call_answer)!.Click += (_, _) => Answer();
        _talking = AndroidConnectionService.CurrentCall != null;
        AndroidConnectionService.CurrentCallChanged += CallChanged;
        Add(Intent);
        Render();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        Add(intent);
        Render();
    }

    protected override void OnDestroy()
    {
        AndroidConnectionService.CurrentCallChanged -= CallChanged;
        base.OnDestroy();
    }

    private void Add(Intent? intent)
    {
        if (!Guid.TryParseExact(intent?.Data?.LastPathSegment, "N", out var id) || WebUiServer.PendingCall(id) is not { } call ||
            _ringing.Any(other => other.Call == call)) return;
        _ringing.Add((call, intent!.GetStringExtra(CallerName) is { Length: > 0 } name ? name : "QuicNet"));
        // Answered elsewhere, cancelled or expired: it goes away by itself.
        _ = call.Tcs.Task.ContinueWith(_ => RunOnUiThread(Render), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void CallChanged() => RunOnUiThread(() =>
    {
        bool talking = AndroidConnectionService.CurrentCall != null;
        if (_answered != null && _talking && !talking) _answered = null;
        _talking = talking;
        Render();
    });

    private void Render()
    {
        if (_leaving || IsFinishing || IsDestroyed) return;
        _ringing.RemoveAll(item => item.Call.Tcs.Task.IsCompleted);
        bool ringing = _ringing.Count > 0;
        if (!ringing && _answered == null) { Leave(); return; }

        var ongoing = ringing ? null : AndroidConnectionService.CurrentCall;
        string name = ringing ? _ringing[^1].Name : ongoing?.Name ?? _answered!;
        FindViewById<TextView>(Resource.Id.call_avatar)!.Text = System.Globalization.StringInfo.GetNextTextElement(name.Trim() is { Length: > 0 } text ? text : "?").ToUpperInvariant();
        FindViewById<TextView>(Resource.Id.call_title)!.Text = name;
        FindViewById<TextView>(Resource.Id.call_message)!.Text = ringing ? "Llamada de QuicNet" :
            ongoing == null ? "Conectando…" : ongoing.Reconnecting ? "Reconectando la llamada…" : ongoing.Muted ? "Micrófono silenciado" : "En llamada";
        var clock = FindViewById<Chronometer>(Resource.Id.call_clock)!;
        clock.Visibility = ongoing != null ? ViewStates.Visible : ViewStates.Gone;
        if (ongoing != null) { clock.Base = ongoing.Since; clock.Start(); } else clock.Stop();

        var button = FindViewById<ImageButton>(Resource.Id.call_answer)!;
        button.SetImageResource(ringing ? Resource.Drawable.ic_call_answer : Resource.Drawable.ic_call_open);
        button.BackgroundTintList = GetColorStateList(ringing ? Resource.Color.call_answer : Resource.Color.call_neutral);
        button.ContentDescription = FindViewById<TextView>(Resource.Id.call_answer_label)!.Text = ringing ? "Contestar" : "Abrir QuicNet";

        // Lit while it rings. During the call the screen turns off as usual.
        if (ringing) Window!.AddFlags(WindowManagerFlags.KeepScreenOn); else Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
        VolumeControlStream = ringing ? Android.Media.Stream.Ring : Android.Media.Stream.VoiceCall;
    }

    private void Decline()
    {
        if (_ringing.Count > 0)
        {
            WebUiServer.TryRespondToCall(_ringing[^1].Call, accept: false);
            Render();
            return;
        }
        _answered = null;
        _ = Task.Run(AndroidConnectionService.HangUp);
        Leave();
    }

    private void Answer()
    {
        _ringing.RemoveAll(item => item.Call.Tcs.Task.IsCompleted);
        if (_ringing.Count == 0)
        {
            if (_answered != null) Unlock(() => Open(new Intent(this, typeof(MainActivity)).PutExtra("quicnetRoute", "/call.html")));
            else Render();
            return;
        }
        var (call, name) = _ringing[^1];
        // Android asks for the microphone on an unlocked phone. The app does it and answers.
        if (CheckSelfPermission(Android.Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            Unlock(() => Open(AndroidCallNotification.AnswerIntent(this, call, "/call.html")));
            return;
        }
        try
        {
            // This visible screen, and the person who touches it, is what gives the service the microphone.
            StartForegroundService(new Intent(this, typeof(AndroidConnectionService)).PutExtra("allowMicrophone", true));
            _answered = name;
            if (!WebUiServer.TryRespondToCall(call, accept: true)) { _answered = null; Render(); return; }
        }
        catch (Exception ex)
        {
            _answered = null;
            QuicNet.Diagnostics.CoreErrorReporter.Report("Contestar llamada", ex);
            Toast.MakeText(this, "No se pudo contestar la llamada.", ToastLength.Short)?.Show();
            return;
        }
        if (!Locked) { Open(new Intent(this, typeof(MainActivity)).PutExtra("quicnetRoute", "/call.html")); return; }
        Render();
        new Handler(Looper.MainLooper!).PostDelayed(() =>
        {
            if (AndroidConnectionService.CurrentCall != null) return;
            _answered = null;
            Render();
        }, (long)ConnectTimeout.TotalMilliseconds);
    }

    private bool Locked => ((KeyguardManager)GetSystemService(KeyguardService)!).IsKeyguardLocked;

    private void Unlock(Action then)
    {
        if (!Locked) { then(); return; }
        ((KeyguardManager)GetSystemService(KeyguardService)!).RequestDismissKeyguard(this, new Unlocked(then));
    }

    private void Open(Intent intent)
    {
        StartActivity(intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ClearTop));
        Leave();
    }

    private void Leave()
    {
        _leaving = true;
        FinishAndRemoveTask();
    }

    internal sealed class Unlocked(Action then) : KeyguardManager.KeyguardDismissCallback
    {
        public override void OnDismissSucceeded() => then();
    }
}
