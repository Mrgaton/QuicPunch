// Avisos sobre lo mismo: uno sustituye al anterior, no repite el sonido y se retira cuando deja de ser cierto.
namespace QuicNet.Notifications;

internal sealed partial class AppNotificationService
{
    // Several messages in a row sound once; a contact who restarts something over and over, too.
    private static readonly TimeSpan ChatSoundGap = TimeSpan.FromSeconds(3), TagSoundGap = TimeSpan.FromSeconds(30);
    // Both belong to _presenceGate.
    private readonly Dictionary<string, DateTimeOffset> _lastSound = new(), _withdrawn = new();

    internal static string VideoTag(string certHash) => "video:" + certHash;
    internal static string MissedCallTag(string certHash) => "missed:" + certHash;

    private bool MaySound(string? about, bool chat, DateTimeOffset now)
    {
        if (about == null) return true;
        Forget(_lastSound, now, TagSoundGap);
        if (_lastSound.TryGetValue(about, out var last) && now - last < (chat ? ChatSoundGap : TagSoundGap)) return false;
        _lastSound[about] = now;
        return true;
    }

    /// <summary>What the notices with this tag said is over: the visible one goes away and a queued one is not shown.</summary>
    internal void Withdraw(string tag)
    {
        lock (_presenceGate)
        {
            var now = DateTimeOffset.UtcNow;
            Forget(_withdrawn, now, QueueTimeout);
            _withdrawn[tag] = now;
        }
        try { Platform?.WithdrawNotification(tag); }
        catch (Exception ex) { ReportFailure("Retirar notificación", ex); }
    }

    private bool IsWithdrawn(string? tag, DateTimeOffset created) => tag != null && _withdrawn.TryGetValue(tag, out var at) && at >= created;

    private static void Forget(Dictionary<string, DateTimeOffset> times, DateTimeOffset now, TimeSpan age)
    {
        foreach (var old in times.Where(pair => now - pair.Value >= age).Select(pair => pair.Key).ToArray()) times.Remove(old);
    }
}
