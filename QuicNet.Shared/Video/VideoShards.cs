// Splits one video unit into data shards plus parity, so losing one or two of them needs no retransmission.
// Parity is RAID-6 style: P is the XOR of the data and Q weights each shard by a power of two in GF(256).
using System.Buffers.Binary;

namespace QuicNet.Video;

internal static class VideoShards
{
    public const int MaximumData = 8;
    public const int MaximumParity = 2;
    /// <summary>[index 1B][data 1B][parity 1B][reserved 1B][unit length 4B]</summary>
    public const int HeaderSize = 8;
    // A shard smaller than a packet would share its fate with its neighbours.
    private const int UsefulShardBytes = 1100;

    public static int DataShards(int unitBytes) =>
        Math.Clamp((unitBytes + UsefulShardBytes - 1) / UsefulShardBytes, 1, MaximumData);

    public static byte[][] Encode(ReadOnlySpan<byte> unit, int parity)
    {
        if (unit.IsEmpty || parity is < 1 or > MaximumParity) throw new ArgumentOutOfRangeException(nameof(parity));
        int data = DataShards(unit.Length), size = ShardSize(unit.Length, data);
        var shards = new byte[data + parity][];
        for (int i = 0; i < shards.Length; i++)
        {
            var shard = shards[i] = new byte[HeaderSize + size];
            shard[0] = (byte)i; shard[1] = (byte)data; shard[2] = (byte)parity;
            BinaryPrimitives.WriteInt32BigEndian(shard.AsSpan(4), unit.Length);
            if (i >= data) continue;
            // The last data shard may be shorter; the rest of it stays zero.
            int offset = i * size;
            if (offset < unit.Length) unit[offset..Math.Min(offset + size, unit.Length)].CopyTo(shard.AsSpan(HeaderSize));
        }
        for (int i = 0; i < data; i++)
        {
            AddScaled(shards[data].AsSpan(HeaderSize), shards[i].AsSpan(HeaderSize), 1);
            if (parity > 1) AddScaled(shards[data + 1].AsSpan(HeaderSize), shards[i].AsSpan(HeaderSize), Power(i));
        }
        return shards;
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> shard, int maximumUnit, out int index, out int data, out int parity, out int unitLength)
    {
        index = data = parity = unitLength = 0;
        if (shard.Length <= HeaderSize) return false;
        index = shard[0]; data = shard[1]; parity = shard[2];
        unitLength = BinaryPrimitives.ReadInt32BigEndian(shard[4..]);
        return data is >= 1 and <= MaximumData && parity is >= 1 and <= MaximumParity && index < data + parity &&
            unitLength >= 1 && unitLength <= maximumUnit && shard.Length - HeaderSize == ShardSize(unitLength, data);
    }

    /// <param name="shards">Data shards followed by parity, with headers; null where one is missing.</param>
    public static byte[] Decode(byte[]?[] shards, int data, int unitLength)
    {
        int size = ShardSize(unitLength, data), first = -1, second = -1;
        for (int i = 0; i < data; i++)
            if (shards[i] == null)
            {
                if (first < 0) first = i;
                else if (second < 0) second = i;
                else throw new InvalidDataException("Too many missing video shards.");
            }
        byte[]? p = shards[data], q = shards.Length > data + 1 ? shards[data + 1] : null;
        var rebuilt = new byte[data][];
        if (first >= 0)
        {
            if (second >= 0 ? p == null || q == null : p == null && q == null)
                throw new InvalidDataException("Too many missing video shards.");
            // What the parity contains once every shard that did arrive is removed from it.
            byte[] sum = new byte[size], weighted = new byte[size];
            if (p != null) Remaining(p, sum, _ => 1);
            if (q != null) Remaining(q, weighted, Power);
            if (second < 0)
            {
                if (p != null) rebuilt[first] = sum;
                else AddScaled(rebuilt[first] = new byte[size], weighted, Inverse(Power(first)));
            }
            else
            {
                // sum = x + y; weighted = gx·x + gy·y
                byte inverse = Inverse((byte)(Power(first) ^ Power(second)));
                var x = rebuilt[first] = new byte[size];
                AddScaled(x, weighted, inverse);
                AddScaled(x, sum, Multiply(inverse, Power(second)));
                AddScaled(sum, x, 1);
                rebuilt[second] = sum;
            }
        }
        var unit = new byte[unitLength];
        for (int i = 0; i < data; i++)
        {
            int offset = i * size;
            if (offset >= unitLength) break;
            var source = rebuilt[i] ?? shards[i].AsSpan(HeaderSize);
            source[..Math.Min(size, unitLength - offset)].CopyTo(unit.AsSpan(offset));
        }
        return unit;

        void Remaining(byte[] from, byte[] into, Func<int, byte> weight)
        {
            from.AsSpan(HeaderSize).CopyTo(into);
            for (int i = 0; i < data; i++)
                if (shards[i] is { } known) AddScaled(into, known.AsSpan(HeaderSize), weight(i));
        }
    }

