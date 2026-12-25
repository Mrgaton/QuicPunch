// Topes por origen. Cuenta por dirección y también por red (/24 en IPv4; /64 y /48 en IPv6), porque cambiar de dirección
// dentro de la propia red es gratis. Vive solo en memoria: nada de esto se escribe ni se muestra.
using System.Net;
using System.Net.Sockets;

namespace QuicNet.Relay;

internal sealed class AddressLimiter(int concurrent, int perMinute = int.MaxValue, int tracked = 65536)
{
    private const int NetworkFactor = 4;
    private sealed class Entry { internal int Active; internal double Tokens; internal long Updated; }
    private readonly Dictionary<UInt128, Entry> _entries = [];
    private readonly object _gate = new();
    private long _swept = long.MinValue / 2;

    internal int Tracked { get { lock (_gate) return _entries.Count; } }

    internal static (UInt128 Single, UInt128 Network) Keys(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        address.TryWriteBytes(bytes, out _);
        UInt128 value = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes);
        // El byte bajo distingue los cuatro tipos de clave: ninguno lo usa para la dirección.
        return address.AddressFamily == AddressFamily.InterNetwork
            ? (value | 1, value >> 104 << 104 | 2)
            : (value >> 64 << 64 | 3, value >> 80 << 80 | 4);
    }

    internal bool TryTake(IPAddress address) => TryTake(address, Environment.TickCount64);

    internal bool TryTake(IPAddress address, long now)
    {
        var (single, network) = Keys(address);
        lock (_gate)
        {
            if (_entries.Count >= tracked && now - _swept > 1000) Sweep(now);
            if (_entries.Count >= tracked && !_entries.ContainsKey(single)) return false;
            Entry one = Find(single, perMinute, now), all = Find(network, (double)perMinute * NetworkFactor, now);
            if (one.Active >= concurrent || all.Active >= (long)concurrent * NetworkFactor || one.Tokens < 1 || all.Tokens < 1) return false;
            one.Active++; all.Active++; one.Tokens--; all.Tokens--;
            return true;
        }
    }

    internal void Release(IPAddress address)
    {
        var (single, network) = Keys(address);
        lock (_gate)
        {
            if (_entries.TryGetValue(single, out var one)) one.Active--;
            if (_entries.TryGetValue(network, out var all)) all.Active--;
        }
    }

    private Entry Find(UInt128 key, double rate, long now)
    {
        if (!_entries.TryGetValue(key, out var entry)) _entries.Add(key, entry = new() { Tokens = rate, Updated = now });
        entry.Tokens = Math.Min(rate, entry.Tokens + (now - entry.Updated) * rate / 60_000);
        entry.Updated = now;
        return entry;
    }

    // Una entrada sin uso durante un minuto ya ha recuperado todo su cupo: olvidarla no regala nada.
    private void Sweep(long now)
    {
        _swept = now;
        foreach (var (key, entry) in _entries)
            if (entry.Active <= 0 && now - entry.Updated > 60_000) _entries.Remove(key);
    }
}
