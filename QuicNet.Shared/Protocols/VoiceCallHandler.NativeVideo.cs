using System.Text.Json;
using System.Diagnostics;
using QuicNet.Serialization;
using QuicNet.Video;
using QuicPunch;

namespace QuicNet.Protocols;

internal sealed record ScreenReceptionSample(long generation, byte codecId, int width, int height, string mode,
    long presented, double ingressFps, double decodedFps, double presentedFps, long ingressBitrate, VideoReceiverView? view,
    double? waitMs = null, double? showMs = null);
internal sealed record ScreenReceptionStatus(string peerId, ScreenReceptionSample sample, string? bottleneck,
    VideoPerformanceProfile[] verifiedProfiles, bool recent = true, long? sustainedIngressBitrate = null);

internal sealed partial class VoiceCallHandler
{
    private const byte FrameTypeNativeVideoCapabilities=0x2B;
    private const byte FrameTypeScreenReception = 0x2E;
    private const int MaxScreenReceptionBytes = 1024;
    /// <summary>Every screen and graphics card shows this rate. Above it, whoever falls behind counts.</summary>
    private const int ComfortableLimit = 60;
    internal event Action<ScreenReceptionStatus>? OnScreenReception;
    public sealed partial class VoiceCallSession
    {
        internal NativeVideoCapabilities? NativeVideoCapabilities {get;set;}
        private readonly object _receptionGate = new();
        private readonly List<VideoPerformanceProfile> _verifiedProfiles = [];
        private ScreenReceptionStatus? _screenReception;
        private long _lastReceptionSent, _lastReceptionReceived, _lastSentGeneration;
        private (long Ack, long Lost) _previousDelivery;
        private int _sustainedSamples, _lateSamples;

        /// <summary>60 once this viewer has not kept up with more during the call, or null.</summary>
        internal int? ComfortableFps { get; private set; }
        private System.Net.IPEndPoint? _receptionEndpoint;
        private readonly Queue<long> _recentIngressRates = new(3);

        internal VideoPerformanceProfile[] VerifiedProfiles { get { lock (_receptionGate) return _verifiedProfiles.ToArray(); } }

        internal ScreenReceptionStatus? ScreenReception
        {
            get
            {
                lock (_receptionGate)
                    return IsLocalScreenSharing && CanReceiveLocalScreen(this) && _screenReception is { } report && report.sample.generation ==
                        (_owner.ScreenEncoder.Profile ?? _owner.PlatformScreenProfile)?.Generation
                        ? report with { recent = IsReceptionRecent() } : null;
            }
        }

        internal Task ReportReceptionAsync(NativeVideoState state)
        {
            if (NativeVideoCapabilities?.receiveReportVersion != 1 || !IsRemoteScreenSharing || state.generation <= 0 ||
                state.presented <= 0 || state.view == null || state.error != null) return Task.CompletedTask;
            lock (_receptionGate)
            {
                long now = Stopwatch.GetTimestamp();
                if (_lastSentGeneration == state.generation && Stopwatch.GetElapsedTime(_lastReceptionSent, now).TotalSeconds < 2)
                    return Task.CompletedTask;
                (_lastSentGeneration, _lastReceptionSent) = (state.generation, now);
            }
            var sample = new ScreenReceptionSample(state.generation, state.codecId, state.width, state.height, state.mode,
                state.presented, state.fps, state.timing?.decodedFps ?? 0, state.timing?.presentedFps ?? 0, state.bitrate, state.view,
                state.timing?.receiveQueue.p50Ms, state.timing is { } timing ? timing.decode.p50Ms + timing.presentation.p50Ms : null);
            return SendFrameAsync(FrameTypeScreenReception, JsonSerializer.SerializeToUtf8Bytes(sample, SharedJson.Options));
        }

