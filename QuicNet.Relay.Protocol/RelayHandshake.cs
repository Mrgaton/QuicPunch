// Saludo del canal de control. El cliente conoce de antemano la huella del relé y nada de esto depende del TLS exterior,
// que un inspector puede terminar. Sigue el esquema NK de Noise con dos acuerdos en paralelo, X25519 y ML-KEM-768:
//
//   cliente → relé   efímera X25519 | cifrado ML-KEM a la clave del relé | efímera ML-KEM | relleno sellado
//   relé → cliente   efímera X25519 | cifrado ML-KEM a la efímera        | relleno sellado
//
// El cliente no envía datos propios hasta tener claves efímeras de ambos lados: robar después la clave del relé no
// descifra conversaciones guardadas, y repetir un saludo ajeno no consigue nada.
using System.Security.Cryptography;

namespace QuicNet.Relay;

internal static class RelayHandshake
{
    private const int KeyBytes = 32, Tag = 16, MaxPadding = 256;
    internal const int HelloBytes = KeyBytes + RelayKem.CiphertextBytes + RelayKem.PublicBytes;
    internal const int ReplyBytes = KeyBytes + RelayKem.CiphertextBytes;
    internal const byte Version = 1;

    internal sealed class Client : IDisposable
    {
        private readonly X25519DiffieHellman _ephemeral = X25519DiffieHellman.GenerateKey();
        private readonly byte[] _kem = RelayKem.Current.Generate();
        private readonly byte[] _chain;
        internal byte[] Hello { get; }

        internal Client(ReadOnlySpan<byte> relayPublicKey, ReadOnlySpan<byte> relayId)
        {
            if (!CryptographicOperations.FixedTimeEquals(RelayIdentity.IdOf(relayPublicKey), relayId))
                throw new CryptographicException("This server is not the expected relay.");
            var (ciphertext, secret) = RelayKem.Current.Encapsulate(relayPublicKey[KeyBytes..]);
            byte[] open = [.. _ephemeral.ExportPublicKey(), .. ciphertext, .. RelayKem.Current.Public(_kem)];
            _chain = Chain(relayPublicKey, open, Agree(_ephemeral, relayPublicKey[..KeyBytes]), secret);
            Hello = [.. open, .. SealPadding(_chain)];
        }

        internal RelaySealer Finish(ReadOnlySpan<byte> reply)
        {
            if (reply.Length < ReplyBytes + Tag + 1) throw new CryptographicException("Invalid relay reply.");
            var open = reply[..ReplyBytes];
            byte[] next = Chain(_chain, open, Agree(_ephemeral, open[..KeyBytes]), RelayKem.Current.Decapsulate(_kem, open[KeyBytes..]));
            OpenPadding(next, reply[ReplyBytes..]);
            return Sealer(next, server: false);
        }

        public void Dispose()
        {
            _ephemeral.Dispose();
            CryptographicOperations.ZeroMemory(_kem);
            CryptographicOperations.ZeroMemory(_chain);
        }
    }

    /// <summary>Contesta al saludo de un cliente. Falla si no iba dirigido a este relé.</summary>
    internal static (byte[] Reply, RelaySealer Sealer) Accept(RelayIdentity identity, ReadOnlySpan<byte> hello)
    {
        if (hello.Length < HelloBytes + Tag + 1 || hello.Length > HelloBytes + Tag + MaxPadding) throw new CryptographicException("Invalid relay hello.");
        var open = hello[..HelloBytes];
        byte[] chain = Chain(identity.PublicKey, open, identity.Agree(open[..KeyBytes]), identity.Decapsulate(open.Slice(KeyBytes, RelayKem.CiphertextBytes)));
        OpenPadding(chain, hello[HelloBytes..]);
        using var ephemeral = X25519DiffieHellman.GenerateKey();
        var (ciphertext, secret) = RelayKem.Current.Encapsulate(open[(KeyBytes + RelayKem.CiphertextBytes)..]);
        byte[] answer = [.. ephemeral.ExportPublicKey(), .. ciphertext];
        byte[] next = Chain(chain, answer, Agree(ephemeral, open[..KeyBytes]), secret);
        return ([.. answer, .. SealPadding(next)], Sealer(next, server: true));
    }

