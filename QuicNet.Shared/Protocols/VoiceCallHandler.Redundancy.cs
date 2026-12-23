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
    int voiceCopies, int screenAudioCopies, int videoParity, string? videoPause = null, long rebuiltVideo = 0);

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

    private static readonly RecentAudioFrames RecentVoice = new(), RecentScreenAudio = new();

    internal static RedundancyMode VoiceRedundancy { get; set; } = RedundancyMode.auto;
    internal static RedundancyMode ScreenAudioRedundancy { get; set; } = RedundancyMode.auto;
    internal static RedundancyMode VideoRedundancy { get; set; } = RedundancyMode.auto;

    public sealed partial class VoiceCallSession
    {
        private byte _redundancyFlags;
        private int _automaticLevel, _calmObservations;
        private bool _congested;
        private double? _lossRatio, _rttMs;
        private long _rebuiltUnits;
        private AudioRun _voiceRun, _screenAudioRun;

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

        internal int VoiceCopies => Understands(VoiceCopiesFlag) ? Level(VoiceRedundancy) : 0;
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

        // A full queue needs less data, not more; and with enough buffer a retransmission arrives in time for free.
        private string? VideoProtectionPause => _congested ? "queue" :
            _rttMs is double rtt && rtt * 1.25 + 10 < Volatile.Read(ref RemoteVideoBufferMs) ? "retransmission" : null;

        private bool UsesMediaStreams => RemoteScreenControlVersion >= 2;

        internal CallNetworkStatus Network => new(_rttMs, _lossRatio * 100, Volatile.Read(ref _redundancyFlags) != 0,
            VoiceCopies, ScreenAudioCopies, VideoParity,
            VideoRedundancy == RedundancyMode.auto && Understands(VideoShardsFlag) && UsesMediaStreams && Level(RedundancyMode.auto) > 0
                ? VideoProtectionPause : null, Interlocked.Read(ref _rebuiltUnits));

        internal void ObserveNetwork(double lossRatio, double rttMs, ulong sentPackets)
        {
            if (rttMs > 0) _rttMs = rttMs;
            // One loss among a handful of packets says nothing about the path.
            if (sentPackets < MinimumObservedPackets) return;
            _lossRatio = lossRatio;
            double queue = rttMs - MinimumRttMs;
            _congested = queue > Math.Max(30, MinimumRttMs * 0.5);
            int wanted = lossRatio >= 0.03 ? 2 : lossRatio >= 0.005 ? 1 : 0;
            if (wanted >= _automaticLevel) { _calmObservations = 0; Volatile.Write(ref _automaticLevel, wanted); }
            else if (++_calmObservations >= CalmObservations) { _calmObservations = 0; Volatile.Write(ref _automaticLevel, _automaticLevel - 1); }
        }

        internal byte[] AddVoiceCopies(byte[] framed, byte[][] previous) =>
            OpusVoiceCodec.IsFramedOpusPacket(framed)
                ? AddCopies(ref _voiceRun, framed, previous, VoiceCopies, Connection.DatagramChannel?.MaxSendDatagramLength ?? 0, OpusVoiceCodec.DefaultFrameDurationMs)
                : framed;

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
