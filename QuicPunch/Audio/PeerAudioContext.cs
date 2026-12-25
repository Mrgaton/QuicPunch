using System.Diagnostics;
using QuicPunch.Helpers;

namespace QuicPunch.Audio;

public sealed record AudioBufferStatistics(int TargetMs, double BufferedMs, long ConcealedPackets,
    long SummaryPackets, long LatePackets, long DuplicatePackets, long OverflowPackets, long InvalidPackets,
    int HistorySamples, int DelayEpisodes, double PlaybackRate, long RecoveredPackets = 0);

/// <summary>
/// Orders encoded packets before decoding. ReadFrame is the only decoder consumer and
/// returns exactly 10 ms. A packet that misses its turn is rebuilt from the speech summary of a later one that already
/// arrived, or else concealed for a bounded time. While the other person pauses it plays soft background noise.
/// </summary>
internal sealed class PeerAudioContext : IDisposable
{
    internal const int MaximumBufferedMs = 160;
    private const int SamplesPerMs = OpusVoiceCodec.DefaultSampleRate / 1000;
    private const int OutputSamples = OpusVoiceCodec.DefaultFrameSize;
    private readonly object _sync = new();
    private readonly OpusDecoder _decoder = new(channels: 1, voice: true);
    private readonly Func<double> _clock;
    private readonly AdaptiveAudioDelay _delay = new();
    private readonly SortedDictionary<long, Packet> _packets = new();
    private readonly List<short> _pcm = new(6240);
    private sealed record Packet(byte[] Payload, int Samples, bool Pcm, bool Copy = false)
    {
        public bool Pause => !Pcm && OpusPacket.IsPause(Payload);
        public bool Summary => !Pcm && OpusPacket.HasPadding(Payload);
    }
    private long? _newestSequence;
    private long _nextSequence, _legacySequence;
    private ushort _newestTimestamp;
    private double _senderTime, _lastArrival, _firstArrival, _lastRead;
    private bool _started, _dormant, _disposed, _transition = true, _lastWasPcm;
    private int _packetSamples = OutputSamples, _missingSamples;
    private double _position, _rate = 1;
    private short _lastOutput;
    private long _concealed, _summaries, _late, _duplicates, _overflow, _invalid, _recovered;
    private int _copies;
    // Pause: the sender stopped on purpose, so nothing is missing until packets come back and _resumeAt passes.
    private const int MaximumPauseMs = 1000;
    private bool _paused;
    private double _resumeAt;
    // Which packets carry a summary: how many frames apart, and the one loaded in the decoder.
    private long? _newestSummary, _loadedSummary;
    private int _summarySpacing;
    private (int Oldest, int Newest) _summaryRange;

    public PeerAudioContext(Func<double>? clock = null) =>
        _clock = clock ?? (() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

    public AudioBufferStatistics Statistics
    {
        get { lock (_sync) return new(TargetMs, BufferedSamples / (double)SamplesPerMs,
            _concealed, _summaries, _late, _duplicates, _overflow, _invalid,
            _delay.HistoryCount, _delay.EpisodeCount, _rate, _recovered); }
    }
    // A copy of a frame arrives one packet later per position, and a summary comes in the first protected packet after
    // the loss. Playing sooner would waste them.
    private int TargetMs => Math.Max(_delay.TargetMs, Math.Max(_copies * OpusVoiceCodec.DefaultFrameDurationMs, SummaryDelayMs));
    private int SummaryDelayMs => _summarySpacing == 0 ? 0 :
        Math.Min(AdaptiveAudioDelay.MaximumMs, _delay.BurstMs + _summarySpacing * OpusVoiceCodec.DefaultFrameDurationMs);
    private int BufferedSamples => _packets.Values.Sum(p => p.Samples) + _pcm.Count - (int)_position;

    public void Enqueue(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0 || data[0] != RedundantAudioPacket.Codec) { EnqueuePacket(data, copies: 0); return; }
        Span<Range> copies = stackalloc Range[RedundantAudioPacket.MaximumCopies];
        lock (_sync)
        {
            if (_disposed) return;
            if (data.Length > 11521 || !RedundantAudioPacket.TryRead(data, copies, out int count, out var current)) { _invalid++; return; }
            // The current frame drives timing and loss detection exactly like a plain packet.
            byte[] framed = new byte[OpusVoiceCodec.FramedHeaderSize + data[current].Length];
            framed[0] = OpusVoiceCodec.CodecOpusFramed;
            data.Slice(1, 4).CopyTo(framed.AsSpan(1));
            data[current].CopyTo(framed.AsSpan(OpusVoiceCodec.FramedHeaderSize));
            if (!EnqueuePacket(framed, count)) return;
            ushort sequence = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
            long newest = _newestSequence!.Value, extended = newest + (short)(sequence - (ushort)newest);
            for (int i = 0; i < count; i++)
            {
                // Copies say nothing about network delay, so they never touch the adaptive target.
                long missing = extended - i - 1;
                if (missing < _nextSequence || _packets.ContainsKey(missing)) continue;
                var payload = data[copies[i]];
                if (OpusPacket.Samples(payload) != _packets[extended].Samples) continue;
                _packets[missing] = new(payload.ToArray(), _packets[extended].Samples, Pcm: false, Copy: true);
            }
        }
    }

