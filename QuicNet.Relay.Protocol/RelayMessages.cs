// Mensajes del canal de control, ya dentro del sellado. Formato binario corto; cualquier dato de más o de menos es un error.
using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace QuicNet.Relay;

public enum RelayReason : byte { Full = 1, Quota = 2, AccessKey = 3, NotFound = 4, Declined = 5, TimedOut = 6, Maintenance = 7, TooMany = 8 }

public abstract record RelayMessage
{
    public const int TagBytes = 16, TicketBytes = 32, MaxTags = 256;

    // Cliente → relé
    public sealed record Open(string AccessKey) : RelayMessage;
    public sealed record Listen(byte[][] Tags) : RelayMessage;
    public sealed record Unlisten(byte[][] Tags) : RelayMessage;
    public sealed record Call(uint Id, byte[] Tag, bool ShareAddress) : RelayMessage;
    public sealed record Accept(uint Id, bool ShareAddress) : RelayMessage;
    public sealed record Decline(uint Id) : RelayMessage;
    public sealed record Ping : RelayMessage;

    // Relé → cliente
    public sealed record Welcome(long UnixTime, IPAddress Observed, uint CircuitKbps, ushort MaxListening) : RelayMessage;
    public sealed record Rejected(RelayReason Reason) : RelayMessage;
    public sealed record Ring(uint Id, byte[] Tag) : RelayMessage;
    public sealed record Circuit(uint Id, bool Incoming, byte[] Ticket, IPAddress? Peer) : RelayMessage;
    public sealed record Refused(uint Id, bool Incoming, RelayReason Reason) : RelayMessage;
    public sealed record Pong : RelayMessage;
    public sealed record Draining(ushort Seconds) : RelayMessage;

    public byte[] Encode()
    {
        var writer = new Writer();
        switch (this)
        {
            case Open m: writer.Byte(1).Text(m.AccessKey); break;
            case Listen m: writer.Byte(2).Tags(m.Tags); break;
            case Unlisten m: writer.Byte(3).Tags(m.Tags); break;
            case Call m: writer.Byte(4).UInt(m.Id).Fixed(m.Tag, TagBytes).Bool(m.ShareAddress); break;
            case Accept m: writer.Byte(5).UInt(m.Id).Bool(m.ShareAddress); break;
            case Decline m: writer.Byte(6).UInt(m.Id); break;
            case Ping: writer.Byte(7); break;
            case Welcome m: writer.Byte(20).Long(m.UnixTime).Address(m.Observed).UInt(m.CircuitKbps).UShort(m.MaxListening); break;
            case Rejected m: writer.Byte(21).Byte((byte)m.Reason); break;
            case Ring m: writer.Byte(22).UInt(m.Id).Fixed(m.Tag, TagBytes); break;
            case Circuit m: writer.Byte(23).UInt(m.Id).Bool(m.Incoming).Fixed(m.Ticket, TicketBytes).Address(m.Peer); break;
            case Refused m: writer.Byte(24).UInt(m.Id).Bool(m.Incoming).Byte((byte)m.Reason); break;
            case Pong: writer.Byte(25); break;
            case Draining m: writer.Byte(26).UShort(m.Seconds); break;
        }
        return writer.ToArray();
    }

    /// <summary>Lanza <see cref="InvalidDataException"/> ante cualquier mensaje desconocido o mal formado.</summary>
    public static RelayMessage Decode(ReadOnlySpan<byte> data)
    {
        var reader = new Reader(data);
        RelayMessage message = reader.Byte() switch
        {
            1 => new Open(reader.Text()),
            2 => new Listen(reader.Tags()),
            3 => new Unlisten(reader.Tags()),
            4 => new Call(reader.UInt(), reader.Fixed(TagBytes), reader.Bool()),
            5 => new Accept(reader.UInt(), reader.Bool()),
            6 => new Decline(reader.UInt()),
            7 => new Ping(),
            20 => new Welcome(reader.Long(), reader.Address() ?? throw new InvalidDataException("Missing address."), reader.UInt(), reader.UShort()),
            21 => new Rejected((RelayReason)reader.Byte()),
            22 => new Ring(reader.UInt(), reader.Fixed(TagBytes)),
            23 => new Circuit(reader.UInt(), reader.Bool(), reader.Fixed(TicketBytes), reader.Address()),
            24 => new Refused(reader.UInt(), reader.Bool(), (RelayReason)reader.Byte()),
            25 => new Pong(),
            26 => new Draining(reader.UShort()),
            var kind => throw new InvalidDataException($"Unknown relay message {kind}.")
        };
        reader.End();
        return message;
    }

