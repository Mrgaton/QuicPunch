using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using QuicPunch;
using QuicPunch.Helpers;
using QuicNet.Video;

namespace QuicNet.Protocols;

internal sealed record ScreenTransportStatistics(string peerId, int inFlight, long acknowledged, long expired,
    long failed, long capacityDrops, long awaitingKey, long receiveGaps, long inboundCapacityDrops, VideoTimingSummary send, long rebuilt = 0);

internal sealed partial class VoiceCallHandler
{
    // Version 2 peers send each media unit on its own cancellable stream. Control
    // never sits behind media bytes, and retransmission cannot retain a stale unit.
    internal const int MaxMediaUnitBytes = 2 * 1024 * 1024;
    private const int BaseMediaInFlight = 8;
    private const int BaseMediaBytes = 4 * 1024 * 1024;
    private const byte FrameTypeVideoRecovery = 0x2D;
    internal static readonly TimeSpan MediaLifetime = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan VideoRecoveryInterval = TimeSpan.FromMilliseconds(200);
    // Video inherits the viewer's tolerance for jitter and the time the route needs. Audio keeps its own budget.
    // A lost packet arrives again after about one and a half round trips. A key frame takes a whole one to ask for and
    // receive, and is much larger, so on any route waiting for the packet cuts the picture for less time.
    internal static TimeSpan VideoReorderGrace(int bufferMs, double rttMs) =>
        TimeSpan.FromMilliseconds(Math.Max(bufferMs, Math.Min(400, 20 + rttMs * 1.5)));
    internal static TimeSpan VideoLifetime(int bufferMs, double rttMs) => MediaLifetime + TimeSpan.FromMilliseconds(bufferMs + rttMs * 2);
    private static int VideoInFlight(int bufferMs, double rttMs) => BaseMediaInFlight + Math.Min(96, (bufferMs + (int)(rttMs * 2) + 5) / 7);
    private static int VideoBytes(int bufferMs, double rttMs) => bufferMs + rttMs > 40 ? 16 * 1024 * 1024 : BaseMediaBytes;

    internal Task RequestRemoteVideoKeyFrameAsync(Guid peer) =>
        ActiveCalls.TryGetValue(peer, out var session) ? session.RequestRemoteVideoKeyFrameAsync() : Task.CompletedTask;

    /// <summary>A receiver without recovery cannot ask for the key frame it needs after a loss.</summary>
    internal static bool NeedsPeriodicKeyFrames() => ActiveCalls.Values.Any(session =>
        !session.SupportsVideoRecovery && CanReceiveLocalScreen(session));

    internal void RequestLocalVideoKeyFrame()
    {
        if (PlatformScreenProfile != null) GetPlatformScreenCapture?.Invoke()?.RequestKeyFrame();
        else ScreenEncoder.RequestKeyFrame();
    }

    public sealed partial class VoiceCallSession
    {
        private readonly object _mediaGate = new();
        private readonly ConcurrentDictionary<long, Task> _mediaTasks = new();
        private long _mediaTaskId;
        private int _mediaBytes, _mediaCount, _audioBytes, _audioCount;
        private uint _videoSequence, _audioSequence, _receivedVideo, _receivedAudio;
        private uint _lastSentVideoKey;
        private uint _sendMediaEpoch;
        internal uint RemoteMediaEpoch;
        private bool _sendNeedsKey = true, _receiveNeedsKey = true;
        private long _acknowledged, _expired, _failed, _capacityDrops, _waitingKey, _gaps, _inboundCapacityDrops;
        private long _lastRecoverySent, _lastRecoveryReceived, _waitingKeySince;
        private readonly RecentVideoTimings _sendTiming = new();
        internal bool SupportsVideoRecovery { get; set; }
        internal ushort RemoteVideoBufferMs;
        private TaskCompletionSource? _videoAdvanced;
        private readonly VideoQueueMonitor _videoQueue = new();

