using QuicPunch.Helpers;

namespace QuicPunch;

internal static class DiscoveryGroup
{
    internal static byte[] FromName(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty) throw new ArgumentException("Empty private group.");
        return Sha3Crypto.Hash384([.. "QuicNet/group/v2\0"u8, .. name]);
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
}
