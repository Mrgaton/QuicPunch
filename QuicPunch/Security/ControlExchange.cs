using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace QuicPunch;

// A small offer is suitable for multicast and port probing. A receiver must
// demonstrate return reachability before a signed record leaves the cache.
// No fragment is trusted individually. The inner receiver verifies ML-DSA.
internal sealed class ControlExchange
{
    private const int Header = 44, Chunk = 1024, Maximum = 16384, Capacity = 128;
    private const byte Offer = 1, Fetch = 2, Challenge = 3, Confirm = 4, Data = 5;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Outbound> _published = new();
    private readonly Dictionary<(IPEndPoint, Guid), Incoming> _incoming = new();
    private readonly Dictionary<(IPEndPoint, Guid), Cookie> _issued = new();
    private sealed record Outbound(byte[] Payload, long Until);
    private sealed record Cookie(Guid Value, long Until);
    private sealed class Incoming(bool lan, long until)
    {
        internal readonly bool Lan = lan;
        internal readonly long Until = until;
        internal Guid ReturnCookie;
        internal byte[]? Payload;
        internal int Mask;
    }

    private static byte[] Frame(byte kind, Guid id, Guid cookie = default, ushort port = 0)
    {
        byte[] frame = new byte[Header];
        "QNX2"u8.CopyTo(frame);
        frame[4] = kind;
        id.TryWriteBytes(frame.AsSpan(5));
        cookie.TryWriteBytes(frame.AsSpan(21));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(37),port);
        return frame;
    }

    private static void Expire<TKey,T>(Dictionary<TKey,T> items, Func<T,long> until, long now) where TKey : notnull
    {
        foreach (var item in items)
            if (until(item.Value) <= now) items.Remove(item.Key);
    }

    internal byte[] Publish(byte[] record, ushort lanPort = 0)
    {
        if (record.Length <= Chunk) return record;
        if (record.Length > Maximum) throw new InvalidDataException("Control record too large.");
        var id = Guid.NewGuid();
        lock (_gate)
        {
            long now = Environment.TickCount64;
            Expire(_published,x=>x.Until,now);
            if (_published.Count >= Capacity) _published.Remove(_published.Keys.First());
            _published.Add(id,new(record.ToArray(),now+10000));
        }
        return Frame(Offer,id,port:lanPort);
    }

    internal static bool IsFrame(ReadOnlySpan<byte> packet) => packet.StartsWith("QNX2"u8);

    internal async Task<(byte[]? Record, bool Lan)> ProcessAsync(UdpClient socket, ReadOnlyMemory<byte> packet,
        IPEndPoint source, bool lan, Func<IPEndPoint,IPEndPoint> translate, CancellationToken token)
    {
        if (packet.Length < Header || packet.Length > Header+Chunk || !IsFrame(packet.Span)) return default;
        byte kind = packet.Span[4];
        if ((lan && kind != Offer) || (kind != Data && packet.Length != Header)) return default;
        Guid id = new(packet.Span.Slice(5,16)), cookie = new(packet.Span.Slice(21,16));
        if (id == Guid.Empty) return default;
        if (lan)
        {
            ushort port = BinaryPrimitives.ReadUInt16BigEndian(packet.Span[37..]);
            if (port == 0) return default;
            source = new(source.Address,port);
        }
        var key = (source,id);
        byte[]? response = null, payload = null;
        lock (_gate)
        {
            long now = Environment.TickCount64;
            Expire(_issued,x=>x.Until,now);
            Expire(_incoming,x=>x.Until,now);
            switch (kind)
            {
                case Offer:
                    if (_incoming.Count >= Capacity || _incoming.ContainsKey(key) ||
                        _incoming.Keys.Count(x => x.Item1.Address.Equals(source.Address)) >= 16) return default;
                    _incoming.Add(key,new(lan,now+5000));
                    response = Frame(Fetch,id);
                    break;
                case Fetch:
                    if (!_published.TryGetValue(id,out var available) || available.Until <= now || _issued.Count >= Capacity)
                        return default;
                    var challenge = Guid.NewGuid();
                    _issued[key] = new(challenge,now+5000);
                    response = Frame(Challenge,id,challenge);
                    break;
                case Challenge:
                    if (cookie == Guid.Empty || !_incoming.TryGetValue(key,out var request)) return default;
                    request.ReturnCookie = cookie;
                    response = Frame(Confirm,id,cookie);
                    break;
                case Confirm:
                    if (!_issued.TryGetValue(key,out var issued) || cookie != issued.Value ||
                        !_published.TryGetValue(id,out var item) || item.Until <= now) return default;
                    _issued.Remove(key);
                    payload = item.Payload;
                    break;
                case Data:
                    if (cookie == Guid.Empty || !_incoming.TryGetValue(key,out var rx) || rx.ReturnCookie != cookie) return default;
                    int total = BinaryPrimitives.ReadUInt16BigEndian(packet.Span[39..]);
                    int index = packet.Span[41], offset = index*Chunk;
                    if (total is <= Chunk or > Maximum || offset >= total ||
                        packet.Length != Header + Math.Min(Chunk,total-offset) || (rx.Mask & (1<<index)) != 0) return default;
                    rx.Payload ??= new byte[total];
                    if (rx.Payload.Length != total) return default;
                    packet.Span[Header..].CopyTo(rx.Payload.AsSpan(offset));
                    rx.Mask |= 1<<index;
                    if (rx.Mask != (1<<((total+Chunk-1)/Chunk))-1) return default;
                    _incoming.Remove(key);
                    return (rx.Payload,rx.Lan);
                default: return default;
            }
        }
        var destination = translate(source);
        if (response != null) await socket.SendAsync(response,destination,token).ConfigureAwait(false);
        if (payload != null)
        {
            for (int offset=0;offset<payload.Length;offset+=Chunk)
            {
                var part = Frame(Data,id,cookie);
                int length = Math.Min(Chunk,payload.Length-offset);
                Array.Resize(ref part,Header+length);
                BinaryPrimitives.WriteUInt16BigEndian(part.AsSpan(39),(ushort)payload.Length);
                part[41] = (byte)(offset/Chunk);
                payload.AsSpan(offset,length).CopyTo(part.AsSpan(Header));
                await socket.SendAsync(part,destination,token).ConfigureAwait(false);
            }
        }
        return default;
    }
}
