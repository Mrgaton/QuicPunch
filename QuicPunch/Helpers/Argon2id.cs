using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace QuicPunch.Helpers;

/// <summary>
/// Argon2id with one lane (RFC 9106) and the BLAKE2b it needs (RFC 7693). .NET does not include them. It only protects
/// the password of an exported identity, so it runs once per backup. The tests check it against the RFC vectors.
/// </summary>
internal static class Argon2id
{
    private const int BlockWords = 128, SyncPoints = 4;

    internal static byte[] Derive(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int length, int memoryKiB, int passes,
        int lanes = 1, ReadOnlySpan<byte> secret = default, ReadOnlySpan<byte> associated = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(passes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(lanes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(memoryKiB, 8 * lanes);
        var start = new Blake2b(64);
        foreach (int value in new[] { lanes, length, memoryKiB, passes, 0x13, 2 }) start.Append(value);
        start.AppendWithLength(password);
        start.AppendWithLength(salt);
        start.AppendWithLength(secret);
        start.AppendWithLength(associated);
        Span<byte> seed = stackalloc byte[72];
        start.Finish(seed[..64]);

        int segment = memoryKiB / (SyncPoints * lanes), columns = segment * SyncPoints;
        ulong[] memory = GC.AllocateUninitializedArray<ulong>(columns * lanes * BlockWords, pinned: true);
        Span<byte> bytes = stackalloc byte[BlockWords * 8];
        try
        {
            for (int lane = 0; lane < lanes; lane++)
                for (int column = 0; column < 2; column++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(seed[64..], column);
                    BinaryPrimitives.WriteInt32LittleEndian(seed[68..], lane);
                    LongHash(seed, bytes);
                    var block = memory.AsSpan((lane * columns + column) * BlockWords, BlockWords);
                    for (int i = 0; i < BlockWords; i++) block[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(i * 8)..]);
                }
            for (int pass = 0; pass < passes; pass++)
                for (int slice = 0; slice < SyncPoints; slice++)
                    for (int lane = 0; lane < lanes; lane++)
                        Fill(memory, pass, slice, lane, lanes, segment, columns, passes);
            Span<ulong> last = stackalloc ulong[BlockWords];
            last.Clear();
            for (int lane = 0; lane < lanes; lane++)
            {
                var block = memory.AsSpan((lane * columns + columns - 1) * BlockWords, BlockWords);
                for (int i = 0; i < BlockWords; i++) last[i] ^= block[i];
            }
            for (int i = 0; i < BlockWords; i++) BinaryPrimitives.WriteUInt64LittleEndian(bytes[(i * 8)..], last[i]);
            byte[] result = new byte[length];
            LongHash(bytes, result);
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(last));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(memory.AsSpan()));
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    private static void Fill(ulong[] memory, int pass, int slice, int lane, int lanes, int segment, int columns, int passes)
    {
        // The first half of the first pass does not depend on the password: it leaves no trace of it in memory accesses.
        bool independent = pass == 0 && slice < SyncPoints / 2;
        Span<ulong> input = stackalloc ulong[BlockWords], addresses = stackalloc ulong[BlockWords], zero = stackalloc ulong[BlockWords];
        input.Clear(); addresses.Clear(); zero.Clear();
        if (independent)
        {
            input[0] = (ulong)pass; input[1] = (ulong)lane; input[2] = (ulong)slice;
            input[3] = (ulong)(columns * lanes); input[4] = (ulong)passes; input[5] = 2;
        }
        for (int index = pass == 0 && slice == 0 ? 2 : 0; index < segment; index++)
        {
            if (independent && (index % BlockWords == 0 || index == 2 && slice == 0))
            {
                input[6] = (ulong)(index / BlockWords + 1);
                Compress(zero, input, addresses, mix: false);
                Compress(zero, addresses, addresses, mix: false);
            }
            int column = slice * segment + index;
            int previous = column == 0 ? columns - 1 : column - 1;
            ulong random = independent ? addresses[index % BlockWords] : memory[(lane * columns + previous) * BlockWords];
            int referenceLane = pass == 0 && slice == 0 ? lane : (int)((random >> 32) % (ulong)lanes);
            bool same = referenceLane == lane;
            int area = pass == 0
                ? slice * segment + (same ? index - 1 : index == 0 ? -1 : 0)
                : columns - segment + (same ? index - 1 : index == 0 ? -1 : 0);
            ulong x = (uint)random;
            x = x * x >> 32;
            long relative = area - 1 - (long)((ulong)area * x >> 32);
            int first = pass == 0 || slice == SyncPoints - 1 ? 0 : (slice + 1) * segment;
            int reference = (int)((first + relative) % columns);
            Compress(memory.AsSpan((lane * columns + previous) * BlockWords, BlockWords),
                memory.AsSpan((referenceLane * columns + reference) * BlockWords, BlockWords),
                memory.AsSpan((lane * columns + column) * BlockWords, BlockWords), mix: pass > 0);
        }
    }

    private static void Compress(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right, Span<ulong> output, bool mix)
    {
        Span<ulong> r = stackalloc ulong[BlockWords], z = stackalloc ulong[BlockWords];
        for (int i = 0; i < BlockWords; i++) r[i] = left[i] ^ right[i];
        r.CopyTo(z);
        for (int row = 0; row < 8; row++) Permute(z, row * 16, 1, 2);
        for (int column = 0; column < 8; column++) Permute(z, column * 2, 1, 16);
        if (mix) for (int i = 0; i < BlockWords; i++) output[i] ^= r[i] ^ z[i];
        else for (int i = 0; i < BlockWords; i++) output[i] = r[i] ^ z[i];
    }

    // Sixteen words, taken in pairs: "pair" is the distance between one pair and the next.
    private static void Permute(Span<ulong> v, int origin, int within, int pair)
    {
        int At(int i) => origin + i / 2 * pair + i % 2 * within;
        for (int i = 0; i < 4; i++) Mix(ref v[At(i)], ref v[At(4 + i)], ref v[At(8 + i)], ref v[At(12 + i)]);
        for (int i = 0; i < 4; i++) Mix(ref v[At(i)], ref v[At(4 + (i + 1) % 4)], ref v[At(8 + (i + 2) % 4)], ref v[At(12 + (i + 3) % 4)]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mix(ref ulong a, ref ulong b, ref ulong c, ref ulong d)
    {
        a += b + 2 * (ulong)(uint)a * (uint)b; d = BitOperations.RotateRight(d ^ a, 32);
        c += d + 2 * (ulong)(uint)c * (uint)d; b = BitOperations.RotateRight(b ^ c, 24);
        a += b + 2 * (ulong)(uint)a * (uint)b; d = BitOperations.RotateRight(d ^ a, 16);
        c += d + 2 * (ulong)(uint)c * (uint)d; b = BitOperations.RotateRight(b ^ c, 63);
    }

    private static void LongHash(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int length = output.Length;
        var hash = new Blake2b(Math.Min(length, 64));
        hash.Append(length);
        hash.Append(input);
        if (length <= 64) { hash.Finish(output); return; }
        Span<byte> part = stackalloc byte[64];
        hash.Finish(part);
        part[..32].CopyTo(output);
        output = output[32..];
        while (output.Length > 64)
        {
            hash = new Blake2b(64); hash.Append(part); hash.Finish(part);
            part[..32].CopyTo(output);
            output = output[32..];
        }
        hash = new Blake2b(output.Length); hash.Append(part); hash.Finish(output);
        CryptographicOperations.ZeroMemory(part);
    }

    internal sealed class Blake2b
    {
        private static readonly ulong[] Iv =
        [
            0x6a09e667f3bcc908, 0xbb67ae8584caa73b, 0x3c6ef372fe94f82b, 0xa54ff53a5f1d36f1,
            0x510e527fade682d1, 0x9b05688c2b3e6c1f, 0x1f83d9abfb41bd6b, 0x5be0cd19137e2179
        ];
        private static readonly byte[] Sigma =
        [
            0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15, 14,10,4,8,9,15,13,6,1,12,0,2,11,7,5,3,
            11,8,12,0,5,2,15,13,10,14,3,6,7,1,9,4, 7,9,3,1,13,12,11,14,2,6,5,10,4,0,15,8,
            9,0,5,7,2,4,10,15,14,1,11,12,6,8,3,13, 2,12,6,10,0,11,8,3,4,13,7,5,15,14,1,9,
            12,5,1,15,14,13,4,10,0,7,6,3,9,2,8,11, 13,11,7,14,12,1,3,9,5,0,15,4,8,6,2,10,
            6,15,14,9,11,3,0,8,12,2,13,7,1,4,10,5, 10,2,8,4,7,6,1,5,15,11,9,14,3,12,13,0
        ];
        private readonly ulong[] _state = (ulong[])Iv.Clone();
        private readonly byte[] _buffer = new byte[128];
        private readonly int _length;
        private int _used;
        private ulong _total;

        internal Blake2b(int length) { _length = length; _state[0] ^= 0x01010000UL ^ (uint)length; }

        internal void Append(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            Append(bytes);
        }
        internal void AppendWithLength(ReadOnlySpan<byte> data) { Append(data.Length); Append(data); }
        internal void Append(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                if (_used == 128) { _total += 128; Block(false); _used = 0; } // The last block waits: it is marked as final.
                int count = Math.Min(128 - _used, data.Length);
                data[..count].CopyTo(_buffer.AsSpan(_used));
                _used += count;
                data = data[count..];
            }
        }
        internal void Finish(Span<byte> output)
        {
            _total += (ulong)_used;
            _buffer.AsSpan(_used).Clear();
            Block(true);
            Span<byte> full = stackalloc byte[64];
            for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt64LittleEndian(full[(i * 8)..], _state[i]);
            full[.._length].CopyTo(output);
            CryptographicOperations.ZeroMemory(_buffer);
            Array.Clear(_state);
        }

        private void Block(bool last)
        {
            Span<ulong> m = stackalloc ulong[16], v = stackalloc ulong[16];
            for (int i = 0; i < 16; i++) m[i] = BinaryPrimitives.ReadUInt64LittleEndian(_buffer.AsSpan(i * 8));
            _state.CopyTo(v);
            Iv.CopyTo(v[8..]);
            v[12] ^= _total;
            if (last) v[14] = ~v[14];
            for (int round = 0; round < 12; round++)
            {
                var s = Sigma.AsSpan(round % 10 * 16, 16);
                for (int i = 0; i < 4; i++) G(ref v[i], ref v[4 + i], ref v[8 + i], ref v[12 + i], m[s[2 * i]], m[s[2 * i + 1]]);
                for (int i = 0; i < 4; i++) G(ref v[i], ref v[4 + (i + 1) % 4], ref v[8 + (i + 2) % 4], ref v[12 + (i + 3) % 4], m[s[8 + 2 * i]], m[s[9 + 2 * i]]);
            }
            for (int i = 0; i < 8; i++) _state[i] ^= v[i] ^ v[8 + i];
        }

        private static void G(ref ulong a, ref ulong b, ref ulong c, ref ulong d, ulong x, ulong y)
        {
            a += b + x; d = BitOperations.RotateRight(d ^ a, 32);
            c += d; b = BitOperations.RotateRight(b ^ c, 24);
            a += b + y; d = BitOperations.RotateRight(d ^ a, 16);
            c += d; b = BitOperations.RotateRight(b ^ c, 63);
        }
    }
}