    internal static byte[] Agree(X25519DiffieHellman own, ReadOnlySpan<byte> other)
    {
        using var peer = X25519DiffieHellman.ImportPublicKey(other);
        byte[] secret = own.DeriveRawSecretAgreement(peer);
        // Una clave de orden bajo da un secreto conocido. ML-KEM ya protegería, pero no hay motivo para aceptarla.
        return secret.AsSpan().ContainsAnyExcept((byte)0) ? secret : throw new CryptographicException("Invalid X25519 key.");
    }

    // Mezcla lo anterior y todo lo enviado con los dos secretos: ninguno basta por sí solo.
    private static byte[] Chain(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> sent, byte[] agreed, byte[] encapsulated)
    {
        byte[] material = [.. agreed, .. encapsulated];
        try { return HKDF.Extract(HashAlgorithmName.SHA256, material, SHA256.HashData([.. "QuicNet/relay/hello/1\0"u8, .. SHA256.HashData(previous), .. sent])); }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(agreed);
            CryptographicOperations.ZeroMemory(encapsulated);
        }
    }

    private static byte[] Expand(byte[] chain, ReadOnlySpan<byte> purpose)
    {
        byte[] key = new byte[32];
        HKDF.Expand(HashAlgorithmName.SHA256, chain, key, purpose);
        return key;
    }

    private static RelaySealer Sealer(byte[] chain, bool server) =>
        new(Expand(chain, server ? "relay"u8 : "client"u8), Expand(chain, server ? "client"u8 : "relay"u8));

    // Largo variable, para que el saludo no tenga siempre el mismo tamaño.
    private static byte[] SealPadding(byte[] chain)
    {
        byte[] clear = new byte[RandomNumberGenerator.GetInt32(1, MaxPadding + 1)], sealedBytes = new byte[clear.Length + Tag];
        clear[0] = Version;
        using var aes = new AesGcm(Expand(chain, "padding"u8), Tag);
        aes.Encrypt(new byte[12], clear, sealedBytes.AsSpan(0, clear.Length), sealedBytes.AsSpan(clear.Length));
        return sealedBytes;
    }

    private static void OpenPadding(byte[] chain, ReadOnlySpan<byte> sealedBytes)
    {
        byte[] clear = new byte[sealedBytes.Length - Tag];
        using var aes = new AesGcm(Expand(chain, "padding"u8), Tag);
        aes.Decrypt(new byte[12], sealedBytes[..^Tag], sealedBytes[^Tag..], clear);
        if (clear[0] != Version) throw new CryptographicException("Unsupported relay version.");
    }
}

/// <summary>AES-256-GCM con contador en cada sentido: un mensaje alterado, repetido o fuera de orden no se abre.</summary>
internal sealed class RelaySealer(byte[] sendKey, byte[] receiveKey) : IDisposable
{
    private const int Tag = 16, Block = 128;
    internal const int MaxClear = 8 * 1024;
    private readonly AesGcm _send = new(sendKey, Tag), _receive = new(receiveKey, Tag);
    private ulong _sent, _received;

    // [largo u16][mensaje][ceros hasta múltiplo de 128]: el tamaño no dice qué mensaje es.
    internal byte[] Seal(ReadOnlySpan<byte> message)
    {
        if (message.Length > MaxClear) throw new InvalidDataException("Relay message too long.");
        byte[] clear = new byte[(message.Length + 2 + Block - 1) / Block * Block], box = new byte[clear.Length + Tag];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(clear, (ushort)message.Length);
        message.CopyTo(clear.AsSpan(2));
        _send.Encrypt(Nonce(_sent++), clear, box.AsSpan(0, clear.Length), box.AsSpan(clear.Length));
        CryptographicOperations.ZeroMemory(clear);
        return box;
    }

    internal byte[] Open(ReadOnlySpan<byte> box)
    {
        if (box.Length < Block + Tag || (box.Length - Tag) % Block != 0 || box.Length > MaxClear + Block + Tag) throw new CryptographicException("Invalid relay message.");
        byte[] clear = new byte[box.Length - Tag];
        _receive.Decrypt(Nonce(_received), box[..^Tag], box[^Tag..], clear);
        _received++;
        int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(clear);
        return length <= clear.Length - 2 ? clear[2..(2 + length)] : throw new CryptographicException("Invalid relay message.");
    }

    private static byte[] Nonce(ulong counter)
    {
        byte[] nonce = new byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
        return nonce;
    }

    public void Dispose() { _send.Dispose(); _receive.Dispose(); }
}
