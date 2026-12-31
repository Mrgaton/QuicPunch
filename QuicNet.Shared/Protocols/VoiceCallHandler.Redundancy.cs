// Extra data that lets a peer rebuild lost voice, screen audio or video without a retransmission:
// the user's choice for each medium, what each peer understands, and when "automatic" spends bandwidth.
using System.Buffers.Binary;
using QuicNet.Video;
using QuicPunch.Audio;
using QuicPunch.Helpers;

namespace QuicNet.Protocols;

/// <summary>Serialized by name in preferences and in the local API.</summary>
internal enum RedundancyMode { off, auto, medium, high }

/// <summary>
/// What the call measures and applies to one peer. videoPause says why the automatic video protection is off despite the
/// losses: "queue" (the connection is full) or "retransmission" (a lost packet arrives again in time).
/// </summary>
internal sealed record CallNetworkStatus(double? rttMs, double? lossPercent, bool redundancySupported,
    int voiceProtection, int screenAudioCopies, int videoParity, string? videoPause = null, long rebuiltVideo = 0);

internal sealed partial class VoiceCallHandler
{
    public const byte FrameTypeVideoShard = 0x31;
    private const byte VoiceCopiesFlag = 1, ScreenAudioCopiesFlag = 2, VideoShardsFlag = 4;
    private const byte LocalRedundancyFlags = VoiceCopiesFlag | ScreenAudioCopiesFlag | VideoShardsFlag;
    // QUIC peers allow 512 incoming streams. A protected unit uses up to ten of them.
    private const int MaximumInboundMediaStreams = 512;
    private const int MaximumShardedUnits = 40;
    // Loss comes in episodes: keep protecting for half a minute after the last one.
    private const int CalmObservations = 15;
    private const int MinimumObservedPackets = 50;

    private static readonly RecentAudioFrames RecentScreenAudio = new();

    private static RedundancyMode _voiceRedundancy = RedundancyMode.auto;
    internal static RedundancyMode VoiceRedundancy
    {
        get => _voiceRedundancy;
        set { _voiceRedundancy = value; Instance?.ApplyVoiceProtection(); }
    }
    internal static RedundancyMode ScreenAudioRedundancy { get; set; } = RedundancyMode.auto;
    internal static RedundancyMode VideoRedundancy { get; set; } = RedundancyMode.auto;

    public sealed partial class VoiceCallSession
    {
        private byte _redundancyFlags;
        private int _automaticLevel, _calmObservations;
        private bool _congested;
        private double? _lossRatio, _rttMs;
        private long _rebuiltUnits;
        private double _currentRttFloor = double.PositiveInfinity, _previousRttFloor = double.PositiveInfinity;
        private long _rttFloorSince;
        private AudioRun _screenAudioRun;
        private readonly object _sentVoiceGate = new();
        private ushort _lastVoiceSequence, _lastVoiceTimestamp;
        private int _sentVoiceMs = -1, _voiceSinceSummary;

        /// <summary>Counts how many earlier frames this peer was already sent, so a copy never reveals one it was denied.</summary>
        private struct AudioRun
        {
            private ushort _last;
            private int _length;

            public int Advance(byte[] framed)
            {
                ushort sequence = BinaryPrimitives.ReadUInt16LittleEndian(framed.AsSpan(1));
                _length = _length > 0 && sequence == (ushort)(_last + 1) ? Math.Min(_length + 1, RedundantAudioPacket.MaximumCopies + 1) : 1;
                _last = sequence;
                return _length - 1;
            }
        }

        internal void ReceiveRedundancyCapabilities(byte[]? payload) =>
            Volatile.Write(ref _redundancyFlags, payload is { Length: >= 2 } ? payload[1] : (byte)0);

        private bool Understands(byte flag) => (Volatile.Read(ref _redundancyFlags) & flag) != 0 && Connection.IsNativeQuic;

        private int Level(RedundancyMode mode) => mode switch
        {
            RedundancyMode.off => 0,
            RedundancyMode.medium => 1,
            RedundancyMode.high => 2,
            _ => Volatile.Read(ref _automaticLevel)
        };