        /// <summary>What the adaptive rate and the pause of the capture need to know about this viewer.</summary>
        internal ScreenRecipient VideoRecipient
        {
            get
            {
                lock (_mediaGate)
                    return new(Peer.Id, _acknowledged, _expired + _failed + _capacityDrops, _videoQueue.AcknowledgedBytes,
                        _videoQueue.QueueMs(Stopwatch.GetTimestamp(), MinimumRttMs), RouteMs);
            }
        }

        internal ScreenTransportStatistics ScreenTransport
        {
            get
            {
                lock (_mediaGate)
                    return new(Peer.Id.ToString(), _mediaCount, _acknowledged, _expired, _failed, _capacityDrops,
                        _waitingKey, _gaps, _inboundCapacityDrops, _sendTiming.Summary(), Interlocked.Read(ref _rebuiltUnits));
            }
        }

        internal (long Sent, long Lost) VideoNetworkCounts
        {
            get { lock (_mediaGate) return (_acknowledged, _expired + _failed + _capacityDrops); }
        }

        internal async Task WaitForVideoPredecessorAsync(uint sequence, uint epoch, bool key, TimeSpan grace, CancellationToken ct)
        {
            long started = Stopwatch.GetTimestamp();
            while (true)
            {
                Task advanced;
                lock (_mediaGate)
                {
                    // A key frame depends on nothing.
                    if (key || epoch != RemoteMediaEpoch || sequence <= 1 || sequence - 1 <= _receivedVideo ||
                        _receiveNeedsKey && _receivedVideo > 0) return;
                    advanced = (_videoAdvanced ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                TimeSpan remaining = grace - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) return;
                try { await advanced.WaitAsync(remaining, ct).ConfigureAwait(false); }
                catch (TimeoutException) { return; }
            }
        }

        private void SignalVideoAdvanced()
        {
            _videoAdvanced?.TrySetResult();
            _videoAdvanced = null;
        }

        internal void RecordInboundCapacityDrop() { lock (_mediaGate) ++_inboundCapacityDrops; }
        internal bool VideoNeedsRecovery() { lock (_mediaGate) return _receiveNeedsKey; }

        internal Task RequestRemoteVideoKeyFrameAsync()
        {
            uint epoch = Volatile.Read(ref RemoteMediaEpoch);
            if (!SupportsVideoRecovery || epoch == 0 || !IsRemoteScreenSharing) return Task.CompletedTask;
            lock (_mediaGate)
            {
                if (!RecoveryAllowed(ref _lastRecoverySent)) return Task.CompletedTask;
            }
            byte[] payload = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(payload, epoch);
            return SendFrameAsync(FrameTypeVideoRecovery, payload);
        }

        internal void ReceiveVideoRecovery(byte[] payload)
        {
            if (payload.Length != 4 || !SupportsVideoRecovery || !IsLocalScreenSharing ||
                !CanReceiveLocalScreen(this) || !IsScreenDecoderApproved) return;
            lock (_mediaGate)
            {
                if (_sendMediaEpoch == 0 || BinaryPrimitives.ReadUInt32BigEndian(payload) != _sendMediaEpoch ||
                    !RecoveryAllowed(ref _lastRecoveryReceived)) return;
                _sendNeedsKey = true;
                _owner.RequestLocalVideoKeyFrame();
            }
        }

        private static bool RecoveryAllowed(ref long previous)
        {
            long now = Stopwatch.GetTimestamp();
            if (previous != 0 && Stopwatch.GetElapsedTime(previous, now) < VideoRecoveryInterval) return false;
            previous = now;
            return true;
        }

        internal byte[] BeginMediaEpoch(ReadOnlyMemory<byte> start)
        {
            byte[] payload = new byte[15];
            start.Span[..Math.Min(start.Length, 11)].CopyTo(payload);
            lock (_mediaGate)
            {
                if (++_sendMediaEpoch == 0) ++_sendMediaEpoch;
                _videoSequence = _audioSequence = 0; _sendNeedsKey = true;
                _lastSentVideoKey = 0;
                _lastRecoveryReceived = 0;
                _videoQueue.Reset();
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(11), _sendMediaEpoch);
            }
            return payload;
        }

