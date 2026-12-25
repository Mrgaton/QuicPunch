// La identidad de un relé son dos claves de cifrado, X25519 y ML-KEM-768, y su identificador, la huella de ambas. No firma
// nada: demuestra quién es al poder abrir el saludo. Perderla solo obliga a anunciar un identificador nuevo.
using System.Security.Cryptography;

namespace QuicNet.Relay;

public sealed class RelayIdentity : IDisposable
{
    public const int PublicBytes = 32 + RelayKem.PublicBytes;
    private readonly X25519DiffieHellman _x25519;
    private readonly byte[] _kem;

    private RelayIdentity(byte[] x25519, byte[] kem)
    {
        _x25519 = X25519DiffieHellman.ImportPrivateKey(x25519);
        _kem = kem;
        PublicKey = [.. _x25519.ExportPublicKey(), .. RelayKem.Current.Public(kem)];
        Id = IdOf(PublicKey);
    }

    public byte[] PublicKey { get; }
    public byte[] Id { get; }

    public static byte[] IdOf(ReadOnlySpan<byte> publicKey) => publicKey.Length == PublicBytes
        ? SHA256.HashData([.. "QuicNet/relay/id/1\0"u8, .. publicKey]) : throw new CryptographicException("Invalid relay key.");

    public static RelayIdentity Create()
    {
        using var key = X25519DiffieHellman.GenerateKey();
        return new(key.ExportPrivateKey(), RelayKem.Current.Generate());
    }

    /// <summary>Lee la identidad o crea una si el archivo no existe. Un archivo dañado es un error: nunca se reemplaza solo.</summary>
    public static RelayIdentity LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            byte[] saved = File.ReadAllBytes(path);
            try
            {
                if (saved.Length < 33 || saved[0] != 1) throw new InvalidDataException($"The relay identity in {path} is damaged. Restore it or delete it to create another.");
                return new(saved[1..33], saved[33..]);
            }
            catch (CryptographicException e) { throw new InvalidDataException($"The relay identity in {path} is damaged. Restore it or delete it to create another.", e); }
            finally { CryptographicOperations.ZeroMemory(saved); }
        }
        var created = Create();
        byte[] x25519 = created._x25519.ExportPrivateKey(), data = [1, .. x25519, .. created._kem];
        string temporary = path + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Options = FileOptions.WriteThrough };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options)) file.Write(data);
            File.Move(temporary, path);
            return created;
        }
        finally { CryptographicOperations.ZeroMemory(x25519); CryptographicOperations.ZeroMemory(data); }
    }

    internal byte[] Agree(ReadOnlySpan<byte> publicKey) => RelayHandshake.Agree(_x25519, publicKey);
    internal byte[] Decapsulate(ReadOnlySpan<byte> ciphertext) => RelayKem.Current.Decapsulate(_kem, ciphertext);

    public void Dispose()
    {
        _x25519.Dispose();
        CryptographicOperations.ZeroMemory(_kem);
    }
}
