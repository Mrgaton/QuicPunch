// Keeps a shared screen close to real time: pauses the capture while the connection drains and adapts the encoder to it.
using System.Diagnostics;
using QuicNet.Video;

namespace QuicNet.Protocols;

internal sealed partial class VoiceCallHandler
{
    /// <summary>
    /// A picture that is encoded while others wait in a queue only arrives later. Waiting for the queue to drain and
    /// capturing then sends a newer picture at the same moment, and nothing has to be discarded afterwards.
    /// </summary>
    internal sealed class ScreenFlow(int bitrate, int fps, int encoderBufferMs, Func<IEnumerable<VoiceCallSession>> viewers, Func<bool> controlled,
        bool automaticFps = false)
    {
        private const int AdaptEveryMs = 50;
        private const double LongestHoldMs = 250;
        // Someone who moves the pointer notices delay before a softer picture after a large change.
        private const int ControlledBufferMs = 40;
        private readonly ScreenBandwidthController _bandwidth = new(bitrate, fps);
        private readonly double _budgetMs = VideoQueueMonitor.BudgetMs(1000.0 / fps);
        private readonly object _gate = new();
        private long _adaptedAt, _holdUntil;
        private bool _held, _limited;

        internal (int Bitrate, int Fps, int BufferMs) Rate { get; private set; } = (bitrate, fps, encoderBufferMs);

        /// <summary>Whether a new picture should be captured now. The encoder asks before each one.</summary>
        internal bool Ready()
        {
            lock (_gate)
            {
                var sessions = viewers().ToArray();
                var current = sessions.Select(session => session.VideoRecipient).ToArray();
                long now = Stopwatch.GetTimestamp();
                if (_adaptedAt == 0 || Stopwatch.GetElapsedTime(_adaptedAt, now).TotalMilliseconds >= AdaptEveryMs)
                {
                    _adaptedAt = now;
                    var rate = _bandwidth.Observe((long)(now * 1000.0 / Stopwatch.Frequency), current);
                    // Nobody chose this rate, so it gives way to somebody who shows fewer pictures than it sends.
                    _limited |= automaticFps && fps > ComfortableLimit && sessions.Any(session => session.ComfortableFps != null);
                    Rate = (rate.Bitrate, _limited ? Math.Min(rate.Fps, ComfortableLimit) : rate.Fps, controlled() ? Math.Min(encoderBufferMs, ControlledBufferMs) : encoderBufferMs);
                }
                // One slow viewer lowers the rate for everybody, but only stops the others when it is far behind.
                double queue = current.Length == 0 ? 0 : Math.Max(current.Min(viewer => viewer.QueueMs), current.Max(viewer => viewer.QueueMs) / 4);
                if (queue <= _budgetMs / 2 || queue <= _budgetMs && now >= _holdUntil) { _held = false; _holdUntil = 0; return true; }
                if (now < _holdUntil) return false;
                // The acknowledgements show the queue of one round trip ago. Waiting for them to improve would stop the
                // picture for too long, so it only stops for as long as the excess takes to drain, and then sends one more.
                if (_held) { _held = false; return true; }
                _held = true;
                _holdUntil = now + (long)(Math.Min(LongestHoldMs, queue - _budgetMs / 2) * Stopwatch.Frequency / 1000);
                return false;
            }
        }
    }

    private static IEnumerable<VoiceCallSession> AdaptiveScreenViewers() => ActiveCalls.Values.Where(session =>
        CanReceiveLocalScreen(session) && session.IsScreenDecoderApproved && session.Connection.IsNativeQuic);
}
