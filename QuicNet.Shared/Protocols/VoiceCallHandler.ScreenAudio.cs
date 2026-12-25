// Screen audio: capture lifetime, Opus framing between peers and playback delivery.
using QuicNet.Video;
using QuicPunch;

namespace QuicNet.Protocols;

internal sealed partial class VoiceCallHandler
{
    public const byte FrameTypeScreenShareOpusAudio = 0x30;
    private const byte FrameTypeScreenAudioCapabilities = 0x2F;
    private const byte ScreenAudioVersion = 1;
    private static readonly ScreenAudioEncoder ScreenAudioOutput = new();

    /// <summary>Opus bits per second for shared audio; applies immediately.</summary>
    internal static int ScreenAudioBitrate
    {
        get => ScreenAudioOutput.Bitrate;
        set => ScreenAudioOutput.Bitrate = value;
    }

    /// <summary>Takes interleaved stereo PCM16 48 kHz from any capture and sends it compressed.</summary>
    public static async Task SendScreenAudioAsync(byte[] pcm)
    {
        if (pcm == null || pcm.Length == 0 || !IsLocalScreenSharing) return;
        // Peers that cannot play Opus get no audio: raw PCM never leaves this device.
        var viewers = ActiveCalls.Values.Where(s => s.SupportsOpusScreenAudio && CanReceiveLocalScreen(s)).ToArray();
        if (viewers.Length == 0) return;
        foreach (byte[] packet in ScreenAudioOutput.Encode(pcm))
        {
            byte[][] previous;
            lock (RecentScreenAudio) { previous = RecentScreenAudio.Snapshot(); RecentScreenAudio.Add(packet); }
            foreach (var session in viewers)
                await session.SendFrameAsync(FrameTypeScreenShareOpusAudio, session.AddScreenAudioCopies(packet, previous)).ConfigureAwait(false);
        }
    }

    private static Task SendScreenAudioCapabilitiesAsync(VoiceCallSession session) =>
        session.SendFrameAsync(FrameTypeScreenAudioCapabilities, new[] { ScreenAudioVersion, LocalRedundancyFlags });

    // Playback always receives PCM, so the local interface does not depend on the wire codec.
    private void DeliverScreenAudio(VoiceCallSession session, byte frameType, byte[] payload)
    {
        if (frameType == FrameTypeScreenShareOpusAudio) payload = session.DecodeScreenAudio(payload);
        else payload = ScreenAudioFormat.FromMono(payload);
        if (payload.Length > 0) OnScreenAudioReceived?.Invoke(session.Peer, payload);
    }

    public sealed partial class VoiceCallSession
    {
        private ScreenAudioDecoder? _screenAudioDecoder;
        internal volatile bool SupportsOpusScreenAudio;

        // Created on first use; calls without shared audio never pay for a decoder.
        internal byte[] DecodeScreenAudio(byte[] packet) =>
            LazyInitializer.EnsureInitialized(ref _screenAudioDecoder, () => new()).Decode(packet);
    }

    private readonly SemaphoreSlim _screenAudioGate = new(1, 1);
    private WindowsSystemAudioCapture? _systemAudioCapture;
    internal volatile string? SystemAudioShareId;
    internal event Action<string, string>? SystemAudioCaptureFailed;

    internal async Task StartSystemAudioAsync(string shareId)
    {
        await _screenAudioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsLocalScreenSharing || ActiveCalls.IsEmpty || LocalVideoKind != "screen" || SystemAudioShareId != shareId)
                throw new InvalidOperationException("La pantalla que autorizó el audio ya no se está compartiendo.");
            if (_systemAudioCapture != null) return;
            var capture = await WindowsSystemAudioCapture.StartAsync(packet =>
                SystemAudioShareId == shareId ? SendScreenAudioAsync(packet) : Task.CompletedTask).ConfigureAwait(false);
            if (!IsLocalScreenSharing || ActiveCalls.IsEmpty || SystemAudioShareId != shareId)
            {
                await capture.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException("La pantalla se dejó de compartir durante el inicio del audio.");
            }
            capture.Failed += error =>
            {
                QuicPunchLog.Error("[SCREEN AUDIO] La captura sin audio de llamada se detuvo: " + error.Message);
                SystemAudioCaptureFailed?.Invoke(shareId, "Se ha detenido el audio compartido: " + error.Message);
            };
            _systemAudioCapture = capture;
        }
        finally { _screenAudioGate.Release(); }
    }

    /// <summary>Adds the computer's sound to the screen. A failure leaves the picture running and is reported.</summary>
    private async Task ShareSystemAudioAsync()
    {
        string shareId = Guid.NewGuid().ToString();
        SystemAudioShareId = shareId;
        try { await StartSystemAudioAsync(shareId).ConfigureAwait(false); }
        catch (Exception error) when (error is PlatformNotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException or TimeoutException)
        {
            Interlocked.CompareExchange(ref SystemAudioShareId, null, shareId);
            SystemAudioCaptureFailed?.Invoke(shareId, "Se comparte la pantalla sin sonido. " + error.Message);
        }
    }

    internal async Task StopSystemAudioAsync(string? shareId = null)
    {
        if (shareId == null) SystemAudioShareId = null;
        await _screenAudioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (shareId != null && SystemAudioShareId != shareId) return;
            SystemAudioShareId = null;
            if (_systemAudioCapture is { } capture)
            {
                _systemAudioCapture = null;
                await capture.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally { _screenAudioGate.Release(); }
    }
}
