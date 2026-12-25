// Códigos de un solo uso por tiempo (RFC 6238) tal como los generan las apps de autenticación.
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace QuicPunch.Helpers;

public static class Totp
{
    public const int Digits = 6;
    public const int PeriodSeconds = 30;
    public const int SecretBytes = 20;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static long Step(DateTime utc) => (long)Math.Floor((utc - DateTime.UnixEpoch).TotalSeconds / PeriodSeconds);

    // SHA-1 es lo que entienden todas las apps de autenticación; aquí actúa como HMAC, no como huella.
    public static string Code(ReadOnlySpan<byte> secret, long step, int digits = Digits)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(secret, counter, hash);
        int offset = hash[^1] & 0x0f;
        int value = BinaryPrimitives.ReadInt32BigEndian(hash.Slice(offset, 4)) & 0x7fffffff;
        int modulus = 1;
        for (int i = 0; i < digits; i++) modulus *= 10;
        return (value % modulus).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>Intervalo del código, admitiendo uno anterior y uno posterior por relojes desajustados.</summary>
    public static long? Match(ReadOnlySpan<byte> secret, string code, DateTime utc)
    {
        if (code.Length != Digits) return null;
        byte[] given = Encoding.ASCII.GetBytes(code);
        long now = Step(utc);
        long? match = null;
        for (long step = now - 1; step <= now + 1; step++)
            if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(Code(secret, step)))) match = step;
        return match;
    }

    public static string ToBase32(ReadOnlySpan<byte> data)
    {
        var text = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (byte value in data)
        {
            buffer = (buffer << 8 | value) & 0xfff;
            bits += 8;
            while (bits >= 5) text.Append(Alphabet[buffer >> (bits -= 5) & 31]);
        }
        if (bits > 0) text.Append(Alphabet[buffer << (5 - bits) & 31]);
        return text.ToString();
    }

    /// <summary>Dirección que leen las apps de autenticación desde el código QR.</summary>
    public static string Uri(ReadOnlySpan<byte> secret, string issuer, string account) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}" +
        $"?secret={ToBase32(secret)}&issuer={System.Uri.EscapeDataString(issuer)}";
}