    private static int ShardSize(int unitLength, int data) => (unitLength + data - 1) / data;

    private static void AddScaled(Span<byte> target, ReadOnlySpan<byte> source, byte factor)
    {
        if (factor == 1)
        {
            int i = 0;
            for (; i <= target.Length - sizeof(ulong); i += sizeof(ulong))
                BinaryPrimitives.WriteUInt64LittleEndian(target[i..],
                    BinaryPrimitives.ReadUInt64LittleEndian(target[i..]) ^ BinaryPrimitives.ReadUInt64LittleEndian(source[i..]));
            for (; i < target.Length; i++) target[i] ^= source[i];
            return;
        }
        Span<byte> products = stackalloc byte[256];
        for (int value = 1; value < 256; value++) products[value] = Multiply((byte)value, factor);
        for (int i = 0; i < target.Length; i++) target[i] ^= products[source[i]];
    }

    private static byte Power(int exponent)
    {
        byte value = 1;
        while (exponent-- > 0) value = Multiply(value, 2);
        return value;
    }

    private static byte Inverse(byte value)
    {
        byte result = 1;
        for (int i = 0; i < 254; i++) result = Multiply(result, value);
        return result;
    }

    private static byte Multiply(byte a, byte b)
    {
        int result = 0, factor = a;
        for (int bits = b; bits != 0; bits >>= 1, factor = (factor & 0x80) != 0 ? factor << 1 ^ 0x11D : factor << 1)
            if ((bits & 1) != 0) result ^= factor;
        return (byte)result;
    }
}

/// <summary>Collects the shards of each unit. Every reader keeps its own shard alive until the unit is complete.</summary>
internal sealed class VideoShardAssembler
{
    private const int RememberedUnits = 64;
    private readonly Dictionary<(uint Epoch, uint Sequence), Pending> _pending = new();
    private readonly Queue<(uint, uint)> _finishedOrder = new();
    private readonly HashSet<(uint, uint)> _finished = new();

    private sealed class Pending(int data, int parity, int unitLength)
    {
        public readonly int Data = data, Parity = parity, UnitLength = unitLength;
        public readonly byte[]?[] Shards = new byte[data + parity][];
        public readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Received, Readers;
    }

    /// <returns>The unit for the reader that completes it; null for every other shard.</returns>
    public async Task<(byte[] Unit, bool Rebuilt)?> AddAsync(uint epoch, uint sequence, byte[] shard, int maximumUnit, CancellationToken ct)
    {
        if (!VideoShards.TryReadHeader(shard, maximumUnit, out int index, out int data, out int parity, out int length))
            throw new InvalidDataException("Invalid video shard.");
        var key = (epoch, sequence);
        Pending pending;
        bool completes;
        lock (_pending)
        {
            if (_finished.Contains(key)) return null;
            if (!_pending.TryGetValue(key, out pending!)) _pending[key] = pending = new(data, parity, length);
            if (pending.Data != data || pending.Parity != parity || pending.UnitLength != length)
                throw new InvalidDataException("Video shards do not match.");
            if (pending.Shards[index] != null) return null;
            pending.Shards[index] = shard;
            completes = ++pending.Received == data;
            if (completes)
            {
                _pending.Remove(key);
                _finished.Add(key); _finishedOrder.Enqueue(key);
                if (_finishedOrder.Count > RememberedUnits) _finished.Remove(_finishedOrder.Dequeue());
            }
            else ++pending.Readers;
        }
        if (completes)
        {
            bool rebuilt = pending.Shards.Take(data).Any(s => s == null);
            try { return (VideoShards.Decode(pending.Shards, data, length), rebuilt); }
            finally { pending.Completed.TrySetResult(); }
        }
        try { await pending.Completed.Task.WaitAsync(ct).ConfigureAwait(false); return null; }
        finally
        {
            lock (_pending)
                if (--pending.Readers == 0 && _pending.TryGetValue(key, out var current) && ReferenceEquals(current, pending)) _pending.Remove(key);
        }
    }
}
