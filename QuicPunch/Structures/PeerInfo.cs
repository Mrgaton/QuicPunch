using System.Globalization;
using System.IO.Hashing;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using QuicPunch.Helpers;
using TransportType = QuicPunch.QuicPunch.TransportType;

namespace QuicPunch
{
    public class PeerInfo : IDisposable
    {
        private readonly object _sessionLock = new();
        private bool _isDisposed;
        private X509Certificate2? _certificate;

        public X509Certificate2? Certificate
        {
            get => _certificate;

            private set
            {
                _certificate = value;
                _certHash = null;
                _idRaw = null;
                _id = null;
            }
        }

        private byte[]? _certHash;
        internal byte[]? DeviceCertificate { get; private set; }
        internal byte[]? ProbePublicKey { get; set; }
        internal byte DeviceScope { get; private set; }
        private int _deviceGeneration;
        internal void SetDevice(byte[] der, byte[] pin, byte scope)
        {
            if (!PqIdentity.Validate(der, scope, pin, out int generation))
                throw new CryptographicException("Invalid device delegation.");
            SetCertificateHash(pin);
            DeviceScope = scope;
            _deviceGeneration = generation;
            DeviceCertificate = der.ToArray();
        }

        // A renewed delegation can be seen while this peer remains cached.
        // Couple the clock update and the generation check so parallel IPv4
        // and IPv6 arrivals cannot roll back either value.
        internal bool AdmitVerifiedHello(byte[] der, byte[] pin, byte scope, long timestamp, bool freshChallenge)
        {
            lock (_sessionLock)
            {
                if (_isDisposed || DeviceCertificate is not { } current || scope != DeviceScope ||
                    !CryptographicOperations.FixedTimeEquals(CertHash, pin) ||
                    (!freshChallenge && timestamp <= LastSeenHelloTicks)) return false;
                if (!current.AsSpan().SequenceEqual(der))
                {
                    if (!PqIdentity.Validate(der, scope, pin, out int next) || next <= _deviceGeneration ||
                        !CryptographicOperations.FixedTimeEquals(PqIdentity.DeviceId(der), PqIdentity.DeviceId(current)))
                        return false;
                    DeviceCertificate = der.ToArray();
                    _deviceGeneration = next;
                }
                Volatile.Write(ref LastSeenHelloTicks, timestamp);
                return true;
            }
        }
        public bool HasCertificate => DeviceCertificate != null || _certificate != null;

        public bool TryGetCertificateHash(out byte[] certHash)
        {
            if (_certHash != null)
            {
                certHash = _certHash;
                return true;
            }

            if (_certificate != null)
            {
                certHash = _certHash = global::QuicPunch.Helpers.Sha3Crypto.Hash256(_certificate.GetPublicKey());
                return true;
            }

            certHash = Array.Empty<byte>();
            return false;
        }

        public byte[] CertHash => TryGetCertificateHash(out var certHash)
            ? certHash
            : Array.Empty<byte>();

        private byte[]? _idRaw;
        public bool TryGetId(out Guid id)
        {
            if (_id.HasValue)
            {
                id = _id.Value;
                return true;
            }

            if (!TryGetCertificateHash(out var certHash) || certHash.Length == 0)
            {
                if (!string.IsNullOrWhiteSpace(NostrPubKey))
                {
                    _idRaw ??= XxHash128.Hash(System.Text.Encoding.UTF8.GetBytes(NostrPubKey.ToLowerInvariant()));
                    _id = new Guid(_idRaw);
                    id = _id.Value;
                    return true;
                }

                id = Guid.Empty;
                return false;
            }

            _idRaw ??= XxHash128.Hash(certHash);
            _id = new Guid(_idRaw);
            id = _id.Value;
            return true;
        }

        public byte[] IdRaw => TryGetId(out _) ? (_idRaw ?? Array.Empty<byte>()) : Array.Empty<byte>();

        private Guid? _id;
        public Guid Id => TryGetId(out var id) ? id : Guid.Empty;

        public uint ShortId => TryGetId(out _) ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(IdRaw.AsSpan(0, 4)) : 0;

        private ECDsa? _curve;
        public ECDsa Curve => _curve ??= Certificate?.GetECDsaPublicKey() ?? throw new InvalidOperationException("Certificate does not contain an ECDSA public key.");

