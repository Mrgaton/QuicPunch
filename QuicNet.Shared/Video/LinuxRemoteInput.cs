// Which way of controlling this Linux computer suits the picture that is being shared.
namespace QuicNet.Video;

internal static class LinuxRemoteInput
{
    private static (LinuxPortalStream Stream, WlrRemoteInput.Output? Output)? _found;

    /// <summary>A Wayland desktop where the control can be granted, once the person has shared a screen.</summary>
    internal static bool WaylandSupported => LinuxScreenPortal.IsWayland && (WlrRemoteInput.IsSupported || LinuxScreenPortal.ControlDevices != 0);

    /// <summary>Whether the desktop and its monitors can be controlled, before knowing what will be shared.</summary>
    internal static bool DesktopSupported => X11RemoteInput.CaptureArea("desktop") != null || WaylandSupported;

    internal static (RemoteInputArea Area, Func<IRemoteInputDevice?> Create)? Find(string source, FfmpegScreenEncoder encoder)
    {
        if (X11RemoteInput.CaptureArea(source) is { } x11) return (x11, () => new X11RemoteInput());
        if (source != LinuxScreenPortal.Source || encoder.PortalStream is not { } stream) return null;
        if (PortalRemoteInput.Area(stream) is { } granted) return (granted, () => new PortalRemoteInput(stream, encoder.SendPortalInput));
        // Asked for every group of events: the monitor of a capture is looked up once.
        if (_found is not { } found || !ReferenceEquals(found.Stream, stream)) _found = found = (stream, WlrRemoteInput.Find(stream));
        return found.Output is { } output ? (output.Area, () => WlrRemoteInput.Open(output.Name)) : null;
    }
}
