using System.Buffers.Binary;
using System.Security.Cryptography;
using QuicPunch.Helpers;
using Mux = QuicPunch.Multiplexer.QuicPeerMultiplexer;

namespace QuicPunch;

public partial class QuicPunch
{
    private readonly Dictionary<Guid,Mux> _overlaps = [];
    private bool Coordinator(PeerInfo peer) => peer.DeviceCertificate is {} cert &&
        PqIdentity.DeviceId(CertManager.Device.Certificate).AsSpan().SequenceCompareTo(PqIdentity.DeviceId(cert))>0;

    private bool MayMove(Mux old) => IsWanStarted && !old.IsDisposed && old.Peer.ActiveTransport==TransportType.Wan &&
        old.PhysicalConnection.Authorization is { Scope:1, PolicyVersion:2 } owner && old.Peer.DeviceCertificate is {} credential &&
        Convert.ToHexString(Sha3Crypto.Hash384(credential))==owner.DeviceDigest && !IsConnectionPaused(old.Peer.Id) &&
        IsTrustedPeer(old.Peer) && !AccessController.IsExplicitlyDenied(old.Peer.CertHash) &&
        CertManager.Device.Accepts(old.Peer.CertHash,credential) && CertManager.Device.Accepts(CertManager.Device.Pin,CertManager.Device.Certificate) &&
        _peerMultiplexers.TryGetValue(old.Peer.Id,out var current) && ReferenceEquals(current,old);

    internal Mux? ReserveOverlap(Guid peer, Guid parent,long revision,bool outgoing)
    {
        if (!PeerTransport.EnableParallelReplacement || !CanUseCurrentPath ||
            !_peerMultiplexers.TryGetValue(peer,out var old) || !MayMove(old) || Coordinator(old.Peer)!=outgoing ||
            old.PhysicalConnection.Authorization?.Attempt!=parent || revision!=old.Revision+1) return null;
        lock (HandshakeCoordinationLock)
        {
            if (_overlaps.Count>=PeerTransport.MaxParallelReplacements || !_overlaps.TryAdd(peer,old)) return null;
            return old;
        }
    }

    internal void ReleaseOverlap(Mux old)
    {
        lock (HandshakeCoordinationLock)
            if (_overlaps.TryGetValue(old.Peer.Id,out var value) && ReferenceEquals(value,old))
                _overlaps.Remove(old.Peer.Id);
    }

    private void WatchReplacement(Mux active)
    {
        if (active.PhysicalConnection.Authorization is not { Scope:1 }) return;
        active.ReplacementSuggested=()=> { if (PeerTransport.EnableParallelReplacement && Coordinator(active.Peer))
            _ = Task.Run(()=>PrepareReplacementAsync(active,TransportLifetime(TransportType.Wan))); };
    }

