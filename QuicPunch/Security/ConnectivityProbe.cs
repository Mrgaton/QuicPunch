using System.Buffers.Binary;
using System.Security.Cryptography;

namespace QuicPunch.Security;

internal sealed class ProbeKey(byte[] bytes) : IDisposable
{
    internal byte[] Bytes => bytes;
    public void Dispose() => CryptographicOperations.ZeroMemory(bytes);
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
    internal static Guid NewChallenge(byte[] secret, bool? masks = null)
    {
        Span<byte> challenge = stackalloc byte[16];
        RandomNumberGenerator.Fill(challenge);
        if (masks ?? MsQuicBridgeTransport.MaskSupported) MaskTag(secret,challenge[..8]).CopyTo(challenge[8..]);
        return new Guid(challenge);
    }
    internal static bool AnnouncesMask(Guid challenge, byte[] secret)
    {
        Span<byte> bytes = stackalloc byte[16];
        challenge.TryWriteBytes(bytes);
        return CryptographicOperations.FixedTimeEquals(bytes[8..],MaskTag(secret,bytes[..8]));
    }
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
