// Actualización al abrir la aplicación: descarga la versión nueva, avisa con una cuenta atrás y la
// instala sin esperar a la inactividad, salvo que el usuario la aplace.
using System.Diagnostics;

namespace QuicNet.Updates;

public sealed partial class AutoUpdateService
{
    internal const int StartupCountdownSeconds = 10;
    /// <summary>After this long the application is in use: only the idle rule applies.</summary>
    private static readonly TimeSpan StartupWindow = TimeSpan.FromMinutes(3);
    internal long StartupTimestamp { get; set; } = Stopwatch.GetTimestamp();
    private bool WithinStartupWindow => Stopwatch.GetElapsedTime(StartupTimestamp) < StartupWindow;
    internal TimeSpan CountdownTick { get; set; } = TimeSpan.FromSeconds(1);
    private CancellationTokenSource? _countdown; // Guarded by _automaticGate, like _startupApproved.
    private bool _startupApproved;

    private static bool DeviceBusy => !QuicNet.Protocols.VoiceCallHandler.ActiveCalls.IsEmpty ||
        QuicNet.Protocols.VoiceCallHandler.Instance?.VirtualDevices.Status.session != null;

    /// <summary>
    /// Offers the pending update right after opening. Returns false while there is nothing to decide yet,
    /// so that the caller asks again.
    /// </summary>
    internal async Task<bool> TryStartupUpdateAsync(CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        if (!await _gate.WaitAsync(0, linked.Token)) return false;
        UpdateArtifact artifact;
        try
        {
            if (!WithinStartupWindow || Held) return true;
            if (Status.Stage is "current") return Status.FeedCheckComplete;
            if (_available == null || Status.Stage is not ("available" or "ready")) return false;
            artifact = _available;
            if (!Status.Automatic || DeviceBusy || File.Exists(FailedMarker(artifact)) ||
                _canStartAutomaticInstallation?.Invoke(artifact) == false) return true;
            if (_readyPath == null) await DownloadCoreAsync(linked.Token);
            if (!WithinStartupWindow) { SetWaitingForIdle(); return true; }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { return true; }
        catch (Exception ex)
        {
            Diagnostics.CoreErrorReporter.Report("Actualización al abrir", ex);
            ReportUpdateError(ex);
            return false;
        }
        finally { _gate.Release(); }

        // The countdown runs without the gate: installing or changing the channel by hand must not wait for it.
        if (!await CountDownAsync(artifact, linked.Token)) return true;
        try { await TryInstallAutomaticallyAsync(linked.Token); }
        finally { lock (_automaticGate) _startupApproved = false; }
        return true;
    }

    private async Task<bool> CountDownAsync(UpdateArtifact artifact, CancellationToken token)
    {
        var countdown = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_automaticGate) _countdown = countdown;
        try
        {
            for (int left = StartupCountdownSeconds; ; left--)
            {
                lock (_automaticGate)
                {
                    if (countdown.IsCancellationRequested || Held || !Status.Automatic || DeviceBusy ||
                        _available != artifact || _readyPath == null || Status.Stage != "ready") return false;
                    if (!WithinStartupWindow) { SetWaitingForIdle(); return false; }
                    if (left == 0)
                    {
                        _startupApproved = true;
                        return true;
                    }
                    Set(s => s with { RestartInSeconds = left, Message = "Actualización verificada. Se instalará en unos segundos." });
                }
                await Task.Delay(CountdownTick, countdown.Token);
            }
        }
        catch (OperationCanceledException) when (countdown.IsCancellationRequested) { return false; }
        finally
        {
            lock (_automaticGate)
            {
                _countdown = null;
                Set(s => s with { RestartInSeconds = null });
            }
            countdown.Dispose();
        }
    }

    /// <summary>The user keeps working: the update waits for the next time the device is idle.</summary>
    public void PostponeStartupUpdate()
    {
        lock (_automaticGate)
        {
            if (_countdown == null && !_startupApproved) return;
            CancelCountdown();
            Set(s => s.Stage == "ready" ? s with { Message = "Aplazada. Se instalará cuando no estés usando QuicNet." } : s);
        }
    }

    private void CancelCountdown()
    {
        lock (_automaticGate)
        {
            _startupApproved = false;
            _countdown?.Cancel();
            Set(s => s with { RestartInSeconds = null });
        }
    }
}
