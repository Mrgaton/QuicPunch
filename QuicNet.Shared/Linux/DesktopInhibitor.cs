// Pide al escritorio que no apague los monitores, bloquee ni suspenda. Vale para KDE, GNOME, hypridle y el servicio de Omarchy.
using QuicPunch;

namespace QuicNet.Linux;

/// <summary>One reason to stay awake. The desktop withdraws it by itself if the process ends without releasing it.</summary>
internal sealed class DesktopInhibitor(string reason, Func<SessionBus?>? connect = null)
{
    private const string Saver = "org.freedesktop.ScreenSaver", SaverPath = "/org/freedesktop/ScreenSaver",
        Portal = "org.freedesktop.portal.Desktop", PortalPath = "/org/freedesktop/portal/desktop";
    private readonly Func<SessionBus?> _connect = connect ?? (() => SessionBus.Shared);
    private readonly object _gate = new();
    private Task _work = Task.CompletedTask;
    private Action? _release;

    internal bool Held { get; private set; }

    /// <summary>Returns at once; the requests reach the desktop in order. The task ends when it has answered.</summary>
    internal Task Hold(bool required)
    {
        if (!OperatingSystem.IsLinux()) return Task.CompletedTask;
        lock (_gate)
        {
            if (Held == required) return _work;
            Held = required;
            return _work = _work.ContinueWith(_ => Apply(required), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    internal bool Granted => Volatile.Read(ref _release) != null;

    private void Apply(bool required)
    {
        try
        {
            if (!required)
            {
                Interlocked.Exchange(ref _release, null)?.Invoke();
                return;
            }
            if (_connect() is not { } bus) return;
            string text = SessionBus.Quote(reason);
            if (bus.Call(Saver, SaverPath, Saver, "Inhibit", $"('QuicNet', {text})") is [{ Number: > 0 } cookie])
                _release = () => bus.Call(Saver, SaverPath, Saver, "UnInhibit", $"(uint32 {cookie.Number},)");
            // 4 is suspending and 8 is being idle.
            else if (bus.Call(Portal, PortalPath, "org.freedesktop.portal.Inhibit", "Inhibit", out string? failure,
                $"('', uint32 12, {{'reason': <{text}>}})", start: true) is [var request])
                _release = () => bus.Call(Portal, request.Text, "org.freedesktop.portal.Request", "Close");
            else QuicPunchLog.Info("[DESKTOP] The monitors may turn off: " + failure);
        }
        catch (Exception ex) { QuicPunchLog.Recovered("Desktop inhibitor", ex); }
    }
}
