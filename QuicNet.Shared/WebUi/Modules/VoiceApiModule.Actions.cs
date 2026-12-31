// Acciones sobre la llamada que comparten la interfaz y el menú de la bandeja.
using QuicNet.Protocols;
using QuicNet.Serialization;
using QuicNet.Video;

namespace QuicNet.WebUi.Modules;

internal sealed partial class VoiceApiModule
{
    internal void SetMuted(bool muted)
    {
        _voiceHandler.AudioService.IsMuted = muted;
        BroadcastVoiceState();
    }

    internal void SetDeafened(bool deafened)
    {
        _voiceHandler.AudioService.IsDeafened = deafened;
        BroadcastVoiceState();
    }

    /// <summary>Hangs up, also while the call is still being placed or is reconnecting.</summary>
    internal bool EndCall(Guid peerId)
    {
        WebUiServer.CancelPendingConnection(peerId, _voiceHandler.ProtocolId);
        bool hungUp = _voiceHandler.Hangup(peerId);
        _logicalCalls.TryRemove(peerId, out _);
        BroadcastVoiceState();
        WebUiServer.BroadcastStatusUpdate();
        return hungUp;
    }

    internal async Task StopLocalVideoAsync(string? requestId = null)
    {
        CancelPortalStart();
        await NativeVideoRuntime.Instance.StopAsync("local").ConfigureAwait(false);
        Interlocked.Increment(ref _platformGeneration);
        _voiceHandler.PlatformScreenProfile = null;
        _platformTarget = null;
        try
        {
            if (_voiceHandler.VirtualDevices.Status.session is not { incoming: true, camera: true, phase: "starting" or "active" }
                && WebUiServer.Instance?.PlatformScreenCapture is { } platformCapture) await platformCapture.StopAsync().ConfigureAwait(false);
            await _voiceHandler.ScreenEncoder.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            // Whatever the capture does, nobody keeps receiving it.
            await VoiceCallHandler.StopScreenShareAsync().ConfigureAwait(false);
            BroadcastVoiceState();
        }
        _hub.Broadcast("screen_share_stopped", new VoiceApiModuleMessage3("local", "You") { requestId = requestId });
    }

    /// <summary>Calls in progress, including those waiting for the network to come back.</summary>
    internal (Guid Id, string? Name, bool Reconnecting)[] CurrentCalls() =>
        VoiceCallHandler.ActiveCalls.Values.Select(call => (call.Peer.Id, (string?)call.Peer.Name, false))
            .Concat(_logicalCalls.Values.Where(call => call.reconnecting && Guid.TryParse(call.peerId, out _))
                .Select(call => (Guid.Parse(call.peerId), call.peerName, true)))
            .DistinctBy(call => call.Item1).ToArray();
}
