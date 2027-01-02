using System.Diagnostics;
using System.Runtime.CompilerServices;
using QuicNet.Settings;
using QuicNet.WebUi;
using QuicPunch;

namespace QuicNet.Notifications;

internal sealed class ContactReviewNotifier : IDisposable
{
    // In the list of contacts to review. A notice interrupts, so it also needs NoticePresence and a contact that wants something.
    internal static readonly TimeSpan MinimumPresence = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan NoticePresence = TimeSpan.FromMinutes(15);
    // The signed availability probe runs after 20 seconds of inactivity. Allow one missed probe.
    internal static readonly TimeSpan MaximumConfirmationGap = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan FreshConfirmationAge = TimeSpan.FromSeconds(10);

    private readonly QuicPunch.QuicPunch _node;
    private readonly AppPreferencesStore _preferences;
    private readonly AppNotificationService _notifications;
    private readonly Action _statusChanged;
    private readonly PeriodicTimer _timer = new(TimeSpan.FromSeconds(5)); // Below FreshConfirmationAge, or a contact could be missed.
    private readonly object _sync = new();
    private readonly ConditionalWeakTable<PeerInfo, PresenceWindow> _windows = new();
    private Dictionary<PeerInfo, QualifiedSession> _eligible = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;

    private readonly record struct QualifiedSession(PeerInfo.AvailabilityConfirmation Proof, CancellationToken Lifetime);

    internal ContactReviewNotifier(QuicPunch.QuicPunch node, AppPreferencesStore preferences,
        AppNotificationService notifications, Action statusChanged, CancellationToken shutdown)
    {
        _node = node;
        _preferences = preferences;
        _notifications = notifications;
        _statusChanged = statusChanged;
        _ = RunAsync(shutdown);
    }

    private async Task RunAsync(CancellationToken shutdown)
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(shutdown).ConfigureAwait(false))
            {
                try
                {
                    bool changed;
                    lock (_sync)
                    {
                        if (_disposed || shutdown.IsCancellationRequested) return;
                        var eligible = new Dictionary<PeerInfo, QualifiedSession>(ReferenceEqualityComparer.Instance);
                        foreach (var (_, peer) in _node.AvailablePeers)
                            if (CheckPeer(peer) is { } session) eligible.Add(peer, session);
                        var previous = Interlocked.Exchange(ref _eligible, eligible);
                        changed = eligible.Count != previous.Count || eligible.Keys.Any(peer => !previous.ContainsKey(peer));
                    }
                    if (changed) _statusChanged();
                }
                catch (Exception ex) { WebUiServer.LogEvent("[NOTIFICATIONS] " + ex.Message); }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    }

    internal bool IsEligible(PeerInfo peer) =>
        Volatile.Read(ref _eligible).TryGetValue(peer, out var session) &&
        !session.Lifetime.IsCancellationRequested && GetLiveProof(peer) is { } proof &&
        proof.Transport == session.Proof.Transport &&
        proof.SessionNonce.AsSpan().SequenceEqual(session.Proof.SessionNonce);

    private static PeerInfo.AvailabilityConfirmation? GetLiveProof(PeerInfo peer)
    {
        if (peer.LastAvailabilityConfirmation is not { } proof || !peer.IsSessionReady ||
            proof.Transport != peer.ActiveTransport || !proof.SessionNonce.AsSpan().SequenceEqual(peer.SessionNonce) ||
            Stopwatch.GetElapsedTime(proof.Timestamp) > MaximumConfirmationGap)
            return null;
        return proof;
    }

    private QualifiedSession? CheckPeer(PeerInfo peer)
    {
        if (_node.IsTrustedPeer(peer))
        {
            _windows.Remove(peer);
            return null;
        }
        if (GetLiveProof(peer) is not { } proof || !peer.TryGetCertificateHash(out var certHash)) return null;
        var lifetime = _node.TransportLifetime(proof.Transport);
        if (lifetime.IsCancellationRequested) return null;

        var window = _windows.GetOrCreateValue(peer);
        window.Confirm(proof, lifetime);
        if (!window.IsQualified(proof, lifetime)) return null;
        if (lifetime.IsCancellationRequested || !_node.AvailablePeers.TryGetValue(peer.Id, out var current) ||
            !ReferenceEquals(current, peer) || _node.IsTrustedPeer(peer))
            return null;

        if (!window.Handled && window.Presence >= NoticePresence && SoughtContact(peer) &&
            Stopwatch.GetElapsedTime(proof.Timestamp) <= FreshConfirmationAge && _preferences.Snapshot().Notifications.NewContacts)
        {
            window.Handled = true;
            Announce(_preferences, _notifications, peer, certHash);
        }
        return new(proof, lifetime);
    }

    // The transport may still hold an earlier description of the same contact.
    private bool SoughtContact(PeerInfo peer) => peer.SoughtContact ||
        _node.TryGetPeerMultiplexer(peer.Id, out var mux) && mux?.Peer.SoughtContact == true;

    /// <summary>Announces an identity once, also across restarts. The review list keeps it until the user decides.</summary>
    internal static void Announce(AppPreferencesStore preferences, AppNotificationService notifications, PeerInfo peer, byte[] certHash)
    {
        string identity = Convert.ToBase64String(certHash);
        var current = preferences.Snapshot();
        if (current.ReviewedUntrustedPeers.Contains(identity) || current.AnnouncedUntrustedPeers.Contains(identity)) return;
        string hash = Convert.ToHexString(certHash);
        // A silenced notice is not remembered: nobody has seen it yet.
        if (notifications.Publish("system", "Contacto por revisar", (peer.Name ?? "Un dispositivo nuevo") + " quiere contactar contigo.", "/",
                hash, "peer:" + peer.Id, tag: "review:" + hash))
            preferences.Update(p => p.AnnouncedUntrustedPeers = [.. p.AnnouncedUntrustedPeers, identity]);
    }
    }

    internal sealed class PresenceWindow
    {
        private long _startedAt;
        private PeerInfo.AvailabilityConfirmation? _last;
        private CancellationToken _transportLifetime;
        internal bool Handled { get; set; }
        internal TimeSpan Presence => _last is { } last ? Stopwatch.GetElapsedTime(_startedAt, last.Timestamp) : TimeSpan.Zero;

        internal bool IsQualified(PeerInfo.AvailabilityConfirmation proof, CancellationToken transportLifetime) =>
            ReferenceEquals(_last, proof) && _transportLifetime == transportLifetime &&
            Stopwatch.GetElapsedTime(_startedAt, proof.Timestamp) >= MinimumPresence;

        internal bool Confirm(PeerInfo.AvailabilityConfirmation proof, CancellationToken transportLifetime)
        {
            if (_last is { } previous && proof.Timestamp <= previous.Timestamp) return false;

            if (_last == null || _transportLifetime != transportLifetime || _last.Transport != proof.Transport ||
                !_last.SessionNonce.AsSpan().SequenceEqual(proof.SessionNonce) ||
                Stopwatch.GetElapsedTime(_last.Timestamp, proof.Timestamp) > MaximumConfirmationGap)
                _startedAt = proof.Timestamp;

            _last = proof;
            _transportLifetime = transportLifetime;
            return IsQualified(proof, transportLifetime);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _timer.Dispose();
        }
    }
}
