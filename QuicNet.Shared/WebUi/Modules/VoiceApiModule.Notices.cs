// Avisos de la llamada que dejan de tener sentido: se retiran en cuanto termina lo que anunciaban.
using QuicNet.Notifications;

namespace QuicNet.WebUi.Modules;

internal sealed partial class VoiceApiModule
{
    private const string PausedTag = "screen-paused", RequestTag = "screen-request:", DevicesTag = "devices:";
    private Guid? _announcedDevices;

    private void WithdrawFinishedNotices()
    {
        _voiceHandler.OnScreenShareStopped += peer => Withdraw(AppNotificationService.VideoTag(Convert.ToHexString(peer.CertHash)));
        _voiceHandler.OnCallEnded += peer => Withdraw(AppNotificationService.VideoTag(Convert.ToHexString(peer.CertHash)));
        _voiceHandler.OnCallEnded += peer => Withdraw(SoundTag(peer.Id));
        _voiceHandler.OnCallEnded += peer => Withdraw(ClipboardTag(peer.Id));
        _voiceHandler.OnCallEstablished += peer => Withdraw(AppNotificationService.MissedCallTag(Convert.ToHexString(peer.CertHash)));
    }

    /// <summary>Which request for the camera or the microphone is waiting now. The notice of the previous one goes away.</summary>
    private void AnnounceDevices(Guid? waiting)
    {
        var previous = _announcedDevices;
        _announcedDevices = waiting;
        if (previous is { } gone && gone != waiting) Withdraw(DevicesTag + gone);
    }

    private static void Withdraw(string tag) => WebUiServer.Instance?.Notifications?.Withdraw(tag);
}