    private async Task PrepareReplacementAsync(Mux old,CancellationToken token)
    {
        if (old.PhysicalConnection.Authorization is not {} auth || !PeerTransport.EnableParallelReplacement || !CanUseCurrentPath) return;
        bool reserved=false;
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token,LifecycleToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(20000,PeerTransport.SessionRecoveryWindow.TotalMilliseconds)));
            if (!MayMove(old)) return;
            if (!Coordinator(old.Peer))
            {
                await old.SuggestReplacementAsync(timeout.Token).ConfigureAwait(false);
                return;
            }
            if (ReserveOverlap(old.Peer.Id,auth.Attempt,old.Revision+1,true)==null) return;
            reserved=true;
            MobilityLog.Record("preparing",old.Revision+1);
            var next=await ConnectMultiplexerCoreAsync(old.Peer,0,timeout.Token,predecessor:old).ConfigureAwait(false);
            if (next.PhysicalConnection.Authorization?.Parent!=auth.Attempt) throw new IOException("Replacement lost arbitration.");
            reserved=false; // Drain owns reservation after publication.
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            MobilityLog.Record("replacement-failed",old.Revision);
        }
        finally { if (reserved) ReleaseOverlap(old); }
    }

    // Before mux.StartAsync the authenticated control stream carries only this
    // transaction. Reliable, ordered delivery makes transport retransmits
    // invisible. Each phase is scoped to both attempts and the frozen session set.
    internal async Task PromoteAsync(Mux old,Mux next,Stream lane,CancellationToken cancellation)
    {
        bool frozen=false, committed=false, published=false;
        long started=Environment.TickCount64;
        try
        {
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancellation,LifecycleToken,TransportLifetime(TransportType.Wan));
            limit.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(5000,PeerTransport.SessionRecoveryWindow.TotalMilliseconds)));
            var token=limit.Token;
            var a=old.PhysicalConnection.Authorization;
            var b=next.PhysicalConnection.Authorization;
            if (a==null || b==null || !ValidSuccessor(a,b) || !MayMove(old) || !CanUseCurrentPath)
                throw new UnauthorizedAccessException("Invalid successor.");
            bool leader=Coordinator(old.Peer);
            if (!await old.CheckPathAsync(TimeSpan.FromSeconds(2),token).ConfigureAwait(false))
                throw new IOException("Previous path lost.");
            byte[] sessions=old.FreezeForMove();
            frozen=true;
            byte[] frame=new byte[93];
            "QMV2"u8.CopyTo(frame);
            a.Attempt.TryWriteBytes(frame.AsSpan(5)); b.Attempt.TryWriteBytes(frame.AsSpan(21));
            BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(37),b.Revision);
            sessions.CopyTo(frame,45);
            byte[] received=new byte[frame.Length];
            for (byte phase=1;phase<=6;phase++)
            {
                token.ThrowIfCancellationRequested();
                if (!MayMove(old) || next.PhysicalConnection.Authorization!=b || !CanUseCurrentPath)
                    throw new UnauthorizedAccessException("Handover revoked.");
                frame[4]=phase;
                if (leader==(phase%2==1))
                {
                    if (phase==3) committed=true;
                    await lane.WriteAsync(frame,token).ConfigureAwait(false);
                }
                else
                {
                    do
                    {
                        await lane.ReadExactlyAsync(received,token).ConfigureAwait(false);
                        if (!received.AsSpan(0,4).SequenceEqual("QMV2"u8) || received[4]==0 ||
                            received[4]>phase || ((phase-received[4])&1)!=0 ||
                            !CryptographicOperations.FixedTimeEquals(frame.AsSpan(5),received.AsSpan(5)))
                            throw new InvalidDataException("Mismatched handover.");
                    } while (received[4]!=phase);
                    if (phase==3) committed=true;
                }
            }
            token.ThrowIfCancellationRequested();
            if (!MayMove(old) || next.PhysicalConnection.Authorization!=b) throw new UnauthorizedAccessException();
            next.AdoptOperations(old);
            await next.StartAsync(TransportLifetime(TransportType.Wan)).ConfigureAwait(false);
            lock (HandshakeCoordinationLock)
            {
                if (IsConnectionPaused(old.Peer.Id) || !IsTrustedPeer(old.Peer) || next.IsDisposed || old.IsDisposed ||
                    !IsWanStarted || !_peerMultiplexers.TryUpdate(old.Peer.Id,next,old))
                    throw new IOException("Generation changed during handover.");
                published=true;
            }
            if (next.RemoteEndPoint is System.Net.IPEndPoint endpoint) QuicPunchConnection.UpdateQuicEndPoint(next.Peer,endpoint);
            WatchReplacement(next);
            _=next.Completion.ContinueWith(_=>UnregisterPeerMultiplexer(next.Peer.Id,next),TaskScheduler.Default);
            MobilityLog.Record("replacement",b.Revision,Environment.TickCount64-started);
            _=DrainOldAsync(old,next);
        }
        catch
        {
            if (!published)
            {
                if (committed)
                {
                    MobilityLog.Record("uncertain",old.Revision);
                    await old.DisposeAsync().ConfigureAwait(false);
                }
                else if (frozen) old.Thaw();
                await next.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
    }

    internal static bool ValidSuccessor(AuthorizedPeer a,AuthorizedPeer b) =>
        a.Scope==1 && b.Scope==1 && a.PolicyVersion==2 && b.PolicyVersion==2 &&
        a.Attempt!=Guid.Empty && b.Attempt!=Guid.Empty && a.Attempt!=b.Attempt && b.Parent==a.Attempt &&
        a.RootPin==b.RootPin && a.DeviceDigest==b.DeviceDigest && a.DeviceGeneration==b.DeviceGeneration &&
        a.Revision<long.MaxValue && b.Revision==a.Revision+1;

    private async Task DrainOldAsync(Mux old,Mux next)
    {
        try
        {
            using var until=CancellationTokenSource.CreateLinkedTokenSource(TransportLifetime(TransportType.Wan),LifecycleToken);
            _=next.Completion.ContinueWith(_=> { try { until.Cancel(); } catch(ObjectDisposedException) {} },TaskScheduler.Default);
            await old.DrainAsync(PeerTransport.DrainTimeout,until.Token).ConfigureAwait(false);
        }
        finally { next.DrainFinished(); ReleaseOverlap(old); }
    }
}
