using System.Collections.Concurrent;

namespace QuicNet.WebUi.Modules;

/// <summary>
/// Which video that starts deserves a notification. A new size, codec or monitor restarts the transmission, and so does a
/// recovered call: for whoever is watching it is still the same video.
/// </summary>
internal sealed class VideoNews(Func<long>? clock = null)
{
    private const long SameVideoMs = 30_000;
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private readonly ConcurrentDictionary<Guid, (string Kind, long? Stopped)> _videos = new();

    /// <param name="requested">This device asked for it and is waiting for the picture.</param>
    internal bool Started(Guid peer, string kind, bool requested)
    {
        bool known = _videos.TryGetValue(peer, out var last) && last.Kind == kind && (last.Stopped is not { } at || _clock() - at < SameVideoMs);
        _videos[peer] = (kind, null);
        return !known && !requested;
    }

    internal void Stopped(Guid peer)
    {
        if (_videos.TryGetValue(peer, out var last) && last.Stopped == null) _videos.TryUpdate(peer, (last.Kind, _clock()), last);
    }

    /// <summary>The call has ended for good, so the next video is another one.</summary>
    internal void Forget(Guid peer) => _videos.TryRemove(peer, out _);
}
