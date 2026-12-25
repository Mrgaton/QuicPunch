// ML-KEM-768 para el saludo del relé. Usa el de .NET cuando el sistema lo trae y, si no, el OpenSSL del puente nativo de
// QuicNet: las distribuciones con OpenSSL anterior a 3.5 no lo incluyen. Los dos producen los mismos bytes.
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace QuicNet.Relay;

internal abstract partial class RelayKem
{
    internal const int PublicBytes = 1184, CiphertextBytes = 1088, SecretBytes = 32;
    // SubjectPublicKeyInfo de ML-KEM-768: esta cabecera fija y después la clave.
    private static readonly byte[] SpkiHeader = Convert.FromHexString("308204B2300B0609608648016503040402038204A100");

    private static readonly Lazy<RelayKem> _current = new(() =>
        MLKem.IsSupported ? new Managed() : Native.Available ? new Native() :
        throw new PlatformNotSupportedException("ML-KEM-768 needs OpenSSL 3.5 or later, a recent Windows, or QuicNet's qp_transport library."));
    internal static RelayKem Current => _current.Value;

    internal abstract byte[] Generate();
    internal abstract byte[] Public(byte[] pkcs8);
    internal abstract (byte[] Ciphertext, byte[] Secret) Encapsulate(ReadOnlySpan<byte> publicKey);
    internal abstract byte[] Decapsulate(byte[] pkcs8, ReadOnlySpan<byte> ciphertext);

    internal sealed class Managed : RelayKem
    {
        internal override byte[] Generate()
        {
            using var key = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
            return key.ExportPkcs8PrivateKey();
        }

        internal override byte[] Public(byte[] pkcs8)
        {
            using var key = MLKem.ImportPkcs8PrivateKey(pkcs8);
            return key.ExportEncapsulationKey();
        }

        internal override (byte[], byte[]) Encapsulate(ReadOnlySpan<byte> publicKey)
        {
            if (publicKey.Length != PublicBytes) throw new CryptographicException("Invalid ML-KEM-768 key.");
            using var key = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, publicKey);
            byte[] ciphertext = new byte[CiphertextBytes], secret = new byte[SecretBytes];
            key.Encapsulate(ciphertext, secret);
            return (ciphertext, secret);
        }

        internal override byte[] Decapsulate(byte[] pkcs8, ReadOnlySpan<byte> ciphertext)
        {
            if (ciphertext.Length != CiphertextBytes) throw new CryptographicException("Invalid ML-KEM-768 ciphertext.");
            using var key = MLKem.ImportPkcs8PrivateKey(pkcs8);
            byte[] secret = new byte[SecretBytes];
            key.Decapsulate(ciphertext, secret);
            return secret;
        }
    }

    internal sealed partial class Native : RelayKem
    {
        private const string Library = "qp_transport";
        [LibraryImport(Library, EntryPoint = "qp_keygen")] private static partial int KeyGen(int kem, [Out] byte[] key, int capacity);
        [LibraryImport(Library, EntryPoint = "qp_kem_public")] private static partial int KemPublic(byte[] key, int length, [Out] byte[] spki, int capacity);
        [LibraryImport(Library, EntryPoint = "qp_probe_secret")] private static partial int Secret(byte[] key, int length, int opening, [In, Out] byte[] ciphertext, [Out] byte[] secret);
        [LibraryImport(Library, EntryPoint = "qp_identity_abi")] private static partial int Abi();

        private static readonly Lazy<bool> _available = new(() =>
        {
            NativeLibrary.SetDllImportResolver(typeof(RelayKem).Assembly, Resolve);
            try { return Abi() == 2; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { return false; }
        });
        internal static bool Available => _available.Value;

        // El puente enlaza con MsQuic por su nombre: hay que cargar antes el que va a su lado.
        private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? search)
        {
            if (name != Library) return 0;
            bool windows = OperatingSystem.IsWindows();
            NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, windows ? "msquic.dll" : "libmsquic.so"), out _);
            return NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, windows ? "qp_transport.dll" : "libqp_transport.so"), out nint handle) ? handle : 0;
        }

        private static byte[] Output(Func<byte[], int> operation, int capacity)
        {
            byte[] buffer = new byte[capacity];
            try
            {
                int length = operation(buffer);
                return length > 0 && length <= capacity ? buffer[..length] : throw new CryptographicException("ML-KEM-768 key rejected.");
            }
            finally { CryptographicOperations.ZeroMemory(buffer); }
        }

        internal override byte[] Generate() => Output(b => KeyGen(1, b, b.Length), 4096);

        internal override byte[] Public(byte[] pkcs8)
        {
            byte[] spki = Output(b => KemPublic(pkcs8, pkcs8.Length, b, b.Length), 2048);
            return spki.Length == SpkiHeader.Length + PublicBytes && spki.AsSpan().StartsWith(SpkiHeader)
                ? spki[SpkiHeader.Length..] : throw new CryptographicException("Unexpected ML-KEM-768 encoding.");
        }

        internal override (byte[], byte[]) Encapsulate(ReadOnlySpan<byte> publicKey)
        {
            if (publicKey.Length != PublicBytes) throw new CryptographicException("Invalid ML-KEM-768 key.");
            byte[] spki = [.. SpkiHeader, .. publicKey], ciphertext = new byte[CiphertextBytes], secret = new byte[SecretBytes];
            return Secret(spki, spki.Length, 0, ciphertext, secret) == 1
                ? (ciphertext, secret) : throw new CryptographicException("Invalid ML-KEM-768 key.");
        }

        internal override byte[] Decapsulate(byte[] pkcs8, ReadOnlySpan<byte> ciphertext)
        {
            if (ciphertext.Length != CiphertextBytes) throw new CryptographicException("Invalid ML-KEM-768 ciphertext.");
            byte[] secret = new byte[SecretBytes];
            return Secret(pkcs8, pkcs8.Length, 1, ciphertext.ToArray(), secret) == 1
                ? secret : throw new CryptographicException("Invalid ML-KEM-768 ciphertext.");
        }
    }
}
