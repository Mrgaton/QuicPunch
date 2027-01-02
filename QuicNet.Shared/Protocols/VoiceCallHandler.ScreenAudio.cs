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
        set => ScreenAudioOutput.Bitrate = SoundOutput.Bitrate = value;
    }

    /// <summary>Takes interleaved stereo PCM16 48 kHz from any capture and sends it compressed.</summary>
    public static async Task SendScreenAudioAsync(byte[] pcm)
    {
        if (pcm == null || pcm.Length == 0 || !IsLocalScreenSharing) return;
        // Whoever already hears this computer on its own does not get it twice.
        // Peers that cannot play Opus get no audio: raw PCM never leaves this device.
        var viewers = ActiveCalls.Values.Where(s => s.SupportsOpusScreenAudio && s.SoundEpoch == 0 && CanReceiveLocalScreen(s)).ToArray();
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

    // One capture of this computer serves the screen and whoever listens without it. The gate protects its start and its end.
    private readonly SemaphoreSlim _screenAudioGate = new(1, 1);
    private ISystemAudioCapture? _systemAudioCapture;
    /// <summary>The share that may have sound, and the one that has it now.</summary>
    internal volatile string? SystemAudioShareId;
    private volatile string? _screenAudioShare;
    internal event Action<string, string>? SystemAudioCaptureFailed;

    internal async Task StartSystemAudioAsync(string shareId)
    {
        await _screenAudioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsLocalScreenSharing || ActiveCalls.IsEmpty || LocalVideoKind != "screen" || SystemAudioShareId != shareId)
                throw new InvalidOperationException("La pantalla que autorizó el audio ya no se está compartiendo.");
            if (_screenAudioShare == shareId) return;
            await EnsureSoundCaptureAsync().ConfigureAwait(false);
            if (!IsLocalScreenSharing || ActiveCalls.IsEmpty || SystemAudioShareId != shareId)
                throw new InvalidOperationException("La pantalla se dejó de compartir durante el inicio del audio.");
            _screenAudioShare = shareId;
        }
        finally
        {
            await DropSoundCaptureAsync().ConfigureAwait(false);
            _screenAudioGate.Release();
        }
        ChangeShares();
    }

    private async Task EnsureSoundCaptureAsync()
    {
        if (_systemAudioCapture != null) return;
        var capture = await StartSoundCapture(async packet =>
        {
            if (_screenAudioShare is { } share && share == SystemAudioShareId) await SendScreenAudioAsync(packet).ConfigureAwait(false);
            await SendSoundAsync(packet).ConfigureAwait(false);
        }).ConfigureAwait(false);
        _systemAudioCapture = capture;
        // Apart: the capture reports it from the work that its end waits for.
        capture.Failed += error => _ = Task.Run(() => SoundCaptureFailedAsync(capture, error));
    }

    // With the gate held.
    private async Task DropSoundCaptureAsync()
    {
        if (_systemAudioCapture is not { } capture || _screenAudioShare != null ||
            ActiveCalls.Values.Any(session => session.Owner == this && session.SoundEpoch != 0)) return;
        _systemAudioCapture = null;
        await capture.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Closes the capture as soon as nobody listens.</summary>
    private async Task ReleaseSoundCaptureAsync()
    {
        await _screenAudioGate.WaitAsync().ConfigureAwait(false);
        try { await DropSoundCaptureAsync().ConfigureAwait(false); }
        finally { _screenAudioGate.Release(); }
    }

    private async Task SoundCaptureFailedAsync(ISystemAudioCapture capture, Exception error)
    {
        QuicPunchLog.Error("[SCREEN AUDIO] La captura sin audio de llamada se detuvo: " + error.Message);
        string? share;
        await _screenAudioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_systemAudioCapture, capture)) return;
            _systemAudioCapture = null;
            share = _screenAudioShare;
            _screenAudioShare = null;
            await capture.DisposeAsync().ConfigureAwait(false);
        }
        finally { _screenAudioGate.Release(); }
        if (share != null) SystemAudioCaptureFailed?.Invoke(share, "Se ha detenido el audio compartido: " + error.Message);
        foreach (var session in ActiveCalls.Values.Where(session => session.Owner == this && session.SoundEpoch != 0).ToArray())
        {
            await StopSoundToAsync(session, "failed").ConfigureAwait(false);
            SoundInterrupted?.Invoke(session.Peer, error.Message);
        }
        ChangeShares();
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
            if (_screenAudioShare == null && _systemAudioCapture == null) return;
            _screenAudioShare = null;
            await DropSoundCaptureAsync().ConfigureAwait(false);
        }
        finally { _screenAudioGate.Release(); }
        ChangeShares();
    }
}
