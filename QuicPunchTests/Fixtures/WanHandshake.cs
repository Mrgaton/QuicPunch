using System.Security.Cryptography;
using QuicPunch;
using QuicPunch.Helpers;
using QP = QuicPunch.QuicPunch;

namespace QuicPunchTests.Fixtures;

internal static class WanHandshake
{
    internal static byte[] Request(QP sender, QP recipient, ushort port, Guid attempt,
        IReadOnlyList<CandidateEndpoint>? routes = null, Guid protocol = default)
    {
        byte[] payload = Request(sender, recipient, attempt, sender.OfferRoute(port, routes), routes, protocol, out byte[] secret);
        CryptographicOperations.ZeroMemory(secret);
        return payload;
    }

    internal static byte[] Request(QP sender, QP recipient, Guid attempt, RouteOffer offer,
        IReadOnlyList<CandidateEndpoint>? routes, Guid protocol, out byte[] secret)
    {
        byte[] ciphertext = new byte[1088];
        secret = PqIdentity.Encapsulate(recipient.CertManager.Device.ProbePublicKey, ciphertext);
        return sender.GenerateHandshakePayload(QuicPunchStructures.HandShakeType.Request, offer.Port, protocol, attempt,
            routes, encapsulation: ciphertext, offer: offer);
    }

    /// <summary>Derives the same key both nodes use for the connectivity checks of an accepted route.</summary>
    internal static byte[] RouteKey(QP sender, PeerInfo recipient, Guid attempt, RouteOffer offer, byte[] secret,
        byte[] acceptPayload, out ushort acceptedPort)
    {
        using var r = new BinaryReader(new MemoryStream(acceptPayload));
        // Magic, message type, peer, handshake type.
        r.BaseStream.Position = QP.MagicHeader.Length + 1 + 16 + 1;
        acceptedPort = r.ReadUInt16();
        // Protocol, attempt, timestamp, encapsulation (absent in replies).
        r.BaseStream.Position += 16 + 16 + 8;
        _ = r.ReadBytes(r.ReadUInt16());
        var remote = RouteOffer.Read(r, acceptedPort) ?? throw new InvalidDataException("The reply has no route offer.");
        return Sha3Crypto.Hmac256(secret, sender.AgreeRoute(attempt, offer, remote, recipient).Digest);
    }
}
