using QuicNet.Video;
using QuicPunch;
using QuicPunch.Permissions;

namespace QuicNet.Protocols;

// The screen with the shape of the viewer's device. It is one more source of the transmission, so it starts, changes and
// ends with the same permissions; here is only what comes before: installing its driver when the viewer asks for it.
internal sealed partial class VoiceCallHandler
{
    private const string InstallVirtualScreenAction = "install-virtual-screen";

    /// <summary>
    /// Shows the question over the given area, which is what the viewer sees, so that whoever controls this computer can
    /// also answer it. Null where there is no window to ask in.
    /// </summary>
    internal Func<string, RemoteInputArea?, Task<bool>>? ConfirmVirtualScreen { get; set; }

    private string? OfferedVirtualScreen => VirtualScreen.Shared.Status is { } status && (status != "missing" || ConfirmVirtualScreen != null) ? status : null;

    private ScreenControlReply RequestVirtualScreen(PeerInfo peer, VoiceCallSession session, ScreenControlRequest request)
    {
        if (!Allows(peer, PermissionCatalog.ScreenView) || !Allows(peer, PermissionCatalog.ScreenConfigure) ||
            !IsLocalScreenSharing || !CanReceiveLocalScreen(session) || _remoteCaptureOwner?.Id != peer.Id)
            return new(request.RequestId, false, "Denied", "No tienes permiso para añadir una pantalla a este equipo.");
        if (ConfirmVirtualScreen is not { } confirm || VirtualScreen.Shared.Status is not { } status)
            return new(request.RequestId, false, "Unsupported", "Ese equipo no admite la pantalla virtual.");
        if (status == "missing")
        {
            string source = NativeScreenSettings?.Source ?? "desktop";
            // Any screen shows a question asked in the whole desktop, and Windows then prefers the main one.
            var area = source == "desktop" ? null : WindowsRemoteInput.CaptureArea(source);
            VirtualScreen.Shared.RequestInstall(() => confirm(peer.Name ?? "Un contacto", area));
        }
        return new(request.RequestId, true, "Requested");
    }
}