        internal void BeginRemoteMediaEpoch(uint epoch)
        {
            lock (_mediaGate)
            {
                _receivedVideo = _receivedAudio = 0; _receiveNeedsKey = true;
                _lastRecoverySent = 0;
                _screenAudioDecoder?.Reset();
                Volatile.Write(ref RemoteMediaEpoch, epoch);
                SignalVideoAdvanced();
            }
        }

        /// <param name="sound">Sound of the computer on its own: it has an epoch that no screen changes.</param>
        internal Task SendMediaAsync(byte type, ReadOnlyMemory<byte> payload, bool sound = false)
        {
            bool video = type == FrameTypeScreenShareVideo;
            bool key = video && payload.Length > 0 && (payload.Span[0] & 1) != 0;
            int bufferMs = video ? Volatile.Read(ref RemoteVideoBufferMs) : 0;
            int parity = video ? VideoParity : 0;
            double routeMs = RouteMs;
            uint sequence, epoch;
            lock (_mediaGate)
            {
                if (_disposed != 0 || payload.Length == 0 || sound && SoundEpoch == 0) return Task.CompletedTask;
                bool full = video
                    ? _mediaCount - _audioCount >= VideoInFlight(bufferMs, routeMs) || _mediaBytes - _audioBytes + payload.Length > VideoBytes(bufferMs, routeMs)
                    : _audioCount >= BaseMediaInFlight || _audioBytes + payload.Length > BaseMediaBytes;
                if (payload.Length > MaxMediaUnitBytes || full)
                {
                    if (video)
                    {
                        ++_capacityDrops;
                        if (!_sendNeedsKey || key) _owner.RequestLocalVideoKeyFrame();
                        _sendNeedsKey = true;
                    }
                    return Task.CompletedTask;
                }
                if (video && _sendNeedsKey && !key)
                {
                    ++_waitingKey;
                    // Nothing else may ever send one: ask again if the expected key frame has not arrived.
                    long now = Stopwatch.GetTimestamp();
                    if (_waitingKeySince == 0) _waitingKeySince = now;
                    else if (Stopwatch.GetElapsedTime(_waitingKeySince, now).TotalMilliseconds >= 300)
                    {
                        _waitingKeySince = now;
                        _owner.RequestLocalVideoKeyFrame();
                    }
                    return Task.CompletedTask;
                }
                sequence = video ? ++_videoSequence : sound ? ++_soundSequence : ++_audioSequence;
                if (key)
                {
                    _lastSentVideoKey = sequence;
                    _sendNeedsKey = false;
                    _waitingKeySince = 0;
                }
                epoch = sound ? SoundEpoch : _sendMediaEpoch;
                if (_mediaCount - _audioCount >= MaximumShardedUnits) parity = 0;
                ++_mediaCount; _mediaBytes += payload.Length;
                if (!video) { ++_audioCount; _audioBytes += payload.Length; }
                else _videoQueue.Sent(sequence, payload.Length, Stopwatch.GetTimestamp());
            }
            byte[] copy = payload.ToArray();
            long id = Interlocked.Increment(ref _mediaTaskId);
            var job = SendMediaUnitAsync(type, sequence, epoch, copy, video ? VideoLifetime(bufferMs, routeMs) : MediaLifetime, parity);
            _mediaTasks[id] = job;
            _ = job.ContinueWith(_ => _mediaTasks.TryRemove(id, out var ignored), TaskScheduler.Default);
            return Task.CompletedTask;
        }

