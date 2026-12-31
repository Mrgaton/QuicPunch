using System.Collections.Concurrent;
using System.Security.Cryptography;
using QuicPunch.Helpers;

namespace QuicPunch.Multiplexer;

public sealed partial class QuicPeerMultiplexer
{
    internal long Revision => _physicalConnection.Authorization?.Revision ?? 0;
    /// <summary>La misma conversación aunque cambie de ruta sin cortarse.</summary>
    internal Guid Continuity { get; private set; } = Guid.NewGuid();
    internal Action? ReplacementSuggested { get; set; }
    private readonly ConcurrentDictionary<Guid,TaskCompletionSource<bool>> _routeChecks = new();
    private volatile bool _frozen;
    private HashSet<Guid> _drainingProtocols = [];
    private readonly HashSet<Guid> _openedOperations = [];
    private readonly HashSet<ushort> _retiredIds = [];
    private long _lastSuggestion;

    internal async Task<bool> CheckPathAsync(TimeSpan timeout, CancellationToken token)
    {
        if (IsDisposed || _routeChecks.Count>=4) return false;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token,_cts.Token);
        limit.CancelAfter(timeout);
        Guid nonce=Guid.NewGuid();
        TaskCompletionSource<bool> pong=new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_routeChecks.TryAdd(nonce,pong)) return false;
        try
        {
            await SendControlMessageAsync(new ControlMessage { Type=ControlMessageType.PathChallenge,
                SessionGuid=nonce, ErrorCode=Revision },limit.Token).ConfigureAwait(false);
            return await pong.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        finally { _routeChecks.TryRemove(nonce,out _); }
    }

    internal Task SuggestReplacementAsync(CancellationToken token) =>
        SendControlMessageAsync(new ControlMessage { Type=ControlMessageType.ReplacementHint, ErrorCode=Revision },token);

    // Refuse to hand off a pending user decision. Never carry consent, bytes,
    // input events or physical short ids across transports.
    internal byte[] FreezeForMove()
    {
        lock (_usedSessionIds)
        {
            if (_frozen || IsDisposed || _pendingSessionResponses.Count!=0 || _pendingIncomingDecisions.Count!=0 ||
                _incomingSessionDecisions!=0 || _sessionReservations.Count!=_activeSessions.Count)
                throw new IOException("Session assignment in progress.");
            var sessions=_activeSessions.Values.OrderBy(x=>x.SessionGuid).ToArray();
            using var state=new MemoryStream();
            using var writer=new BinaryWriter(state);
            writer.Write("QuicNet/drain/2"u8);
            foreach (var s in sessions)
            {
                if (!CanAccess(s.ProtocolId)) throw new UnauthorizedAccessException();
                writer.Write(s.SessionGuid.ToByteArray()); writer.Write(s.ProtocolId.ToByteArray());
                writer.Write(s.SessionShortId); writer.Write(s.Recoverable);
            }
            _frozen=true;
            return Sha3Crypto.Hash384(state.ToArray());
        }
    }

    internal void Thaw()
    {
        lock (_usedSessionIds) _frozen=false;
    }

    internal void AdoptOperations(QuicPeerMultiplexer old)
    {
        lock (old._usedSessionIds)
        lock (_usedSessionIds)
        {
            Continuity = old.Continuity;
            _openedOperations.UnionWith(old._openedOperations);
            _drainingProtocols = old._activeSessions.Values.Where(s=>!s.Recoverable).Select(s=>s.ProtocolId).ToHashSet();
            foreach (var s in old._activeSessions.Values.Where(s=>s.Recoverable))
            {
                old._retiredIds.Add(s.SessionShortId);
                s.TransportLost=true;
            }
        }
    }

    internal void DrainFinished()
    {
        lock (_usedSessionIds) _drainingProtocols.Clear();
    }

    internal async Task DrainAsync(TimeSpan timeout, CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            foreach (var s in _activeSessions.Values.Where(s=>s.Recoverable))
            {
                RaiseSessionState(s,SessionState.Reconnecting);
                await s.DisposeAsync().ConfigureAwait(false);
            }
            while (!IsDisposed && HasApplicationSessions)
                await Task.Delay(150,limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
        finally { await DisposeAsync().ConfigureAwait(false); }
    }
}
