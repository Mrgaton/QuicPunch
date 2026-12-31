// Llamada entrante en el escritorio: contestar o rechazar sin abrir QuicNet. Ventana propia en Windows y botones del aviso en Linux.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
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

    public void WithdrawNotification(string tag) => _icon?.Withdraw(tag);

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
                    accept => Answer(notice, accept)).WaitAsync(ct).ConfigureAwait(false);
                _calls[notice.Id] = window.Close;
                return true;
            }
            return OperatingSystem.IsLinux() && await ShowLinuxCallAsync(notice, ct).ConfigureAwait(false);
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

    // notify-send espera la respuesta y la escribe. Las versiones sin --action salen con un error y se usa el aviso normal.
    private async Task<bool> ShowLinuxCallAsync(AppNotice notice, CancellationToken ct)
    {
        var start = new ProcessStartInfo("notify-send") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in LinuxCallArguments(notice)) start.ArgumentList.Add(argument);
        Process process;
        try { process = Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception) { return false; }
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        // La primera línea es el número del aviso, que hace falta para retirarlo.
        string? number;
        try { number = await process.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            Stop(process);
            if (ex is OperationCanceledException) throw;
            return false;
        }
        if (!uint.TryParse(number, out uint shown)) { Stop(process); return false; }
        _calls[notice.Id] = () =>
        {
            Stop(process);
            _ = RunAsync("gdbus", ["call", "--session", "--dest", "org.freedesktop.Notifications", "--object-path", "/org/freedesktop/Notifications",
                "--method", "org.freedesktop.Notifications.CloseNotification", shown.ToString()], CancellationToken.None);
        };
        _ = Task.Run(async () =>
        {
            try
            {
                string? answer = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (answer is "answer" or "decline") Answer(notice, answer == "answer");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally { process.Dispose(); }
        }, CancellationToken.None);
        return true;

        static void Stop(Process process)
        {
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    internal static string[] LinuxCallArguments(AppNotice notice) =>
        ["--app-name=QuicNet", "--urgency=critical", "--category=call.incoming", "--hint=boolean:suppress-sound:true", "--print-id",
            "--action=answer=Contestar", "--action=decline=Rechazar", "--", notice.Title, System.Security.SecurityElement.Escape(notice.Message) ?? ""];
}
