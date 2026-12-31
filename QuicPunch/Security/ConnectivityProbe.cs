using System.Buffers.Binary;
using System.Security.Cryptography;

namespace QuicPunch.Security;

internal sealed class ProbeKey(byte[] bytes) : IDisposable
{
    internal byte[] Bytes => bytes;
    public void Dispose() => CryptographicOperations.ZeroMemory(bytes);
}

/// <summary>Whether a device can use several paths at once, and whether it gains anything from it.</summary>
internal enum PathSupport : byte { None, Supported, Wanted }

/// <summary>What each side can do, exchanged inside the probes.</summary>
internal sealed class ProbeCapabilities(PathSupport paths)
{
    internal PathSupport Paths => paths;
    internal volatile bool PeerMasks;
    internal volatile PathSupport PeerPaths;
    internal bool UsesPaths => paths != PathSupport.None && PeerPaths != PathSupport.None && (paths == PathSupport.Wanted || PeerPaths == PathSupport.Wanted);
    internal void Read(Guid challenge, byte[] secret)
    {
        if (ConnectivityProbe.AnnouncesMask(challenge,secret)) PeerMasks = true;
        if (ConnectivityProbe.AnnouncedPaths(challenge,secret) is var announced and not PathSupport.None) PeerPaths = announced;
    }
}

// Only the signed negotiation carries the ML-KEM ciphertext. Each probe
// authenticates the connection, both root pins, lifetime and return challenge.
// A valid probe permits a TLS attempt only.
internal static class ConnectivityProbe
{
    private const int Body = QuicPunchHolePacket.HeaderSize;
    internal const int PacketSize = QuicPunchHolePacket.PacketSize;
    // A challenge is random. When this device can mask QUIC, its second half is derived from the first one with the
    // secret of the attempt: the peer recognises it, and versions that do not know it still see a random number.
    private static readonly byte[] MaskLabel = "QuicNet/mask/1"u8.ToArray();
    // The support for several paths goes the same way, in the second half of that first number.
    private static readonly byte[] PathsLabel = "QuicNet/paths/1"u8.ToArray();
    internal static Guid NewChallenge(byte[] secret, bool? masks = null, PathSupport paths = PathSupport.None)
    {
        Span<byte> challenge = stackalloc byte[16];
        RandomNumberGenerator.Fill(challenge);
        if (paths != PathSupport.None) PathsTag(secret,challenge[..4],paths).CopyTo(challenge[4..]);
        if (masks ?? MsQuicBridgeTransport.MaskSupported) MaskTag(secret,challenge[..8]).CopyTo(challenge[8..]);
        return new Guid(challenge);
    }
    internal static bool AnnouncesMask(Guid challenge, byte[] secret)
    {
        Span<byte> bytes = stackalloc byte[16];
        challenge.TryWriteBytes(bytes);
        return CryptographicOperations.FixedTimeEquals(bytes[8..],MaskTag(secret,bytes[..8]));
    }
    internal static PathSupport AnnouncedPaths(Guid challenge, byte[] secret)
    {
        Span<byte> bytes = stackalloc byte[16];
        challenge.TryWriteBytes(bytes);
        foreach (var support in (ReadOnlySpan<PathSupport>)[PathSupport.Supported, PathSupport.Wanted])
            if (CryptographicOperations.FixedTimeEquals(bytes[4..8],PathsTag(secret,bytes[..4],support))) return support;
        return PathSupport.None;
    }
    private static ReadOnlySpan<byte> PathsTag(byte[] secret, ReadOnlySpan<byte> random, PathSupport support) =>
        Helpers.Sha3Crypto.Hmac256(secret,[.. PathsLabel, (byte)support, .. random]).AsSpan(0,4);
    private static ReadOnlySpan<byte> MaskTag(byte[] secret, ReadOnlySpan<byte> random) =>
        Helpers.Sha3Crypto.Hmac256(secret,[.. MaskLabel, .. random]).AsSpan(0,8);
    internal static byte[] MaskKey(byte[] secret) => Helpers.Sha3Crypto.Hmac256(secret,"QuicNet/quic-mask/1"u8);

    internal static byte[] Create(Guid connectionId, Guid challenge, Guid echo,
        PeerInfo sender, PeerInfo recipient, byte[]? secret, long? timestamp = null)
    {
        if (connectionId == Guid.Empty || challenge == Guid.Empty || secret is not { Length: >= 32 } ||
            sender.CertHash.Length != 32 || recipient.CertHash.Length != 32)
            throw new CryptographicException("Missing authenticated negotiation.");
        byte[] record = new byte[PacketSize];
        QuicPunchHolePacket.Magic.CopyTo(record);
        connectionId.TryWriteBytes(record.AsSpan(4));
        challenge.TryWriteBytes(record.AsSpan(20));
        echo.TryWriteBytes(record.AsSpan(36));
        sender.CertHash.CopyTo(record,52);
        recipient.CertHash.CopyTo(record,84);
        BinaryPrimitives.WriteInt64BigEndian(record.AsSpan(116),timestamp ?? Helpers.PreciseTime.GetCorrectTime().Ticks);
        Helpers.Sha3Crypto.Hmac256(secret,record.AsSpan(0,Body)).CopyTo(record,Body);
        return record;
    }

    internal static bool TryVerify(ReadOnlySpan<byte> packet, Guid connectionId,
        PeerInfo recipient, PeerInfo sender, byte[]? secret, out Guid challenge, out Guid echo)
    {
        challenge = echo = Guid.Empty;
        if (secret is not { Length: >= 32 } || connectionId == Guid.Empty || packet.Length != PacketSize ||
            !packet.StartsWith(QuicPunchHolePacket.Magic) || new Guid(packet.Slice(4,16)) != connectionId ||
            !packet.Slice(52,32).SequenceEqual(sender.CertHash) || !packet.Slice(84,32).SequenceEqual(recipient.CertHash) ||
            !Helpers.PreciseTime.IsTimestampFresh(BinaryPrimitives.ReadInt64BigEndian(packet[116..]), Helpers.PreciseTime.GetCorrectTime().Ticks, sender.ClockSkewTicks) ||
            !CryptographicOperations.FixedTimeEquals(packet[Body..],Helpers.Sha3Crypto.Hmac256(secret,packet[..Body])))
            return false;
        challenge = new Guid(packet.Slice(20,16));
        echo = new Guid(packet.Slice(36,16));
        return challenge != Guid.Empty;
    }
}
