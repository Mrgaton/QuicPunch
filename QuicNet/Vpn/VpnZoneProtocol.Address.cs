using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace QuicNet.Vpn;

internal sealed partial class VpnZoneProtocol
{
    private const byte AddressMarker = 0x22;
    private const byte AddressRequest = 1, AddressGranted = 2, AddressDenied = 3;
    private const int AddressMessageSize = 22;
    private sealed record PendingAddress(Guid Zone, Link Link, uint Address, TaskCompletionSource<bool> Reply);
    private readonly ConcurrentDictionary<Guid, byte> _addressRequests = new();
    private readonly ConcurrentDictionary<Guid, PendingAddress> _addressReplies = new();

    internal async Task<VpnZoneCommandResult> RequestAddressAsync(Guid id, long revision, string address)
    {
        if (!_node.WanEnabled || !_tunnels.TryGetValue(id, out var tunnel) || !tunnel.IsActive || tunnel.Settings.Zone.Revision != revision)
            throw new InvalidDataException("Activa la zona y vuelve a abrirla para solicitar una IP.");
        var zone = tunnel.Settings.Zone;
        if (!zone.AllowAddressRequests || VpnZone.SameIdentity(zone.Owner, _workspace.LocalIdentity))
            throw new InvalidDataException("Esta zona no admite solicitudes de IP.");
        var member = zone.Members.Single(item => VpnZone.SameIdentity(item.Identity, _workspace.LocalIdentity));
        zone.SetMember(member.Identity, member.Name, address);
        uint requested = Ipv4Prefix.Address(address);
        var owner = ConnectedLinks(tunnel).SingleOrDefault(link => VpnZone.SameIdentity(link.Identity, zone.Owner))
            ?? throw new InvalidDataException("El propietario debe estar conectado para confirmar la IP.");
        var pending = new PendingAddress(id, owner, requested, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_addressRequests.TryAdd(id, 0)) throw new InvalidDataException("Ya hay una solicitud de IP en curso.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            Guid nonce = Guid.NewGuid();
            if (!_addressReplies.TryAdd(nonce, pending)) throw new InvalidDataException("Vuelve a intentar la solicitud de IP.");
            try
            {
                if (!SendFrame(owner, EncodeAddress(id, AddressRequest, nonce, requested), datagram: false) ||
                    !await pending.Reply.Task.WaitAsync(deadline.Token).ConfigureAwait(false))
                    throw new InvalidDataException("El propietario no pudo reservar esa IP. Comprueba que esté libre.");

                string canonical = Ipv4Prefix.Format(requested);
                while (!_workspace.Snapshot().Any(item => item.Zone.Id == id && item.Zone.Members.Any(entry =>
                    VpnZone.SameIdentity(entry.Identity, member.Identity) && entry.Reserved && entry.Address == canonical)))
                    await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                return new(true, id, _workspace.GetView());
            }
            finally { _addressReplies.TryRemove(nonce, out _); }
        }
        catch (OperationCanceledException ex) { throw new InvalidDataException("La solicitud de IP no se pudo confirmar a tiempo.", ex); }
        finally { _addressRequests.TryRemove(id, out _); }
    }

    private void ReceiveAddressMessage(VpnZoneTunnel tunnel, Link link, ReadOnlySpan<byte> message)
    {
        if (message.Length != AddressMessageSize) return;
        var nonce = new Guid(message.Slice(2, 16));
        uint address = BinaryPrimitives.ReadUInt32BigEndian(message[18..]);
        if (message[1] == AddressRequest)
        {
            long now = Environment.TickCount64;
            long previous = Interlocked.Read(ref link.LastAddressRequest);
            bool allowed = (previous == 0 || now - previous >= 2000) && Interlocked.CompareExchange(ref link.LastAddressRequest, now, previous) == previous;
            if (allowed)
            {
                try { _workspace.ReserveRequestedAddress(tunnel.Id, link.Identity, Ipv4Prefix.Format(address)); }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { allowed = false; }
            }
            SendFrame(link, EncodeAddress(tunnel.Id, allowed ? AddressGranted : AddressDenied, nonce, address), datagram: false);
        }
        else if (message[1] is AddressGranted or AddressDenied && _addressReplies.TryGetValue(nonce, out var pending) &&
            ReferenceEquals(pending.Link, link) && pending.Zone == tunnel.Id && pending.Address == address)
            pending.Reply.TrySetResult(message[1] == AddressGranted);
    }

    private static byte[] EncodeAddress(Guid id, byte kind, Guid nonce, uint address)
    {
        var frame = new byte[ZoneIdLength + AddressMessageSize];
        id.TryWriteBytes(frame);
        var data = frame.AsSpan(ZoneIdLength);
        data[0] = AddressMarker;
        data[1] = kind;
        nonce.TryWriteBytes(data[2..]);
        BinaryPrimitives.WriteUInt32BigEndian(data[18..], address);
        return frame;
    }
}