        /// <summary>
        /// 1 sends the speech summary in alternate packets and 2 in all of them. Both rebuild the same losses; the second
        /// survives losing many packets in a row that carry it. A full connection gets no more than the first.
        /// </summary>
        internal int VoiceProtection => !Connection.IsNativeQuic ? 0 :
            VoiceRedundancy == RedundancyMode.auto && _congested ? Math.Min(1, Level(RedundancyMode.auto)) : Level(VoiceRedundancy);
        internal int ScreenAudioCopies => Understands(ScreenAudioCopiesFlag) && UsesMediaStreams ? Level(ScreenAudioRedundancy) : 0;

        internal int VideoParity
        {
            get
            {
                if (!Understands(VideoShardsFlag) || !UsesMediaStreams) return 0;
                if (VideoRedundancy != RedundancyMode.auto) return Level(VideoRedundancy);
                return VideoProtectionPause != null ? 0 : Level(RedundancyMode.auto);
            }
        }

        // A full queue needs less data, not more; and with enough buffer a retransmission arrives in time for free. A small
        // margin adapts to the network instead: there a retransmission costs delay, which the spare data avoids.
        private string? VideoProtectionPause => _congested ? "queue" :
            _rttMs is double rtt && Volatile.Read(ref RemoteVideoBufferMs) is var margin && margin > VideoPlayoutClock.AdaptiveMaximumMs &&
            rtt * 1.25 + 10 < margin && _owner.ScreenController != this ? "retransmission" : null;

        private bool UsesMediaStreams => RemoteScreenControlVersion >= 2;

        internal CallNetworkStatus Network => new(_rttMs, _lossRatio * 100, Volatile.Read(ref _redundancyFlags) != 0,
            VoiceProtection, ScreenAudioCopies, VideoParity,
            VideoRedundancy == RedundancyMode.auto && Understands(VideoShardsFlag) && UsesMediaStreams && Level(RedundancyMode.auto) > 0
                ? VideoProtectionPause : null, Interlocked.Read(ref _rebuiltUnits));

        /// <summary>
        /// The lowest delay of the last minute or so. It must expire: after moving to a longer route, the old minimum
        /// would make the call look congested, and hold back its quality, for as long as it lasted.
        /// </summary>
        internal double MinimumRttMs => Math.Min(_currentRttFloor, _previousRttFloor);

        /// <summary>The round trip that decides how long a video unit is worth waiting for. Unknown routes count as slow.</summary>
        internal double RouteMs => Math.Clamp(_rttMs ?? 100, 0, 500);

        internal void ResetRtt(double rttMs)
        {
            if (rttMs > 0) _rttMs = rttMs;
            _previousRttFloor = double.PositiveInfinity;
            _currentRttFloor = rttMs > 0 ? rttMs : double.PositiveInfinity;
            _rttFloorSince = Environment.TickCount64;
        }

        internal void ObserveRtt(double rttMs, long? at = null)
        {
            long now = at ?? Environment.TickCount64;
            if (now - _rttFloorSince >= 45_000)
            {
                _previousRttFloor = _currentRttFloor;
                _currentRttFloor = double.PositiveInfinity;
                _rttFloorSince = now;
            }
            _currentRttFloor = Math.Min(_currentRttFloor, rttMs);
        }

        /// <summary>More delay than usual for this route: data is waiting somewhere along the way.</summary>
        internal bool IsCongested => _congested;
        /// <summary>The recent loss, which rises at once and fades over several measurements.</summary>
        internal double? ExpectedLoss { get; private set; }

        internal void ObserveNetwork(double lossRatio, double rttMs, ulong sentPackets)
        {
            if (rttMs > 0) _rttMs = rttMs;
            // One loss among a handful of packets says nothing about the path.
            if (sentPackets < MinimumObservedPackets) return;
            _lossRatio = lossRatio;
            ExpectedLoss = Math.Max(lossRatio, (ExpectedLoss ?? 0) * 0.85) is > 0.002 and var expected ? expected : 0;
            double queue = rttMs - MinimumRttMs;
            _congested = queue > Math.Max(30, MinimumRttMs * 0.5);
            // Sending a lost packet again takes longer than a round trip, so on a slow route even a few losses cut the picture.
            bool slowRoute = rttMs > 80;
            int wanted = lossRatio >= (slowRoute ? 0.004 : 0.03) ? 2 : lossRatio >= (slowRoute ? 0.0005 : 0.005) ? 1 : 0;
            if (wanted >= _automaticLevel) { _calmObservations = 0; Volatile.Write(ref _automaticLevel, wanted); }
            else if (++_calmObservations >= CalmObservations) { _calmObservations = 0; Volatile.Write(ref _automaticLevel, _automaticLevel - 1); }
        }

