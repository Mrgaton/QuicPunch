// Llamadas entrantes. No son un aviso que pasa: mientras suenan se pueden contestar, también si se sale de la aplicación a mitad.
using System.Collections.Concurrent;
using QuicNet.Settings;

namespace QuicNet.Notifications;

internal sealed partial class AppNotificationService
{
    private sealed class RingingCall(string name, string hash)
    {
        internal readonly string Name = name, Hash = hash;
        /// <summary>The system already shows it. Only the ringer changes this.</summary>
        internal bool Shown;
    }

    private readonly ConcurrentDictionary<Guid, RingingCall> _ringingCalls = new();

    internal void RingIncomingCall(Guid request, string name, string hash, Task decision)
    {
        _ringingCalls[request] = new(name, hash);
        StopOutgoingTone();
        // The interface draws its card from the pending request. Only a missed call stays in the list of notices.
        RingChanged();
        _ = decision.ContinueWith(_ =>
        {
            _ringingCalls.TryRemove(request, out var _); RingChanged();
            DismissCall(request);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal void CallMissed(string name, string hash) =>
        Publish("calls", name, "Llamada perdida", "/call.html", hash, playSound: false, tag: MissedCallTag(hash), call: "missed");

    private static AppNotice? CallNotice(NotificationPreferences settings, Guid request, RingingCall call, bool focused) =>
        // The ringer makes the sound, so that it stops at once.
        Decide(settings, "calls", call.Name, "Llamada entrante", "/call.html", call.Hash, focused, DateTimeOffset.Now, request.ToString("N")) is { } notice
            ? notice with { Message = "Llamada entrante", Sound = false, Call = "incoming" } : null;

    // Checked again on each ring: whoever leaves QuicNet with a call ringing finds it in the system.
    private async Task ShowRingingCallsAsync(NotificationPreferences settings, bool focused)
    {
        if (!settings.Desktop || (focused && settings.InApp) || Platform is not { } platform) return;
        foreach (var (request, call) in _ringingCalls)
        {
            if (call.Shown || CallNotice(settings, request, call, focused) is not { Popup: true } notice) continue;
            call.Shown = true;
            try { await platform.NotifyAsync(WithPicture(notice, settings, call.Hash), true, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { throw; }
            catch (Exception ex) { ReportFailure("Enviar notificación de llamada", ex); }
            // It may have ended while the system was drawing it.
            if (!_ringingCalls.ContainsKey(request)) DismissCall(request);
        }
    }

    private void DismissCall(Guid request)
    {
        try { Platform?.DismissNotification(request.ToString("N")); }
        catch (Exception ex) { ReportFailure("Retirar notificación de llamada", ex); }
    }
}
