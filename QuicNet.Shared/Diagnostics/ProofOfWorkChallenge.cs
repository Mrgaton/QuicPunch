using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace QuicNet.Diagnostics;

internal readonly record struct ProofOfWorkChallenge(string Value, int Difficulty)
{
    internal static bool TryRead(string? value, string digest, out ProofOfWorkChallenge challenge)
    {
        challenge = default;
        if (value is not { Length: <= 182 }) return false;

        string[] fields = value.Split('.');
        if (fields.Length != 6 || fields[0] != "v1" ||
            fields[1] is not { Length: >= 1 and <= 12 } || !fields[1].All(char.IsAsciiDigit) ||
            fields[2] is not { Length: >= 1 and <= 2 } ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int bits) || bits is < 1 or > 22 ||
            fields[3].Length != 32 || !fields[3].All(char.IsAsciiHexDigitLower) ||
            fields[4] != digest || fields[5].Length != 64 || !fields[5].All(char.IsAsciiHexDigitLower)) return false;

        challenge = new(value, bits);
        return true;
    }

    internal ulong Solve(CancellationToken token)
    {
        Span<byte> input = stackalloc byte[Value.Length + 1 + 20];
        int start = Encoding.ASCII.GetBytes(Value, input);
        input[start++] = (byte)':';
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        for (ulong solution = 0; ; solution++)
        {
            if ((solution & 1023) == 0) token.ThrowIfCancellationRequested();
            Utf8Formatter.TryFormat(solution, input[start..], out int length);
            SHA256.HashData(input[..(start + length)], digest);
            if ((BinaryPrimitives.ReadUInt32BigEndian(digest) >> (32 - Difficulty)) == 0)
                return solution;
        }
    }
}
