using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace QuicPunch;

// A small offer is suitable for multicast and port probing. A receiver must
// demonstrate return reachability before a signed record leaves the cache.
// No fragment is trusted individually. The inner receiver verifies ML-DSA.
//
// UDP sources can be forged, so an offer reserves nothing that another source could be denied:
// Fetch carries a token derived from the sender's address, the Challenge echoes it, and only that
// echo creates a reassembly entry. The sender side keeps no per-challenge state either.
// Peers that predate the echo use a small separate pool.
//
// Repeating a record repeats the same offer. While it is incomplete the receiver asks again, and its Confirm
// lists the fragments it already has, so one lost datagram does not cost the other five. Once complete, a repeated
// offer is answered from memory. Peers that do not know the list send every fragment.
//
// In a room, the LAN beacon is a RoomOffer: the same frame with a member tag in the cookie field,
// and the record sealed for the room. Other nodes drop it without answering.
internal sealed class ControlExchange
{
    private const int Header = 44, Echo = 16, Chunk = 1024, Maximum = 16384, Capacity = 128;
    private const int OfferCapacity = 512, IncomingCapacity = 256, LegacyCapacity = 32, PerAddress = 16, CompletedCapacity = 64;
    private const int MissingAttempts = 3, FirstMissingDelay = 120;
    private const long LifetimeMilliseconds = 10000;
    private const long EpochMilliseconds = 10000;
    private const byte Offer = 1, Fetch = 2, Challenge = 3, Confirm = 4, Data = 5, RoomOffer = 6;
    private readonly object _gate = new();
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<Guid, Outbound> _published = new();
    private readonly Dictionary<(IPEndPoint, Guid), Offered> _offers = new();
    private readonly Dictionary<(IPEndPoint, Guid), Incoming> _incoming = new();
    private readonly Dictionary<(IPEndPoint, Guid, Guid), long> _served = new();
    private readonly Dictionary<(IPEndPoint, Guid), Completed> _completed = new();
    private sealed record Outbound(byte[] Payload, byte[] Hash, long Until);
    private sealed record Completed(byte[] Payload, bool Lan, long Until);
    private sealed class Offered(bool lan, long until, long askedAt)
    {
        internal readonly bool Lan = lan;
        internal readonly long Until = until;
        internal long AskedAt = askedAt;
    }
    private sealed class Incoming(bool lan, bool legacy, long until)
    {
        internal readonly bool Lan = lan;
        internal readonly bool Legacy = legacy;
        internal readonly long Until = until;
        internal Guid ReturnCookie, PreviousCookie;
        internal bool Recovering;
        internal byte[]? Payload;
        internal int Mask;
    }

    /// <summary>48-byte room. LAN beacons are then only exchanged with its members.</summary>
    internal byte[]? Room { get; set; }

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

    // A full table drops its oldest entry instead of refusing the newest one.
    private static void MakeRoom<TKey,T>(Dictionary<TKey,T> items, int capacity, Func<T,long> until,
        Func<KeyValuePair<TKey,T>,bool>? counted = null) where TKey : notnull
    {
        var candidates = counted == null ? items : items.Where(counted);
        if (candidates.Count() >= capacity) items.Remove(candidates.MinBy(item => until(item.Value)).Key);
    }

    // Half nonce, half MAC: stateless to check, yet every challenge is different.
    private Guid Token(byte purpose, IPEndPoint source, Guid id, long epoch, ReadOnlySpan<byte> nonce = default)
    {
        Span<byte> input = stackalloc byte[1 + 16 + 2 + 16 + 8 + 8];
        input.Clear();
        input[0] = purpose;
        source.Address.TryWriteBytes(input[1..17], out _);
        BinaryPrimitives.WriteUInt16BigEndian(input[17..], (ushort)source.Port);
        id.TryWriteBytes(input[19..]);
        BinaryPrimitives.WriteInt64BigEndian(input[35..], epoch);
        if (nonce.IsEmpty) RandomNumberGenerator.Fill(input[43..]);
        else nonce.CopyTo(input[43..]);
        Span<byte> token = stackalloc byte[32];
        HMACSHA256.HashData(_secret, input, token);
        token[..8].CopyTo(token[8..]);
        input[43..].CopyTo(token);
        return new(token[..16]);
    }

    private bool Issued(Guid token, byte purpose, IPEndPoint source, Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        token.TryWriteBytes(bytes);
        long epoch = Environment.TickCount64 / EpochMilliseconds;
        return token == Token(purpose, source, id, epoch, bytes[..8]) || token == Token(purpose, source, id, epoch - 1, bytes[..8]);
    }

