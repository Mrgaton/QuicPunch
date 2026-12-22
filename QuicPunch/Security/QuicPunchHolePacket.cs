namespace QuicPunch.Security;

// The old standalone password proof is intentionally absent from the library.
// Only a fresh authenticated negotiation can provide this per-attempt key.
internal static class QuicPunchHolePacket
{
    internal static ReadOnlySpan<byte> Magic => "QCP3"u8;
    internal const int HeaderSize = 4+16+16+16+32+32+8;
    internal const int PacketSize = HeaderSize+32;
}
