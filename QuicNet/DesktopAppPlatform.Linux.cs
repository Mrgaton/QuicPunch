// Integración con el escritorio de Linux: avisos que se pueden pulsar, icono de la bandeja y equipo despierto en las llamadas.
using QuicNet.Linux;
using QuicNet.Notifications;

namespace QuicNet;

internal sealed partial class DesktopAppPlatform
{
    // Se conectan en segundo plano: el arranque no espera al panel ni al servicio de avisos.
    private Task<LinuxNotifications?> _linuxNotices = Task.FromResult<LinuxNotifications?>(null);
    private Task<LinuxTrayIcon?> _linuxTray = Task.FromResult<LinuxTrayIcon?>(null);
    private readonly DesktopInhibitor _callAwake = new("En una llamada");

    private void StartLinuxDesktop(string directory, CancellationTokenSource lifetime)
    {
        string? icon = DesktopWindowManager.PrepareWindowIcon(directory);
        _linuxNotices = Task.Run(() => Guarded(() => SessionBus.Shared is { } bus ? LinuxNotifications.Connect(bus, icon) : null));
        _linuxTray = Task.Run(() => Guarded(() =>
        {
            if (SessionBus.Open() is not { } bus) return null;
            var tray = LinuxTrayIcon.Create(bus, icon, () => _ = OpenWindowAsync(null, lifetime.Token), lifetime.Cancel);
            if (tray == null) bus.Dispose();
            return tray;
        }));

        static T? Guarded<T>(Func<T?> connect) where T : class
        {
            try { return connect(); }
            catch (Exception ex)
            {
                WebUi.WebUiServer.LogEvent("[NOTIFICATIONS] Escritorio de Linux: " + ex.Message);
                return null;
            }
        }
    }

    private bool TrayVisible => _icon?.IsReady == true || _linuxTray.Wait(TimeSpan.FromSeconds(3)) && _linuxTray.Result?.Visible == true;

    /// <summary>La ventana se ha cerrado y nada a la vista dice que QuicNet sigue en marcha.</summary>
    internal void TellStillRunning() => _ = Task.Run(() => TrayVisible ? Task.CompletedTask : TellAsync("QuicNet sigue abierto",
        "Este escritorio no tiene bandeja. Pulsa este aviso o abre QuicNet otra vez para volver a la ventana."));

    internal void TellWindowFailed() => _ = TellAsync("La ventana de QuicNet se ha cerrado",
        "QuicNet sigue funcionando. Pulsa este aviso para abrirla otra vez.");

    private Task TellAsync(string title, string message) => NotifyAsync(new("background", "system", title, message, "/", true, false, 0, "soft") { Tag = "background" }, true, CancellationToken.None);

    private void SetLinuxTrayMenu(Func<TrayItem[]> menu) => _ = SetLinuxTrayMenuAsync(menu);
    private async Task SetLinuxTrayMenuAsync(Func<TrayItem[]> menu)
    {
        if (await _linuxTray.ConfigureAwait(false) is not { } tray) return;
        tray.Menu = menu;
        tray.MenuChanged();
    }

    /// <summary>False when there is no notification service and another way has to be tried.</summary>
    private async Task<bool> ShowLinuxNoticeAsync(AppNotice notice) => await _linuxNotices.ConfigureAwait(false) is { } notices &&
        await Task.Run(() => notices.Show(notice.Title, notice.Message, notice.Tag, call: false, ["default", "Abrir"], _ => Open(notice.Url), notice.Picture)).ConfigureAwait(false) != 0;

    private async Task<bool> ShowLinuxCallAsync(AppNotice notice)
    {
        if (await _linuxNotices.ConfigureAwait(false) is not { } notices) return false;
        uint number = await Task.Run(() => notices.Show(notice.Title, notice.Message, notice.Tag, call: true, LinuxCallActions, action =>
        {
            if (action == "default") Open(notice.Url);
            else if (action is "answer" or "decline") Answer(notice, action == "answer");
        }, notice.Picture)).ConfigureAwait(false);
        if (number == 0) return false;
        _calls[notice.Id] = () => _ = Task.Run(() => notices.Close(number));
        return true;
    }
    internal static readonly string[] LinuxCallActions = ["default", "Abrir QuicNet", "answer", "Contestar", "decline", "Rechazar"];

    private void WithdrawLinuxNotice(string tag)
    {
        if (_linuxNotices is { IsCompletedSuccessfully: true, Result: { } notices }) _ = Task.Run(() => notices.Withdraw(tag));
    }

    /// <summary>Windows stays awake while there is sound; a Linux desktop would suspend in the middle of a call.</summary>
    public void CallsChanged()
    {
        _ = _callAwake.Hold(!QuicNet.Protocols.VoiceCallHandler.ActiveCalls.IsEmpty);
        if (_linuxTray is { IsCompletedSuccessfully: true, Result: { } tray }) _ = Task.Run(tray.MenuChanged);
    }

    private void StopLinuxDesktop()
    {
        if (!OperatingSystem.IsLinux()) return;
        _callAwake.Hold(false).Wait(TimeSpan.FromSeconds(2));
        if (_linuxTray.Wait(TimeSpan.FromSeconds(2))) _linuxTray.Result?.Dispose();
    }
}