        internal bool VerifySignature(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature)
        {
            lock (_sessionLock)
            {
                if (_isDisposed) return false;
                if (DeviceCertificate is { } device)
                    return PqIdentity.Validate(device,DeviceScope,CertHash,out _) &&
                        PqIdentity.Verify(device,payload.ToArray(),signature.ToArray());
                return false;
            }
        }

        public string? Name;

        public QuicPunch.NetworkType NetworkType;
        public ConnectionFlags ConnectionFlags = new();

        public string? OnionAddress;

        public IPEndPoint? ActiveEndPoint;

        /// <summary>The QUIC data path; never used for discovery/control routing or persisted as such.</summary>
        public IPEndPoint? QuicEndPoint { get; internal set; }

        public Helpers.QuicConnectionTelemetry? LastTelemetry;

        public IPAddress[] Addresses = Array.Empty<IPAddress>();
        /// <summary>
        /// Exact host/LAN control port, separate from public STUN port lists or ranges.
        /// Zero means the advertisement did not include a local port.
        /// </summary>
        public ushort PreferredPort { get; set; }

        private ushort[] _portArray = Array.Empty<ushort>();
        public ushort[] PortArray
        {
            get => _portArray;
            set
            {
                _portArray = PortAdvertisementCodec.Normalize(value);
                if (_portArray.Length <= 1)
                {
                    ConnectionFlags.PortMode = PortMode.Single;
                }
                else if (ConnectionFlags.PortMode == PortMode.Single)
                {
                    ConnectionFlags.PortMode = PortAdvertisementCodec.SelectMode(_portArray);
                }
            }
        }

        public DateTime LastSeen;
        public long LastActivityTimestampMonotonic { get; private set; } = System.Diagnostics.Stopwatch.GetTimestamp();

        internal sealed record AvailabilityConfirmation(long Timestamp, TransportType Transport, byte[]? SessionNonce);
        private AvailabilityConfirmation? _lastAvailabilityConfirmation;
        internal AvailabilityConfirmation? LastAvailabilityConfirmation => Volatile.Read(ref _lastAvailabilityConfirmation);

        public void MarkSeen() => MarkSeen(confirmsAvailability: false);

        internal void MarkAvailabilityConfirmed() => MarkSeen(confirmsAvailability: true);

        private void MarkSeen(bool confirmsAvailability)
        {
            LastSeen = PreciseTime.GetCorrectTime();
            long timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            LastActivityTimestampMonotonic = timestamp;
            if (confirmsAvailability)
                Volatile.Write(ref _lastAvailabilityConfirmation, new(timestamp, ActiveTransport, SessionNonce));
        }

        public TransportType ActiveTransport { get; set; } = TransportType.Wan;
        // Saved contacts and invitations may not have an active transport yet.
        internal bool UsesTor => ActiveTransport == TransportType.Tor || NetworkType == QuicPunch.NetworkType.Tor ||
            !string.IsNullOrWhiteSpace(OnionAddress);
        internal long WanRouteRevision { get; set; }
        internal IPEndPoint[]? WanCandidates { get; set; }
        public TorQuicConnectionManager? TorChannel { get; set; }

        public TimeSpan? Ping { get; set; }
        public DateTime? LastPingResponseUtc { get; set; }

        internal long LastAvailabilityProbeTimestamp;
        public string? LastQuicConnectionError { get; internal set; }
        public DateTime? LastQuicConnectionAttemptUtc { get; internal set; }

        // Discovery liveness says nothing about an established QUIC tunnel.

        public bool IsAvailableAndResponsive(TimeSpan? timeout = null) =>
            (ActiveTransport != TransportType.Tor || TorChannel is not { IsClosed: true }) && HasRecentActivity(timeout);

        // Keep a recently lost Tor route long enough for a new authenticated Hello.
        internal bool HasRecentActivity(TimeSpan? timeout = null)
        {
            var maxAge = timeout ?? TimeSpan.FromMinutes(1);
            var now = DateTime.UtcNow;

            if (LastPingResponseUtc.HasValue && (now - LastPingResponseUtc.Value) <= maxAge)
                return true;

            if (LastSeen > DateTime.MinValue && (now - LastSeen) <= maxAge)
                return true;

            if (System.Diagnostics.Stopwatch.GetElapsedTime(LastActivityTimestampMonotonic) <= maxAge)
                return true;

            return false;
        }