        internal ScreenReceptionStatus? ReceiveReception(byte[] payload)
        {
            if (payload.Length > MaxScreenReceptionBytes || NativeVideoCapabilities?.receiveReportVersion != 1 ||
                !IsLocalScreenSharing || !CanReceiveLocalScreen(this) || !IsScreenDecoderApproved) return null;
            var profile = _owner.ScreenEncoder.Profile ?? _owner.PlatformScreenProfile;
            if (profile == null) return null;
            ScreenReceptionSample? sample;
            try { sample = JsonSerializer.Deserialize<ScreenReceptionSample>(payload, SharedJson.Options); }
            catch (JsonException) { return null; }
            if (sample == null || sample.generation != profile.Generation || sample.codecId != profile.CodecId ||
                sample.width != profile.Width || sample.height != profile.Height || sample.presented <= 0 ||
                sample.mode is not ("hardware" or "software") || !ValidRate(sample.ingressFps) || !ValidRate(sample.decodedFps) ||
                !ValidRate(sample.presentedFps) || !ValidDelay(sample.waitMs) || !ValidDelay(sample.showMs) || sample.ingressBitrate is < 0 or > 500_000_000 ||
                sample.view is not { width: >= 1 and <= 16384, height: >= 1 and <= 16384 }) return null;

            lock (_receptionGate)
            {
                long now = Stopwatch.GetTimestamp();
                var previous = _screenReception?.sample;
                bool sameStream = previous?.generation == sample.generation;
                bool sameRoute = Equals(_receptionEndpoint, Peer.QuicEndPoint);
                double elapsed = Stopwatch.GetElapsedTime(_lastReceptionReceived, now).TotalSeconds;
                if (sameStream && elapsed < 1) return null;
                var delivery = VideoNetworkCounts;
                long lost = Math.Max(0, delivery.Lost - _previousDelivery.Lost);
                long delivered = Math.Max(0, delivery.Sent - _previousDelivery.Ack);
                _previousDelivery = delivery;
                string? bottleneck = sameStream && sameRoute && lost >= 3 && lost * 9 >= delivered ? "delivery" :
                    sample.ingressFps >= 10 && sample.decodedFps < sample.ingressFps * .8 ? "decoding" :
                    sample.decodedFps >= 10 && sample.presentedFps < sample.decodedFps * .8 ? "presentation" : null;
                _lateSamples = sameStream && bottleneck is "decoding" or "presentation" && sample.ingressFps > ComfortableLimit * 1.25 ? _lateSamples + 1 : 0;
                if (_lateSamples == 3) ComfortableFps = ComfortableLimit;
                double threshold = profile.Fps - Math.Max(1, profile.Fps * .03);
                if (sameStream && previous!.mode == sample.mode && elapsed is >= 1.5 and <= 4.5 &&
                    sample.ingressFps >= threshold && sample.decodedFps >= threshold && sample.presentedFps >= threshold &&
                    (sample.presented - previous.presented) / elapsed >= threshold && bottleneck == null)
                {
                    if (++_sustainedSamples == 3)
                    {
                        var verified = new VideoPerformanceProfile(sample.codecId, sample.width, sample.height, profile.Fps, sample.mode, "playback");
                        _verifiedProfiles.Remove(verified);
                        _verifiedProfiles.Add(verified);
                        if (_verifiedProfiles.Count > 12) _verifiedProfiles.RemoveAt(0);
                    }
                }
                else _sustainedSamples = 0;

                if (!sameStream || !sameRoute || elapsed > 4.5 || bottleneck == "delivery" || sample.ingressBitrate <= 0)
                    _recentIngressRates.Clear();
                if (sample.ingressBitrate > 0 && bottleneck != "delivery")
                {
                    if (_recentIngressRates.Count == 3) _recentIngressRates.Dequeue();
                    _recentIngressRates.Enqueue(sample.ingressBitrate);
                }
                _receptionEndpoint = Peer.QuicEndPoint;
                _lastReceptionReceived = now;
                long? sustainedBitrate = _recentIngressRates.Count == 3 ? _recentIngressRates.Min() : null;
                return _screenReception = new(Peer.Id.ToString(), sample, bottleneck, _verifiedProfiles.ToArray(),
                    sustainedIngressBitrate: sustainedBitrate);
            }

            static bool ValidRate(double value) => double.IsFinite(value) && value is >= 0 and <= 300;
            static bool ValidDelay(double? value) => value is null or >= 0 and <= 60_000;
        }

