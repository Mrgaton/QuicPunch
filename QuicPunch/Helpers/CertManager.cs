using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace QuicPunch.Helpers
{
    public sealed class CertManager : IDisposable
    {
        private static readonly byte[] BundleMagic = "QPID"u8.ToArray();
        private const byte BundleVersion = 0x02;

        public const string EcdhExtensionOid = "1.3.6.1.4.1.99999.1";
        public const int SignatureLength = PqIdentity.SignatureBytes;

        private readonly object _lock = new();
        private readonly string _configPath;
        private readonly string _prefix;

        private X509Certificate2? _peerCertificate;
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
        private ECDiffieHellman? _ecdhKey;
        private byte[]? _ecdhPublicKeyRaw;
        private ECDsa? _curve;
        private byte[]? _curveHash;
        private byte[]? _nostrPrivateKey;
        private byte[]? _nostrPublicKey;
        private string? _nostrPublicKeyHex;
        private byte[] _sessionNonce = RandomNumberGenerator.GetBytes(32);
        private ECDiffieHellman? _ephemeralEcdh;
        private byte[]? _ephemeralEcdhPublicKeyRaw;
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
                if (TryLoadBundle(IdentityPath, out var loadedCert, out var loadedEcdh))
                {
                    _peerCertificate = loadedCert;
                    _ecdhKey = loadedEcdh;
                    SanitizeTorCertificateLocked(persist: true);
                    _isLoaded = true;
                    return;
                }
                throw new InvalidDataException($"The existing identity '{IdentityPath}' is invalid or unreadable. Restore it from a backup; it has not been overwritten.");
            }

            if (File.Exists(CertPath) && File.Exists(EcdhKeyPath))
            {
                if (TryLoadLegacy(CertPath, EcdhKeyPath, out var legacyCert, out var legacyEcdh))
                {
                    _peerCertificate = legacyCert;
                    _ecdhKey = legacyEcdh;
                    SanitizeTorCertificateLocked(persist: false);
                    SaveBundleAtomic(IdentityPath, _peerCertificate!, _ecdhKey!);
                    _isLoaded = true;
                    return;
                }
                throw new InvalidDataException("The existing legacy identity is invalid or unreadable. Restore the certificate and ECDH key from a backup.");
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

        // The bundle is the persisted identity; loading it must not create extra persisted OS keys.
        private static X509KeyStorageFlags DefaultKeyStorageFlags =>
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable;

        private static bool TryLoadBundle(string path, out X509Certificate2? cert, out ECDiffieHellman? ecdh)
        {
            cert = null;
            ecdh = null;
            try
            {
                byte[] data = File.ReadAllBytes(path);
                if (data.Length < 5 + 4 + 4 || !data.AsSpan(0, 4).SequenceEqual(BundleMagic) || data[4] != BundleVersion)
                    return false;

                int offset = 5;
                int pfxLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
                offset += 4;
                if (pfxLen <= 0 || offset + pfxLen > data.Length)
                    return false;

                byte[] pfxBytes = data.AsSpan(offset, pfxLen).ToArray();
                offset += pfxLen;

                int ecdhLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
                offset += 4;
                if (ecdhLen <= 0 || offset + ecdhLen > data.Length)
                    return false;

                byte[] ecdhBytes = data.AsSpan(offset, ecdhLen).ToArray();

                var loadedCert = X509CertificateLoader.LoadPkcs12(
                    pfxBytes,
                    (string?)null,
                    DefaultKeyStorageFlags);

                var loadedEcdh = ECDiffieHellman.Create();
                loadedEcdh.ImportPkcs8PrivateKey(ecdhBytes, out _);

                var ecdhExt = loadedCert.Extensions[EcdhExtensionOid];
                if (ecdhExt == null || !CryptographicOperations.FixedTimeEquals(ecdhExt.RawData, loadedEcdh.ExportSubjectPublicKeyInfo()))
                {
                    loadedCert.Dispose();
                    loadedEcdh.Dispose();
                    return false;
                }

                using (var ecdsa = loadedCert.GetECDsaPublicKey())
                {
                    if (ecdsa == null || ecdsa.KeySize != 256 || loadedEcdh.KeySize != 256)
                    {
                        loadedCert.Dispose();
                        loadedEcdh.Dispose();
                        return false;
                    }
                }

                cert = loadedCert;
                ecdh = loadedEcdh;
                return true;
            }
            catch
            {
                cert?.Dispose();
                ecdh?.Dispose();
                return false;
            }
        }

        private static bool TryLoadLegacy(string certPath, string keyPath, out X509Certificate2? cert, out ECDiffieHellman? ecdh)
        {
            cert = null;
            ecdh = null;
            try
            {
                var loadedCert = X509CertificateLoader.LoadPkcs12FromFile(
                    certPath,
                    (string?)null,
                    DefaultKeyStorageFlags);

                var loadedEcdh = ECDiffieHellman.Create();
                loadedEcdh.ImportPkcs8PrivateKey(File.ReadAllBytes(keyPath), out _);

                var ecdhExt = loadedCert.Extensions[EcdhExtensionOid];
                if (ecdhExt == null || !CryptographicOperations.FixedTimeEquals(ecdhExt.RawData, loadedEcdh.ExportSubjectPublicKeyInfo()))
                {
                    loadedCert.Dispose();
                    loadedEcdh.Dispose();
                    return false;
                }

                using (var ecdsa = loadedCert.GetECDsaPublicKey())
                {
                    if (ecdsa == null || ecdsa.KeySize != 256 || loadedEcdh.KeySize != 256)
                    {
                        loadedCert.Dispose();
                        loadedEcdh.Dispose();
                        return false;
                    }
                }

                cert = loadedCert;
                ecdh = loadedEcdh;
                return true;
            }
            catch
            {
                cert?.Dispose();
                ecdh?.Dispose();
                return false;
            }
        }

        private void GenerateAndSaveAtomicIdentity()
        {
            _ecdhKey?.Dispose();
            _peerCertificate?.Dispose();

            var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var (username, hostname, _) = Utilities.GenerateRandomIdentityNames();
            X509Certificate2 cert;
            if (IsTorIdentity)
            {
                using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                cert = GenerateTorIdentityCertificate(signingKey, ecdh);
            }
            else cert = GenerateIdentityCertificate(hostname, username, ecdh);

            SaveBundleAtomic(IdentityPath, cert, ecdh);

            _peerCertificate = cert;
            _ecdhKey = ecdh;
        }

        private static void SaveBundleAtomic(string targetPath, X509Certificate2 cert, ECDiffieHellman ecdh, bool overwrite = false)
        {
            byte[] pfxBytes = cert.Export(X509ContentType.Pfx);
            byte[] ecdhBytes = ecdh.ExportPkcs8PrivateKey();

            int totalLength = BundleMagic.Length + 1 + 4 + pfxBytes.Length + 4 + ecdhBytes.Length;
            byte[] bundle = new byte[totalLength];

            int offset = 0;
            BundleMagic.CopyTo(bundle.AsSpan(offset));
            offset += BundleMagic.Length;

            bundle[offset++] = BundleVersion;

            BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(offset, 4), pfxBytes.Length);
            offset += 4;
            pfxBytes.CopyTo(bundle.AsSpan(offset));
            offset += pfxBytes.Length;

            BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(offset, 4), ecdhBytes.Length);
            offset += 4;
            ecdhBytes.CopyTo(bundle.AsSpan(offset));

            string tempFile = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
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
                File.Move(tempFile, targetPath, overwrite);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfxBytes);
                CryptographicOperations.ZeroMemory(ecdhBytes);
                CryptographicOperations.ZeroMemory(bundle);
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        public X509Certificate2 PeerCertificate
        {
            get
            {
                lock (_lock)
                {
                    EnsureLoadedLocked();
                    return _peerCertificate!;
                }
            }
        }

        public string PeerName
        {
            get
            {
                lock (_lock)
                {
                    EnsureLoadedLocked();
                    if (IsTorIdentity) return TorDisplayName(_peerCertificate!);
                    string? upn = _peerCertificate?.GetNameInfo(X509NameType.UpnName, false);
                    if (!string.IsNullOrWhiteSpace(upn))
                        return upn;

                    string? cn = _peerCertificate?.GetNameInfo(X509NameType.SimpleName, false);
                    if (!string.IsNullOrWhiteSpace(cn))
                        return $"user@{cn}";

                    return "quic-punch-peer";
                }
            }
        }

        public byte[] CertPublicHash => Device.Pin.ToArray();
        // A pre-consent LAN preview must not issue a credential or expose a legacy pin.
        internal byte[] LocalAddressSeed => CreationPending ? Sha3Crypto.Hash256("QuicNet/preview/v2"u8) : CertPublicHash;

        public ECDiffieHellman EcdhKey
        {
            get
            {
                lock (_lock)
                {
                    EnsureLoadedLocked();
                    return _ecdhKey!;
                }
            }
        }

        public byte[] DeriveStaticSecret(ECDiffieHellmanPublicKey remotePublicKey)
        {
            if (remotePublicKey == null)
                throw new ArgumentNullException(nameof(remotePublicKey));

            lock (_lock)
            {
                if (_isDisposed)
                    throw new ObjectDisposedException(nameof(CertManager));

                EnsureLoadedLocked();
                return _ecdhKey!.DeriveRawSecretAgreement(remotePublicKey);
            }
        }

        public byte[] EcdhPublicKeyRaw
        {
            get
            {
                lock (_lock)
                {
                    if (_ecdhPublicKeyRaw != null)
                        return _ecdhPublicKeyRaw;

                    EnsureLoadedLocked();
                    var ext = _peerCertificate!.Extensions[EcdhExtensionOid];
                    if (ext != null)
                        return _ecdhPublicKeyRaw = ext.RawData;

                    return _ecdhPublicKeyRaw = _ecdhKey!.ExportSubjectPublicKeyInfo();
                }
            }
        }

        public ECDsa Curve
        {
            get
            {
                lock (_lock)
                {
                    if (_curve != null)
                        return _curve;

                    EnsureLoadedLocked();
                    return _curve = _peerCertificate!.GetECDsaPrivateKey() ?? throw new InvalidOperationException("Certificate does not contain an ECDSA private key.");
                }
            }
        }

        public byte[] CurveHash
        {
            get
            {
                lock (_lock)
                {
                    if (_curveHash != null)
                        return _curveHash;

                    return _curveHash = Sha3Crypto.Hash256(Curve.ExportSubjectPublicKeyInfo());
                }
            }
        }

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
                    byte[] ecdhBytes = _ecdhKey!.ExportPkcs8PrivateKey();
                    try
                    {
                        _nostrPrivateKey = NostrSchnorr.DerivePrivateKey(ecdhBytes, NostrIdentityInfo);
                        return _nostrPrivateKey;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(ecdhBytes);
                    }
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

    internal static string TorDisplayName(X509Certificate2 certificate)
    {
        using var key = certificate.GetECDsaPublicKey() ?? throw new CryptographicException("Tor identity requires an ECDSA key.");
        byte[] hash = SHA256.HashData(key.ExportSubjectPublicKeyInfo());
        int suffix = ((hash[2] << 8) | hash[3]) % 1000;
        return FormattableString.Invariant($"{TorNameFirst[hash[0] % TorNameFirst.Length]} {TorNameSecond[hash[1] % TorNameSecond.Length]} {suffix:D3}");
    }

        internal static string TorPseudonym(X509Certificate2 certificate)
        {
            using var key = certificate.GetECDsaPublicKey() ?? throw new CryptographicException("Tor identity requires an ECDSA key.");
            return TorPseudonym(key);
        }

        private static string TorPseudonym(ECDsa key) =>
            "tor-" + Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()).AsSpan(0, 8)).ToLowerInvariant();

        private static SubjectAlternativeNameBuilder IdentityNames(string hostname, string? username)
        {
            var san = new SubjectAlternativeNameBuilder();
            if (username != null) san.AddUserPrincipalName($"{username}@{hostname}");
            san.AddDnsName(hostname);
            san.AddDnsName("quic-punch");
            san.AddDnsName("cloudflare-quic.com");
            san.AddDnsName("cdn.cloudflare.net");
            san.AddDnsName("localhost");
            if (username != null)
            {
                san.AddIpAddress(IPAddress.Loopback);
                san.AddIpAddress(IPAddress.IPv6Loopback);
                san.AddIpAddress(IPAddress.Any);
            }
            return san;
        }

        private static X509Certificate2 GenerateTorIdentityCertificate(ECDsa signingKey, ECDiffieHellman ecdh) =>
            GenerateIdentityCertificate(TorPseudonym(signingKey), null, ecdh, signingKey);

        private void SanitizeTorCertificateLocked(bool persist)
        {
            if (!IsTorIdentity) return;
            string name = TorPseudonym(_peerCertificate!);
            var expectedSan = IdentityNames(name, null).Build().RawData;
            var san = _peerCertificate!.Extensions["2.5.29.17"];
            string[] allowedExtensions = ["2.5.29.19", "2.5.29.15", "2.5.29.37", "2.5.29.17", "2.5.29.14", EcdhExtensionOid];
            if (_peerCertificate.Subject == "CN=" + name && _peerCertificate.Issuer == _peerCertificate.Subject &&
                san != null && san.RawData.AsSpan().SequenceEqual(expectedSan) &&
                _peerCertificate.Extensions.All(e => allowedExtensions.Contains(e.Oid?.Value))) return;

            // Reissue public metadata with the SAME signing/ECDH keys. Certificate
            // public-key pins, peer IDs, Nostr identity and saved trust stay valid.
            using var signingKey = _peerCertificate.GetECDsaPrivateKey() ?? throw new CryptographicException("Tor identity has no signing key.");
            var sanitized = GenerateTorIdentityCertificate(signingKey, _ecdhKey!);
            try { if (persist) SaveBundleAtomic(IdentityPath, sanitized, _ecdhKey!, overwrite: true); }
            catch { sanitized.Dispose(); throw; }
            _peerCertificate.Dispose();
            _peerCertificate = sanitized;
        }

        public static X509Certificate2 GenerateIdentityCertificate(string hostname, string username, ECDiffieHellman ecdh)
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return GenerateIdentityCertificate(hostname, username, ecdh, ecdsa);
        }

        private static X509Certificate2 GenerateIdentityCertificate(string hostname, string? username, ECDiffieHellman ecdh, ECDsa ecdsa)
        {
            var request = new CertificateRequest(
                $"CN={hostname}",
                ecdsa,
                HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(
                    certificateAuthority: false,
                    hasPathLengthConstraint: false,
                    pathLengthConstraint: 0,
                    critical: true));

            request.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature,
                    critical: true));

            var eku = new OidCollection
            {
                new("1.3.6.1.5.5.7.3.1"),
                new("1.3.6.1.5.5.7.3.2")
            };

            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    eku,
                    critical: true));

            request.CertificateExtensions.Add(IdentityNames(hostname, username).Build());

            request.CertificateExtensions.Add(
                new X509SubjectKeyIdentifierExtension(
                    request.PublicKey,
                    false));

            byte[] ecdhPub = ecdh.ExportSubjectPublicKeyInfo();
            request.CertificateExtensions.Add(
                new X509Extension(
                    new Oid(EcdhExtensionOid, "ECDH Key Extension"),
                    ecdhPub,
                    critical: false));

            var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
            var notAfter = notBefore.AddYears(20);

            using var cert = request.CreateSelfSigned(
                notBefore,
                notAfter);

            return X509CertificateLoader.LoadPkcs12(
                cert.Export(X509ContentType.Pfx),
                (string?)null,
                DefaultKeyStorageFlags);
        }

        public static X509Certificate2 GenerateIdentityCertificate(string peerId, ECDiffieHellman ecdh)
        {
            if (peerId.Contains('@'))
            {
                var parts = peerId.Split('@', 2);
                return GenerateIdentityCertificate(parts[1], parts[0], ecdh);
            }
            return GenerateIdentityCertificate(peerId, "user", ecdh);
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

        public ECDiffieHellman EphemeralEcdhKey
        {
            get
            {
                lock (_lock)
                {
                    if (_ephemeralEcdh != null)
                        return _ephemeralEcdh;
                    _ephemeralEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                    _ephemeralEcdhPublicKeyRaw = _ephemeralEcdh.ExportSubjectPublicKeyInfo();
                    return _ephemeralEcdh;
                }
            }
        }

        public byte[] EphemeralEcdhPublicKeyRaw
        {
            get
            {
                lock (_lock)
                {
                    if (_ephemeralEcdhPublicKeyRaw != null)
                        return _ephemeralEcdhPublicKeyRaw;
                    _ = EphemeralEcdhKey;
                    return _ephemeralEcdhPublicKeyRaw!;
                }
            }
        }

        public void CopySessionEntropyTo(global::QuicPunch.PeerInfo peer)
        {
            if (peer == null)
                throw new ArgumentNullException(nameof(peer));

            lock (_lock)
            {
                if (_isDisposed)
                    throw new ObjectDisposedException(nameof(CertManager));

                if (_ephemeralEcdh == null)
                {
                    _ephemeralEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                    _ephemeralEcdhPublicKeyRaw = _ephemeralEcdh.ExportSubjectPublicKeyInfo();
                }

                peer.SetLocalEntropy(_sessionNonce, _ephemeralEcdh);
            }
        }

        public void RenewSessionEntropy()
        {
            lock (_lock)
            {
                _sessionNonce = RandomNumberGenerator.GetBytes(32);
                try { _ephemeralEcdh?.Dispose(); } catch { }
                _ephemeralEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                _ephemeralEcdhPublicKeyRaw = _ephemeralEcdh.ExportSubjectPublicKeyInfo();
            }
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

                _peerCertificate?.Dispose();
                _peerCertificate = null;
                _ecdhKey?.Dispose();
                _ecdhKey = null;
                _curve?.Dispose();
                _curve = null;
                try { _ephemeralEcdh?.Dispose(); } catch { }
                _ephemeralEcdh = null;
            }
        }
    }
}
