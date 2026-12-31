using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using QuicPunch.Helpers;
using QuicPunch.Security;

namespace QuicPunch;

internal partial class QuicPunchConnection
{
    internal const int MaxBirthdaySockets = 256;
    private static readonly SemaphoreSlim BirthdayPoolGate = new(1, 1);

    internal static bool HasTranslatedSinglePort(PeerInfo peer) =>
        peer.ConnectionFlags.PortMode == PortMode.Single && peer.ConnectionFlags.ExternalPortMayDiffer;

    // Grow a local search window without changing the peer's actual advertisement.
    // Eight small rounds per forward window give nearby allocations a head start.
    internal static (int Minimum, int Maximum) TranslatedSinglePortWindow(int port, int round) =>
        (round <= 16 ? port : Math.Max(1, port - 1024), Math.Min(65535, port + (round <= 8 ? 512 : 1024)));

    // Public addresses where the peer's data socket may answer, best first. STUN describes the control socket and
    // other destinations: some mobile networks spread one device over several addresses, so the address that the
    // peer uses towards us goes first.
    private static IPAddress[] PublicAddresses(PeerInfo peer, IReadOnlyList<CandidateEndpoint>? candidates)
    {
        bool Public(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork &&
            !Utilities.IsPrivateLanAddress(address) && !IPAddress.IsLoopback(address) && Utilities.IsValidPeerAddress(address);
        return new[] { peer.ActiveEndPoint?.Address ?? IPAddress.None }
            .Concat((candidates ?? []).Where(c => c.Type == CandidateType.ServerReflexive).OrderByDescending(c => c.Priority).Select(c => c.EndPoint.Address))
            .Concat(peer.Addresses).Where(Public).Distinct().Take(8).ToArray();
    }

    private static int PublicDataPort(IReadOnlyList<CandidateEndpoint>? candidates, ushort askedPort) =>
        candidates?.Where(c => c.Type == CandidateType.ServerReflexive && c.EndPoint.Address.AddressFamily == AddressFamily.InterNetwork)
            .OrderByDescending(c => c.Priority).FirstOrDefault()?.EndPoint.Port ?? askedPort;

    // Where the extra sockets of this side aim: the peer's primary data socket.
    internal static IPEndPoint[] BirthdayTargets(PeerInfo remotePeer, IReadOnlyList<CandidateEndpoint>? candidates, ushort askedPort)
    {
        int port = PublicDataPort(candidates, askedPort);
        return port == 0 ? [] : PublicAddresses(remotePeer, candidates).Take(2).Select(address => new IPEndPoint(address, port)).ToArray();
    }

    // The port mode that peers advertise is measured on the control socket. The data socket may get another kind of
    // mapping, so once the exact candidates have failed neither side trusts it. One side opens many sockets while the
    // other one walks its port space, and then they swap: it works whichever of the two is behind the difficult NAT.
    // Turns also keep both sides from nominating different sockets.
    /// <summary>The one socket of this side that may confirm a path. Without it, two sockets that succeed almost
    /// together leave each side with a different one.</summary>
    internal sealed class PathClaim
    {
        private UdpClient? _owner;
        internal volatile bool Competing;
        internal bool TryTake(UdpClient socket) => (Interlocked.CompareExchange(ref _owner, socket, null) ?? socket) == socket;
    }

    internal static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(750);
    internal static readonly TimeSpan SearchTurn = TimeSpan.FromMilliseconds(4500);

    internal static async Task<(UdpClient? Socket, IPEndPoint? Endpoint)> SearchPortsAsync(bool openFirst, UdpClient primary,
        Guid connectionGuid, PeerInfo ownPeer, PeerInfo remotePeer, IReadOnlyList<CandidateEndpoint>? candidates, ushort askedPort,
        byte[] secret, Func<IPEndPoint, IPEndPoint>? translate, ProbeCapabilities? capabilities, CancellationToken token, PathClaim claim)
    {
        var targets = BirthdayTargets(remotePeer, candidates, askedPort);
        if (targets.Length == 0) return (null, null);
        try
        {
            await Task.Delay(SearchDelay, token).ConfigureAwait(false);
            var schedule = new PortProbeSchedule();
            for (bool open = openFirst; ; open = !open)
            {
                using var turn = CancellationTokenSource.CreateLinkedTokenSource(token);
                turn.CancelAfter(SearchTurn);
                // Only the side with many sockets decides. If the other one asked again too, its question would let
                // any of them confirm.
                claim.Competing = open;
                if (open)
                {
                    var found = await OpenBirthdaySocketsAsync([.. targets.Select(target => translate?.Invoke(target) ?? target)],
                        connectionGuid, ownPeer, remotePeer, secret, turn.Token, capabilities, claim).ConfigureAwait(false);
                    if (found.Socket != null) return found;
                }
                else await WalkPortsAsync(primary, schedule, connectionGuid, ownPeer, remotePeer, candidates, askedPort,
                    secret, translate, turn.Token).ConfigureAwait(false);
                // Another contact may own the socket pool: keep the pace of the turns anyway.
                try { await Task.Delay(Timeout.Infinite, turn.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
                await Task.Delay(250, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return (null, null); }
    }

    // About 320 probes per second. A quarter of them stay near the known port, where NATs that assign ports in order
    // or in blocks put the new sockets of the peer. The rest cover the whole range.
    private static async Task WalkPortsAsync(UdpClient socket, PortProbeSchedule schedule, Guid connectionGuid, PeerInfo ownPeer,
        PeerInfo remotePeer, IReadOnlyList<CandidateEndpoint>? candidates, ushort askedPort, byte[] secret,
        Func<IPEndPoint, IPEndPoint>? translate, CancellationToken token)
    {
        var addresses = PublicAddresses(remotePeer, candidates);
        int known = PublicDataPort(candidates, askedPort);
        QuicPunchLog.Info($"[BIRTHDAY] Exact candidates failed. Walking the public ports of {remotePeer.Name} over {addresses.Length} address(es).");
        try
        {
            long started = Environment.TickCount64;
            for (int round = 0; !token.IsCancellationRequested; round++)
            {
                // The address observed on the control channel gets three of every four rounds.
                var address = round % 4 == 3 ? addresses[round / 4 % addresses.Length] : addresses[0];
                byte[] probe = ConnectivityProbe.Create(connectionGuid, ConnectivityProbe.NewChallenge(secret), Guid.Empty, ownPeer, remotePeer, secret);
                foreach (ushort port in schedule.Take(Math.Max(1024, known - 1024), Math.Min(65535, known + 2048), 4)
                             .Concat(schedule.Take(1024, 65535, 12)))
                {
                    var target = new IPEndPoint(address, port);
                    try { await socket.SendAsync(probe, translate?.Invoke(target) ?? target, token).ConfigureAwait(false); }
                    catch (SocketException swallowed) { QuicPunchLog.Recovered("UDP port search probe not sent", swallowed); }
                }
                // Timers wake up late: follow the clock instead of adding up the delays.
                long wait = (round + 1) * 50 - (Environment.TickCount64 - started);
                if (wait > 0) await Task.Delay((int)wait, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    internal static async Task<(UdpClient? Socket, IPEndPoint? Endpoint)> OpenBirthdaySocketsAsync(
        IPEndPoint[] targets, Guid connectionGuid, PeerInfo ownPeer, PeerInfo remotePeer,
        byte[] secret, CancellationToken token, ProbeCapabilities? capabilities = null, PathClaim? claim = null)
    {
        if (!BirthdayPoolGate.Wait(0)) return (null, null);
        claim ??= new PathClaim { Competing = true };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sockets = new List<UdpClient>(MaxBirthdaySockets);
        var receivers = new List<Task<(UdpClient Socket, IPEndPoint? Endpoint)>>();
        UdpClient? winner = null;
        Task sender = Task.CompletedTask;
        try
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < MaxBirthdaySockets; i++)
            {
                var socket = SecureNetwork.OpenUdp(targets[0].AddressFamily, loopback: targets.All(target => IPAddress.IsLoopback(target.Address)));
                try
                {
                    QuicPunch.ConfigureUdpSocket(socket);
                    socket.Client.Bind(new IPEndPoint(EndpointAddressCodec.BindAddress(socket), 0));
                    sockets.Add(socket);
                    receivers.Add(Receive(socket));
                }
                catch (SocketException) { socket.Dispose(); break; }
            }
            if (sockets.Count == 0) return (null, null);
            QuicPunchLog.Info($"[BIRTHDAY] Opening {sockets.Count} authenticated UDP paths toward the data port of the peer.");
            sender = SendAsync();
            var pending = new List<Task<(UdpClient Socket, IPEndPoint? Endpoint)>>(receivers);
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(completed);
                var result = await completed.ConfigureAwait(false);
                if (result.Endpoint != null)
                {
                    winner = result.Socket;
                    QuicPunchLog.Info("[BIRTHDAY] Verified an additional socket path; retaining the winning local port for QUIC.");
                    return result;
                }
            }
            return (null, null);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return (null, null); }
        finally
        {
            stop.Cancel();
            foreach (var socket in sockets) if (!ReferenceEquals(socket, winner)) socket.Dispose();
            try { await sender.ConfigureAwait(false); } catch (OperationCanceledException) { }
            try { await Task.WhenAll(receivers).ConfigureAwait(false); } catch (OperationCanceledException) { }
            BirthdayPoolGate.Release();
        }

        async Task<(UdpClient Socket, IPEndPoint? Endpoint)> Receive(UdpClient socket) =>
            (socket, await ReceiveHoleLoopAsync(socket, connectionGuid, ownPeer, remotePeer, secret, stop.Token,
                capabilities: capabilities, bufferSize: 2048, claim: claim).ConfigureAwait(false));
        async Task SendAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    byte[] probe = ConnectivityProbe.Create(connectionGuid, ConnectivityProbe.NewChallenge(secret), Guid.Empty,
                        ownPeer, remotePeer, secret);
                    int sent = 0;
                    foreach (var socket in sockets)
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        foreach (var target in targets)
                        {
                            try { await socket.SendAsync(probe, target, stop.Token).ConfigureAwait(false); }
                            catch (SocketException swallowed) { QuicPunchLog.Recovered("Birthday probe not sent", swallowed, target); }
                            catch (ObjectDisposedException) { }
                        }
                        // The whole pool opens in about half a second instead of in one burst.
                        if (++sent % 32 == 0) await Task.Delay(50, stop.Token).ConfigureAwait(false);
                    }
                    // The mappings are open by now. Repeat only in case the first packets were lost.
                    await Task.Delay(1000, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