        private async Task SendMediaUnitAsync(byte type, uint sequence, uint epoch, byte[] payload, TimeSpan lifetime, int parity)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            deadline.CancelAfter(lifetime);
            long started = Stopwatch.GetTimestamp();
            bool video = type == FrameTypeScreenShareVideo;
            try
            {
                if (parity > 0) await SendVideoShardsAsync(sequence, epoch, payload, parity, deadline.Token).ConfigureAwait(false);
                else await WriteMediaStreamAsync(type, sequence, epoch, payload, deadline.Token).ConfigureAwait(false);
                if (video) lock (_mediaGate)
                {
                    if (epoch == _sendMediaEpoch)
                    {
                        ++_acknowledged;
                        _videoQueue.Acknowledged(sequence, Stopwatch.GetTimestamp());
                        _sendTiming.Add((long)Stopwatch.GetElapsedTime(started).TotalMicroseconds);
                    }
                }
            }
            catch (Exception ex)
            {
                if (video) lock (_mediaGate)
                {
                    if (epoch == _sendMediaEpoch)
                    {
                        _videoQueue.Abandoned(sequence);
                        if (deadline.IsCancellationRequested) ++_expired;
                        else ++_failed;
                        if (sequence >= _lastSentVideoKey)
                        {
                            _sendNeedsKey = true;
                            _owner.RequestLocalVideoKeyFrame();
                        }
                    }
                }
                if (ex is not (OperationCanceledException or IOException or System.Net.Quic.QuicException or ObjectDisposedException))
                    QuicPunchLog.Info($"[MEDIA] Send failed: {ex.Message}");
            }
            finally
            {
                lock (_mediaGate)
                {
                    --_mediaCount; _mediaBytes -= payload.Length;
                    if (!video) { --_audioCount; _audioBytes -= payload.Length; }
                }
            }
        }

        // Pictures are shown in order. Sharing the connection equally between several of them would delay them all.
        private static ushort VideoPriority(uint sequence) => (ushort)((ushort)QuicStreamPriority.AboveNormal + 0xFFF - (sequence & 0xFFF));