        private bool IsReceptionRecent() =>
            Equals(_receptionEndpoint, Peer.QuicEndPoint) && Stopwatch.GetElapsedTime(_lastReceptionReceived).TotalSeconds < 7;
    }
    internal async Task PublishNativeVideoCapabilitiesAsync()
    {
        var caps=NativeVideoRuntime.Instance.Capabilities;
        await SetLocalScreenCodecCapabilitiesAsync(LocalScreenEncoderCodecMask,caps.decoderMask,caps.hardwareMask).ConfigureAwait(false);
        foreach(var session in ActiveCalls.Values)await SendNativeCapabilitiesAsync(session).ConfigureAwait(false);
    }
    private static async Task SendNativeCapabilitiesAsync(VoiceCallSession session)
    {
        var capabilities=await NativeVideoRuntime.Instance.EnsureCapabilitiesAsync().ConfigureAwait(false);
        await session.SendFrameAsync(FrameTypeNativeVideoCapabilities,JsonSerializer.SerializeToUtf8Bytes(capabilities,SharedJson.Options)).ConfigureAwait(false);
    }
    private void ReceiveNativeCapabilities(PeerInfo peer,byte[] payload)
    {
        if(payload.Length>32768)return;
        try
        {
            var caps=JsonSerializer.Deserialize<NativeVideoCapabilities>(payload,SharedJson.Options);
            if(caps==null||caps.engine==null||caps.engine.Length>128||caps.decoders==null||caps.decoders.Length>16||caps.decoders.Any(d=>d==null||d.codecId is not (0 or 1 or 3 or 4 or 5)||d.reason==null||d.reason.Length>1024||d.codec==null||d.codec.Length>128||d.status is not ("hardware" or "software" or "unsupported" or "unknown")||d.component?.Length>256||d.testWidth is < 0 or > 7680||d.testHeight is < 0 or > 4320))return;
            if (caps.displayFps is < 0 or > 1000) return;
            if (caps.profiles is { } profiles && (profiles.Length > 48 || profiles.Any(p => p == null ||
                p.codecId is not (1 or 3 or 4 or 5) || p.width is < 2 or > 7680 || p.height is < 2 or > 4320 ||
                p.fps is < 1 or > 240 || p.mode is not ("hardware" or "software") || p.source != "mediacodec"))) return;
            if(ActiveCalls.TryGetValue(peer.Id,out var session))
            {
                session.NativeVideoCapabilities=caps;
                OnScreenCodecCapabilitiesReceived?.Invoke(peer,session.RemoteScreenEncoderCodecMask,session.RemoteScreenDecoderCodecMask);
            }
        }
        catch(JsonException){}
    }

    internal Task ReportScreenReceptionAsync(NativeVideoState state) =>
        Guid.TryParse(state.peerId, out var peerId) && ActiveCalls.TryGetValue(peerId, out var session)
            ? session.ReportReceptionAsync(state) : Task.CompletedTask;
    internal async Task ReplyNativeDecoderProbeAsync(PeerInfo peer,JsonElement probe)
    {
        try
        {
            var request=probe.Deserialize<ScreenDecoderProbeMessage>(SharedJson.Options);
            if(request==null)return;
            var result=await NativeVideoRuntime.Instance.CheckProfileAsync(request.codec,request.width,request.height,request.description).ConfigureAwait(false);
            var diagnostic=JsonSerializer.SerializeToElement(new ScreenDecoderDiagnostic(request.codec,request.width,request.height,result.Mode,result.Reason),SharedJson.Options);
            await ReplyScreenDecoderProbeAsync(peer.Id,request.requestId,result.Supported,diagnostic).ConfigureAwait(false);
        }
        catch(Exception ex){QuicPunchLog.Info("[NATIVE VIDEO] Probe failed: "+ex.Message);}
    }
}
