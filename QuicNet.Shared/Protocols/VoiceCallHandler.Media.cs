using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using QuicPunch;
using QuicPunch.Helpers;
using QuicNet.Video;

namespace QuicNet.Protocols;

internal sealed record ScreenTransportStatistics(string peerId, int inFlight, long acknowledged, long expired,
    long failed, long capacityDrops, long awaitingKey, long receiveGaps, long inboundCapacityDrops, VideoTimingSummary send);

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
    // Video inherits the viewer's tolerance for jitter. Audio keeps its own budget.
    internal static TimeSpan VideoReorderGrace(int bufferMs) => TimeSpan.FromMilliseconds(Math.Max(20, bufferMs));
    internal static TimeSpan VideoLifetime(int bufferMs) => MediaLifetime + TimeSpan.FromMilliseconds(bufferMs);
    private static int VideoInFlight(int bufferMs) => BaseMediaInFlight + Math.Min(48, (bufferMs + 5) / 7);
    private static int VideoBytes(int bufferMs) => bufferMs > 0 ? 16 * 1024 * 1024 : BaseMediaBytes;

    internal Task RequestRemoteVideoKeyFrameAsync(Guid peer) =>
        ActiveCalls.TryGetValue(peer, out var session) ? session.RequestRemoteVideoKeyFrameAsync() : Task.CompletedTask;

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
        private long _lastRecoverySent, _lastRecoveryReceived;
        private readonly RecentVideoTimings _sendTiming = new();
        internal bool SupportsVideoRecovery { get; set; }
        internal ushort RemoteVideoBufferMs;
        private TaskCompletionSource? _videoAdvanced;

        internal ScreenTransportStatistics ScreenTransport
        {
            get
            {
                lock (_mediaGate)
                    return new(Peer.Id.ToString(), _mediaCount, _acknowledged, _expired, _failed, _capacityDrops,
                        _waitingKey, _gaps, _inboundCapacityDrops, _sendTiming.Summary());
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
                    if (epoch != RemoteMediaEpoch || sequence <= 1 || sequence - 1 <= _receivedVideo ||
                        _receiveNeedsKey && (_receivedVideo > 0 || key)) return;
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
                Volatile.Write(ref RemoteMediaEpoch, epoch);
                SignalVideoAdvanced();
            }
        }

        internal Task SendMediaAsync(byte type, ReadOnlyMemory<byte> payload)
        {
            bool video = type == FrameTypeScreenShareVideo;
            bool key = video && payload.Length > 0 && (payload.Span[0] & 1) != 0;
            int bufferMs = video ? Volatile.Read(ref RemoteVideoBufferMs) : 0;
            uint sequence, epoch;
            lock (_mediaGate)
            {
                if (_disposed != 0 || payload.Length == 0) return Task.CompletedTask;
                bool full = video
                    ? _mediaCount - _audioCount >= VideoInFlight(bufferMs) || _mediaBytes - _audioBytes + payload.Length > VideoBytes(bufferMs)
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
                if (video && _sendNeedsKey && !key) { ++_waitingKey; return Task.CompletedTask; }
                sequence = video ? ++_videoSequence : ++_audioSequence;
                if (key)
                {
                    _lastSentVideoKey = sequence;
                    _sendNeedsKey = false;
                }
                epoch = _sendMediaEpoch;
                ++_mediaCount; _mediaBytes += payload.Length;
                if (!video) { ++_audioCount; _audioBytes += payload.Length; }
            }
            byte[] copy = payload.ToArray();
            long id = Interlocked.Increment(ref _mediaTaskId);
            var job = SendMediaUnitAsync(type, sequence, epoch, copy, VideoLifetime(bufferMs));
            _mediaTasks[id] = job;
            _ = job.ContinueWith(_ => _mediaTasks.TryRemove(id, out var ignored), TaskScheduler.Default);
            return Task.CompletedTask;
        }

        private async Task SendMediaUnitAsync(byte type, uint sequence, uint epoch, byte[] payload, TimeSpan lifetime)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            deadline.CancelAfter(lifetime);
            QuicStream? media = null;
            long started = Stopwatch.GetTimestamp();
            bool video = type == FrameTypeScreenShareVideo;
            try
            {
                media = await Connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, deadline.Token).ConfigureAwait(false);
                media.SetQuicPriority(type == FrameTypeScreenShareAudio ? QuicStreamPriority.Critical : QuicStreamPriority.Normal);
                byte[] header = new byte[13]; header[0] = type;
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1), sequence);
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), payload.Length);
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(9), epoch);
                await media.WriteAsync(header, deadline.Token).ConfigureAwait(false);
                await media.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
                media.CompleteWrites();
                await media.WritesClosed.WaitAsync(deadline.Token).ConfigureAwait(false);
                if (video) lock (_mediaGate)
                {
                    if (epoch == _sendMediaEpoch)
                    {
                        ++_acknowledged;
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
                        if (deadline.IsCancellationRequested) ++_expired;
                        else ++_failed;
                        if (sequence >= _lastSentVideoKey)
                        {
                            _sendNeedsKey = true;
                            _owner.RequestLocalVideoKeyFrame();
                        }
                    }
                }
                try { media?.Abort(QuicAbortDirection.Write, 0x4D454449); } catch { }
                if (ex is not (OperationCanceledException or IOException or System.Net.Quic.QuicException or ObjectDisposedException))
                    QuicPunchLog.Info($"[MEDIA] Send failed: {ex.Message}");
            }
            finally
            {
                if (media != null) try { await media.DisposeAsync().ConfigureAwait(false); } catch { }
                lock (_mediaGate)
                {
                    --_mediaCount; _mediaBytes -= payload.Length;
                    if (!video) { --_audioCount; _audioBytes -= payload.Length; }
                }
            }
        }

        internal bool AcceptMediaSequence(byte type, uint sequence, ReadOnlySpan<byte> payload, uint? epoch = null)
        {
            lock (_mediaGate)
            {
                if (sequence == 0 || (epoch.HasValue && epoch.Value != RemoteMediaEpoch)) return false;
                if (type == FrameTypeScreenShareAudio)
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
        using var slots = new SemaphoreSlim(VideoInFlight(NativePlaybackOptions.MaxBufferMs) + BaseMediaInFlight);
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
                int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5));
                if (header[0] is not (FrameTypeScreenShareVideo or FrameTypeScreenShareAudio) || length is <= 0 or > MaxMediaUnitBytes)
                    throw new InvalidDataException("Invalid media unit.");
                video = header[0] == FrameTypeScreenShareVideo;
                int bufferMs = video ? NativeVideoRuntime.Instance.Playback.bufferMs : 0;
                if (bufferMs > 0)
                {
                    var remaining = VideoLifetime(bufferMs) - Stopwatch.GetElapsedTime(started);
                    deadline.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                }
                delivery = video ? videoDelivery : audioDelivery;
                lock (bufferGate)
                {
                    if (video ? videoUnits >= VideoInFlight(bufferMs) || videoBytes + length > VideoBytes(bufferMs)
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
                uint epoch = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(9));
                if (epoch == 0) return;
                // Independent streams may overtake Start on the control stream.
                // Wait only within this unit's lifetime; old epochs never reach a new decoder.
                while (Volatile.Read(ref session.RemoteMediaEpoch) != epoch)
                    await Task.Delay(5, deadline.Token).ConfigureAwait(false);
                uint sequence = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
                if (video)
                    await session.WaitForVideoPredecessorAsync(sequence, epoch, (payload[0] & 1) != 0,
                        VideoReorderGrace(bufferMs), deadline.Token).ConfigureAwait(false);
                await delivery.WaitAsync(deadline.Token).ConfigureAwait(false);
                delivering = true;
                if (!session.IsRemoteScreenSharing || Volatile.Read(ref session.RemoteMediaEpoch) != epoch) return;
                if (!session.AcceptMediaSequence(header[0], sequence, payload, epoch))
                {
                    if (header[0] == FrameTypeScreenShareVideo && session.VideoNeedsRecovery()) _ = session.RequestRemoteVideoKeyFrameAsync();
                    return;
                }
                if (header[0] == FrameTypeScreenShareAudio) OnScreenAudioReceived?.Invoke(session.Peer, payload);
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