        /// <summary>Returns once the peer has acknowledged the whole stream; otherwise the stream is reset.</summary>
        private async Task WriteMediaStreamAsync(byte type, uint sequence, uint epoch, ReadOnlyMemory<byte> body, CancellationToken ct)
        {
            QuicStream? media = null;
            bool delivered = false;
            try
            {
                media = await Connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, ct).ConfigureAwait(false);
                media.SetQuicPriority(type is FrameTypeScreenShareVideo or FrameTypeVideoShard ? VideoPriority(sequence) : (ushort)QuicStreamPriority.Critical);
                byte[] unit = new byte[13 + body.Length]; unit[0] = type;
                BinaryPrimitives.WriteUInt32BigEndian(unit.AsSpan(1), sequence);
                BinaryPrimitives.WriteInt32BigEndian(unit.AsSpan(5), body.Length);
                BinaryPrimitives.WriteUInt32BigEndian(unit.AsSpan(9), epoch);
                body.Span.CopyTo(unit.AsSpan(13));
                await media.WriteAsync(unit, ct).ConfigureAwait(false);
                media.CompleteWrites();
                await media.WritesClosed.WaitAsync(ct).ConfigureAwait(false);
                delivered = true;
            }
            finally
            {
                if (!delivered) try { media?.Abort(QuicAbortDirection.Write, 0x4D454449); } catch { }
                if (media != null) try { await media.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }

        internal bool AcceptMediaSequence(byte type, uint sequence, ReadOnlySpan<byte> payload, uint? epoch = null)
        {
            lock (_mediaGate)
            {
                if (sequence == 0 || (epoch.HasValue && epoch.Value != RemoteMediaEpoch)) return false;
                if (type is FrameTypeScreenShareAudio or FrameTypeScreenShareOpusAudio)
                {
                    if (sequence <= _receivedAudio) return false;
                    _receivedAudio = sequence; return true;
                }
                if (type != FrameTypeScreenShareVideo || sequence <= _receivedVideo) return false;
                bool key = payload.Length > 0 && (payload[0] & 1) != 0;
                if (sequence != _receivedVideo + 1 && (!_receiveNeedsKey || key)) { _receiveNeedsKey = true; ++_gaps; }
                if (_receiveNeedsKey && !key) { SignalVideoAdvanced(); return false; }
                _receivedVideo = sequence;
                _receiveNeedsKey = false;
                SignalVideoAdvanced();
                return true;
            }
        }

        internal async Task DrainMediaAsync()
        { try { await Task.WhenAll(_mediaTasks.Values).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { } }
    }

    private async Task ReceiveMediaAsync(VoiceCallSession session, CancellationToken ct)
    {
        // A protected unit uses several streams. The byte limits below are what bounds memory.
        using var slots = new SemaphoreSlim(MaximumInboundMediaStreams);
        var shards = new VideoShardAssembler();
        using var videoDelivery = new SemaphoreSlim(1);
        using var audioDelivery = new SemaphoreSlim(1);
        var workers = new List<Task>();
        var bufferGate = new object();
        int videoBytes = 0, audioBytes = 0, videoUnits = 0, audioUnits = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var stream = await session.Connection.AcceptInboundStreamAsync(ct).ConfigureAwait(false);
                if (!await slots.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    session.RecordInboundCapacityDrop();
                    stream.Abort(QuicAbortDirection.Read, 0x4D454449); await stream.DisposeAsync(); continue;
                }
                workers.RemoveAll(t => t.IsCompleted);
                workers.Add(ReadUnitAsync(stream));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.Quic.QuicException or ObjectDisposedException or NotSupportedException) { }
        finally { await Task.WhenAll(workers).ConfigureAwait(false); }

        async Task ReadUnitAsync(QuicStream stream)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            long started = Stopwatch.GetTimestamp();
            deadline.CancelAfter(MediaLifetime);
            bool delivering = false;
            bool video = false;
            int reserved = 0;
            SemaphoreSlim delivery = audioDelivery;
            try
            {
                if (stream.Type != QuicStreamType.Unidirectional) throw new InvalidDataException("Invalid media stream type.");
                byte[] header = new byte[13];
                await stream.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
                uint epoch = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(9));
                bool sound = header[0] == FrameTypeScreenShareOpusAudio && (epoch & SoundEpochFlag) != 0;
                if (epoch == 0 || (sound ? epoch <= Volatile.Read(ref session.EndedSoundEpoch) : !session.ReceiveVideo)) return;
                int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5));
                if (header[0] is not (FrameTypeScreenShareVideo or FrameTypeVideoShard or FrameTypeScreenShareOpusAudio or FrameTypeScreenShareAudio) || length is <= 0 or > MaxMediaUnitBytes)
                    throw new InvalidDataException("Invalid media unit.");
                bool shard = header[0] == FrameTypeVideoShard;
                video = shard || header[0] == FrameTypeScreenShareVideo;
                int bufferMs = video ? NativeVideoRuntime.Instance.Playback.bufferMs : 0;
                double routeMs = session.RouteMs;
                if (video)
                {
                    var remaining = VideoLifetime(bufferMs, routeMs) - Stopwatch.GetElapsedTime(started);
                    deadline.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                }
                delivery = video ? videoDelivery : audioDelivery;
                lock (bufferGate)
                {
                    if (video ? videoUnits >= VideoInFlight(bufferMs, routeMs) * (shard ? VideoShards.MaximumData + VideoShards.MaximumParity : 1) || videoBytes + length > VideoBytes(bufferMs, routeMs)
                        : audioUnits >= BaseMediaInFlight || audioBytes + length > BaseMediaBytes)
                    {
                        session.RecordInboundCapacityDrop();
                        return;
                    }
                    if (video) { ++videoUnits; videoBytes += length; }
                    else { ++audioUnits; audioBytes += length; }
                    reserved = length;
                }
                byte[] payload = new byte[length];
                await stream.ReadExactlyAsync(payload, deadline.Token).ConfigureAwait(false);
                // A reset/partial unit is never delivered to the decoder.
                byte[] end = new byte[1];
                if (await stream.ReadAsync(end, deadline.Token).ConfigureAwait(false) != 0) throw new InvalidDataException("Trailing media data.");
                // Independent streams may overtake Start on the control stream.
                // Wait only within this unit's lifetime; old epochs never reach a new decoder.
                while ((sound ? Volatile.Read(ref session.RemoteSoundEpoch) : Volatile.Read(ref session.RemoteMediaEpoch)) != epoch)
                    await Task.Delay(5, deadline.Token).ConfigureAwait(false);
                uint sequence = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
                if (shard)
                {
                    if (session.HasReceivedVideo(sequence, epoch) ||
                        await shards.AddAsync(epoch, sequence, payload, MaxMediaUnitBytes, deadline.Token).ConfigureAwait(false) is not { } unit) return;
                    payload = unit.Unit;
                    header[0] = FrameTypeScreenShareVideo;
                    if (unit.Rebuilt) session.RecordRebuiltVideo();
                }
                if (video)
                    await session.WaitForVideoPredecessorAsync(sequence, epoch, (payload[0] & 1) != 0,
                        VideoReorderGrace(bufferMs, routeMs), deadline.Token).ConfigureAwait(false);
                await delivery.WaitAsync(deadline.Token).ConfigureAwait(false);
                delivering = true;
                if (sound)
                {
                    if (session.AcceptSound(sequence, epoch)) DeliverSound(session, payload);
                    return;
                }
                if (!session.IsRemoteScreenSharing || Volatile.Read(ref session.RemoteMediaEpoch) != epoch) return;
                if (!session.AcceptMediaSequence(header[0], sequence, payload, epoch))
                {
                    if (header[0] == FrameTypeScreenShareVideo && session.VideoNeedsRecovery()) _ = session.RequestRemoteVideoKeyFrameAsync();
                    return;
                }
                if (header[0] != FrameTypeScreenShareVideo) DeliverScreenAudio(session, header[0], payload);
                else
                {
                    if (OnScreenFrameReceivedAsync != null)
                    {
                        var consumers = Task.WhenAll(OnScreenFrameReceivedAsync.GetInvocationList().Cast<Func<PeerInfo, byte, byte[], Task>>()
                            .Select(h => h(session.Peer, session.RemoteScreenCodecId, payload)));
                        try { await consumers.WaitAsync(deadline.Token).ConfigureAwait(false); }
                        catch when (!consumers.IsCompleted)
                        {
                            // An observer has no cancellation API. Keep its delivery
                            // slot until it finishes, rather than accumulating abandoned
                            // decoder tasks whenever the media deadline expires.
                            delivering = false;
                            _ = consumers.ContinueWith(t =>
                            {
                                _ = t.Exception;
                                try { delivery.Release(); } catch (ObjectDisposedException) { }
                            }, TaskScheduler.Default);
                            throw;
                        }
                    }
                    OnScreenFrameReceived?.Invoke(session.Peer, session.RemoteScreenCodecId, payload);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or System.Net.Quic.QuicException or ObjectDisposedException) { }
            catch (Exception ex) { QuicPunchLog.Info($"[MEDIA] Receiver failed: {ex.Message}"); }
            finally
            {
                if (delivering) delivery.Release();
                try { stream.Abort(QuicAbortDirection.Read, 0x4D454449); } catch { }
                try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
                if (reserved != 0) lock (bufferGate)
                {
                    if (video) { --videoUnits; videoBytes -= reserved; }
                    else { --audioUnits; audioBytes -= reserved; }
                }
                slots.Release();
            }
        }
    }
}
