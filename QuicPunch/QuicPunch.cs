using QuicPunch.Discovery;
using QuicPunch.Discovery.PortMapping;
using QuicPunch.Helpers;
using QuicPunch.PacketHandler;
using QuicPunch.Security;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunch
{
    public partial class QuicPunch : IDisposable, IAsyncDisposable, IPeerDiscoveryContext
    {  
        public static bool EnableLogging
        {
            get => QuicPunchLog.EnableLogging;
            set => QuicPunchLog.EnableLogging = value;
        }

        public static bool EnableErrorLogging
        {
            get => QuicPunchLog.EnableErrorLogging;
            set => QuicPunchLog.EnableErrorLogging = value;
        }

        public static Action<string>? LogHandler
        {
            get => QuicPunchLog.LogHandler;
            set => QuicPunchLog.LogHandler = value;
        }

        public static Action<string>? ErrorHandler
        {
            get => QuicPunchLog.ErrorHandler;
            set => QuicPunchLog.ErrorHandler = value;
        }

        public static void WriteLine(string m) => QuicPunchLog.Info(m);

        public static string AppDataPath { get; set; } = ResolveDefaultAppDataPath();

        private static string ResolveDefaultAppDataPath()
        {
            string baseFolder = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(baseFolder))
            {
                baseFolder = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
            }
            if (string.IsNullOrWhiteSpace(baseFolder))
            {
                baseFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            if (string.IsNullOrWhiteSpace(baseFolder))
            {
                baseFolder = Path.GetTempPath();
            }
            return Path.Combine(baseFolder, "QuicPunchV17");
        }
        public string NodeAppDataPath { get; set; }

        public PeerInfo CurrentPeer { get; private set; } = null!;

        public NatPinCoordinator NatCoordinator { get; }
        public IReadOnlyList<IPEndPoint> StunServerEndpoints
        {
            get => NatCoordinator.Servers;
            set => NatCoordinator.SetServerEndpoints(value ?? Array.Empty<IPEndPoint>());
        }

        public PeerStore? PeerStore { get; private set; }

        // Human consent is independent of transport/heartbeat deadlines.
        public static readonly TimeSpan SessionConsentTimeout = TimeSpan.FromMinutes(3);

        public Task<bool> AuthorizeIncomingSessionAsync(PeerInfo peer, Guid protocolId, TransportType transport, CancellationToken ct) =>
            AuthorizeIncomingSessionAsync(peer, protocolId, transport, ct, null);

        private async Task<bool> AuthorizeIncomingSessionAsync(PeerInfo peer, Guid protocolId, TransportType transport, CancellationToken ct, Action? confirmPending)
        {
            if (!CanAccessApplicationProtocol(peer, protocolId, transport) || !peer.TryGetCertificateHash(out var certHash)) return false;
            if (ProtocolHandlers.TryGetValue(protocolId, out var policyHandler) && policyHandler.IncomingSessionPolicy(peer) == false) return false;
            foreach (Action<PeerInfo, Guid> observer in OnIncomingSessionRequested?.GetInvocationList() ?? [])
                try { observer(peer, protocolId); } catch (Exception ex) { QuicPunchLog.Info("[SESSION] Incoming observer failed: " + ex.Message); }
            if (HasAutomaticProtocolPermission(peer, protocolId)) return true;
            var endpoint = peer.ActiveEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0);
            var request = new HandshakeRequest(Guid.NewGuid(), protocolId, endpoint, peer.Id, certHash, transport) { ConfirmPending = confirmPending };
            var decision = await Manager.WaitForDecisionAsync(request, SessionConsentTimeout, true, ct).ConfigureAwait(false);
            return decision.Accepted;
        }

        internal bool HasAutomaticProtocolPermission(PeerInfo peer, Guid protocolId)
        {
            if (!CanAccessApplicationProtocol(peer, protocolId, peer.ActiveTransport) || !peer.TryGetCertificateHash(out var hash)) return false;
            if (ProtocolHandlers.TryGetValue(protocolId, out var handler))
            {
                if (handler.IncomingSessionPolicy(peer) is bool automatic) return automatic;
                // A VPN's explicit per-peer policy overrides older global grants, including administrator profiles.
                if (handler.UsesOwnSessionPermissions) return false;
            }
            return AutomaticPermissionForProtocol(protocolId) == "chat" || PeerStore?.IsAdministrator(hash) == true ||
                PeerStore?.HasAutomaticPermission(hash, AutomaticPermissionForProtocol(protocolId)) == true;
        }

        internal static string AutomaticPermissionForProtocol(Guid protocolId) =>
            protocolId.ToString("D") switch
            {
                "00000000-0000-0000-0000-000000000001" => "chat",
                "00000000-0000-0000-0000-000000000002" => "vpn",
                "00000000-0000-0000-0000-000000000003" => "voice",
                "00000000-0000-0000-0000-000000000006" => "speedtest",
                "00000000-0000-0000-0000-000000000007" or "00000000-0000-0000-0000-000000000008" => "watch",
                "00000000-0000-0000-0000-000000000009" => "virtual-disk",
                _ => ""
            };

        public readonly HandshakeManager _manager = new HandshakeManager();
        public HandshakeManager Manager => _manager;
        public event Action<PeerInfo, Guid>? OnIncomingSessionRequested;

        private readonly IpRateLimiter _rateLimiter = new IpRateLimiter(500);
        public IpReputationFilter? ReputationFilter { get; set; }

        public readonly ConcurrentDictionary<Guid, IProtocolHandler> ProtocolHandlers = new();

        public bool EnableUpnp
        {
            get => PortMappingMode != RouterPortMappingMode.Disabled;
            set => PortMappingMode = value ? RouterPortMappingMode.Automatic : RouterPortMappingMode.Disabled;
        }
        public bool IsUpnpMapped { get; private set; }
        public string? ActivePortMappingProtocol { get; private set; }
        public UpnpPortMapper? UpnpMapper => _controlMapping?.Mapper.UpnpMapper;
        private Task? _upnpMappingTask;

        private int LocalPort;

        private void ResetNatMapping(bool resetStun = true)
        {
            if (resetStun) NatCoordinator.ResetMapping();
            if (CurrentPeer != null)
            {
                CurrentPeer.PortArray = LocalDiscoveryPort > 0 ? [(ushort)LocalDiscoveryPort] : Array.Empty<ushort>();
                CurrentPeer.PreferredPort = LocalDiscoveryPort is > 0 and <= ushort.MaxValue
                    ? (ushort)LocalDiscoveryPort
                    : (ushort)0;
                CurrentPeer.ConnectionFlags.PortMode = PortMode.Single;
                CurrentPeer.ConnectionFlags.ExternalPortMayDiffer = false;
            }
            InvalidateTokenCache();
        }

        public CertManager CertManager { get; private set; } = null!;
        public CertManager TorCertManager { get; private set; } = null!;

        public string? TorOnionAddress { get; private set; }
        public TorIdentity? TorIdentity { get; private set; }
        public TorPeerTransportHub? TorHub { get; private set; }
        public TorManager? TorManager { get; private set; }
        private bool _ownsTorManager;
        public bool IsTorStarted => TorManager != null && TorHub != null;
        public string TorBootstrapStatus { get; private set; } = "Not initialized";
        public int TorBootstrapProgress { get; private set; } = 0;
        public string? TorLastError { get; private set; }
        public TorTransportTier TorActiveTransport => TorManager?.ActiveTransport ?? TorTransportTier.Direct;

        public enum TransportType
        {
            Wan = 0,
            Tor = 1
        }

        public static QuicPunchBuilder CreateBuilder() => new();

        public QuicPunch(CancellationTokenSource? cts, byte[]? discoveryId, byte[]? connectionPassword, ushort listeningPort = 0, string? appDataPath = null)
            : this(cts?.Token ?? default, discoveryId, connectionPassword, listeningPort, appDataPath)
        {
        }

        public QuicPunch(CancellationToken cancellationToken = default, byte[]? discoveryId = null, byte[]? connectionPassword = null, int listeningPort = 0, string? appDataPath = null)
            : this(cancellationToken, false, discoveryId, connectionPassword, listeningPort, appDataPath)
        {
        }

        internal QuicPunch(CancellationToken cancellationToken, bool updateIpReputationOnlyWithWan, byte[]? discoveryId = null,
            byte[]? connectionPassword = null, int listeningPort = 0, string? appDataPath = null, bool requireIdentityConsent = false)
        {
            if (!MsQuicNativeLoader.IsCustomLibraryLoaded && !OperatingSystem.IsAndroid())
            {
                throw new NotSupportedException("QUIC is not supported on this machine.");
            }

            NodeAppDataPath = appDataPath ?? AppDataPath;
            _parentCancellationToken = cancellationToken;
            CancellationSource = cancellationToken.CanBeCanceled 
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) 
                : new CancellationTokenSource();
            CertManager = new CertManager(NodeAppDataPath, "wan");
            TorCertManager = new CertManager(NodeAppDataPath, "tor");
            Discovery = new PeerDiscoveryManager(this);
            IdentityPending = requireIdentityConsent && !File.Exists(IdentityReceipt) && !File.Exists(IdentityJournal) &&
                !File.Exists(CertManager.IdentityPath+".v2") && !File.Exists(TorCertManager.IdentityPath+".v2");
            CertManager.CreationPending = TorCertManager.CreationPending = IdentityPending;
            Mailbox = new NostrMailbox(CertManager, Path.Combine(NodeAppDataPath, "nostr_mailbox.state"), proxyProvider: () => !WanEnabled && !IsTorStarted ? throw new InvalidOperationException("Tor must be ready before mailbox connections can start while WAN is disabled.") : GetTorSocksProxy());
            Mailbox.CanUseCredential = CanUseMailbox;
            Mailbox.OnTypedMessageReceived += HandleMailboxDirectMessage;
            Mailbox.OnGlobalMessageReceived += HandleMailboxGlobalMessage;

            if (discoveryId != null)
            {
                _poolId = DiscoveryGroup.Parse(discoveryId);
            }

            _connectionPassword = connectionPassword;
            if (_connectionPassword != null)
            {
                DerivePasswordHash();
            }

            AccessController = new PeerAccessController(
                peerStoreProvider: () => PeerStore,
                peerByIdResolver: id => AvailablePeers.TryGetValue(id, out var p) ? p : null);

            NatCoordinator = new NatPinCoordinator();
            NatCoordinator.MappingChanged += OnNatMappingChanged;
            NatCoordinator.TranslateTarget = TranslateWanTarget;
            NatCoordinator.OnStunRefreshRequested = (force, token) => RefreshStunEndpointsAsync(force, token);

            LocalPort = listeningPort;

            CurrentPeer = new PeerInfo()
            {
                Name = CertManager.PeerName,
                Addresses = Array.Empty<IPAddress>(),
            };

            TorCurrentPeer = new PeerInfo()
            {
                Name = TorCertManager.PeerName,
                Addresses = Array.Empty<IPAddress>(),
                NetworkType = NetworkType.Tor
            };

            if (!IdentityPending) ConfigureIdentity();
            _updateIpReputationOnlyWithWan = updateIpReputationOnlyWithWan;
            ReputationFilter = new IpReputationFilter(
                level: 2,
                cacheFilePath: Path.Combine(NodeAppDataPath, "ipsum.cache"),
                autoUpdateInterval: TimeSpan.FromHours(24),
                autoLoadCache: true,
                autoStart: !updateIpReputationOnlyWithWan);
        }

        public PeerInfo TorCurrentPeer { get; private set; } = null!;

        public PeerInfo GetLocalIdentityForPeer(PeerInfo peer)
        {
            ArgumentNullException.ThrowIfNull(peer);
            return GetCurrentPeer(peer.ActiveTransport == TransportType.Tor || peer.NetworkType == NetworkType.Tor ||
                !string.IsNullOrWhiteSpace(peer.OnionAddress) ? TransportType.Tor : TransportType.Wan);
        }

        public CertManager GetCertManager(TransportType transport = TransportType.Wan) =>
            transport == TransportType.Tor ? TorCertManager : CertManager;

        public PeerInfo GetCurrentPeer(TransportType transport = TransportType.Wan) =>
            (transport == TransportType.Tor && TorCurrentPeer != null) ? TorCurrentPeer : CurrentPeer;

        public async Task SendResponseAsync(byte[] payload, EndPoint remoteEndPoint, TransportType transport, TorQuicConnectionManager? torChannel = null)
        {
            if (LifecycleState != QuicPunchLifecycleState.Started)
                return;
            if (transport == TransportType.Tor)
            {
                if (torChannel != null)
                {
                    await torChannel.SendMessageAsync(payload).ConfigureAwait(false);
                }
                else
                {
                    var peer = AvailablePeers.Values.FirstOrDefault(p =>
                        p.TorChannel != null && !p.TorChannel.IsClosed && (
                            (remoteEndPoint is DnsEndPoint dns && (string.Equals(p.OnionAddress, dns.Host, StringComparison.OrdinalIgnoreCase) || string.Equals(p.TorChannel.RemoteOnion, dns.Host, StringComparison.OrdinalIgnoreCase))) ||
                            (p.ActiveEndPoint != null && p.ActiveEndPoint.Equals(remoteEndPoint))
                        ));
                    if (peer?.TorChannel != null)
                    {
                        await peer.TorChannel.SendMessageAsync(payload).ConfigureAwait(false);
                    }
                }
            }
            else if (udp != null && remoteEndPoint is IPEndPoint ipEp)
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        await udp.SendAsync(_controlExchange.Publish(payload), TranslateWanTarget(ipEp)).ConfigureAwait(false);
                        break;
                    }
                    catch (SocketException ex) when (attempt < 2 && ex.SocketErrorCode is SocketError.AccessDenied or SocketError.NetworkUnreachable or SocketError.HostUnreachable)
                    {
                        QuicPunchLog.Info($"[UDP CONTROL] Send to {ipEp} returned {ex.SocketErrorCode}; retrying.");
                        await Task.Delay(25 * (attempt + 1)).ConfigureAwait(false);
                    }
                }
            }
        }

        public async Task SendToPeerAsync(PeerInfo peer, byte[] payload, TransportType transport = TransportType.Wan)
        {
            EnsureStarted();
            if (transport == TransportType.Tor || peer.UsesTor)
            {
                if (peer.TorChannel is not { IsClosed: false } channel)
                    throw new IOException("El canal Tor está cerrado.");
                await channel.SendMessageAsync(payload).ConfigureAwait(false);
            }
            else if (udp != null && peer.ActiveEndPoint != null)
            {
                await udp.SendAsync(_controlExchange.Publish(payload), peer.ActiveEndPoint).ConfigureAwait(false);
            }
        }

        public async Task ConnectTorAsync(string remoteOnion, int remotePort = 443, CancellationToken token = default, PeerInfo? targetPeer = null)
        {
            await OpenTorControlAsync(remoteOnion, remotePort, token, targetPeer).ConfigureAwait(false);
        }

        private async Task<TorQuicConnectionManager> OpenTorControlAsync(string remoteOnion, int remotePort, CancellationToken token, PeerInfo? targetPeer)
        {
            EnsureStarted();
            if (TorManager == null || TorHub == null)
                throw new InvalidOperationException("Tor service is not started. Call StartTorAsync first.");

            var channel = await TorQuicConnectionManager.ConnectAsync(TorManager, TorHub, remoteOnion, remotePort, cancellationToken: token).ConfigureAwait(false);
            try
            {
                // Only HelloHandler can bind a replacement lane to an authenticated peer.
                using var anonymous = targetPeer == null ? new PeerInfo() : null;
                var payload = GenerateHelloPayload(MessageType.Interrogation, true, transport: TransportType.Tor, targetPeer: targetPeer ?? anonymous);
                StartTorReceiveLoop(channel);
                await channel.SendMessageAsync(payload, token).ConfigureAwait(false);
                return channel;
            }
            catch
            {
                await channel.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private byte[]? _connectionPassword;
        private static readonly byte[] DefaultPasswordSalt = Sha3Crypto.Hash384("QuicNet/password/default/v2"u8);

        internal void DerivePasswordHash()
        {
            if (_connectionPassword == null)
            {
                PasswordHash = null;
                return;
            }

            byte[] salt = (_poolId != null && _poolId.Length > 0)
                ? Sha3Crypto.Hash384(Utilities.Combine("QuicNet/password/v2"u8.ToArray(), _poolId))
                : DefaultPasswordSalt;

            PasswordHash = Sha3Crypto.Pbkdf2Sha3_512(_connectionPassword, salt, 600_000, 64);
        }

        private byte[] _poolId = [];
        public byte[] PoolId
        {
            get => (byte[])_poolId.Clone();
            set
            {
                value = DiscoveryGroup.Require(value);

                _poolId = value;

                if (_connectionPassword != null)
                    DerivePasswordHash();

                if (IsStarted)
                {
                    if (Discovery.WanNostrDiscoveryEnabled && Discovery.WanNostrDiscovery != null)
                        _ = Discovery.RestartWanNostrDiscoveryAsync(LifecycleToken);
                    if (Discovery.TorNostrDiscoveryEnabled && Discovery.TorNostrDiscovery != null)
                        _ = Discovery.RestartTorNostrDiscoveryAsync(LifecycleToken);
                }
            }
        }
        internal byte[]? PasswordHash { get; set; }
        public PeerAccessController AccessController { get; }

        public bool SharePeers { get; set; }
        public bool AcceptSharedPeers { get; set; }

        public PeerDiscoveryManager Discovery { get; }
        public NostrMailbox Mailbox { get; }
        private IMailboxStore? _mailboxStore;
        public IMailboxStore MailboxStore => _mailboxStore ?? throw new InvalidOperationException("La identidad está pendiente de autorización.");
        private string IdentityReceipt => Path.Combine(NodeAppDataPath,"identity-v2.approved");
        private string IdentityJournal => Path.Combine(NodeAppDataPath,"identity-v2.installing");
        internal bool IdentityPending { get; private set; }

        internal void ApproveIdentity()
        {
            if (!IdentityPending) return;
            CertManager.CreationPending = TorCertManager.CreationPending = false;
            ConfigureIdentity();
            IdentityPending = false;
        }

        private void ConfigureIdentity()
        {
            using var migration = new FileStream(IdentityJournal+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            bool hasWan = File.Exists(CertManager.IdentityPath+".v2");
            bool hasTor = File.Exists(TorCertManager.IdentityPath+".v2");
            bool approved = File.Exists(IdentityReceipt);
            bool installing = File.Exists(IdentityJournal);
            if ((approved && (!hasWan || !hasTor)) || (hasTor && !hasWan) || (hasWan && !hasTor && !installing))
                throw new InvalidDataException("Falta un perfil v2. Restaura la copia original.");
            if (!approved && !hasWan && !installing)
                PqIdentity.WriteNew(IdentityJournal,"QPI2"u8.ToArray());
            if (!approved && installing && !File.ReadAllBytes(IdentityJournal).AsSpan().SequenceEqual("QPI2"u8))
                throw new InvalidDataException("Diario de instalación v2 dañado.");
            var wan = CertManager.Device;
            var tor = TorCertManager.Device;
            byte[] receipt = Sha3Crypto.Hash384([.. "QuicNet/profile/v2"u8, .. wan.Pin, .. tor.Pin]);
            if (File.Exists(IdentityReceipt))
            {
                if (!CryptographicOperations.FixedTimeEquals(File.ReadAllBytes(IdentityReceipt),receipt))
                    throw new CryptographicException("Las raíces del perfil han cambiado.");
            }
            else PqIdentity.WriteNew(IdentityReceipt,receipt);
            File.Delete(IdentityJournal);
            CurrentPeer.SetDevice(wan.Certificate,wan.Pin,1);
            TorCurrentPeer.SetDevice(tor.Certificate,tor.Pin,2);
            CurrentPeer.ProbePublicKey = wan.ProbePublicKey;
            TorCurrentPeer.ProbePublicKey = tor.ProbePublicKey;
            if (LocalPort == 0) LocalPort = Utilities.GetDeterministicPortFromCertHash(wan.Pin);
            byte[] previous = HMACSHA256.HashData(CertManager.NostrPrivateKey,"quicpunch-mailbox-store-v1"u8);
            try
            {
                _mailboxStore ??= SqliteMailboxStore.Upgrade(Path.Combine(NodeAppDataPath,"nostr_mailbox.db"),previous,wan.MailboxSecret);
            }
            finally { CryptographicOperations.ZeroMemory(previous); }
        }
        internal bool RunNostrMailbox { get; init; } = true;
        internal Task StartMailboxRelaysAsync(CancellationToken token) =>
            RunNostrMailbox ? Mailbox.StartAsync(Discovery.NostrRelays, token) : Task.CompletedTask;

        private const int MaxConcurrentDiscoveryInterrogations = 8;
        private readonly SemaphoreSlim _discoveryInterrogationSlots = new(MaxConcurrentDiscoveryInterrogations, MaxConcurrentDiscoveryInterrogations);
        public CancellationTokenSource CancellationSource { get; private set; }

        #region IPeerDiscoveryContext Implementation

        bool IPeerDiscoveryContext.IsStarted => IsStarted;
        bool IPeerDiscoveryContext.IsTorStarted => IsTorStarted;
        CancellationToken IPeerDiscoveryContext.LifecycleToken => LifecycleToken;
        byte[] IPeerDiscoveryContext.PoolId => PoolId;
        public byte[]? LocalWanCertHash => CurrentPeer?.TryGetCertificateHash(out var h) == true ? h : null;
        public byte[]? LocalTorCertHash => (TorCurrentPeer != null && TorCurrentPeer.TryGetCertificateHash(out var th)) ? th : null;
        byte[]? IPeerDiscoveryContext.LocalWanCertHash => LocalWanCertHash;
        byte[]? IPeerDiscoveryContext.LocalTorCertHash => LocalTorCertHash;
        byte[]? IPeerDiscoveryContext.WanCertPublicKey => CertManager?.Device.Certificate;
        byte[]? IPeerDiscoveryContext.TorCertPublicKey => TorCertManager?.Device.Certificate;
        bool IPeerDiscoveryContext.AcceptDevice(bool tor, byte[] pin, byte[] device) =>
            (tor ? TorCertManager : CertManager).Device.Accepts(pin,device);
        byte[]? IPeerDiscoveryContext.WanMailCertificate => CertManager.Device.MailCertificate;
        void IPeerDiscoveryContext.ObserveMailCredential(string author, byte[] pin, byte[] device, byte[] recipient, long revision)
            => Mailbox.Observe(author,pin,device,recipient,revision);

        private bool CanUseMailbox(string author, byte[] pin) =>
            PeerStore?.TryGetByNostrPubKey(author, out var saved) == true && saved != null &&
            saved.CertHash.AsSpan().SequenceEqual(pin) && saved.NetworkType != NetworkType.Tor &&
            !saved.ConnectionPaused && string.IsNullOrEmpty(saved.OnionAddress) && IsTrustedPeer(pin);

        byte[] IPeerDiscoveryContext.SignDiscovery(bool tor, byte[] payload) =>
            (tor ? TorCertManager : CertManager).Device.Sign(payload);
        byte[]? IPeerDiscoveryContext.WanNostrPrivateKey => CertManager?.NostrPrivateKey;
        byte[]? IPeerDiscoveryContext.TorNostrPrivateKey => TorCertManager?.NostrPrivateKey;
        public string? WanNostrPublicKeyHex => CertManager?.NostrPublicKeyHex;
        public string? TorNostrPublicKeyHex => TorCertManager?.NostrPublicKeyHex;
        string? IPeerDiscoveryContext.WanNostrPublicKeyHex => WanNostrPublicKeyHex;
        string? IPeerDiscoveryContext.TorNostrPublicKeyHex => TorNostrPublicKeyHex;
        int IPeerDiscoveryContext.LocalBoundPort => LocalBoundPort;
        X509Certificate2? IPeerDiscoveryContext.WanCertificate => CertManager?.PeerCertificate;
        X509Certificate2? IPeerDiscoveryContext.TorCertificate => TorCertManager?.PeerCertificate;
        string? IPeerDiscoveryContext.GetWanToken() => GetWanToken();
        (string?, IPEndPoint[]) IPeerDiscoveryContext.GetWanAnnouncementSnapshot()
        {
            lock (_tokenCacheLock) return (GetWanToken(), CurrentPeer.WanCandidates ?? []);
        }
        string IPeerDiscoveryContext.WanAnnouncementRevisionPath => Path.Combine(NodeAppDataPath, "wan-announcement-revision");
        string? IPeerDiscoveryContext.GetTorToken() => GetTorToken();
        IWebProxy? IPeerDiscoveryContext.GetTorSocksProxy() => GetTorSocksProxy();
        PeerStore? IPeerDiscoveryContext.PeerStore => PeerStore;
        bool IPeerDiscoveryContext.IsTrustedPeer(byte[] certHash) => IsTrustedPeer(certHash);
        bool IPeerDiscoveryContext.TryGetActivePeer(byte[] certHash, out PeerInfo? peer) => TryGetPeerByCertHash(certHash, out peer);
        IReadOnlyList<ActiveInterrogationSession> IPeerDiscoveryContext.GetActiveInterrogations() => ActiveInterrogations.Values.ToList();
        void IPeerDiscoveryContext.CancelInterrogation(string sessionId) => CancelInterrogation(sessionId);
        Task IPeerDiscoveryContext.InterrogatePeerAsync(PeerInfo peer, CancellationToken cancellationToken) => PeerInterrogation(peer, cancellationToken);
        Task IPeerDiscoveryContext.VerifyWanRouteAsync(PeerInfo peer, CancellationToken cancellationToken) =>
            PeerInterrogationCore(peer, cancellationToken, ownsPeer: true, useDiscoveryBudget: true, verifyRoute: true);
        bool IPeerDiscoveryContext.QueueSavedPeerReconnect(PeerInfo peer, bool restartProbe) => QueueSavedPeerReconnect(peer, restartProbe);
        Task IPeerDiscoveryContext.ConnectTorAsync(string onionAddress, int port, CancellationToken cancellationToken) => ConnectTorAsync(onionAddress, port, cancellationToken);
        bool IPeerDiscoveryContext.CanAccessLocalNetwork => CanAccessLocalNetwork;
        byte[] IPeerDiscoveryContext.GenerateLanBeaconPayload() => _controlExchange.Publish(PacketBuilder.GenerateHelloPayload(this, MessageType.Interrogation, true, lanBeacon: true), checked((ushort)LocalBoundPort));
        Task IPeerDiscoveryContext.ProcessIncomingLanPacketAsync(byte[] buffer, int length, EndPoint remoteEndPoint) =>
            length <= 1024 ? ProcessIncomingPacketAsync(buffer, length, remoteEndPoint, TransportType.Wan, isLanDiscovery: true) : Task.CompletedTask;
        void IPeerDiscoveryContext.ConfigureUdpSocket(UdpClient client) => ConfigureUdpSocket(client);
        UdpClient? IPeerDiscoveryContext.WanUdpClient => udp;
        bool IPeerDiscoveryContext.AutoConnectDiscoveredPeers => PeerTransport.AutoConnectDiscoveredPeers;
        PeerInfo? IPeerDiscoveryContext.LocalWanPeer => CurrentPeer;
        PeerInfo? IPeerDiscoveryContext.LocalTorPeer => TorCurrentPeer;

        #endregion

        internal IWebProxy? GetTorSocksProxy()
        {
            int socksPort = TorManager?.SocksPort ?? 0;
            if (socksPort > 0)
            {
                return new WebProxy($"socks5://127.0.0.1:{socksPort}");
            }
            return null;
        }

        private readonly ControlExchange _controlExchange = new();
        public static byte[] MagicHeader = Encoding.UTF8.GetBytes("QNv2");

        public interface IProtocolHandler
        {
            public Guid ProtocolId { get; }
            public string ProtocolName { get; }
            public ushort StreamPriority => (ushort)Helpers.QuicStreamPriority.Normal;
            /// <summary>False denies a session; true allows automatic acceptance; null uses the normal local permission workflow.</summary>
            bool? IncomingSessionPolicy(PeerInfo peer) => null;
            /// <summary>When true, a null policy asks locally instead of inheriting stored automatic grants.</summary>
            bool UsesOwnSessionPermissions => false;
            /// <summary>Grants access only to this handler using an independently verified application membership.</summary>
            bool GrantsScopedAccess(PeerInfo peer, TransportType transport) => false;
            /// <summary>Whether this host can start the protocol's resources; this does not grant session consent.</summary>
            bool CanStartSession => true;
            /// <summary>Resolve simultaneous opens to one session on the shared transport.</summary>
            bool SingleSessionPerPeer => false;
            /// <summary>Allows re-entering HandleAsync with the same logical SessionId after transport loss.
            /// The handler must restore its application state/checkpoints; raw bytes are never replayed.</summary>
            bool SupportsSessionRecovery => false;
            Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct);
            Task DeniedAsync(PeerInfo peer, CancellationToken ct);
            /// <summary>Provides the local identity for the remote peer's actual transport.</summary>
            void OnLocalIdentityProviderAttached(Func<PeerInfo, PeerInfo> provider) { }
            void OnDatagramReceived(QuicConnection connection, PeerInfo peer, Datagrams.QuicDatagramMessage datagram) { }
            void OnFrameReceived(QuicConnection connection, PeerInfo peer, byte category, ReadOnlyMemory<byte> framePayload, bool isKeyFrame) { }

            /// <summary>
            /// Called when a Mailbox channel is attached to this protocol handler, granting access to
            /// decentralized store-and-forward offline messaging via the Nostr network.
            /// </summary>
            bool SupportsMailbox => true;
            void OnMailboxAttached(IMailboxChannel channel) { }

            /// <summary>
            /// Invoked when an end-to-end encrypted offline direct message addressed to this protocol is received via the Nostr Mailbox.
            /// </summary>
            Task OnOfflineMessageReceivedAsync(PeerInfo peer, ReadOnlyMemory<byte> payload, DateTimeOffset timestamp, string messageId) => Task.CompletedTask;

            /// <summary>
            /// Invoked when a decentralized public global message under this protocol is received via the Nostr Mailbox.
            /// </summary>
            Task OnGlobalMessageReceivedAsync(string senderPubKey, string senderName, ReadOnlyMemory<byte> payload, DateTimeOffset timestamp, string messageId) => Task.CompletedTask;
        }

        public void RegisterProtocol(IProtocolHandler handler)
        {
            handler.OnLocalIdentityProviderAttached(GetLocalIdentityForPeer);
            ProtocolHandlers[handler.ProtocolId] = handler;
            if (!handler.SupportsMailbox) return;
            var channel = GetMailboxChannel(handler.ProtocolId);
            handler.OnMailboxAttached(channel);
        }

        public event Action<PeerInfo>? OnPeerAvailable;
        internal void RaisePeerAvailable(PeerInfo peerInfo)
        {
            OnPeerAvailable?.Invoke(peerInfo);
        }

        internal byte[] GenerateAck(bool sharePeers, TransportType transport = TransportType.Wan) =>
            PacketBuilder.GenerateAck(this, sharePeers, transport);

        internal byte[] GenerateHelloPayload(MessageType type, bool passwordProof, byte[]? challengeNonce = null, TransportType transport = TransportType.Wan, PeerInfo? targetPeer = null) =>
            PacketBuilder.GenerateHelloPayload(this, type, passwordProof, challengeNonce, transport, targetPeer);

        internal byte[] BuildPingPacket(long timestamp, bool isResponse = false, TransportType transport = TransportType.Wan) =>
            PacketBuilder.BuildPingPacket(this, timestamp, isResponse, transport);

        internal byte[] GenerateHandshakePayload(HandShakeType type, ushort port, Guid protocolId, Guid connectionGuid, IReadOnlyList<CandidateEndpoint>? candidates = null, TransportType transport = TransportType.Wan, long? timestamp = null, byte[]? encapsulation = null, RouteOffer? offer = null) =>
            PacketBuilder.GenerateHandshakePayload(this, type, port, protocolId, connectionGuid, candidates, transport, timestamp, encapsulation, offer);

        private string? _cachedWanToken;
        private string? _cachedTorToken;
        private readonly object _tokenCacheLock = new();

        public void InvalidateTokenCache()
        {
            lock (_tokenCacheLock)
            {
                _cachedWanToken = null;
                _cachedTorToken = null;
            }
        }

        public string GetToken() => GetWanToken();

        public string GetWanToken()
        {
            lock (_tokenCacheLock)
            {
                if (_cachedWanToken != null)
                    return _cachedWanToken;

                ushort[]? ports = CurrentPeer.PortArray;
                if (ports is not { Length: > 0 } || ports.Any(port => port == 0) ||
                    (CurrentPeer.Addresses.Length == 0 && Utilities.GetValidLocalIPAddresses().Count == 0))
                {
                    QuicPunchLog.Info("[TOKEN] WAN endpoint is not ready; no token is available yet.");
                    return "";
                }

                return _cachedWanToken = Utilities.EncodeEndpointToken(CurrentPeer);
            }
        }

        public string? GetTorToken()
        {
            if (string.IsNullOrEmpty(TorCurrentPeer?.OnionAddress))
                return null;
            lock (_tokenCacheLock)
            {
                if (_cachedTorToken != null)
                    return _cachedTorToken;
                return _cachedTorToken = Utilities.EncodeEndpointToken(TorCurrentPeer);
            }
        }

        public string GetToken(TransportType transport) =>
            transport == TransportType.Tor ? (GetTorToken() ?? "") : GetWanToken();

        public enum NetworkType : byte
        {
            Unknown = 255,
            Static  = 0,
            DynamicPort = 1,
            DynamicAddress = 2,
            DynamicPortAndAddress = 3,
            Tor = 4
        }
    }
}