        // The encoder reaches a little further back than the summary it is asked for.
        private const int SummaryReachMs = OpusVoiceCodec.SummaryMs + 80;

        /// <summary>
        /// Whether this packet goes to this peer with its speech summary. A summary describes earlier speech, so it never
        /// travels until the peer has been sent everything that it could describe.
        /// </summary>
        internal bool KeepsVoiceSummary(byte[] framed)
        {
            if (!OpusVoiceCodec.TryUnpackFramed(framed, out ushort sequence, out ushort timestamp, out _)) return false;
            lock (_sentVoiceGate)
            {
                _sentVoiceMs = _sentVoiceMs >= 0 && sequence == (ushort)(_lastVoiceSequence + 1)
                    ? Math.Min(SummaryReachMs, _sentVoiceMs + (ushort)(timestamp - _lastVoiceTimestamp)) : 0;
                _lastVoiceSequence = sequence; _lastVoiceTimestamp = timestamp;
                int level = VoiceProtection;
                if (level == 0 || _sentVoiceMs < SummaryReachMs || ++_voiceSinceSummary < (level == 1 ? 2 : 1) ||
                    !OpusVoiceCodec.HasSummary(framed) || framed.Length > (Connection.DatagramChannel?.MaxSendDatagramLength ?? 0)) return false;
                _voiceSinceSummary = 0;
                return true;
            }
        }

        private void ForgetSentVoice() { lock (_sentVoiceGate) _sentVoiceMs = -1; }

        internal byte[] AddScreenAudioCopies(byte[] framed, byte[][] previous) =>
            AddCopies(ref _screenAudioRun, framed, previous, ScreenAudioCopies, ScreenAudioDecoder.MaximumPacketBytes, ScreenAudioFormat.FrameMs);

        private static byte[] AddCopies(ref AudioRun run, byte[] framed, byte[][] previous, int copies, int maximumBytes, int frameMs)
        {
            int available = run.Advance(framed);
            return copies == 0 || available == 0 ? framed
                : RedundantAudioPacket.Build(framed, previous, Math.Min(copies, available), maximumBytes, frameMs);
        }

        internal void RecordRebuiltVideo() => Interlocked.Increment(ref _rebuiltUnits);
        internal bool HasReceivedVideo(uint sequence, uint epoch) { lock (_mediaGate) return epoch == RemoteMediaEpoch && sequence <= _receivedVideo; }

        /// <summary>Sends each shard on its own stream and finishes as soon as enough of them were acknowledged.</summary>
        private async Task SendVideoShardsAsync(uint sequence, uint epoch, byte[] unit, int parity, CancellationToken ct)
        {
            byte[][] shards = VideoShards.Encode(unit, parity);
            int needed = shards.Length - parity;
            using var remaining = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sends = shards.Select(shard => WriteMediaStreamAsync(FrameTypeVideoShard, sequence, epoch, shard, remaining.Token)).ToList();
            var all = Task.WhenAll(sends);
            Exception? failure = null;
            try
            {
                while (needed > 0 && sends.Count >= needed)
                {
                    var finished = await Task.WhenAny(sends).ConfigureAwait(false);
                    sends.Remove(finished);
                    if (finished.IsCompletedSuccessfully) needed--;
                    else failure ??= finished.Exception?.InnerException;
                }
                ct.ThrowIfCancellationRequested();
                if (needed > 0) throw failure ?? new IOException("The video unit could not be delivered.");
            }
            finally
            {
                // What is still in flight is no longer useful: reset it instead of retransmitting it.
                remaining.Cancel();
                try { await all.ConfigureAwait(false); } catch { }
            }
        }
    }
}
