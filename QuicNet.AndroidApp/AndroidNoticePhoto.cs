// La foto del contacto en las notificaciones. Un mensaje se publica como conversación: Android pone la foto grande
// y el logotipo de QuicNet en pequeño encima, igual que en otras aplicaciones de mensajes.
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using QuicNet.Notifications;

namespace QuicNet.AndroidApp;

internal static class AndroidNoticePhoto
{
    internal static Icon? Load(AppNotice notice)
    {
        if (notice.Picture == null) return null;
        var bitmap = BitmapFactory.DecodeFile(notice.Picture);
        return bitmap == null ? null : Icon.CreateWithBitmap(bitmap);
    }

    private static string ShortcutOf(Guid chat) => $"chat:{chat}";

    internal static void Forget(Context context, Guid chat)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) || context.GetSystemService(Context.ShortcutService) is not ShortcutManager shortcuts) return;
        try { shortcuts.RemoveLongLivedShortcuts([ShortcutOf(chat)]); }
        catch (Java.Lang.RuntimeException ex) { Android.Util.Log.Warn("QuicNet", "[CHAT NOTICE] " + ex.Message); }
    }

    /// <summary>False when Android refuses the conversation: the message is then shown like any other notice.</summary>
    internal static bool TryUseConversation(Context context, Notification.Builder builder, AppNotice notice, Guid chat, Intent open, Icon? photo)
    {
        try
        {
            string id = ShortcutOf(chat), name = string.IsNullOrWhiteSpace(notice.Title) ? "QuicNet" : notice.Title;
            var person = new Person.Builder().SetName(name)!.SetKey(id)!.SetIcon(photo)!.SetImportant(true)!.Build()!;
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && context.GetSystemService(Context.ShortcutService) is ShortcutManager shortcuts)
            {
                // A conversation needs a shortcut that outlives the notification.
                var shortcut = new ShortcutInfo.Builder(context, id).SetShortLabel(name)!.SetLongLived(true)!.SetPerson(person)!
                    .SetIntent(new Intent(open).SetAction(Intent.ActionView)!)!;
                if (photo != null) shortcut.SetIcon(photo);
                // Only for the notification: contacts are not listed in the menu of the launcher icon.
                if (OperatingSystem.IsAndroidVersionAtLeast(33)) shortcut.SetExcludedFromSurfaces((int)ShortcutSurface.Launcher);
                shortcuts.PushDynamicShortcut(shortcut.Build()!);
                builder.SetShortcutId(id);
            }
            builder.SetStyle(new Notification.MessagingStyle(new Person.Builder().SetName("Tú")!.Build()!)
                .AddMessage(new Notification.MessagingStyle.Message(notice.Message, Java.Lang.JavaSystem.CurrentTimeMillis(), person)));
            return true;
        }
        catch (Java.Lang.RuntimeException ex)
        {
            // The launcher limits how often shortcuts change; the message matters more than how it looks.
            Android.Util.Log.Warn("QuicNet", "[CHAT NOTICE] " + ex.Message);
            return false;
        }
    }
}
