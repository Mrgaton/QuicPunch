// Llamada entrante en el escritorio: contestar o rechazar sin abrir QuicNet. Ventana propia en Windows y botones del aviso en Linux
// (DesktopAppPlatform.Linux.cs).
using System.Collections.Concurrent;
using QuicNet.Notifications;
using QuicNet.WebUi;

namespace QuicNet;

internal sealed partial class DesktopAppPlatform
{
    // Cada llamada que se está mostrando, con la forma de retirarla.
    private readonly ConcurrentDictionary<string, Action> _calls = new();
    private Func<bool>? _torColors;

    public void DismissNotification(string id)
    {
        if (_calls.TryRemove(id, out var close)) close();
    }

    public void WithdrawNotification(string tag)
    {
        _icon?.Withdraw(tag);
        WithdrawLinuxNotice(tag);
    }

    private void CloseCalls()
    {
        foreach (string id in _calls.Keys) DismissNotification(id);
    }

    /// <summary>False when this system cannot offer the buttons: the call is announced like any other notice.</summary>
    private async Task<bool> ShowCallAsync(AppNotice notice, CancellationToken ct)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (WindowsCallWindow.Busy) return false;
                var window = await WindowsCallWindow.ShowAsync(notice.Title, notice.Message, _torColors?.Invoke() == true,
                    accept => Answer(notice, accept), notice.Picture).WaitAsync(ct).ConfigureAwait(false);
                _calls[notice.Id] = window.Close;
                return true;
            }
            return OperatingSystem.IsLinux() && await ShowLinuxCallAsync(notice).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            WebUiServer.LogEvent("[NOTIFICATIONS] Ventana de llamada: " + ex.Message);
            return false;
        }
    }

    private void Answer(AppNotice notice, bool accept)
    {
        DismissNotification(notice.Id);
        if (!Guid.TryParseExact(notice.Id, "N", out var request)) return;
        try
        {
            WebUiServer.AnswerCall(request, accept);
            if (accept) Open(notice.Url);
        }
        // Quien llamaba colgó justo antes: el aviso de llamada perdida ya lo cuenta.
        catch (InvalidOperationException ex) { WebUiServer.LogEvent("[NOTIFICATIONS] " + ex.Message); }
    }
}
