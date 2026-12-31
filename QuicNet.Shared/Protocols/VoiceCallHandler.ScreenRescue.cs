using QuicNet.Video;
using QuicPunch;

namespace QuicNet.Protocols;

// Gives the monitors back to this computer while its desktop is on the screen made for a contact. The end of the call or of
// the transmission already does it. This is for the cases in which none of them ends: somebody sits down at the computer,
// or the device that asked for it is still connected but nobody is looking (its application is frozen, or in the background).
internal sealed partial class VoiceCallHandler
{
    // A picture that does not change sends nothing, and a viewer without pictures has nothing to report. So before giving up
    // a whole picture is sent, which any viewer that works answers.
    internal TimeSpan ViewerSilence { get; set; } = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ViewerProbeInterval = TimeSpan.FromSeconds(5);
    // Turning monitors on and off reconnects devices, and the first events are not from anybody.
    private static readonly TimeSpan LocalInputGrace = TimeSpan.FromSeconds(1.5);

    /// <summary>Tells when somebody uses the mouse or the keyboard of this computer. Null where it cannot be known.</summary>
    internal Func<Action, IDisposable?> WatchLocalPresence { get; set; } = WindowsLocalPresence.Watch;

    private int _watchingVirtualScreen;
    private long _viewerSeen;
    private long _virtualScreenSince;
    private int _localPresence;

    // The viewer has shown a picture, or keeps controlling.
    private void ViewerSeen(VoiceCallSession call)
    {
        if (_remoteCaptureOwner?.Id == call.Peer.Id) Volatile.Write(ref _viewerSeen, Environment.TickCount64);
    }

    private void GuardVirtualScreen()
    {
        Volatile.Write(ref _viewerSeen, Environment.TickCount64);
        Volatile.Write(ref _virtualScreenSince, Environment.TickCount64);
        Volatile.Write(ref _localPresence, 0);
        if (Interlocked.Exchange(ref _watchingVirtualScreen, 1) == 0) _ = Task.Run(WatchVirtualScreenAsync);
    }

    private void LocalPresenceNoticed()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _virtualScreenSince) >= LocalInputGrace.TotalMilliseconds)
            Volatile.Write(ref _localPresence, 1);
    }

    private async Task WatchVirtualScreenAsync()
    {
        var ct = _screenControlLifetime.Token;
        IDisposable? presence = null;
        try
        {
            presence = WatchLocalPresence(LocalPresenceNoticed);
            long probed = 0;
            while (VirtualScreen.Shared.Shown)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                if (Volatile.Read(ref _localPresence) != 0) await RestoreMonitorsAsync("local").ConfigureAwait(false);
                else if (_remoteCaptureOwner is { } owner && ActiveCalls.TryGetValue(owner.Id, out var call) && call.NativeVideoCapabilities?.receiveReportVersion == 1)
                {
                    long now = Environment.TickCount64, silence = now - Volatile.Read(ref _viewerSeen);
                    if (silence >= ViewerSilence.TotalMilliseconds) await RestoreMonitorsAsync("unseen").ConfigureAwait(false);
                    else if (silence >= ViewerSilence.TotalMilliseconds / 2 && now - probed >= ViewerProbeInterval.TotalMilliseconds)
                    {
                        probed = now;
                        RequestLocalVideoKeyFrame();
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            VirtualScreen.Log(ex.Message);
            await Task.Delay(1000).ConfigureAwait(false); // It starts again below while the screen is on.
        }
        finally
        {
            presence?.Dispose();
            Volatile.Write(ref _watchingVirtualScreen, 0);
            // Another capture may have asked for it while this one was ending.
            if (!ct.IsCancellationRequested && VirtualScreen.Shared.Shown) GuardVirtualScreen();
        }
    }

    // The contact goes on seeing the computer, now in its main monitor. The control ends: the person who is here goes first.
    private async Task RestoreMonitorsAsync(string reason)
    {
        VirtualScreen.Log(reason == "local" ? "Somebody is using this computer. The monitors come back." : "Nobody is looking at the shared screen. The monitors come back.");
        EndRemoteInput(incoming: true, reason: reason);
        var change = LeaveVirtualScreenAsync();
        // Whatever the capture is doing, the person in front of the computer does not wait for it.
        for (int attempt = 0; attempt < 30 && VirtualScreen.Shared.Shown && !change.IsCompleted; attempt++) await Task.Delay(100).ConfigureAwait(false);
        if (VirtualScreen.Shared.Shown) await Task.Run(VirtualScreen.Shared.Hide).ConfigureAwait(false);
        await change.ConfigureAwait(false);
        // What was noticed until now is already attended.
        Volatile.Write(ref _localPresence, 0);
        Volatile.Write(ref _viewerSeen, Environment.TickCount64);
    }

    private async Task LeaveVirtualScreenAsync()
    {
        bool entered = false;
        try
        {
            entered = await _screenChangeGate.WaitAsync(TimeSpan.FromSeconds(10), _screenControlLifetime.Token).ConfigureAwait(false);
            // The change in progress may have been the end of the adapted screen.
            if (!entered || NativeScreenSettings is not { } options || !ScreenShape.IsVirtual(options.Source) || !IsLocalScreenSharing) return;
            await StartNativeScreenCoreAsync(options with { Source = DefaultScreenSource(VirtualScreen.Shared.Displays()) },
                _remoteCaptureOwner, _screenControlLifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            VirtualScreen.Log("The transmission ends: " + ex.Message);
            await ScreenEncoder.StopAsync().ConfigureAwait(false);
            await StopScreenShareAsync().ConfigureAwait(false);
            OnLocalScreenControlChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        finally { if (entered) _screenChangeGate.Release(); }
    }
}
