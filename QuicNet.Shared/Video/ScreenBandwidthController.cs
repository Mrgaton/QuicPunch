namespace QuicNet.Video;

/// <summary>What the transport knows about one viewer. Every count grows during the whole transmission.</summary>
internal readonly record struct ScreenRecipient(Guid Peer, long Sent, long Lost, long AcknowledgedBytes, double QueueMs, double RttMs);

/// <summary>
/// Chooses the rate of the shared encoder for its slowest viewer. A queue that lasts lowers it to what the connection has
/// just delivered; without one, the rate rises quickly up to the last one that failed and carefully from there.
/// </summary>
internal sealed class ScreenBandwidthController
{
    private const int LastingQueueMs = 120, UnmeasuredQueueMs = 400;
    private const int LossWindowMs = 500;
    private const int RaiseEveryMs = 400, CalmBeforeRaisingMs = 1000;
    private const int RememberFailureMs = 15_000;
    // A new connection has not found out yet how much it can send. The capture waits meanwhile, but this is not a failure.
    private const int StartMs = 500, StartRoundTrips = 4;

    private readonly Dictionary<Guid, (long Sent, long Lost)> _previous = new();
    private readonly Dictionary<Guid, long> _bytesAtQueueStart = new();
    private readonly int _requestedBitrate, _requestedFps, _minBitrate, _smoothBitrate, _minFps;
    private readonly double _queueBudgetMs;
    // Bits per second on the network. Fewer frames also reduce it, because each one keeps its size.
    private double _rate, _failedRate;
    private long? _queuedSince, _lossSince;
    private long? _startedAt;
    private long _changedAt, _loweredAt = long.MinValue / 2, _troubleAt = long.MinValue / 2;

    internal ScreenBandwidthController(int requestedBitrate, int requestedFps)
    {
        _requestedBitrate = requestedBitrate;
        _rate = requestedBitrate;
        _requestedFps = requestedFps;
        // Below the smooth floor the picture needs fewer frames before it can take even fewer bits.
        _smoothBitrate = Math.Min(requestedBitrate, Math.Max(500_000, requestedBitrate / 3));
        _minBitrate = Math.Min(requestedBitrate, Math.Max(500_000, requestedBitrate / 8));
        _minFps = Math.Min(15, requestedFps);
        _queueBudgetMs = VideoQueueMonitor.BudgetMs(1000.0 / requestedFps);
    }

    internal (int Bitrate, int Fps) Current
    {
        get
        {
            if (_rate >= _smoothBitrate) return ((int)_rate, _requestedFps);
            double fps = _requestedFps * _rate / _smoothBitrate;
            return fps >= _minFps ? (_smoothBitrate, (int)Math.Round(fps))
                : (Math.Max(_minBitrate, (int)(_rate * _requestedFps / _minFps)), _minFps);
        }
    }

    /// <param name="nowMs">Any clock in milliseconds that never goes back.</param>
    internal (int Bitrate, int Fps) Observe(long nowMs, IReadOnlyCollection<ScreenRecipient> recipients)
    {
        if (recipients.Count == 0) { _queuedSince = null; return Current; }
        bool queued = false;
        double rttMs = 0;
        foreach (var viewer in recipients)
        {
            queued |= viewer.QueueMs > _queueBudgetMs;
            rttMs = Math.Max(rttMs, double.IsFinite(viewer.RttMs) ? viewer.RttMs : 0);
        }
        if (!queued) _queuedSince = null;
        else if (_queuedSince == null) StartQueue(nowMs, recipients);

        bool lossy = MeasureLoss(nowMs, recipients);
        if (queued || lossy) _troubleAt = nowMs;
        _startedAt ??= nowMs;
        if (nowMs - _startedAt < StartMs + StartRoundTrips * rttMs) _queuedSince = queued ? nowMs : null;
        else if (nowMs - _loweredAt >= 350 + rttMs)
        {
            if (_queuedSince is long since && nowMs - since >= LastingQueueMs)
            {
                double? delivered = DeliveredRate(nowMs - since, recipients);
                if (delivered != null || nowMs - since >= UnmeasuredQueueMs)
                {
                    Lower(nowMs, Math.Clamp((delivered ?? 0) * 0.9, _rate * 0.35, _rate * 0.85));
                    StartQueue(nowMs, recipients);
                }
            }
            else if (lossy) Lower(nowMs, _rate * 0.75);
        }
        if (nowMs - _troubleAt >= CalmBeforeRaisingMs && nowMs - _changedAt >= RaiseEveryMs)
        {
            bool nearFailure = _rate > _failedRate * 0.85 && nowMs - _loweredAt < RememberFailureMs;
            _rate = Math.Min(_requestedBitrate, _rate * (nearFailure ? 1.025 : 1.08));
            _changedAt = nowMs;
        }
        return Current;
    }

    private void Lower(long nowMs, double rate)
    {
        _failedRate = _rate;
        _rate = Math.Max((double)_minBitrate * _minFps / _requestedFps, rate);
        _loweredAt = _changedAt = nowMs;
    }

    private void StartQueue(long nowMs, IReadOnlyCollection<ScreenRecipient> recipients)
    {
        _queuedSince = nowMs;
        _bytesAtQueueStart.Clear();
        foreach (var viewer in recipients) _bytesAtQueueStart[viewer.Peer] = viewer.AcknowledgedBytes;
    }

    // While there is a queue the connection carries all it can, so this is its capacity.
    private double? DeliveredRate(long elapsedMs, IReadOnlyCollection<ScreenRecipient> recipients)
    {
        double? slowest = null;
        foreach (var viewer in recipients)
        {
            if (viewer.QueueMs <= _queueBudgetMs || !_bytesAtQueueStart.TryGetValue(viewer.Peer, out long start) ||
                viewer.AcknowledgedBytes <= start) continue;
            double rate = (viewer.AcknowledgedBytes - start) * 8000.0 / elapsedMs;
            slowest = Math.Min(slowest ?? rate, rate);
        }
        return slowest;
    }

    // Units that expired or did not fit. A single lost packet is not one: it is sent again.
    private bool MeasureLoss(long nowMs, IReadOnlyCollection<ScreenRecipient> recipients)
    {
        if (_lossSince is long since && nowMs - since < LossWindowMs) return false;
        _lossSince = nowMs;
        bool lossy = false;
        foreach (var viewer in recipients)
        {
            if (!_previous.TryGetValue(viewer.Peer, out var previous)) continue;
            long sent = viewer.Sent - previous.Sent, lost = viewer.Lost - previous.Lost;
            lossy |= sent >= 0 && lost >= 3 && lost * 100.0 / (sent + lost) >= 5;
        }
        _previous.Clear();
        foreach (var viewer in recipients) _previous[viewer.Peer] = (viewer.Sent, viewer.Lost);
        return lossy;
    }
}