    /// <returns>Whether the packet is now queued.</returns>
    private bool EnqueuePacket(ReadOnlySpan<byte> data, int copies)
    {
        lock (_sync)
        {
            if (_disposed) return false;
            double now = _clock();
            bool framed = data.Length >= OpusVoiceCodec.FramedHeaderSize && data[0] == OpusVoiceCodec.CodecOpusFramed;
            bool pcm = data.Length > 1 && data[0] == OpusVoiceCodec.CodecPcm;
            int header = framed ? OpusVoiceCodec.FramedHeaderSize : 1;
            if (data.Length <= header || data.Length > 11521 || (!framed && !pcm && data[0] != OpusVoiceCodec.CodecOpus)) { _invalid++; return false; }
            var payload = data[header..];
            int samples = pcm ? payload.Length / 2 : OpusPacket.Samples(payload);
            if (samples < 120 || samples > 5760 || (pcm && payload.Length % 2 != 0)) { _invalid++; return false; }
            ushort sequence = framed ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data[1..]) : (ushort)++_legacySequence;
            ushort timestamp = framed ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data[3..]) : (ushort)(long)now;
            // Muted microphones do not transmit. A fresh talk spurt needs a fresh
            // deadline, not seconds of synthetic losses or old decoder prediction.
            if (_newestSequence.HasValue && (now - _lastArrival > 2000 || (_dormant && now - _lastArrival > 120)))
                ResetStream();
            long extended = _newestSequence.HasValue
                ? _newestSequence.Value + (short)(sequence - (ushort)_newestSequence.Value) : sequence;
            if (_packets.TryGetValue(extended, out var queued))
            {
                // The original of a frame already rebuilt from a copy is reordering, not duplication.
                if (queued.Copy) { _packets[extended] = queued with { Copy = false }; return true; }
                _duplicates++; return false;
            }
            if (!_newestSequence.HasValue)
            {
                _nextSequence = extended;
                _firstArrival = now;
                _senderTime = now;
                _newestTimestamp = timestamp;
                _packetSamples = samples;
            }
            double senderTime = _senderTime + (short)(timestamp - _newestTimestamp);
            bool advancing = !_newestSequence.HasValue || extended > _newestSequence.Value;
            // Observe late arrivals too: measuring only successful packets hides jitter.
            if (advancing)
            {
                if (_newestSequence is long before && extended - before - 1 is > 0 and var lost)
                    _delay.ObserveBurst(now, (int)Math.Min(lost, 1000) * samples / SamplesPerMs);
                ObserveSummary(extended, OpusPacket.HasPadding(payload) && !pcm);
                _delay.Observe(now, now - senderTime);
                _senderTime = senderTime;
                _newestTimestamp = timestamp;
                _newestSequence = extended;
            }
            else if (_newestSequence is long newest && extended < newest) _delay.Observe(now, now - senderTime);
            if (_started && extended < _nextSequence)
            {
                _late++;
                // A route-delay step can put the entire stream behind its old
                // deadline. After 20ms of concealment, resync to a newly advancing
                // packet instead of discarding all subsequent speech indefinitely.
                // Ordinary reordered/duplicate packets never rewind decoder state.
                if (_missingSamples < 20 * SamplesPerMs || _packets.Count != 0 || !advancing) return false;
                _nextSequence = extended; _pcm.Clear(); _position = 0;
                ResetDecoder(); _missingSamples = 0;
            }
            if (!_started) _nextSequence = Math.Min(_nextSequence, extended);
            _lastArrival = now;
            if (advancing) _copies = copies;
            // The first packet after a pause waits like the first one of a call.
            if (_paused && _packets.Count == 0) _resumeAt = now + TargetMs;
            _packets[extended] = new(payload.ToArray(), samples, pcm);
            if (_started && (extended - _nextSequence) * _packetSamples > MaximumBufferedMs * SamplesPerMs)
            {
                // Bound sequence gaps as well as stored bytes (e.g. sender restart).
                foreach (long key in _packets.Keys.Where(k => k < extended).ToArray()) { _packets.Remove(key); _overflow++; }
                _nextSequence = extended; _pcm.Clear(); _position = 0;
                ResetDecoder(); _missingSamples = 0;
            }
            bool trimmed = false;
            while (BufferedSamples > MaximumBufferedMs * SamplesPerMs && _packets.Count > 1)
            {
                _packets.Remove(_packets.First().Key); _overflow++; trimmed = true;
            }
            if (trimmed)
            {
                _nextSequence = _packets.First().Key;
                _pcm.Clear(); _position = 0;
                ResetDecoder();
            }
            return _packets.ContainsKey(extended);
        }
    }

    public short[] ReadFrame()
    {
        lock (_sync)
        {
            var output = new short[OutputSamples];
            if (_disposed) return output;
            double now = _clock();
            _delay.Evaluate(now);
            // A stopped mixer must not replay speech queued before its suspension.
            if (_started && now - _lastRead > MaximumBufferedMs && _packets.Count > 0)
            {
                while (_packets.Count > 1 && BufferedSamples > (TargetMs + 20) * SamplesPerMs)
                { _packets.Remove(_packets.First().Key); _overflow++; }
                _nextSequence = _packets.First().Key;
                _pcm.Clear(); _position = 0; ResetDecoder();
            }
            _lastRead = now;
            if (!_started)
            {
                if (_packets.Count == 0 || now - _firstArrival < TargetMs) return output;
                _started = true; _dormant = false;
            }
            if (_dormant) return output;

            // Change actual occupancy, not just a target number. A continuous linear
            // resampler adjusts by at most 2%, slewed over 100ms; no whole-frame cuts.
            // Half a frame of phase tolerance keeps the low-water mark above a
            // full output tick, including when sender/device clocks drift apart.
            double errorMs = BufferedSamples / (double)SamplesPerMs - (TargetMs + 15);
            double desiredRate = _paused ? 1 : errorMs > 2 ? 1.02 : errorMs < -2 ? 0.98 : 1;
            _rate += Math.Clamp(desiredRate - _rate, -0.002, 0.002);
            int needed = (int)Math.Floor(_position + (OutputSamples - 1) * _rate) + 1;
            while (_pcm.Count < needed && !_dormant) DecodeNext(now);
            if (_pcm.Count < needed)
            {
                // Long interruption: fade to silence once, then wait for a talk spurt.
                for (int i = 0; i < output.Length; i++) output[i] = (short)(_lastOutput * (1.0 - (i + 1.0) / output.Length));
                _pcm.Clear(); _position = 0; _lastOutput = 0;
                return output;
            }
            for (int i = 0; i < output.Length; i++)
            {
                double p = _position + i * _rate;
                int index = (int)p;
                double fraction = p - index;
                output[i] = (short)Math.Clamp(Math.Round(_pcm[index] * (1 - fraction) +
                    _pcm[Math.Min(index + 1, _pcm.Count - 1)] * fraction), short.MinValue, short.MaxValue);
            }
            double consumed = _position + output.Length * _rate;
            int whole = Math.Min((int)consumed, _pcm.Count);
            _pcm.RemoveRange(0, whole); _position = consumed - whole;
            if (_transition)
            {
                // Stitch resets/recovery to the previous output over 2ms. Normal
                // packets retain their exact PCM; Opus handles its own PLC overlap.
                const int blend = 96;
                double correction = _lastOutput - output[0];
                for (int i = 0; i < blend; i++) output[i] = (short)Math.Clamp(
                    output[i] + correction * (1.0 - (i + 1.0) / blend), short.MinValue, short.MaxValue);
                _transition = false;
            }
            _lastOutput = output[^1];
            return output;
        }
    }

    private void ObserveSummary(long sequence, bool summary)
    {
        if (summary)
        {
            // Alternate packets are protected. A longer distance means that packets were lost in between.
            if (_newestSummary is long previous) _summarySpacing = (int)Math.Clamp(sequence - previous, 1, 2);
            _newestSummary = sequence;
        }
        else if (_newestSummary is long previous && sequence - previous > 50) { _newestSummary = null; _summarySpacing = 0; }
    }

    /// <summary>Rebuilds the next frame from the first later packet whose summary reaches back to it.</summary>
    private bool TryDecodeSummary(short[] frame)
    {
        int inspected = 0;
        foreach (var (sequence, packet) in _packets)
        {
            long offset = (sequence - _nextSequence) * _packetSamples;
            if (offset > OpusVoiceCodec.SummaryMs * 2 * SamplesPerMs || inspected == 2) break;
            if (offset <= 0 || !packet.Summary || packet.Samples != _packetSamples) continue;
            inspected++;
            if (_loadedSummary != sequence)
            {
                _loadedSummary = null;
                _summaryRange = _decoder.ReadSummary(packet.Payload);
                _loadedSummary = sequence;
            }
            // It says nothing about moments when nobody was speaking.
            if (_summaryRange.Oldest < offset || _summaryRange.Newest >= offset) continue;
            return _decoder.DecodeSummary((int)offset, frame, frame.Length) == frame.Length;
        }
        return false;
    }

    private void DecodeNext(double now)
    {
        if (_paused && (_packets.Count == 0 || now < _resumeAt))
        {
            // Muting during a pause sends nothing more: fade out instead of keeping the noise forever.
            if (_packets.Count == 0 && now - _lastArrival > MaximumPauseMs) { _paused = false; _dormant = true; _transition = true; return; }
            var background = new short[_packetSamples];
            try { _decoder.Decode([], background, background.Length); }
            catch (OpusCodecException) { ResetDecoder(); }
            _pcm.AddRange(background);
            return;
        }
        if (_packets.Remove(_nextSequence, out var packet))
        {
            _packetSamples = packet.Samples;
            _lastWasPcm = packet.Pcm;
            var decoded = new short[packet.Samples];
            try
            {
                if (packet.Pcm)
                    for (int i = 0; i < decoded.Length; i++) decoded[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(packet.Payload.AsSpan(i * 2));
                else if (_decoder.Decode(packet.Payload, decoded, decoded.Length) != decoded.Length)
                    throw new InvalidDataException("Unexpected Opus duration.");
                if (_missingSamples > 0)
                {
                    // Recovery can begin inside an output frame when time scaling
                    // leaves a PCM remainder. Stitch at that actual sample boundary.
                    short anchor = _pcm.Count > 0 ? _pcm[^1] : _lastOutput;
                    double correction = anchor - decoded[0];
                    int blend = Math.Min(96, decoded.Length);
                    for (int i = 0; i < blend; i++) decoded[i] = (short)Math.Clamp(
                        decoded[i] + correction * (1.0 - (i + 1.0) / blend), short.MinValue, short.MaxValue);
                }
                _missingSamples = 0; _paused = packet.Pause;
                if (packet.Copy) _recovered++;
                _pcm.AddRange(decoded);
                _nextSequence++;
                return;
            }
            catch { _invalid++; _transition = true; }
        }
        _paused = false;
        if (_missingSamples >= 120 * SamplesPerMs && now - _lastArrival >= 120)
        { _dormant = true; _transition = true; return; }
        var replacement = new short[_packetSamples];
        try
        {
            if (!_lastWasPcm)
            {
                if (TryDecodeSummary(replacement))
                {
                    _pcm.AddRange(replacement);
                    _summaries++; _recovered++; _missingSamples = 0; _nextSequence++;
                    return;
                }
                _decoder.Decode([], replacement, replacement.Length);
            }
            else
            {
                short last = _pcm.Count > 0 ? _pcm[^1] : _lastOutput;
                for (int i = 0; i < replacement.Length; i++) replacement[i] = (short)(last * (1.0 - (i + 1.0) / replacement.Length));
            }
        }
        catch (OpusCodecException) { ResetDecoder(); }
        _pcm.AddRange(replacement);
        _concealed++; _missingSamples += _packetSamples; _nextSequence++;
    }

    private void ResetDecoder() { _decoder.Reset(); _transition = true; _loadedSummary = null; _paused = false; }

    private void ResetStream()
    {
        _packets.Clear(); _pcm.Clear(); _position = 0; _rate = 1;
        _newestSequence = null; _started = _dormant = false; _copies = 0;
        _newestSummary = null; _summarySpacing = 0; _missingSamples = 0; ResetDecoder();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            ResetStream(); _disposed = true;
            _decoder.Dispose();
        }
    }
}