        public byte[]? EcdhPublicKey;
        public byte[]? SessionNonce;
        public byte[]? EphemeralEcdhPublicKey;
        public string? NostrPubKey;
        public bool IsCertVerified { get; set; }
        public byte[]? CertPublicKey { get; set; }

        /// <summary>
        /// Cached TLS 1.3 0-RTT session resumption ticket for fast connection resumption.
        /// </summary>
        public byte[]? ResumptionTicket { get; set; }

        public byte[]? LocalSessionNonce { get; set; }
        public ECDiffieHellman? LocalEphemeralEcdh { get; set; }
        private byte[]? _localEphemeralPublicKeyRaw;
        public byte[] LocalEphemeralEcdhPublicKeyRaw
        {
            get
            {
                if (_localEphemeralPublicKeyRaw == null && LocalEphemeralEcdh != null)
                {
                    _localEphemeralPublicKeyRaw = LocalEphemeralEcdh.ExportSubjectPublicKeyInfo();
                }
                return _localEphemeralPublicKeyRaw ?? Array.Empty<byte>();
            }
        }
        public byte[]? ActiveLocalSessionNonce { get; private set; }
        public byte[]? ActiveRemoteSessionNonce { get; private set; }

        public byte[]? ActiveSessionKeyId { get; private set; }
        public AesGcm? TxCipher { get; private set; }
        public AesGcm? RxCipher { get; private set; }
        public byte[]? TxSalt { get; private set; }
        public byte[]? RxSalt { get; private set; }

        public bool IsSessionReady => DeviceCertificate != null
            ? !_isDisposed && ActiveRemoteSessionNonce is { Length: 32 } && ActiveLocalSessionNonce is { Length: 32 }
            : TxCipher != null && RxCipher != null && TxSalt != null && RxSalt != null;

        internal byte[] ControlNonce()
        {
            lock (_sessionLock)
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                return LocalSessionNonce ??= RandomNumberGenerator.GetBytes(32);
            }
        }
        public AesGcm? PeerCipher => TxCipher;

        private ulong _outboundSequence;
        public AntiReplayWindow InboundReplayFilter { get; } = new();
        public long LastSeenHelloTicks;
        internal QuicPunch.LanClock? LocalLinkClock;
        internal QuicPunch.LanRoutes? LocalRoutes;
        public long LastSeenAckTicks;
        public long LastSeenPingTimestamp;

        public ulong GetNextOutboundSequence() => Interlocked.Increment(ref _outboundSequence);

        public void RenewLocalEntropy()
        {
            lock (_sessionLock)
            {
                if (_isDisposed) return;
                LocalSessionNonce = RandomNumberGenerator.GetBytes(32);
                try { LocalEphemeralEcdh?.Dispose(); } catch { }
                LocalEphemeralEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                _localEphemeralPublicKeyRaw = null;
            }
        }

        public void EnsureLocalEntropy()
        {
            lock (_sessionLock)
            {
                if (_isDisposed) return;
                if (LocalSessionNonce is { Length: 32 } && LocalEphemeralEcdh != null)
                    return;

                LocalSessionNonce = RandomNumberGenerator.GetBytes(32);
                try { LocalEphemeralEcdh?.Dispose(); } catch { }
                LocalEphemeralEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                _localEphemeralPublicKeyRaw = null;
            }
        }

        internal void SetLocalEntropy(byte[] sessionNonce, ECDiffieHellman sourceEcdh)
        {
            if (sessionNonce == null || sessionNonce.Length != 32)
                throw new ArgumentException("Session nonce must be exactly 32 bytes.", nameof(sessionNonce));
            if (sourceEcdh == null)
                throw new ArgumentNullException(nameof(sourceEcdh));

            byte[] privateKey;
            try
            {
                privateKey = sourceEcdh.ExportPkcs8PrivateKey();
            }
            catch (ObjectDisposedException)
            {
                RenewLocalEntropy();
                return;
            }

            try
            {
                var clonedEcdh = ECDiffieHellman.Create();
                try
                {
                    clonedEcdh.ImportPkcs8PrivateKey(privateKey, out int bytesRead);
                    if (bytesRead != privateKey.Length)
                        throw new CryptographicException("Could not import the complete ephemeral ECDH key.");

                    lock (_sessionLock)
                    {
                        if (_isDisposed)
                        {
                            clonedEcdh.Dispose();
                            return;
                        }

                        try { LocalEphemeralEcdh?.Dispose(); } catch { }
                        LocalEphemeralEcdh = clonedEcdh;
                        clonedEcdh = null!;
                        LocalSessionNonce = (byte[])sessionNonce.Clone();
                        _localEphemeralPublicKeyRaw = LocalEphemeralEcdh.ExportSubjectPublicKeyInfo();
                    }
                }
                finally
                {
                    clonedEcdh?.Dispose();
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKey);
            }
        }

