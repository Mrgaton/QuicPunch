using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace QuicPunch.Helpers
{
    public sealed class CertManager : IDisposable
    {
        private static readonly byte[] BundleMagic = "QPID"u8.ToArray();
        // La versión 3 solo guarda una semilla y el nombre. La 2 (certificado y clave ECDH P-256) se
        // sigue leyendo, sin reescribirla, porque de ella salen el nombre y la clave Nostr del perfil.
        private const byte BundleVersion = 0x03, LegacyBundleVersion = 0x02;
        private const string LegacyEcdhExtensionOid = "1.3.6.1.4.1.99999.1";
        public const int SignatureLength = PqIdentity.SignatureBytes;

        private readonly object _lock = new();
        private readonly string _configPath;
        private readonly string _prefix;

        private byte[]? _seed;
        private string? _name;
        internal bool CreationPending { get; set; }
        private PqIdentity? _device;
        internal PqIdentity Device
        {
            get
            {
                lock (_lock)
                {
                    EnsureLoadedLocked();
                    if (CreationPending) throw new InvalidOperationException("Confirma la creación de la identidad v2.");
                    if (_device != null) return _device;
                    var nostr = File.Exists(IdentityPath+".v2") ? _nostrPrivateKey : NostrPrivateKey;
                    using var lease = AcquireIdentityLock();
                    return _device = PqIdentity.LoadOrCreate(IdentityPath + ".v2", IsTorIdentity ? (byte)2 : (byte)1, nostr);
                }
            }
        }

        public byte[] ExportPublicTlsCertificate() => Device.TlsCertificate.ToArray();
        public byte[] ExportPublicDevice() => Device.Certificate.ToArray();
        public byte[] ExportDeviceId() => PqIdentity.DeviceId(Device.Certificate);
        public byte[] SignRevocationList(long revision, DateTimeOffset expires, IReadOnlyList<byte[]> revokedDeviceIds)
        {
            lock (_lock) return Device.SignRevocations(revision, expires, revokedDeviceIds);
        }
        public void PublishRevocationList(byte[] record) => Device.PublishRevocations(record);

        public void ApplyRevocationList(byte[] trustedRootPin, byte[] signedDevice, byte[] list) =>
            Device.ApplyRevocations(trustedRootPin,signedDevice,list);

        public byte[] ExportEncryptedIdentity(ReadOnlySpan<byte> password)
        {
            lock (_lock) return Device.Backup(password);
        }

        public void ImportEncryptedIdentity(byte[] backup, ReadOnlySpan<byte> password) =>
            ImportEncryptedIdentity(backup, password, null);

        /// <summary>Restores into an empty profile, optionally checking a newer signed list from the root authority.</summary>
        public void ImportEncryptedIdentity(byte[] backup, ReadOnlySpan<byte> password, byte[]? signedRevocations)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_isDisposed,this);
                if (_device != null || File.Exists(Path.Combine(_configPath,"identity-v2.approved")))
                    throw new IOException("Restore to an empty staging profile.");
                byte[]? nostr = File.Exists(IdentityPath) || File.Exists(CertPath) || File.Exists(EcdhKeyPath) ? NostrPrivateKey : null;
                using var lease = AcquireIdentityLock();
                PqIdentity.RestoreNew(IdentityPath + ".v2", IsTorIdentity ? (byte)2 : (byte)1, backup, password, nostr, signedRevocations);
            }
        }
        private byte[]? _nostrPrivateKey;
        private byte[]? _nostrPublicKey;
        private string? _nostrPublicKeyHex;
        private byte[] _sessionNonce = RandomNumberGenerator.GetBytes(32);
        private bool _isLoaded;
        private bool _isDisposed;

        public string IdentityPath { get; }
        public string CertPath { get; }
        public string EcdhKeyPath { get; }

        public CertManager(string configPath, string prefix)
        {
            _configPath = configPath;
            _prefix = prefix;
            IdentityPath = Path.Combine(configPath, $"{prefix}_identity.bin");
            CertPath = Path.Combine(configPath, $"{prefix}_peerCert.pfx");
            EcdhKeyPath = Path.Combine(configPath, $"{prefix}_ecdhKey.key");

            if (!Directory.Exists(configPath))
            {
                Directory.CreateDirectory(configPath);
            }
        }

        private void EnsureLoadedLocked()
        {
            if (_isDisposed)
                throw new ObjectDisposedException(nameof(CertManager));

            if (_isLoaded)
                return;

            // Serialize first creation/migration across managers and processes sharing this identity.
            using var identityLock = AcquireIdentityLock();


            if (File.Exists(IdentityPath))
            {
                if (!TryLoadBundle(IdentityPath))
                    throw new InvalidDataException($"The existing identity '{IdentityPath}' is invalid or unreadable. Restore it from a backup; it has not been overwritten.");
                _isLoaded = true;
                return;
            }

            if (File.Exists(CertPath) && File.Exists(EcdhKeyPath))
            {
                if (!TryLoadLegacy(() => X509CertificateLoader.LoadPkcs12FromFile(CertPath, null, DefaultKeyStorageFlags), File.ReadAllBytes(EcdhKeyPath)))
                    throw new InvalidDataException("The existing legacy identity is invalid or unreadable. Restore the certificate and ECDH key from a backup.");
                _isLoaded = true;
                return;
            }

            if (File.Exists(CertPath) || File.Exists(EcdhKeyPath))
                throw new InvalidDataException("The legacy identity is incomplete. Restore its missing file before starting the node.");

            if (!File.Exists(IdentityPath + ".v2") && File.Exists(IdentityPath + ".v2.restoring"))
                throw new InvalidDataException("Reanuda la importación de la identidad antes de continuar.");
            GenerateAndSaveAtomicIdentity();
            _isLoaded = true;
        }

        private FileStream AcquireIdentityLock()
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (true)
            {
                try { return new FileStream(IdentityPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
                {
                    Thread.Sleep(20);
                }
            }
        }

        // Reading an old identity must not create extra persisted OS keys.
        private static X509KeyStorageFlags DefaultKeyStorageFlags =>
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable;

        private bool TryLoadBundle(string path)
        {
            try
            {
                byte[] data = File.ReadAllBytes(path);
                if (data.Length < 5 || !data.AsSpan(0, 4).SequenceEqual(BundleMagic)) return false;
                if (data[4] == BundleVersion)
                {
                    if (data.Length < 5 + 32 + 2 || data.Length != 5 + 32 + 1 + data[37]) return false;
                    _seed = data.AsSpan(5, 32).ToArray();
                    _name = Encoding.UTF8.GetString(data.AsSpan(38));
                    return true;
                }
                if (data[4] != LegacyBundleVersion) return false;

                int offset = 5;
                byte[]? Block()
                {
                    if (offset + 4 > data.Length) return null;
                    int length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
                    offset += 4;
                    if (length <= 0 || length > data.Length - offset) return null;
                    offset += length;
                    return data.AsSpan(offset - length, length).ToArray();
                }
                if (Block() is not { } pfx || Block() is not { } ecdh) return false;
                return TryLoadLegacy(() => X509CertificateLoader.LoadPkcs12(pfx, null, DefaultKeyStorageFlags), ecdh);
            }
            catch { return false; }
        }

        // La clave ECDH antigua solo sirve ya de semilla; el certificado, de nombre.
        private bool TryLoadLegacy(Func<X509Certificate2> load, byte[] ecdhBytes)
        {
            try
            {
                using var certificate = load();
                using var ecdh = ECDiffieHellman.Create();
                ecdh.ImportPkcs8PrivateKey(ecdhBytes, out _);
                var extension = certificate.Extensions[LegacyEcdhExtensionOid];
                if (extension == null || !CryptographicOperations.FixedTimeEquals(extension.RawData, ecdh.ExportSubjectPublicKeyInfo()))
                    return false;

                if (IsTorIdentity)
                {
                    using var key = certificate.GetECDsaPublicKey();
                    if (key == null) return false;
                    _name = TorDisplayName(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
                }
                else
                {
                    string upn = certificate.GetNameInfo(X509NameType.UpnName, false);
                    string cn = certificate.GetNameInfo(X509NameType.SimpleName, false);
                    _name = !string.IsNullOrWhiteSpace(upn) ? upn : !string.IsNullOrWhiteSpace(cn) ? $"user@{cn}" : "quic-punch-peer";
                }
                _seed = ecdh.ExportPkcs8PrivateKey();
                return true;
            }
            catch { return false; }
            finally { CryptographicOperations.ZeroMemory(ecdhBytes); }
        }

        private void GenerateAndSaveAtomicIdentity()
        {
            byte[] seed = RandomNumberGenerator.GetBytes(32);
            var (username, hostname, _) = Utilities.GenerateRandomIdentityNames();
            string name = IsTorIdentity ? TorDisplayName(SHA256.HashData(seed)) : $"{username}@{hostname}";
            byte[] encoded = Encoding.UTF8.GetBytes(name);
            byte[] bundle = [.. BundleMagic, BundleVersion, .. seed, checked((byte)encoded.Length), .. encoded];

            string tempFile = IdentityPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                    Share = FileShare.None, Options = FileOptions.WriteThrough };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var file = new FileStream(tempFile, options))
                {
                    file.Write(bundle);
                    file.Flush(flushToDisk: true);
                }
                File.Move(tempFile, IdentityPath, false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bundle);
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }

            _seed = seed;
            _name = name;
        }

        public string PeerName
        {
            get
            {
                lock (_lock)
                {
                    EnsureLoadedLocked();
                    return _name!;
                }
            }
        }

        public byte[] CertPublicHash => Device.Pin.ToArray();
        // A pre-consent LAN preview must not issue a credential or expose a legacy pin.
        internal byte[] LocalAddressSeed => CreationPending ? Sha3Crypto.Hash256("QuicNet/preview/v2"u8) : CertPublicHash;

        private static readonly byte[] NostrIdentityInfo = "QuicPunch:NostrIdentity"u8.ToArray();

        public byte[] NostrPrivateKey
        {
            get
            {
                lock (_lock)
                {
                    if (_isDisposed)
                        throw new ObjectDisposedException(nameof(CertManager));

                    if (_nostrPrivateKey != null)
                        return _nostrPrivateKey;

                    EnsureLoadedLocked();
                    // A standalone recovery carries the original relay identity.
                    // Never derive a replacement from the local metadata certificate.
                    if (File.Exists(IdentityPath+".v2") && !CreationPending)
                        return _nostrPrivateKey = Device.NostrSecret.ToArray();
                    return _nostrPrivateKey = NostrSchnorr.DerivePrivateKey(_seed!, NostrIdentityInfo);
                }
            }
        }

        public byte[] NostrPublicKey
        {
            get
            {
                lock (_lock)
                {
                    if (_nostrPublicKey != null)
                        return _nostrPublicKey;

                    _nostrPublicKey = NostrSchnorr.GetPublicKeyX(NostrPrivateKey);
                    return _nostrPublicKey;
                }
            }
        }

        public string NostrPublicKeyHex
        {
            get
            {
                lock (_lock)
                {
                    if (_nostrPublicKeyHex != null)
                        return _nostrPublicKeyHex;

                    _nostrPublicKeyHex = Convert.ToHexString(NostrPublicKey).ToLowerInvariant();
                    return _nostrPublicKeyHex;
                }
            }
        }

        private bool IsTorIdentity => string.Equals(_prefix, "tor", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] TorNameFirst =
    [
        "Alba", "Amapola", "Aurora", "Brisa", "Bruma", "Cala", "Cascada", "Cima",
        "Duna", "Estela", "Isla", "Ladera", "Lluvia", "Loma", "Luna", "Marea",
        "Neblina", "Niebla", "Nube", "Ola", "Orilla", "Perla", "Pluma", "Pradera",
        "Ribera", "Roca", "Selva", "Senda", "Sierra", "Sombra", "Vega", "Vereda"
    ];

    private static readonly string[] TorNameSecond =
    [
        "Abedul", "Agua", "Almendro", "Atlas", "Azul", "Bosque", "Canto", "Cedro",
        "Cielo", "Cobre", "Coral", "Cristal", "Dorado", "Faro", "Helecho", "Jazmin",
        "Laurel", "Lino", "Mar", "Mirlo", "Musgo", "Norte", "Olivo", "Pino",
        "Plata", "Roble", "Sal", "Sauce", "Sur", "Trigo", "Valle", "Viento"
    ];

    private static string TorDisplayName(ReadOnlySpan<byte> hash)
    {
        int suffix = ((hash[2] << 8) | hash[3]) % 1000;
        return FormattableString.Invariant($"{TorNameFirst[hash[0] % TorNameFirst.Length]} {TorNameSecond[hash[1] % TorNameSecond.Length]} {suffix:D3}");
    }

        public byte[] SessionNonce
        {
            get
            {
                lock (_lock)
                {
                    return _sessionNonce;
                }
            }
        }

        public void RenewSessionEntropy()
        {
            lock (_lock) _sessionNonce = RandomNumberGenerator.GetBytes(32);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_isDisposed)
                    return;

                _isDisposed = true;
                _device?.Dispose();
                if (_nostrPrivateKey != null)
                {
                    CryptographicOperations.ZeroMemory(_nostrPrivateKey);
                    _nostrPrivateKey = null;
                }

                if (_seed != null) CryptographicOperations.ZeroMemory(_seed);
                _seed = null;
            }
        }
    }
}