    // Purposes: 1 and 2 are the receiver token (unicast and LAN offer), 3 the sender challenge.
    private static byte ReceiverPurpose(bool lan) => lan ? (byte)2 : (byte)1;
    private const byte SenderPurpose = 3;

    internal byte[] Publish(byte[] record, ushort lanPort = 0)
    {
        byte[]? room = lanPort != 0 ? Room : null; // Only the beacon announces a port.
        if (room == null && record.Length <= Chunk) return record;
        if (room != null) record = DiscoveryGroup.Seal(room, record, "lan"u8);
        if (record.Length > Maximum) throw new InvalidDataException("Control record too large.");
        byte[] hash = SHA256.HashData(record);
        var id = Guid.NewGuid();
        lock (_gate)
        {
            long now = Environment.TickCount64;
            Expire(_published,x=>x.Until,now);
            var same = room == null ? _published.FirstOrDefault(x=>x.Value.Hash.AsSpan().SequenceEqual(hash)) : default;
            if (same.Value != null) _published[id = same.Key] = same.Value with { Until = now+LifetimeMilliseconds };
            else
            {
                MakeRoom(_published, Capacity, x=>x.Until);
                _published.Add(id,new(record.ToArray(),hash,now+LifetimeMilliseconds));
            }
        }
        return room == null ? Frame(Offer,id,port:lanPort) : Frame(RoomOffer,id,DiscoveryGroup.OfferTag(room,id,lanPort),lanPort);
    }

    internal static bool IsFrame(ReadOnlySpan<byte> packet) => packet.StartsWith("QNX2"u8);