        internal void CopyLocalEntropyTo(PeerInfo target)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));

            byte[] nonce;
            ECDiffieHellman ecdh;
            lock (_sessionLock)
            {
                if (_isDisposed) return;
                EnsureLocalEntropy();
                nonce = (byte[])LocalSessionNonce!.Clone();
                ecdh = LocalEphemeralEcdh!;
            }
            target.SetLocalEntropy(nonce, ecdh);
        }

        public PeerInfo() { }

        public PeerInfo(X509Certificate2? certificate, byte[]? ecdhPublicKey)
        {
            if (certificate != null)
                Certificate = certificate;
            EcdhPublicKey = ecdhPublicKey;
        }

        public PeerInfo SetECDHPublicKey(byte[] ecdhPublicKey)
        {
            EcdhPublicKey = ecdhPublicKey;
            return this;
        }
        public PeerInfo SetCertificateHash(byte[] hash)
        {
            ArgumentNullException.ThrowIfNull(hash);
            if (hash.Length != 32)
                throw new ArgumentException("Certificate hash must be exactly 32 bytes.", nameof(hash));

            _certHash = (byte[])hash.Clone();
            _idRaw = null;
            _id = null;
            return this;
        }

        public bool IsTrusted(QuicPunch qp) => qp.IsTrustedPeer(this);

        public PeerInfo InitSession(QuicPunch qp, TransportType transport = TransportType.Wan)
        {
            lock (_sessionLock)
            {
                if (_isDisposed)
                    throw new ObjectDisposedException(nameof(PeerInfo));

                if (DeviceCertificate != null)
                {
                    if (DeviceScope != (transport == TransportType.Tor ? 2 : 1) || SessionNonce is not { Length: 32 })
                        throw new CryptographicException("Invalid v2 control scope or nonce.");
                    ActiveLocalSessionNonce = ControlNonce().ToArray();
                    ActiveRemoteSessionNonce = SessionNonce.ToArray();
                    return this; // No application keys or ciphers before TLS.
                }
                var certMgr = qp.GetCertManager(transport);

                if (EcdhPublicKey == null)
                    throw new ArgumentNullException("Remote public key is null.");

                if (LocalEphemeralEcdh == null || LocalSessionNonce is not { Length: 32 })
                {
                    // CertManager copies nonce + ECDH under one lock. PeerInfo owns the
                    // resulting clone, so disposing/rekeying one peer cannot affect another.
                    certMgr.CopySessionEntropyTo(this);
                }

                if (SessionNonce is not { Length: 32 })
                    throw new CryptographicException("Remote session nonce must be exactly 32 bytes.");
                if (EphemeralEcdhPublicKey == null || EphemeralEcdhPublicKey.Length == 0)
                    throw new CryptographicException("Remote ephemeral ECDH public key is required.");

                using var remoteStaticEcdh = ECDiffieHellman.Create();
                remoteStaticEcdh.ImportSubjectPublicKeyInfo(EcdhPublicKey, out _);

                byte[] staticSecret = certMgr.DeriveStaticSecret(remoteStaticEcdh.PublicKey);
                byte[] ephemeralSecret;

                using (var remoteEphemeralEcdh = ECDiffieHellman.Create())
                {
                    remoteEphemeralEcdh.ImportSubjectPublicKeyInfo(EphemeralEcdhPublicKey, out int bytesRead);
                    if (bytesRead != EphemeralEcdhPublicKey.Length)
                        throw new CryptographicException("Could not import the complete remote ephemeral ECDH key.");

                    ephemeralSecret = LocalEphemeralEcdh!.DeriveRawSecretAgreement(remoteEphemeralEcdh.PublicKey);
                }

                byte[] ikmSource = Utilities.Combine(staticSecret, ephemeralSecret);
                byte[] ikm = SHA256.HashData(ikmSource);

                byte[] keyMaterial = new byte[72]; // 32B Key_A->B + 4B Salt_A->B + 32B Key_B->A + 4B Salt_B->A

                try
                {
                    var currentPeer = qp.GetCurrentPeer(transport);
                    bool isInitiator = currentPeer != null && currentPeer.Id.CompareTo(this.Id) > 0;

                    byte[] localNonce = LocalSessionNonce ?? Array.Empty<byte>();
                    byte[] remoteNonce = SessionNonce ?? Array.Empty<byte>();

                    byte[] nonceA = isInitiator ? localNonce : remoteNonce;
                    byte[] nonceB = isInitiator ? remoteNonce : localNonce;

                    byte[] poolId = qp.PoolId != null && qp.PoolId.Length > 0 ? qp.PoolId : Array.Empty<byte>();
                    byte[] sessionSalt = SHA256.HashData(Utilities.Combine(nonceA, nonceB, poolId));

                    byte[] info = System.Text.Encoding.UTF8.GetBytes("QuicPunch-DataChannel-v2");

                    HKDF.DeriveKey(
                        HashAlgorithmName.SHA256,
                        ikm: ikm,
                        output: keyMaterial,
                        salt: sessionSalt,
                        info: info
                    );

                    ReadOnlySpan<byte> keyAtoB = keyMaterial.AsSpan(0, 32);
                    ReadOnlySpan<byte> saltAtoB = keyMaterial.AsSpan(32, 4);
                    ReadOnlySpan<byte> keyBtoA = keyMaterial.AsSpan(36, 32);
                    ReadOnlySpan<byte> saltBtoA = keyMaterial.AsSpan(68, 4);

                    TxCipher?.Dispose();
                    RxCipher?.Dispose();

                    if (isInitiator)
                    {
                        TxCipher = new AesGcm(keyAtoB, tagSizeInBytes: 16);
                        TxSalt = saltAtoB.ToArray();
                        RxCipher = new AesGcm(keyBtoA, tagSizeInBytes: 16);
                        RxSalt = saltBtoA.ToArray();
                    }
                    else
                    {
                        TxCipher = new AesGcm(keyBtoA, tagSizeInBytes: 16);
                        TxSalt = saltBtoA.ToArray();
                        RxCipher = new AesGcm(keyAtoB, tagSizeInBytes: 16);
                        RxSalt = saltAtoB.ToArray();
                    }

                    ActiveLocalSessionNonce = (byte[])LocalSessionNonce!.Clone();
                    ActiveRemoteSessionNonce = (byte[])remoteNonce.Clone();
                    ActiveSessionKeyId = SHA256.HashData(Utilities.Combine(saltAtoB.ToArray(), saltBtoA.ToArray()));
                    InboundReplayFilter.Reset();
                    Interlocked.Exchange(ref _outboundSequence, 0);

                    return this;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(staticSecret);
                    CryptographicOperations.ZeroMemory(ephemeralSecret);
                    CryptographicOperations.ZeroMemory(ikm);
                    CryptographicOperations.ZeroMemory(keyMaterial);
                }
            }
        }

        public override string ToString()
        {
            if (!string.IsNullOrWhiteSpace(Name)) return Name;
            if (TryGetCertificateHash(out var hash) && hash.Length > 0) return Convert.ToHexString(hash)[..8];
            if (ActiveEndPoint != null) return ActiveEndPoint.ToString();
            return "UnknownPeer";
        }

        public void Dispose()
        {
            lock (_sessionLock)
            {
                if (_isDisposed) return;
                _isDisposed = true;

                try { TxCipher?.Dispose(); } catch { }
                try { RxCipher?.Dispose(); } catch { }
                try { _curve?.Dispose(); } catch { }
                try { _certificate?.Dispose(); } catch { }
                try { TorChannel?.Dispose(); } catch { }
                try { LocalEphemeralEcdh?.Dispose(); } catch { }
                LocalEphemeralEcdh = null;
                _localEphemeralPublicKeyRaw = null;
                TxCipher = null;
                RxCipher = null;
                TxSalt = null;
                RxSalt = null;
                ActiveLocalSessionNonce = null;
                ActiveRemoteSessionNonce = null;
                ActiveSessionKeyId = null;
                InboundReplayFilter.Reset();
            }
        }
    }
}
