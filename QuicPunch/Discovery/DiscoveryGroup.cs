using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using QuicPunch.Helpers;

namespace QuicPunch;

// A room (pool) is 48 bytes derived from its name. Whatever discovery publishes
// for it is sealed with keys derived from them, so relays and neighbours that do
// not know the room read nothing. Sealed box: nonce(12) | AES-256-GCM | tag(16).
// The room is only as private as its name is hard to guess.
internal static class DiscoveryGroup
{
    private const int Nonce = 12, Tag = 16;

    internal static byte[] FromName(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty) throw new ArgumentException("Empty private group.");
        return Sha3Crypto.Hash384([.. "QuicNet/group/v2\0"u8, .. name]);
    }

    internal static byte[] FromRoomName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Pool identifier cannot be null or empty.", nameof(name));
        if (name.Length == 40 && name.All(char.IsAsciiHexDigit))
            throw new ArgumentException("A legacy SHA-1 group needs its original name.", nameof(name));
        return FromName(Encoding.UTF8.GetBytes(name));
    }

    internal static byte[] Require(ReadOnlySpan<byte> id) => id.Length == 48
        ? id.ToArray() : throw new ArgumentException("A v2 group ID must contain 48 bytes.");

    internal static byte[] Parse(ReadOnlySpan<byte> value) => value.Length switch
    {
        20 => throw new ArgumentException("Legacy group digest. Supply the original group name."),
        48 => Require(value),
        _ => FromName(value)
    };

    internal static byte[]? ForAnnouncement(byte[]? value) =>
        value is null or { Length: 0 } ? null : Require(value);

    private static byte[] Key(ReadOnlySpan<byte> purpose, byte[] id) =>
        Sha3Crypto.Hash384([.. purpose, .. Require(id)])[..32];

    // Lets members recognise a LAN offer. It differs in every offer, so it does not name the room.
    internal static Guid OfferTag(byte[] id, Guid offer, ushort port)
    {
        Span<byte> input = stackalloc byte[18];
        offer.TryWriteBytes(input);
        BinaryPrimitives.WriteUInt16BigEndian(input[16..], port);
        return new(Sha3Crypto.Hmac256(Key("QuicNet/room/offer/v1\0"u8, id), input).AsSpan(0, 16));
    }

    internal static byte[] Seal(byte[] id, ReadOnlySpan<byte> data, ReadOnlySpan<byte> context)
    {
        byte[] box = new byte[Nonce + data.Length + Tag];
        RandomNumberGenerator.Fill(box.AsSpan(0, Nonce));
        using var aes = new AesGcm(Key("QuicNet/room/seal/v1\0"u8, id), Tag);
        aes.Encrypt(box.AsSpan(0, Nonce), data, box.AsSpan(Nonce, data.Length), box.AsSpan(Nonce + data.Length), context);
        return box;
    }

    /// <summary>Null when the box is not from this room, was altered or belongs to another context.</summary>
    internal static byte[]? Open(byte[] id, ReadOnlySpan<byte> box, ReadOnlySpan<byte> context)
    {
        if (box.Length < Nonce + Tag) return null;
        byte[] data = new byte[box.Length - Nonce - Tag];
        using var aes = new AesGcm(Key("QuicNet/room/seal/v1\0"u8, id), Tag);
        try { aes.Decrypt(box[..Nonce], box[Nonce..^Tag], box[^Tag..], data, context); }
        catch (AuthenticationTagMismatchException) { return null; }
        return data;
    }

    // Text form for relays: base64(sealed(brotli(text))), no larger than the clear announcement.
    // With a block, the size is hidden too: length(4) | brotli | zeros up to a multiple of it. Pools use it.
    internal static string SealText(byte[] id, string text, string context, int block = 0)
    {
        byte[] clear = Encoding.UTF8.GetBytes(text);
        byte[] packed = new byte[BrotliEncoder.GetMaxCompressedLength(clear.Length)];
        if (!BrotliEncoder.TryCompress(clear, packed, out int length, quality: 5, window: 22))
            throw new InvalidOperationException("Cannot compress the room announcement.");
        if (block > 0)
        {
            byte[] padded = new byte[(4 + length + block - 1) / block * block];
            BinaryPrimitives.WriteInt32BigEndian(padded, length);
            packed.AsSpan(0, length).CopyTo(padded.AsSpan(4));
            (packed, length) = (padded, padded.Length);
        }
        return Convert.ToBase64String(Seal(id, packed.AsSpan(0, length), Encoding.ASCII.GetBytes(context)));
    }

    internal static string? OpenText(byte[] id, string content, string context, int maxBytes, bool padded = false)
    {
        byte[] box = new byte[content.Length];
        if (!Convert.TryFromBase64String(content, box, out int boxLength) ||
            Open(id, box.AsSpan(0, boxLength), Encoding.ASCII.GetBytes(context)) is not { } packed) return null;
        if (padded)
        {
            if (packed.Length < 4) return null;
            int size = BinaryPrimitives.ReadInt32BigEndian(packed);
            if (size < 0 || size > packed.Length - 4) return null;
            packed = packed.AsSpan(4, size).ToArray();
        }
        byte[] clear = new byte[maxBytes]; // Bounds what a member can make us expand.
        return BrotliDecoder.TryDecompress(packed, clear, out int length) ? Encoding.UTF8.GetString(clear, 0, length) : null;
    }
}
