// Per-call video subscriptions and the current remote stream for reconnecting viewers.
using System.Collections.Concurrent;
using QuicPunch;

namespace QuicNet.Protocols;

internal sealed record RemoteVideoProfile(Guid streamId, int width, int height, byte codecId, byte fps, string kind);

internal sealed partial class VoiceCallHandler
{
    internal const byte VideoReceptionVersion = 6;
    private const byte FrameTypeVideoReception = 0x32;

    // Transport recovery keeps the logical call ID. A new call gets fresh preferences.
    private readonly ConcurrentDictionary<(Guid Peer, Guid Call), VideoPreferences> _videoPreferences = new();
    private sealed class VideoPreferences
    {
        internal volatile bool Receive = true;
        internal volatile bool Send = true;
        internal volatile bool Allowed = true;
    }

    private void ForgetVideoPreferences(SessionStateChange change)
    {
        if (change.ProtocolId == ProtocolId && change.State == SessionState.Closed)
            _videoPreferences.TryRemove((change.PeerId, change.SessionId), out _);
    }

    public sealed partial class VoiceCallSession
    {
        private readonly VideoPreferences _video;
        internal bool PeerReceivesVideo { get => _video.Send; set => _video.Send = value; }
        internal bool ReceiveVideo { get => _video.Receive; set => _video.Receive = value; }
        public bool IsScreenShareAllowed { get => _video.Allowed; set => _video.Allowed = value; }
        internal volatile RemoteVideoProfile? RemoteVideo;
        private volatile string? _unwatchedVideo;
        // What the contact is sharing while this device has chosen not to watch it.
        internal string? UnwatchedVideo { get => ReceiveVideo ? null : _unwatchedVideo; set => _unwatchedVideo = value; }
        // A request of this device for the contact's video, until a moment after its answer.
        private int _videoRequests;
        private long _videoRequestedUntil;
        internal bool RequestingVideo => Volatile.Read(ref _videoRequests) > 0 || Environment.TickCount64 < Volatile.Read(ref _videoRequestedUntil);
        internal void BeginVideoRequest() => Interlocked.Increment(ref _videoRequests);
        internal void EndVideoRequest(bool answered)
        {
            if (answered) Volatile.Write(ref _videoRequestedUntil, Environment.TickCount64 + 10_000);
            Interlocked.Decrement(ref _videoRequests);
        }
        public bool IsRemoteScreenSharing => ReceiveVideo && RemoteVideo != null;
        public string RemoteVideoKind => RemoteVideo?.kind ?? "screen";
        public byte RemoteScreenCodecId => RemoteVideo?.codecId ?? 1;
    }

    internal event Action<PeerInfo>? OnUnwatchedVideoChanged;

    internal async Task<bool> SetVideoReceptionAsync(Guid peerId, bool enabled)
    {
        if (!ActiveCalls.TryGetValue(peerId, out var session))
            throw new InvalidOperationException("La llamada ha terminado.");
        bool supported = session.RemoteScreenControlVersion >= VideoReceptionVersion;
        if (session.ReceiveVideo == enabled) return supported;

        session.UnwatchedVideo = enabled ? null : session.RemoteVideo?.kind;
        session.ReceiveVideo = enabled;
        if (!enabled)
        {
            EndRemoteInput(session, incoming: false);
            // Legacy senders continue streaming. Keep their profile for local resume.
            if (supported) session.RemoteVideo = null;
        }
        if (supported || session.RemoteScreenControlVersion == null)
            await session.SendFrameAsync(FrameTypeVideoReception, new byte[] { enabled ? (byte)1 : (byte)0 }).ConfigureAwait(false);
        else if (enabled)
            await session.RequestRemoteVideoKeyFrameAsync().ConfigureAwait(false);
        return supported;
    }

    private async Task ApplyPeerVideoReceptionAsync(VoiceCallSession session, bool enabled)
    {
        if (session.PeerReceivesVideo == enabled) return;
        session.PeerReceivesVideo = enabled;
        if (!enabled)
            EndRemoteInput(session, incoming: true);
        else if (IsLocalScreenSharing && CanReceiveLocalScreen(session))
        {
            await NotifySessionScreenShareStartAsync(session).ConfigureAwait(false);
            RequestLocalVideoKeyFrame();
        }
    }
}
