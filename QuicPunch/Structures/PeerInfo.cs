using System.Globalization;
using System.IO.Hashing;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using QuicPunch.Helpers;
using TransportType = QuicPunch.QuicPunch.TransportType;

namespace QuicPunch
{
    public class PeerInfo : IDisposable
    {
        private readonly object _sessionLock = new();
        private bool _isDisposed;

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
        public bool HasCertificate => DeviceCertificate != null;

        public bool TryGetCertificateHash(out byte[] certHash)
        {
            if (_certHash != null)
            {
                certHash = _certHash;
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

        private int _soughtContact;
        /// <summary>Without our trust, it opened a session or reported its presence. An application only does that with the contacts it trusts.</summary>
        internal bool SoughtContact => Volatile.Read(ref _soughtContact) != 0;
        internal void MarkSoughtContact() => Volatile.Write(ref _soughtContact, 1);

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

        public byte[]? SessionNonce;
        public string? NostrPubKey;
        public bool IsCertVerified { get; set; }
        public byte[]? CertPublicKey { get; set; }

        public byte[]? LocalSessionNonce { get; set; }
        public byte[]? ActiveLocalSessionNonce { get; private set; }
        public byte[]? ActiveRemoteSessionNonce { get; private set; }

        public bool IsSessionReady => DeviceCertificate != null && !_isDisposed &&
            ActiveRemoteSessionNonce is { Length: 32 } && ActiveLocalSessionNonce is { Length: 32 };

        internal byte[] ControlNonce()
        {
            lock (_sessionLock)
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                return LocalSessionNonce ??= RandomNumberGenerator.GetBytes(32);
            }
        }

        public long LastSeenHelloTicks;
        internal QuicPunch.LanClock? LocalLinkClock;
        internal QuicPunch.LanRoutes? LocalRoutes;
        /// <summary>How far ahead this device's clock is, measured with a signed answer to our own challenge.</summary>
        internal long ClockSkewTicks;

        public PeerInfo() { }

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

        /// <summary>Fija los nonces de control de la sesión; las claves de aplicación las pone TLS.</summary>
        public PeerInfo InitSession(TransportType transport = TransportType.Wan)
        {
            lock (_sessionLock)
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                if (DeviceCertificate == null || DeviceScope != (transport == TransportType.Tor ? 2 : 1) || SessionNonce is not { Length: 32 })
                    throw new CryptographicException("Invalid v2 control identity, scope or nonce.");
                ActiveLocalSessionNonce = ControlNonce().ToArray();
                ActiveRemoteSessionNonce = SessionNonce.ToArray();
                return this;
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

                try { TorChannel?.Dispose(); } catch { }
                ActiveLocalSessionNonce = null;
                ActiveRemoteSessionNonce = null;
            }
        }
    }
}