    private sealed class Writer
    {
        private readonly MemoryStream _data = new();
        internal byte[] ToArray() => _data.ToArray();
        internal Writer Byte(byte value) { _data.WriteByte(value); return this; }
        internal Writer Bool(bool value) => Byte(value ? (byte)1 : (byte)0);
        internal Writer UShort(ushort value) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, value); _data.Write(b); return this; }
        internal Writer UInt(uint value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, value); _data.Write(b); return this; }
        internal Writer Long(long value) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, value); _data.Write(b); return this; }
        internal Writer Fixed(byte[] value, int length)
        {
            if (value.Length != length) throw new InvalidDataException($"Expected {length} bytes.");
            _data.Write(value);
            return this;
        }
        internal Writer Text(string value)
        {
            byte[] text = Encoding.UTF8.GetBytes(value);
            if (text.Length > 128) throw new InvalidDataException("The access key is longer than 128 bytes.");
            Byte((byte)text.Length)._data.Write(text);
            return this;
        }
        internal Writer Tags(byte[][] tags)
        {
            if (tags.Length is 0 or > MaxTags) throw new InvalidDataException("Invalid number of tags.");
            UShort((ushort)tags.Length);
            foreach (byte[] tag in tags) Fixed(tag, TagBytes);
            return this;
        }
        internal Writer Address(IPAddress? address)
        {
            byte[] bytes = address == null ? [] : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes();
            Byte((byte)bytes.Length)._data.Write(bytes);
            return this;
        }
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _rest = data;
        private ReadOnlySpan<byte> Take(int length)
        {
            if (length > _rest.Length) throw new InvalidDataException("Truncated relay message.");
            var taken = _rest[..length];
            _rest = _rest[length..];
            return taken;
        }
        internal readonly void End() { if (!_rest.IsEmpty) throw new InvalidDataException("Unexpected data after a relay message."); }
        internal byte Byte() => Take(1)[0];
        internal bool Bool() => Byte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException("Invalid flag.") };
        internal ushort UShort() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        internal uint UInt() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        internal long Long() => BinaryPrimitives.ReadInt64BigEndian(Take(8));
        internal byte[] Fixed(int length) => Take(length).ToArray();
        internal string Text()
        {
            int length = Byte();
            return length <= 128 ? Encoding.UTF8.GetString(Take(length)) : throw new InvalidDataException("Invalid text.");
        }
        internal byte[][] Tags()
        {
            int count = UShort();
            if (count is 0 or > MaxTags) throw new InvalidDataException("Invalid number of tags.");
            var tags = new byte[count][];
            for (int i = 0; i < count; i++) tags[i] = Fixed(TagBytes);
            return tags;
        }
        internal IPAddress? Address() => Byte() switch
        {
            0 => null,
            4 => new IPAddress(Take(4)),
            16 => new IPAddress(Take(16)),
            _ => throw new InvalidDataException("Invalid address.")
        };
    }
}

public static class RelayTags
{
    /// <summary>
    /// Etiqueta con la que dos contactos se encuentran en un relé. Solo la calculan quienes comparten el secreto, y cambia
    /// con el relé, el día y a quién se llama: para el relé es un número al azar.
    /// </summary>
    public static byte[] Derive(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> relayId, ReadOnlySpan<byte> calleeId, DateOnly day)
    {
        if (secret.Length < 16) throw new ArgumentException("The meeting secret is too short.", nameof(secret));
        Span<byte> date = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(date, day.DayNumber);
        return System.Security.Cryptography.HMACSHA256.HashData(secret,
            [.. "QuicNet/relay/tag/1\0"u8, .. date, (byte)relayId.Length, .. relayId, .. calleeId])[..RelayMessage.TagBytes];
    }
}
