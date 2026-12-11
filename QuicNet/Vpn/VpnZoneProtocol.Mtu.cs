using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;

namespace QuicNet.Vpn;

internal sealed partial class VpnZoneProtocol
{
    // IPv4 packets always start with version 4. Probe data follows the exact same frame and transport.
    private const byte MtuMarker = 0x21;
    private const int ProbeHeader = 20;
    private const byte ProbeRequest = 1, ProbeAccepted = 2, ProbeTooLarge = 3;
    private readonly ConcurrentDictionary<Guid, byte> _measuring = new();
    private readonly ConcurrentDictionary<Guid, PendingProbe> _probes = new();

    private sealed record ProbePath(Link Link, bool Datagram, EndPoint? Local, EndPoint? Remote);
    private sealed record PendingProbe(Guid Zone, Link Link, bool Datagram, int Size, TaskCompletionSource<bool> Reply);

    private Link[] ConnectedLinks(VpnZoneTunnel tunnel) => _links.Values.Where(link => link.Contains(tunnel.Id) &&
        !ExplicitlyDenied(link.Peer) && Authorizes(tunnel, link.Identity)).OrderBy(link => link.Peer.Id).ToArray();

    internal async Task<VpnZoneMtuResult> OptimizeMtuAsync(Guid id, long revision)
    {
        if (!_measuring.TryAdd(id, 0)) throw new InvalidDataException("Ya hay una medición de MTU en curso para esta zona.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            var token = deadline.Token;
            if (!_node.WanEnabled || !_tunnels.TryGetValue(id, out var tunnel) || !tunnel.IsActive || tunnel.Settings.Zone.Revision != revision)
                throw new InvalidDataException("Activa la zona y vuelve a abrirla para medir su MTU.");
            int previous = tunnel.Settings.Mtu;
            var paths = ConnectedLinks(tunnel).Select(link => new ProbePath(link, CanUseDatagrams(link),
                link.Connection.LocalEndPoint, link.Connection.RemoteEndPoint)).ToArray();
            if (paths.Length == 0) throw new InvalidDataException("Conecta al menos un dispositivo de la zona antes de medir.");

            int[] limits = await Task.WhenAll(paths.Select(path => VpnZoneMtuSearch.FindAsync(
                (size, cancel) => ProbeAsync(id, path, size, cancel), token))).ConfigureAwait(false);
            int mtu = limits.Min();
            lock (_reconcileGate)
            {
                token.ThrowIfCancellationRequested();
                if (!_node.WanEnabled || !_tunnels.TryGetValue(id, out var current) || !ReferenceEquals(tunnel, current) ||
                    !ConnectedLinks(tunnel).SequenceEqual(paths.Select(path => path.Link)) || paths.Any(path => !PathMatches(path)))
                    throw new InvalidDataException("Las conexiones de la zona han cambiado durante la medición. Prueba de nuevo.");
                _workspace.ApplyMeasuredMtu(id, revision, previous, mtu, tunnel.SetMtu);
            }
            return new(true, mtu, limits.Length, _workspace.GetView());
        }
        catch (OperationCanceledException ex) { throw new InvalidDataException("La medición de MTU se ha interrumpido.", ex); }
        catch (IOException ex) { throw new InvalidDataException($"No se pudo aplicar el MTU de la zona. {ex.Message}", ex); }
        finally { _measuring.TryRemove(id, out _); }
    }

    private static bool PathMatches(ProbePath path) => CanUseDatagrams(path.Link) == path.Datagram &&
        Equals(path.Local, path.Link.Connection.LocalEndPoint) && Equals(path.Remote, path.Link.Connection.RemoteEndPoint);

    private async Task<bool> ProbeAsync(Guid zone, ProbePath path, int size, CancellationToken token)
    {
        if (!_node.WanEnabled || !path.Link.Contains(zone) || !PathMatches(path) || ExplicitlyDenied(path.Link.Peer))
            throw new InvalidDataException("Un dispositivo cambió de conexión durante la medición.");
        Guid nonce = Guid.NewGuid();
        var pending = new PendingProbe(zone, path.Link, path.Datagram, size, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_probes.TryAdd(nonce, pending)) return false;
        try
        {
            if (!SendFrame(path.Link, MakeProbe(zone, ProbeRequest, nonce, size, size), path.Datagram)) return false;
            try { return await pending.Reply.Task.WaitAsync(TimeSpan.FromMilliseconds(600), token).ConfigureAwait(false); }
            catch (TimeoutException) { return false; }
        }
        finally { _probes.TryRemove(nonce, out _); }
    }

    private void ReceiveMtuProbe(VpnZoneTunnel tunnel, Link link, ReadOnlySpan<byte> packet, bool datagram)
    {
        if (packet.Length < ProbeHeader) return;
        byte kind = packet[1];
        Guid nonce = new(packet.Slice(2, 16));
        int size = BinaryPrimitives.ReadUInt16LittleEndian(packet[18..]);
        if (size is < VpnZoneMtuSearch.Minimum or > VpnZoneMtuSearch.Maximum) return;
        if (kind == ProbeRequest)
        {
            if (packet.Length != size || (datagram && !CanUseDatagrams(link)) || !link.ProbeBudget.TryTake()) return;
            bool accepted = size <= tunnel.Settings.Mtu;
            SendFrame(link, MakeProbe(tunnel.Id, accepted ? ProbeAccepted : ProbeTooLarge, nonce, size, accepted ? size : ProbeHeader), datagram);
        }
        else if ((kind == ProbeAccepted && packet.Length == size || kind == ProbeTooLarge && packet.Length == ProbeHeader) &&
            _probes.TryGetValue(nonce, out var pending) && pending.Zone == tunnel.Id && ReferenceEquals(pending.Link, link) &&
            pending.Datagram == datagram && pending.Size == size)
        {
            pending.Reply.TrySetResult(kind == ProbeAccepted);
        }
    }

    private static byte[] MakeProbe(Guid zone, byte kind, Guid nonce, int size, int payloadLength)
    {
        byte[] frame = new byte[ZoneIdLength + payloadLength];
        zone.TryWriteBytes(frame);
        var header = frame.AsSpan(ZoneIdLength);
        header[0] = MtuMarker;
        header[1] = kind;
        nonce.TryWriteBytes(header[2..]);
        BinaryPrimitives.WriteUInt16LittleEndian(header[18..], (ushort)size);
        return frame;
    }

    private sealed class PeerProbeBudget
    {
        private long _window;
        private int _used;
        private readonly object _gate = new();

        public bool TryTake()
        {
            lock (_gate)
            {
                long now = Environment.TickCount64;
                if (now - _window >= 1000) { _window = now; _used = 0; }
                if (_used >= 96) return false;
                _used++;
                return true;
            }
        }
    }
}
