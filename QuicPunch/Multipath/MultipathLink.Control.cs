// Mensajes propios entre los dos extremos: prueban cada camino, miden su tiempo y anuncian las direcciones.
// Van cifrados con una clave de este intento y miden siempre lo mismo; lo que no se descifra es un paquete de QUIC.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using QuicPunch.Helpers;

namespace QuicPunch.Multipath;

internal sealed partial class MultipathLink
{
    internal const int ControlSize = 331; // Uncommon among QUIC packets: trying to open one of those costs time.
    private const int NonceSize = 12, TagSize = 16, BodySize = ControlSize - NonceSize - TagSize;
    private const int MaxCandidates = 14, CandidateSize = 19;
    private readonly object _sealGate = new(), _openGate = new();
    private long _sequence;
    private ulong _peerCandidateSequence, _peerActiveSequence;
    private int _announcedVersion = 1, _confirmedVersion;

    private readonly record struct Candidate(IPEndPoint EndPoint, bool Metered);
    private sealed record ControlMessage(ulong Sequence, ulong Challenge, ulong Echo, bool Metered, bool Active, bool Shares, int Network, Candidate[] Candidates, PathReport? Report = null);

    private byte[] Seal(ulong challenge, ulong echo, Uplink uplink, bool active, Candidate[] candidates)
    {
        Span<byte> body = stackalloc byte[BodySize];
        body.Clear();
        body[0] = 1;
        body[1] = (byte)((uplink.Metered ? 1 : 0) | (active ? 2 : 0) | (CanShare(uplink) ? 4 : 0) | uplink.Number << 4);
        BinaryPrimitives.WriteUInt64BigEndian(body[2..], (ulong)Interlocked.Increment(ref _sequence));
        BinaryPrimitives.WriteUInt64BigEndian(body[10..], challenge);
        BinaryPrimitives.WriteUInt64BigEndian(body[18..], echo);
        body[26] = (byte)Math.Min(candidates.Length, MaxCandidates);
        for (int i = 0; i < body[26]; i++)
        {
            var entry = body.Slice(27 + i * CandidateSize, CandidateSize);
            candidates[i].EndPoint.Address.TryWriteBytes(entry[1..], out int length);
            entry[0] = (byte)(length | (candidates[i].Metered ? 0x80 : 0));
            BinaryPrimitives.WriteUInt16BigEndian(entry[17..], (ushort)candidates[i].EndPoint.Port);
        }
        return Seal(body);
    }

    private bool CanShare(Uplink uplink) => !uplink.Metered || _host.AggregateMobileData?.Invoke() == true;

    private byte[] SealReport(PathReport report)
    {
        Span<byte> body = stackalloc byte[BodySize];
        body.Clear();
        body[0] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(body[2..], report.Highest);
        BinaryPrimitives.WriteUInt32BigEndian(body[6..], report.Count);
        BinaryPrimitives.WriteUInt64BigEndian(body[10..], report.Bytes);
        BinaryPrimitives.WriteUInt64BigEndian(body[18..], report.Clock);
        BinaryPrimitives.WriteUInt32BigEndian(body[26..], report.Delay);
        return Seal(body);
    }

    private byte[] Seal(ReadOnlySpan<byte> body)
    {
        byte[] packet = new byte[ControlSize];
        RandomNumberGenerator.Fill(packet.AsSpan(0, NonceSize));
        lock (_sealGate) _seal.Encrypt(packet.AsSpan(0, NonceSize), body, packet.AsSpan(NonceSize, BodySize), packet.AsSpan(NonceSize + BodySize));
        return packet;
    }

