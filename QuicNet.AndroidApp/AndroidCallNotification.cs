// Notificación de llamada entrante: Contestar, Colgar y, con el móvil bloqueado, la pantalla de llamada completa.
using System.Runtime.CompilerServices;
using Android.App;
using Android.Content;
using Android.Graphics.Drawables;
using Android.Widget;
using QuicNet.Notifications;
using QuicNet.WebUi;

namespace QuicNet.AndroidApp;

internal static class AndroidCallNotification
{
    private const string CallToken = "quicnetCallToken";
    private const PendingIntentFlags Flags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
    // MainActivity is exported. Only the notification holds the token for this specific request.
    private static readonly ConditionalWeakTable<WebUiServer.PendingPetitionItem, string> Tokens = new();

    internal static bool TryConfigure(Context context, Notification.Builder builder, AppNotice notice, Icon? photo)
    {
        if (!Guid.TryParseExact(notice.Id, "N", out var id) || WebUiServer.PendingCall(id) is not { } call)
            return false;

        var (decline, answer) = Buttons(context, call, notice.Url);
        // With the phone in use, Android shows the notification over the current app. Locked or with the screen off, this opens.
        // Android 12 and later also reject a call notification that does not have it.
        var screen = PendingIntent.GetActivity(context, 0, new Intent(context, typeof(IncomingCallActivity)).SetData(Address(call))
            .PutExtra(IncomingCallActivity.CallerName, notice.Title).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop), Flags);
        builder.SetAutoCancel(false).SetOngoing(true).SetSmallIcon(Resource.Drawable.ic_call_answer).SetFullScreenIntent(screen, true);
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var caller = new Person.Builder().SetName(string.IsNullOrWhiteSpace(notice.Title) ? "QuicNet" : notice.Title).SetIcon(photo).Build();
            builder.SetStyle(Notification.CallStyle.ForIncomingCall(caller, decline, answer)
                .SetIsVideo(false)
                .SetAnswerButtonColorHint(new Android.Graphics.Color(context.GetColor(Resource.Color.call_answer)))
                .SetDeclineButtonColorHint(new Android.Graphics.Color(context.GetColor(Resource.Color.call_decline))));
        }
        else
        {
            // Android 10 and 11 hide standard action icons in the shade. Keep the actions
            // for notification listeners and show the same intents in the phone layout.
            AddActions(context, builder, decline, answer);
            builder.SetCustomContentView(CallView(Resource.Layout.call_incoming));
            builder.SetCustomHeadsUpContentView(CallView(Resource.Layout.call_incoming));
            builder.SetCustomBigContentView(CallView(Resource.Layout.call_incoming_expanded));

            RemoteViews CallView(int layout)
            {
                var view = new RemoteViews(context.PackageName, layout);
                view.SetTextViewText(Resource.Id.call_title, notice.Title);
                view.SetTextViewText(Resource.Id.call_message, notice.Message);
                view.SetOnClickPendingIntent(Resource.Id.call_decline, decline);
                view.SetOnClickPendingIntent(Resource.Id.call_answer, answer);
                return view;
            }
        }
        return true;
    }

    /// <summary>The same buttons without the call design, for a system that refuses it.</summary>
    internal static void UsePlainButtons(Context context, Notification.Builder builder, AppNotice notice)
    {
        builder.SetStyle(new Notification.BigTextStyle().BigText(notice.Message));
        if (!Guid.TryParseExact(notice.Id, "N", out var id) || WebUiServer.PendingCall(id) is not { } call) return;
        var (decline, answer) = Buttons(context, call, notice.Url);
        AddActions(context, builder, decline, answer);
    }

    /// <summary>Opens the app and answers there, with the phone unlocked and the microphone allowed.</summary>
    internal static Intent AnswerIntent(Context context, WebUiServer.PendingPetitionItem call, string route) =>
        new Intent(context, typeof(MainActivity)).SetData(Address(call)).PutExtra("quicnetRoute", route).PutExtra(CallToken, Token(call))
            .AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);

    private static string Token(WebUiServer.PendingPetitionItem call) => Tokens.GetValue(call, static _ => Guid.NewGuid().ToString("N"));
    private static Android.Net.Uri Address(WebUiServer.PendingPetitionItem call) => Android.Net.Uri.Parse($"quicnet://call/{call.RequestId:N}")!;

    private static (PendingIntent Decline, PendingIntent Answer) Buttons(Context context, WebUiServer.PendingPetitionItem call, string route) =>
        (PendingIntent.GetBroadcast(context, 0, new Intent(context, typeof(DeclineCallReceiver)).SetData(Address(call)).PutExtra(CallToken, Token(call)), Flags)!,
         PendingIntent.GetActivity(context, 0, AnswerIntent(context, call, route), Flags)!);

    private static void AddActions(Context context, Notification.Builder builder, PendingIntent decline, PendingIntent answer)
    {
        builder.AddAction(new Notification.Action.Builder(Icon.CreateWithResource(context, Resource.Drawable.ic_call_decline),
            context.GetString(Resource.String.call_decline), decline).Build());
        builder.AddAction(new Notification.Action.Builder(Icon.CreateWithResource(context, Resource.Drawable.ic_call_answer),
            context.GetString(Resource.String.call_answer), answer).Build());
    }

    internal static WebUiServer.PendingPetitionItem? TakeCall(Intent? intent)
    {
        if (intent?.GetStringExtra(CallToken) is not { } token) return null;
        intent.RemoveExtra(CallToken);
        return Guid.TryParseExact(intent.Data?.LastPathSegment, "N", out var id) &&
            WebUiServer.PendingCall(id) is { } call && Tokens.TryGetValue(call, out var expected) && token == expected
            ? call : null;
    }
}

[BroadcastReceiver(Exported = false)]
public sealed class DeclineCallReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (AndroidCallNotification.TakeCall(intent) is { } call)
            WebUiServer.TryRespondToCall(call, accept: false);
    }
}
