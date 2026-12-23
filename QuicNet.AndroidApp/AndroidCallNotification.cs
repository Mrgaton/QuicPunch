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

    internal static bool TryConfigure(Context context, Notification.Builder builder, AppNotice notice)
    {
        if (!Guid.TryParseExact(notice.Id, "N", out var id) || WebUiServer.PendingCall(id) is not { } call)
            return false;

        var token = Tokens.GetValue(call, static _ => Guid.NewGuid().ToString("N"));
        var uri = Android.Net.Uri.Parse($"quicnet://call/{id:N}");
        var decline = PendingIntent.GetBroadcast(context, 0,
            new Intent(context, typeof(DeclineCallReceiver)).SetData(uri).PutExtra(CallToken, token), Flags)!;
        var answer = PendingIntent.GetActivity(context, 0,
            new Intent(context, typeof(MainActivity)).SetData(uri)
                .PutExtra("quicnetRoute", notice.Url)
                .PutExtra(CallToken, token)
                .AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop), Flags)!;

        builder.SetAutoCancel(false).SetSmallIcon(Resource.Drawable.ic_call_answer);
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var caller = new Person.Builder().SetName(string.IsNullOrWhiteSpace(notice.Title) ? "QuicNet" : notice.Title).Build();
            builder.SetStyle(Notification.CallStyle.ForIncomingCall(caller, decline, answer)
                .SetIsVideo(false)
                .SetAnswerButtonColorHint(new Android.Graphics.Color(context.GetColor(Resource.Color.call_answer)))
                .SetDeclineButtonColorHint(new Android.Graphics.Color(context.GetColor(Resource.Color.call_decline))));
        }
        else
        {
            // Android 10 and 11 hide standard action icons in the shade. Keep the actions
            // for notification listeners and show the same intents in the phone layout.
            builder.AddAction(new Notification.Action.Builder(Icon.CreateWithResource(context, Resource.Drawable.ic_call_decline),
                context.GetString(Resource.String.call_decline), decline).Build());
            builder.AddAction(new Notification.Action.Builder(Icon.CreateWithResource(context, Resource.Drawable.ic_call_answer),
                context.GetString(Resource.String.call_answer), answer).Build());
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
