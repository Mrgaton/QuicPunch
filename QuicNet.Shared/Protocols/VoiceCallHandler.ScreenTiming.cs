// Where the delay of a shared screen comes from. Each side only knows its own part, so the sender answers the periodic
// report of the viewer with the time the picture takes to leave. Peers that do not announce it never receive the message.
using System.Text.Json;
using QuicNet.Serialization;
using QuicNet.Video;

namespace QuicNet.Protocols;

/// <param name="encodeMs">From a captured picture to an encoded one, or null when the capture does not measure it.</param>
/// <param name="queueMs">Waiting in this computer to be sent.</param>
/// <param name="networkMs">On the way, without the confirmation that comes back.</param>
internal sealed record ScreenSendTiming(long generation, double? encodeMs, double queueMs, double networkMs);

internal sealed partial class VoiceCallHandler
{
    private const byte FrameTypeScreenTiming = 0x34;
    private const int MaxScreenTimingBytes = 512;

    public sealed partial class VoiceCallSession
    {
        private ScreenSendTiming? _receivedTiming;
        private long _receivedTimingAt;

        /// <summary>What the contact says about the screen it is sending, while it is recent.</summary>
        internal ScreenSendTiming? ReceivedScreenTiming => IsRemoteScreenSharing && Environment.TickCount64 - Volatile.Read(ref _receivedTimingAt) < 7000
            ? Volatile.Read(ref _receivedTiming) : null;

        /// <summary>The same about our own screen for this contact.</summary>
        internal ScreenSendTiming? SentScreenTiming
        {
            get
            {
                var profile = _owner.ScreenEncoder.Profile ?? _owner.PlatformScreenProfile;
                if (profile == null || !IsLocalScreenSharing || !CanReceiveLocalScreen(this)) return null;
                var capture = _owner.ScreenEncoder.Statistics ?? _owner.GetPlatformScreenCapture?.Invoke()?.Statistics;
                var send = ScreenTransport.send;
                // A picture is confirmed once it has arrived and the answer has come back.
                double back = RouteMs / 2;
                return new(profile.Generation, capture is { encode.samples: > 0 } ? capture.composition.p50Ms + capture.encode.p50Ms : null,
                    capture?.sendQueue.p50Ms ?? 0, send.samples > 0 ? Math.Max(send.p50Ms - back, back) : back);
            }
        }

        internal Task SendScreenTimingAsync() => NativeVideoCapabilities?.timingReportVersion == 1 && SentScreenTiming is { } timing
            ? SendFrameAsync(FrameTypeScreenTiming, JsonSerializer.SerializeToUtf8Bytes(timing, SharedJson.Options)) : Task.CompletedTask;

        internal void ReceiveScreenTiming(byte[] payload)
        {
            if (payload.Length > MaxScreenTimingBytes || !IsRemoteScreenSharing) return;
            try
            {
                if (JsonSerializer.Deserialize<ScreenSendTiming>(payload, SharedJson.Options) is not { } timing ||
                    !Valid(timing.encodeMs ?? 0) || !Valid(timing.queueMs) || !Valid(timing.networkMs)) return;
                Volatile.Write(ref _receivedTiming, timing);
                Volatile.Write(ref _receivedTimingAt, Environment.TickCount64);
            }
            catch (JsonException) { }

            static bool Valid(double value) => value is >= 0 and <= 60_000;
        }
    }
}
