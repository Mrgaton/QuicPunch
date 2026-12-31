// Screen captured by the operating system (Android): what a contact can choose and how the request reaches the capture.
using QuicNet.Video;
using QuicPunch;
using QuicPunch.Permissions;

namespace QuicNet.Protocols;

internal sealed partial class VoiceCallHandler
{
    internal Func<PeerInfo, bool, ScreenTransmissionSettings?, CancellationToken, Task>? StartRemotePlatformScreen { get; set; }
    internal Func<ScreenEncoderOptions, CancellationToken, Task>? ConfigureRemotePlatformScreen { get; set; }
    internal Func<ScreenEncoderOptions?>? GetPlatformScreenOptions { get; set; }

    /// <summary>The first codec, in the automatic order, that this device can really encode.</summary>
    internal static (string Codec, int Bitrate)? AutomaticPlatformScreenCodec(IReadOnlyCollection<ScreenEncoderCapability> encoders,
        uint receiverMask, uint? receiverHardware)
    {
        foreach (var choice in AutomaticScreenCodecs(encoders, receiverMask, receiverHardware))
            if (encoders.Any(encoder => encoder.Available && encoder.Codec == choice.Codec)) return choice;
        return null;
    }

    private ScreenControlCapabilities PlatformScreenCapabilities(PeerInfo peer, VoiceCallSession? session, IPlatformScreenCapture platform)
    {
        uint receiverMask = session?.RemoteScreenDecoderCodecMask ?? 0;
        var encoders = platform.Encoders().Where(e => e.Available &&
            (receiverMask == 0 || (receiverMask & (1u << ScreenEncoderOptions.CodecIdFor(e.Codec))) != 0)).ToArray();
        bool sharing = IsLocalScreenSharing;
        bool accessible = !sharing || session != null && CanReceiveLocalScreen(session);
        // A camera is chosen on the device that holds it.
        bool canConfigure = accessible && (!sharing || LocalVideoKind == "screen") && Allows(peer, PermissionCatalog.ScreenConfigure);
        bool canRequest = Allows(peer, PermissionCatalog.ScreenView);
        bool chooseDisplay = !sharing && canConfigure && canRequest && session is { IsScreenShareAllowed: true };
        var options = sharing ? GetPlatformScreenOptions?.Invoke() : null;
        var profile = sharing ? PlatformScreenProfile : null;
        ScreenTransmissionSettings current;
        if (options != null)
            current = new(options.Codec, profile?.Width ?? options.Width, profile?.Height ?? options.Height, profile?.Fps ?? options.Fps,
                options.Bitrate, "auto", options.Preset, options.RateControl, options.Quality, options.KeyFrameIntervalMs, options.BufferMs);
        else
        {
            var automatic = AutomaticPlatformScreenCodec(encoders, receiverMask, session?.RemoteScreenDecoderHardwarePreferenceMask);
            current = new(automatic?.Codec ?? "h264", Fps: 30, Bitrate: automatic?.Bitrate ?? 12_000_000, RateControl: "vbr",
                KeyFrameIntervalMs: 0, BufferMs: 100, Source: chooseDisplay ? "desktop" : null);
        }
        ScreenControlReceiver[]? receivers = canConfigure && sharing ? ScreenControlReceivers(peer) : null;
        lock (_screenSettingsLock)
            return new(1, _screenSettingsRevision, "platform", sharing && accessible, canRequest, canConfigure,
                encoders.Select(e => e.Codec).Distinct().ToArray(), ["auto"], [720, 1080, 1440, 2160], [15, 24, 30, 60],
                500_000, 100_000_000, current, [], ["cbr", "vbr"], 0, 51, 0, 5000, 16, 250, receivers,
                AdministersScreen: canConfigure && sharing && session != null && canRequest,
                Displays: chooseDisplay ? [new ScreenCaptureSource("desktop", "Pantalla del dispositivo")] : null,
                HeightLimit: options?.Height, ControlIssue: session == null ? null : RemoteControlIssue(session, platform));
    }
}
