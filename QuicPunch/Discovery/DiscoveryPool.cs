// Un pool de descubrimiento: el secreto que comparten sus miembros, la red a la que pertenece (WAN o Tor, nunca
// las dos), las claves que cambian cada día y el código de invitación. No interviene en las sesiones ni en la confianza.
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using QuicPunch.Helpers;

namespace QuicPunch.Discovery;

public sealed class DiscoveryPool
{
    public const string InvitationPrefix = "qp://pool/";
    public const int MaxNameLength = 40;
    private const int SecretBytes = 32, ChecksumBytes = 4, MaxNameBytes = 160;
    private const byte InvitationVersion = 1;
    internal static readonly TimeSpan Period = TimeSpan.FromDays(1);
    private readonly byte[] _secret;

    /// <summary>Identificador para la API local. Sale del secreto: no se publica ni se escribe en los registros.</summary>
    public Guid Id { get; }
    /// <summary>Nombre local. Solo sale del equipo dentro de una invitación.</summary>
    public string Name { get; }
    public bool Tor { get; }
    internal ReadOnlySpan<byte> Secret => _secret;

    internal DiscoveryPool(string name, bool tor, ReadOnlySpan<byte> secret)
    {
        if (secret.Length != SecretBytes) throw new ArgumentException("El secreto de un pool ocupa 32 bytes.", nameof(secret));
        Name = NormalizeName(name);
        Tor = tor;
        _secret = secret.ToArray();
        Id = new Guid(Derive("QuicNet/pool/id/v1"u8, []).AsSpan(0, 16));
    }

    /// <summary>El secreto es siempre aleatorio: un nombre elegido por una persona se puede adivinar.</summary>
    public static DiscoveryPool Create(string name, bool tor) => new(name, tor, RandomNumberGenerator.GetBytes(SecretBytes));

    public static string NormalizeName(string? name)
    {
        string clean = string.Join(' ', new string((name ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length == 0) throw new ArgumentException("Escribe un nombre para el pool.");
        if (clean.Length > MaxNameLength || Encoding.UTF8.GetByteCount(clean) > MaxNameBytes)
            throw new ArgumentException($"El nombre del pool admite hasta {MaxNameLength} caracteres.");
        return clean;
    }

    // La red entra en todas las derivaciones: ni reutilizando el secreto coincidirían los canales de WAN y Tor.
    private byte[] Derive(ReadOnlySpan<byte> purpose, ReadOnlySpan<byte> extra) =>
        Sha3Crypto.Hash384([.. purpose, 0, (byte)(Tor ? 2 : 1), .. _secret, .. extra]);

    /// <summary>
    /// Sala de un instante. De ella salen el canal y la clave de cifrado, y cambia cada 24 horas a una hora distinta en
    /// cada pool. Quien no tenga el secreto no puede relacionar la de un día con la del siguiente.
    /// </summary>
    internal (byte[] Room, DateTime EndsUtc) RoomAt(DateTime utc)
    {
        long length = (long)Period.TotalSeconds;
        long offset = BinaryPrimitives.ReadUInt32BigEndian(Derive("QuicNet/pool/offset/v1"u8, [])) % length;
        long now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds() + offset;
        long number = Math.DivRem(now, length, out long elapsed);
        Span<byte> period = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(period, number);
        return (Derive("QuicNet/pool/room/v1"u8, period), utc.AddSeconds(length - elapsed));
    }

    /// <summary>
    /// Marca de presencia que la identidad firma dentro del anuncio. Ata esa firma a este pool y a la clave Nostr de un
    /// solo uso que lo publica: un miembro no puede volver a publicar el anuncio de otro, ni aquí ni en otro pool.
    /// </summary>
    internal static string Presence(byte[] room, string authorHex) =>
        Convert.ToHexString(Sha3Crypto.Hash384([.. "QuicNet/pool/presence/v1\0"u8, .. DiscoveryGroup.Require(room),
            .. Encoding.ASCII.GetBytes(authorHex.ToLowerInvariant())]).AsSpan(0, 16)).ToLowerInvariant();

    /// <summary>Código para invitar. Contiene el secreto: quien lo tenga es miembro.</summary>
    public string Invitation()
    {
        byte[] body = [InvitationVersion, (byte)(Tor ? 2 : 1), .. _secret, .. Encoding.UTF8.GetBytes(Name)];
        return InvitationPrefix + Base64Url.EncodeToString([.. body, .. Checksum(body)]);
    }

    public static bool IsInvitation(string? text) =>
        text?.Trim().StartsWith(InvitationPrefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <param name="name">Nombre local. Sin él se usa el que propone la invitación.</param>
    public static DiscoveryPool FromInvitation(string text, string? name = null)
    {
        const string damaged = "La invitación al pool está incompleta o dañada. Cópiala entera otra vez.";
        if (!IsInvitation(text)) throw new ArgumentException("Esto no es una invitación a un pool.");
        string code = text.Trim()[InvitationPrefix.Length..].TrimEnd('/');
        const int fixedBytes = 2 + SecretBytes + ChecksumBytes;
        if (code.Length > Base64Url.GetEncodedLength(fixedBytes + MaxNameBytes)) throw new ArgumentException(damaged);
        byte[] raw;
        try { raw = Base64Url.DecodeFromChars(code); }
        catch (FormatException) { throw new ArgumentException(damaged); }
        if (raw.Length < 1) throw new ArgumentException(damaged);
        if (raw[0] != InvitationVersion) throw new ArgumentException("Esta invitación necesita una versión más reciente de QuicNet.");
        // Sin esta suma, una letra mal copiada daría otro pool válido y siempre vacío.
        if (raw.Length <= fixedBytes || raw[1] is not (1 or 2) ||
            !Checksum(raw.AsSpan(0, raw.Length - ChecksumBytes)).AsSpan().SequenceEqual(raw.AsSpan(raw.Length - ChecksumBytes)))
            throw new ArgumentException(damaged);
        string suggested = Encoding.UTF8.GetString(raw.AsSpan(2 + SecretBytes, raw.Length - fixedBytes));
        return new(string.IsNullOrWhiteSpace(name) ? suggested : name, raw[1] == 2, raw.AsSpan(2, SecretBytes));
    }

    private static byte[] Checksum(ReadOnlySpan<byte> body) =>
        Sha3Crypto.Hash384([.. "QuicNet/pool/invitation/v1\0"u8, .. body])[..ChecksumBytes];
}