    private bool TryOpen(ReadOnlySpan<byte> packet, out ControlMessage message)
    {
        message = null!;
        Span<byte> body = stackalloc byte[BodySize];
        try
        {
            lock (_openGate) _open.Decrypt(packet[..NonceSize], packet.Slice(NonceSize, BodySize), packet[(NonceSize + BodySize)..], body);
        }
        catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException) { return false; }
        if (body[0] == 2)
        {
            message = new ControlMessage(0, 0, 0, false, false, false, 0, [], new PathReport(BinaryPrimitives.ReadUInt32BigEndian(body[2..]),
                BinaryPrimitives.ReadUInt32BigEndian(body[6..]), BinaryPrimitives.ReadUInt64BigEndian(body[10..]),
                BinaryPrimitives.ReadUInt64BigEndian(body[18..]), BinaryPrimitives.ReadUInt32BigEndian(body[26..])));
            return true;
        }
        if (body[0] != 1 || body[26] > MaxCandidates) return false;
        var candidates = new List<Candidate>(body[26]);
        for (int i = 0; i < body[26]; i++)
        {
            var entry = body.Slice(27 + i * CandidateSize, CandidateSize);
            int length = entry[0] & 0x7f;
            if (length is not (4 or 16)) return false;
            var endpoint = EndpointAddressCodec.Normalize(new IPEndPoint(new IPAddress(entry.Slice(1, length)), BinaryPrimitives.ReadUInt16BigEndian(entry[17..])));
            if (CanProbe(endpoint)) candidates.Add(new Candidate(endpoint, (entry[0] & 0x80) != 0));
        }
        message = new ControlMessage(BinaryPrimitives.ReadUInt64BigEndian(body[2..]), BinaryPrimitives.ReadUInt64BigEndian(body[10..]),
            BinaryPrimitives.ReadUInt64BigEndian(body[18..]), (body[1] & 1) != 0, (body[1] & 2) != 0, (body[1] & 4) != 0, body[1] >> 4, [.. candidates]);
        return true;
    }

    // The peer chooses these addresses: never this device, nor a group of devices. Loopback only between two nodes that already use it.
    private bool CanProbe(IPEndPoint endpoint) => endpoint.Port > 0 && !endpoint.Address.IsIPv6Multicast && !endpoint.Address.IsIPv6LinkLocal &&
        (IPAddress.IsLoopback(endpoint.Address) ? IPAddress.IsLoopback(_uplinks[0].FirstRemote) : Utilities.IsValidPeerAddress(endpoint.Address)) &&
        !(endpoint.Address.AddressFamily == AddressFamily.InterNetwork && endpoint.Address.GetAddressBytes()[0] is 0 or >= 224);

    private void OnControl(Uplink uplink, NetworkPath? path, IPEndPoint remote, ControlMessage message)
    {
        if (message.Report is { } report)
        {
            if (path is not { Accepted: true }) return;
            path.LastReceived = Environment.TickCount64;
            if (path == Volatile.Read(ref _active)) Volatile.Write(ref _awaitingSince, 0);
            OnReport(path, report);
            return;
        }
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || uplink.Closed) return;
            long now = Environment.TickCount64;
            // An authenticated message from an unknown address: the NAT of the peer changed its port, or it is another network.
            // It is not used until it answers a challenge of its own.
            path ??= AddPath(uplink, remote, verified: false);
            if (path == null) return;
            path.LastReceived = now;
            path.Shares = CanShare(uplink);
            // One that arrives late must not bring back a permission that was withdrawn.
            if (message.Sequence > path.DescribedBy)
                (path.DescribedBy, path.RemoteMetered, path.RemoteShares, path.RemoteNetwork) = (message.Sequence, message.Metered, message.Shares, message.Network);
            if (path == _active) Volatile.Write(ref _awaitingSince, 0);
            if (message.Echo != 0 && path.TakeChallenge(message.Echo, out double rtt, out int version))
            {
                path.Answered(rtt, now);
                _confirmedVersion = Math.Max(_confirmedVersion, version);
                if (!path.Usable) BecomeUsable(path, now);
            }
            if (message.Sequence > _peerCandidateSequence)
            {
                _peerCandidateSequence = message.Sequence;
                LearnCandidates(message.Candidates, now);
            }
            if (message.Challenge != 0)
            {
                // The answer carries a question only while this side does not know the path, so it never becomes a loop.
                bool ask = !path.Usable && now - path.LastPing >= 50;
                SendControl(path, now, message.Challenge, ask);
            }
            if (message.Active && message.Sequence > _peerActiveSequence && path.Usable)
            {
                _peerActiveSequence = message.Sequence;
                FollowPeer(path, now);
            }
            if (_sleeping) Wake();
        }
    }

    /// <summary>The owner allowed or stopped large transfers over mobile data. The peer must know it now, since it also sends.</summary>
    internal void SharingChanged()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || !_activated) return;
            long now = Environment.TickCount64;
            foreach (var path in _paths) path.Shares = CanShare(path.Uplink);
            if (_pool.Any(path => !path.Shares)) Volatile.Write(ref _pool, [.. _pool.Where(path => path.Shares)]);
            foreach (var path in _paths) if (path.Usable) Ping(path, now); // Without an answer it is asked again.
            if (_sleeping) Wake();
        }
    }

    private void Ping(NetworkPath path, long now) => SendControl(path, now, 0, true);

    private void SendControl(NetworkPath path, long now, ulong echo, bool ask)
    {
        ulong challenge = 0;
        if (ask)
        {
            challenge = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) | 1;
            path.Asked(challenge, _announcedVersion, now);
        }
        TrySend(path, Seal(challenge, echo, path.Uplink, path == _active, _candidates), now);
    }
}