    // Verified: the source echoed a token sent to its address, so it really receives there.
    internal async Task<(byte[]? Record, bool Lan, bool Verified)> ProcessAsync(UdpClient socket, ReadOnlyMemory<byte> packet,
        IPEndPoint source, bool lan, Func<IPEndPoint,IPEndPoint> translate, CancellationToken token)
    {
        if (packet.Length < Header || packet.Length > Header+Chunk || !IsFrame(packet.Span)) return default;
        byte kind = packet.Span[4];
        byte[]? room = Room;
        bool echoes = kind == Challenge && packet.Length == Header + Echo;
        if ((lan && kind != (room == null ? Offer : RoomOffer)) || (kind != Data && !echoes && packet.Length != Header)) return default;
        Guid id = new(packet.Span.Slice(5,16)), cookie = new(packet.Span.Slice(21,16));
        if (id == Guid.Empty) return default;
        if (lan)
        {
            ushort port = BinaryPrimitives.ReadUInt16BigEndian(packet.Span[37..]);
            if (port == 0 || (room != null && cookie != DiscoveryGroup.OfferTag(room,id,port))) return default;
            source = new(source.Address,port);
        }
        var key = (source,id);
        byte[]? response = null, payload = null;
        int received = 0;
        Incoming? recovering = null;
        lock (_gate)
        {
            long now = Environment.TickCount64;
            Expire(_served,x=>x,now);
            Expire(_offers,x=>x.Until,now);
            Expire(_incoming,x=>x.Until,now);
            Expire(_completed,x=>x.Until,now);
            switch (kind)
            {
                case Offer:
                case RoomOffer when lan:
                    if (_completed.TryGetValue(key,out var complete) && complete.Lan == lan) return (complete.Payload,lan,true);
                    if (_incoming.ContainsKey(key)) return default; // Already asking for what is missing.
                    if (_offers.TryGetValue(key,out var repeated))
                    {
                        // The first question or its answer was lost. Never ask more often than the offers arrive.
                        if (now-repeated.AskedAt < FirstMissingDelay) return default;
                        repeated.AskedAt = now;
                    }
                    else
                    {
                        MakeRoom(_offers, OfferCapacity, x=>x.Until);
                        _offers.Add(key,new(lan,now+5000,now));
                    }
                    response = Frame(Fetch,id,Token(ReceiverPurpose(lan),source,id,now/EpochMilliseconds));
                    break;
                case Fetch:
                    if (!_published.TryGetValue(id,out var available) || available.Until <= now) return default;
                    response = Frame(Challenge,id,Token(SenderPurpose,source,id,now/EpochMilliseconds));
                    if (cookie != Guid.Empty)
                    {
                        Array.Resize(ref response, Header + Echo);
                        cookie.TryWriteBytes(response.AsSpan(Header));
                    }
                    break;
                case Challenge:
                    if (cookie == Guid.Empty || _completed.ContainsKey(key)) return default;
                    bool fromLan = false;
                    if (echoes)
                    {
                        Guid echoed = new(packet.Span.Slice(Header,Echo));
                        fromLan = Issued(echoed,ReceiverPurpose(true),source,id);
                        if (!fromLan && !Issued(echoed,ReceiverPurpose(false),source,id)) return default;
                    }
                    if (!_incoming.TryGetValue(key,out var request))
                    {
                        if (echoes)
                        {
                            MakeRoom(_incoming, PerAddress, x=>x.Until, x=>x.Key.Item1.Address.Equals(source.Address));
                            MakeRoom(_incoming, IncomingCapacity, x=>x.Until, x=>!x.Value.Legacy);
                            request = new(fromLan,legacy:false,now+5000);
                        }
                        else
                        {
                            if (!_offers.TryGetValue(key,out var offered)) return default;
                            MakeRoom(_incoming, LegacyCapacity, x=>x.Until, x=>x.Value.Legacy);
                            request = new(offered.Lan,legacy:true,now+5000);
                        }
                        _incoming.Add(key,request);
                        _offers.Remove(key);
                    }
                    // A blind, unechoed challenge never replaces the cookie of a verified exchange.
                    else if (!echoes && !request.Legacy) return default;
                    // Fragments of the previous answer may still be on their way.
                    request.PreviousCookie = request.ReturnCookie;
                    request.ReturnCookie = cookie;
                    response = Frame(Confirm,id,cookie);
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(39),(ushort)request.Mask);
                    if (echoes && !request.Recovering) { request.Recovering = true; recovering = request; }
                    break;
                case Confirm:
                    if (!Issued(cookie,SenderPurpose,source,id) || !_published.TryGetValue(id,out var item) ||
                        item.Until <= now || _served.ContainsKey((source,id,cookie))) return default;
                    MakeRoom(_served, OfferCapacity, x=>x);
                    _served.Add((source,id,cookie),now+2*EpochMilliseconds);
                    payload = item.Payload;
                    received = BinaryPrimitives.ReadUInt16BigEndian(packet.Span[39..]);
                    break;
                case Data:
                    if (cookie == Guid.Empty || !_incoming.TryGetValue(key,out var rx) ||
                        (rx.ReturnCookie != cookie && rx.PreviousCookie != cookie)) return default;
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
                    // In a room every LAN exchange started from a RoomOffer, so its record is sealed.
                    var record = rx.Lan && room != null ? DiscoveryGroup.Open(room,rx.Payload,"lan"u8) : rx.Payload;
                    if (record == null) return default;
                    if (!rx.Legacy)
                    {
                        MakeRoom(_completed, CompletedCapacity, x=>x.Until);
                        _completed[key] = new(record,rx.Lan,now+LifetimeMilliseconds);
                    }
                    return (record,rx.Lan,!rx.Legacy);
                default: return default;
            }
        }
        var destination = translate(source);
        if (response != null) await socket.SendAsync(response,destination,token).ConfigureAwait(false);
        if (recovering != null) _ = AskForMissingAsync(socket,key,recovering,destination,token);
        if (payload != null)
        {
            for (int offset=0;offset<payload.Length;offset+=Chunk)
            {
                if ((received & 1<<(offset/Chunk)) != 0) continue;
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

    // The source has already proven that it receives here, so asking again cannot be aimed at anybody else.
    private async Task AskForMissingAsync(UdpClient socket, (IPEndPoint Source, Guid Id) key, Incoming request, IPEndPoint destination, CancellationToken token)
    {
        try
        {
            for (int attempt = 0; attempt < MissingAttempts; attempt++)
            {
                await Task.Delay(FirstMissingDelay << attempt,token).ConfigureAwait(false);
                byte[] question;
                lock (_gate)
                {
                    long now = Environment.TickCount64;
                    if (!_incoming.TryGetValue(key,out var current) || !ReferenceEquals(current,request) || request.Until <= now) return;
                    question = Frame(Fetch,key.Id,Token(ReceiverPurpose(request.Lan),key.Source,key.Id,now/EpochMilliseconds));
                }
                await socket.SendAsync(question,destination,token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (SocketException ex) { QuicPunchLog.Recovered("Missing control fragments not requested",ex); }
    }
}
