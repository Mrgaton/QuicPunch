#nullable enable

using QuicPunch;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace QuicPunch.Helpers;

public enum PeerProfile { Friend, Administrator }

public sealed partial class PeerStore : IDisposable
{
    // Only roots explicitly trusted before the first save can start trusted.
    // Updates always preserve the stored decision, including revocations.
    internal Security.ExpectedPeerCertSet? ExplicitTrust { get; set; }

    public sealed record SavedPeer
    {
        public IPAddress[] Addresses { get; init; }
        public ushort[] PortArray { get; init; } = [];
        public ushort PreferredPort { get; init; }
        internal IPEndPoint[]? WanCandidates { get; init; }
        internal long WanRouteRevision { get; init; }
        public byte[] CertHash { get; init; }
        public byte[]? EcdhPublicKey { get; init; }
        public string? Name { get; init; }
        public string? OnionAddress { get; init; }
        public bool AutoConnect { get; init; } = true;
        public bool ConnectionPaused { get; init; }
        internal Guid PeerId => new(System.IO.Hashing.XxHash128.Hash(CertHash));
        public bool ContinuousWanSearch { get; init; }
        public bool LockEndpoints { get; init; }
        public bool Trusted { get; init; }
        public bool NeedsNewInvitation { get; init; }
        public Guid? PreviousContactId { get; init; }
        public string[] AutomaticPermissions { get; init; } = [];
        public PeerProfile Profile { get; init; } = PeerProfile.Friend;
        public QuicPunch.NetworkType NetworkType { get; init; } = QuicPunch.NetworkType.Static;
        public ConnectionFlags ConnectionFlags { get; init; } = new();
        public string? NostrPubKey { get; init; }
        public byte[]? ResumptionTicket { get; init; }
        public DateTime? LastConnectedUtc { get; init; }
        public DateTime? LastAuthenticatedActivityUtc { get; init; }
        public string? LastKnownIp { get; init; }
        public DateTime? LastUsedUtc { get; init; }
        public long UsageCount { get; init; }

        // Certificate hash is the stable peer identity. Addresses and ports can change with NAT.
        internal string Key => PeerStore.Key(CertHash);

        public SavedPeer(IPAddress[] addresses, ushort[] portArray, byte[] certHash, byte[]? ecdhPublicKey = null, string? name = null, string? onionAddress = null, bool autoConnect = true, QuicPunch.NetworkType networkType = QuicPunch.NetworkType.Static, string? nostrPubKey = null, byte[]? resumptionTicket = null, ConnectionFlags? connectionFlags = null)
        {
            Addresses = NormalizeAddresses(addresses);
            PortArray = PortAdvertisementCodec.Normalize(portArray);

            if (certHash is null || certHash.Length == 0)
                throw new ArgumentException("Certificate hash cannot be empty.", nameof(certHash));

            CertHash = certHash.ToArray();
            EcdhPublicKey = ecdhPublicKey?.ToArray();
            Name = name;
            OnionAddress = onionAddress;
            AutoConnect = autoConnect;
            NetworkType = networkType;
            ConnectionFlags = connectionFlags != null
                ? new ConnectionFlags(connectionFlags.RawValue)
                : new ConnectionFlags
                {
                    IsTor = networkType == QuicPunch.NetworkType.Tor,
                    MultipleIps = Addresses.Length > 1
                };
            ConnectionFlags.PortMode = PortAdvertisementCodec.ResolveMode(PortArray, ConnectionFlags.PortMode);
            PortArray = PortAdvertisementCodec.NormalizeForMode(PortArray, ConnectionFlags.PortMode);
            NostrPubKey = nostrPubKey;
            ResumptionTicket = resumptionTicket?.ToArray();
        }

        public SavedPeer(IEnumerable<IPAddress> addresses, ushort[] portArray, byte[] certHash, byte[]? ecdhPublicKey = null, string? name = null, string? onionAddress = null, bool autoConnect = true, QuicPunch.NetworkType networkType = QuicPunch.NetworkType.Static, string? nostrPubKey = null, byte[]? resumptionTicket = null, ConnectionFlags? connectionFlags = null)
            : this(NormalizeAddresses(addresses), portArray, certHash, ecdhPublicKey, name, onionAddress, autoConnect, networkType, nostrPubKey, resumptionTicket, connectionFlags)
        {
        }

        internal SavedPeer Copy() => this with
        {
            Addresses = Addresses.Select(CloneAddress).ToArray(),
            PortArray = (ushort[])PortArray.Clone(),
            CertHash = CertHash.ToArray(),
            EcdhPublicKey = EcdhPublicKey?.ToArray(),
            ResumptionTicket = ResumptionTicket?.ToArray(),
            ConnectionFlags = new ConnectionFlags(ConnectionFlags.RawValue),
            WanCandidates = WanCandidates?.Select(EndpointAddressCodec.Normalize).ToArray(),
            AutomaticPermissions = (string[])AutomaticPermissions.Clone()
        };

        internal bool SameCertificate(SavedPeer other) =>
            CertHash.AsSpan().SequenceEqual(other.CertHash);

        internal bool SameValue(SavedPeer other) =>
            SameCertificate(other) && LastConnectedUtc == other.LastConnectedUtc && LastAuthenticatedActivityUtc == other.LastAuthenticatedActivityUtc && LastKnownIp == other.LastKnownIp && LastUsedUtc == other.LastUsedUtc && UsageCount == other.UsageCount &&
            PortArray.SequenceEqual(other.PortArray) && PreferredPort == other.PreferredPort &&
            WanRouteRevision == other.WanRouteRevision && (WanCandidates ?? []).SequenceEqual(other.WanCandidates ?? []) &&
            Name == other.Name &&
            OnionAddress == other.OnionAddress &&
            AutoConnect == other.AutoConnect &&
            ConnectionPaused == other.ConnectionPaused &&
            ContinuousWanSearch == other.ContinuousWanSearch &&
            LockEndpoints == other.LockEndpoints &&
            NeedsNewInvitation == other.NeedsNewInvitation && PreviousContactId == other.PreviousContactId &&
            Trusted == other.Trusted &&
            Profile == other.Profile &&
            AutomaticPermissions.Order(StringComparer.Ordinal).SequenceEqual(other.AutomaticPermissions.Order(StringComparer.Ordinal), StringComparer.Ordinal) &&
            NetworkType == other.NetworkType &&
            ConnectionFlags.RawValue == other.ConnectionFlags.RawValue &&
            string.Equals(NostrPubKey, other.NostrPubKey, StringComparison.OrdinalIgnoreCase) &&
            ((ResumptionTicket == null && other.ResumptionTicket == null) || (ResumptionTicket != null && other.ResumptionTicket != null && ResumptionTicket.AsSpan().SequenceEqual(other.ResumptionTicket))) &&
            Addresses.Select(a => a.ToString()).SequenceEqual(other.Addresses.Select(a => a.ToString()), StringComparer.Ordinal);
    }

    private sealed class Db
    {
        public int Version { get; set; } = 4;
        public List<Row> SavedPeers { get; set; } = [];
    }

    private sealed class Row
    {
        public string[] Ips { get; set; } = [];
        public string CertHash { get; set; } = "";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ushort[]? Ports { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public ushort PreferredPort { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? WanCandidates { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long WanRouteRevision { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MinPort { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxPort { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OnionAddress { get; set; }

        public bool AutoConnect { get; set; } = true;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ConnectionPaused { get; set; }
        public bool ContinuousWanSearch { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool LockEndpoints { get; set; }
        public bool Trusted { get; set; } = true;
        public bool NeedsNewInvitation { get; set; }
        public Guid? PreviousContactId { get; set; }
        public string[] AutomaticPermissions { get; set; } = [];
        public PeerProfile Profile { get; set; } = PeerProfile.Friend;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? EcdhPublicKey { get; set; }

        public int NetworkType { get; set; } = 0;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public byte? ConnectionFlags { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? NostrPubKey { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ResumptionTicket { get; set; }
        public DateTime? LastConnectedUtc { get; set; }
        public DateTime? LastAuthenticatedActivityUtc { get; set; }
        public string? LastKnownIp { get; set; }
        public DateTime? LastUsedUtc { get; set; }
        public long UsageCount { get; set; }

        // Legacy-read support for older files that used { Ip, Port, CertHash }.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Ip { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Port { get; set; }
    }

    private readonly string _path;
    private readonly string _lockPath;
    private readonly string _dir;
    private readonly string _name;
    private readonly object _sync = new();
    private readonly Dictionary<string, SavedPeer> _peers = new(StringComparer.Ordinal);
    private IReadOnlyList<SavedPeer> _cachedPeers = [];
    private readonly HashSet<Guid> _pausedSaved = [];
    private readonly HashSet<Guid> _pausedUnsaved = [];
    private readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
    private readonly TimeSpan _lockTimeout = TimeSpan.FromSeconds(10);

    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private (bool Exists, long Length, long Ticks) _last;
    private bool _disposed;

    public event Action<SavedPeer, bool>? PeerAdded;
    public event Action<SavedPeer, bool>? PeerModified;
    public event Action<SavedPeer, bool>? PeerRemoved;
    public event Action<IReadOnlyList<SavedPeer>, bool>? PeersLoaded;
    public event Action<Exception>? Error;

    public static PeerStore OpenProfile(string directory, bool watch = true)
    {
        Directory.CreateDirectory(directory);
        string previous = Path.Combine(directory,"peers.db");
        string path = Path.Combine(directory,"peers.v2.db");
        string floor = path+".minimum";
        using var migration = new FileStream(path+".migration",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        if (!File.Exists(path))
        {
            if (File.Exists(floor)) throw new InvalidDataException("Restore the missing v2 address book.");
            using var staged = new PeerStore(path,autoLoad:false,watch:false);
            using var old = new PeerStore(previous,watch:false);
            foreach (var contact in old.SavedPeers)
            {
                staged._peers.Add(contact.Key, contact with {
                    NeedsNewInvitation = true, Trusted = false, ConnectionPaused = true,
                    AutoConnect = false, ContinuousWanSearch = false, AutomaticPermissions = [],
                    Profile = PeerProfile.Friend, ResumptionTicket = null, EcdhPublicKey = null,
                    WanCandidates = null, WanRouteRevision = 0, NostrPubKey = null
                });
            }
            staged.SaveOverwrite();
        }
        if (!File.Exists(floor)) PqIdentity.WriteNew(floor,"QPA2"u8.ToArray());
        return new PeerStore(path,watch:watch);
    }

    // Only the explicit invitation flow calls this. Keep the historical GUID
    // for local lookup without attaching any old permissions to the new pin.
    public SavedPeer ConfirmInvitation(byte[] previousPin, string invitation)
    {
        using var peer = Utilities.DecodeEndpointToken(invitation);
        if (!peer.TryGetCertificateHash(out var pin) || pin.Length!=32 || pin.AsSpan().SequenceEqual(previousPin))
            throw new InvalidDataException("Se necesita una invitación v2 con una raíz nueva.");
        SavedPeer old, next;
        using (FileLock())
        {
            lock (_sync)
            {
                var disk = ReadUnlocked();
                if (!disk.TryGetValue(Key(previousPin),out old!) || !old.NeedsNewInvitation ||
                    disk.ContainsKey(Key(pin)) || _peers.ContainsKey(Key(pin)) ||
                    (old.NetworkType==QuicPunch.NetworkType.Tor) != (peer.NetworkType==QuicPunch.NetworkType.Tor))
                    throw new InvalidDataException("El contacto ya existe o el ámbito no coincide.");
                next = new SavedPeer(peer.Addresses ?? [],peer.PortArray,pin,name:old.Name,onionAddress:peer.OnionAddress,
                    autoConnect:false,networkType:peer.NetworkType,connectionFlags:peer.ConnectionFlags)
                {
                    PreferredPort=peer.PreferredPort, PreviousContactId=old.PeerId, Trusted=true,
                    Profile=PeerProfile.Friend, AutomaticPermissions=[]
                };
                disk.Remove(old.Key);
                disk.Add(next.Key,next);
                WriteUnlocked(disk);
                _peers.Remove(old.Key);
                _peers.Add(next.Key,next);
                UpdateCacheLocked();
            }
        }
        Safe(() => PeerRemoved?.Invoke(old.Copy(),false));
        Safe(() => PeerAdded?.Invoke(next.Copy(),false));
        return next.Copy();
    }

    public PeerStore(string filePath, bool autoLoad = true, bool watch = true)
    {
        _path = Path.GetFullPath(filePath);
        _lockPath = _path + ".lock";
        _dir = Path.GetDirectoryName(_path) ?? ".";
        _name = Path.GetFileName(_path);

        Directory.CreateDirectory(_dir);

        if (autoLoad) Load();
        else _last = Fingerprint();

        if (watch) StartWatcher();
    }

    public IReadOnlyList<SavedPeer> SavedPeers
    {
        get
        {
            lock (_sync)
                return _cachedPeers;
        }
    }

    public static readonly IReadOnlySet<string> SupportedAutomaticPermissions = new HashSet<string>(StringComparer.Ordinal)
    {
        "chat", "voice", "vpn", "speedtest", "watch", "screen-share-request", "screen-settings", "virtual-disk"
    };

    public bool HasAutomaticPermission(byte[]? certificate, string permission)
    {
        if (certificate is null || !SupportedAutomaticPermissions.Contains(permission)) return false;
        lock (_sync)
            return _peers.TryGetValue(Key(certificate), out var peer) && peer.Trusted &&
                (peer.Profile == PeerProfile.Administrator || peer.AutomaticPermissions.Contains(permission, StringComparer.Ordinal));
    }

    public bool IsAdministrator(byte[]? certificate) => certificate != null &&
        TryGet(certificate, out var peer) && peer?.Trusted == true && peer.Profile == PeerProfile.Administrator;

    public bool SetProfile(byte[] certificate, PeerProfile profile)
    {
        ThrowIfDisposed();
        if (!Enum.IsDefined(profile)) throw new ArgumentOutOfRangeException(nameof(profile));
        SavedPeer previous;
        SavedPeer updated;
        lock (_sync)
        {
            if (!_peers.TryGetValue(Key(certificate), out previous!)) return false;
            updated = previous with { Profile = profile };
            _peers[updated.Key] = updated;
            UpdateCacheLocked();
        }
        try { Save(); }
        catch
        {
            lock (_sync) { _peers[updated.Key] = previous; UpdateCacheLocked(); }
            throw;
        }
        Safe(() => PeerModified?.Invoke(updated.Copy(), false));
        return true;
    }

    public bool SetTrusted(byte[] certificate, bool trusted)
    {
        ThrowIfDisposed();
        SavedPeer previous;
        SavedPeer updated;
        lock (_sync)
        {
            if (!_peers.TryGetValue(Key(certificate), out previous!)) return false;
            if (previous.NeedsNewInvitation && trusted) return false;
            if (previous.Trusted == trusted) return true;
            updated = previous with { Trusted = trusted };
            _peers[updated.Key] = updated;
            UpdateCacheLocked();
        }
        try { Save(); }
        catch
        {
            lock (_sync) { _peers[updated.Key] = previous; UpdateCacheLocked(); }
            throw;
        }
        Safe(() => PeerModified?.Invoke(updated.Copy(), false));
        return true;
    }

    public bool SetAutomaticPermission(byte[] certificate, string permission, bool allowed)
    {
        ThrowIfDisposed();
        if (certificate is null || !SupportedAutomaticPermissions.Contains(permission)) return false;
        SavedPeer updated;
        SavedPeer previous;
        lock (_sync)
        {
            if (!_peers.TryGetValue(Key(certificate), out var old)) return false;
            previous = old;
            var next = old.AutomaticPermissions.Where(value => value != permission).ToList();
            if (allowed) next.Add(permission);
            updated = old with { AutomaticPermissions = next.Order(StringComparer.Ordinal).ToArray() };
            _peers[updated.Key] = updated;
            UpdateCacheLocked();
        }
        try { Save(); }
        catch
        {
            lock (_sync) { _peers[updated.Key] = previous; UpdateCacheLocked(); }
            throw;
        }
        Safe(() => PeerModified?.Invoke(updated.Copy(), false));
        return true;
    }

    public bool TryGet(byte[] certificate, out SavedPeer? peer)
    {
        if (certificate is null || certificate.Length == 0)
        {
            peer = null;
            return false;
        }

        lock (_sync)
        {
            if (_peers.TryGetValue(Key(certificate), out var p))
            {
                peer = p.Copy();
                return true;
            }

            peer = null;
            return false;
        }
    }

    public bool TryGetResumptionTicket(byte[] certificate, out byte[]? ticket)
    {
        if (TryGet(certificate, out var peer) && peer?.ResumptionTicket != null)
        {
            ticket = peer.ResumptionTicket;
            return true;
        }
        ticket = null;
        return false;
    }

    public bool SetResumptionTicket(byte[] certificate, byte[] ticket, bool save = false)
    {
        ThrowIfDisposed();
        if (certificate == null || certificate.Length == 0 || ticket == null) return false;
        lock (_sync)
        {
            if (!_peers.TryGetValue(Key(certificate), out var old)) return false;
            var updated = old with { ResumptionTicket = ticket.ToArray() };
            _peers[old.Key] = updated;
            UpdateCacheLocked();
        }
        if (save) Save();
        return true;
    }



    public bool TryGetByNostrPubKey(string? nostrPubKey, out SavedPeer? peer)
    {
        peer = null;
        if (string.IsNullOrWhiteSpace(nostrPubKey)) return false;

        lock (_sync)
        {
            var p = _peers.Values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.NostrPubKey) && string.Equals(x.NostrPubKey, nostrPubKey, StringComparison.OrdinalIgnoreCase));
            peer = p?.Copy();
            return peer is not null;
        }
    }
    public bool AddOrUpdate(string token, bool autoConnect = true, bool save = true)
    {
        using var decodedPeer = Utilities.DecodeEndpointToken(token);
        return AddOrUpdate(decodedPeer, autoConnect, save);
    }

    public bool AddOrUpdate(PeerInfo peer, bool autoConnect = true, bool save = true) =>
        AddOrUpdate(peer, autoConnect, save, nostrPubKey: null);

    public bool AddOrUpdate(PeerInfo peer, bool autoConnect, bool save, string? nostrPubKey)
    {
        if (peer.CertHash == null || peer.CertHash.Length == 0)
            return false;

        var addrsList = new List<IPAddress>();
        if (peer.Addresses != null && peer.Addresses.Length > 0)
        {
            foreach (var a in peer.Addresses)
            {
                if (EndpointAddressCodec.CanAdvertise(a) && !addrsList.Contains(a))
                    addrsList.Add(a);
            }
        }

        if (peer.ActiveEndPoint != null && EndpointAddressCodec.CanAdvertise(peer.ActiveEndPoint.Address) && !addrsList.Contains(peer.ActiveEndPoint.Address))
        {
            addrsList.Insert(0, peer.ActiveEndPoint.Address);
        }

        if (addrsList.Count == 0 && !string.IsNullOrEmpty(peer.OnionAddress))
        {
            addrsList.Add(IPAddress.Loopback);
        }

        if (addrsList.Count == 0 && peer.ActiveEndPoint?.Address is not { IsIPv6LinkLocal: true, ScopeId: > 0 })
            return false;

        var ports = new List<ushort>(peer.PortArray ?? []);
        if (peer.ActiveEndPoint != null && !peer.ActiveEndPoint.Address.IsIPv6LinkLocal && peer.ActiveEndPoint.Port > 0 &&
            !(peer.PreferredPort > 0 && Utilities.IsPrivateLanAddress(peer.ActiveEndPoint.Address)))
        {
            ushort activePort = (ushort)peer.ActiveEndPoint.Port;
            if (!ports.Contains(activePort))
            {
                ports.Add(activePort);
            }
        }
        var portArray = PortAdvertisementCodec.Normalize(ports);
        PortMode portMode = PortAdvertisementCodec.ResolveMode(portArray, peer.ConnectionFlags.PortMode);
        portArray = PortAdvertisementCodec.NormalizeForMode(portArray, portMode);

        peer.PortArray = portArray;
        peer.ConnectionFlags.MultipleIps = addrsList.Count > 1;
        peer.ConnectionFlags.PortMode = portMode;

        return AddOrUpdate(addrsList, portArray, peer.CertHash, peer.EcdhPublicKey, peer.Name, peer.OnionAddress, autoConnect, save, peer.NetworkType, peer.NostrPubKey ?? nostrPubKey, peer.ResumptionTicket, peer.ConnectionFlags, peer.PreferredPort, peer.WanCandidates, peer.WanRouteRevision);
    }

    public bool AddOrUpdate(IPAddress[] addresses, ushort[] portArray, byte[] certificate, bool save) =>
        AddOrUpdate((IEnumerable<IPAddress>)addresses, portArray, certificate, null, null, null, true, save);

    public bool AddOrUpdate(IPAddress[] addresses, ushort[] portArray, byte[] certificate, byte[]? ecdhPublicKey = null, bool save = true) =>
        AddOrUpdate((IEnumerable<IPAddress>)addresses, portArray, certificate, ecdhPublicKey, null, null, true, save);

    public bool AddOrUpdate(IEnumerable<IPAddress> addresses, ushort[] portArray, byte[] certificate, bool save) =>
        AddOrUpdate(addresses, portArray, certificate, null, null, null, true, save);

    public bool AddOrUpdate(IEnumerable<IPAddress> addresses, ushort[] portArray, byte[] certificate, byte[]? ecdhPublicKey = null, bool save = true) =>
        AddOrUpdate(addresses, portArray, certificate, ecdhPublicKey, null, null, true, save);

    public bool AddOrUpdate(IEnumerable<IPAddress> addresses, ushort[] portArray, byte[] certificate, byte[]? ecdhPublicKey = null, string? name = null, string? onionAddress = null, bool autoConnect = true, bool save = true, QuicPunch.NetworkType networkType = QuicPunch.NetworkType.Static, string? nostrPubKey = null, byte[]? resumptionTicket = null, ConnectionFlags? connectionFlags = null, ushort preferredPort = 0) =>
        AddOrUpdate(addresses, portArray, certificate, ecdhPublicKey, name, onionAddress, autoConnect, save,
            networkType, nostrPubKey, resumptionTicket, connectionFlags, preferredPort, null, 0);

    internal bool AddOrUpdate(IEnumerable<IPAddress> addresses, ushort[] portArray, byte[] certificate,
        string? name, string? onionAddress, bool autoConnect, QuicPunch.NetworkType networkType,
        bool? continuousWanSearch, PortMode? portMode, bool? lockEndpoints) =>
        AddOrUpdate(addresses, portArray, certificate, null, name, onionAddress, autoConnect, true,
            networkType, null, null, null, 0, null, 0, continuousWanSearch, portMode, lockEndpoints, manualEdit: true);

    private bool AddOrUpdate(IEnumerable<IPAddress> addresses, ushort[] portArray, byte[] certificate,
        byte[]? ecdhPublicKey, string? name, string? onionAddress, bool autoConnect, bool save,
        QuicPunch.NetworkType networkType, string? nostrPubKey, byte[]? resumptionTicket,
        ConnectionFlags? connectionFlags, ushort preferredPort, IPEndPoint[]? wanCandidates, long wanRouteRevision,
        bool? continuousWanSearch = null, PortMode? portMode = null, bool? lockEndpoints = null, bool manualEdit = false)
    {
        ThrowIfDisposed();

        bool added;
        bool modified;
        SavedPeer savedPeerToNotify;
        SavedPeer? old;

        lock (_sync)
        {
            if (!_peers.TryGetValue(Key(certificate), out old))
            {
                var normalizedAddresses = NormalizeAddresses(addresses);
                if (portMode is { } selectedMode)
                {
                    connectionFlags = new ConnectionFlags
                    {
                        IsTor = networkType == QuicPunch.NetworkType.Tor,
                        MultipleIps = normalizedAddresses.Length > 1,
                        PortMode = selectedMode
                    };
                }
                var peer = new SavedPeer(normalizedAddresses, portArray, certificate, ecdhPublicKey, name, onionAddress, autoConnect, networkType, nostrPubKey, resumptionTicket, connectionFlags)
                {
                    Trusted = ExplicitTrust?.Contains(certificate) == true,
                    ContinuousWanSearch = continuousWanSearch == true,
                    ConnectionPaused = _pausedUnsaved.Contains(new Guid(System.IO.Hashing.XxHash128.Hash(certificate))),
                    LockEndpoints = lockEndpoints == true,
                    PreferredPort = preferredPort,
                    WanCandidates = wanCandidates,
                    WanRouteRevision = wanRouteRevision
                };
                _peers[peer.Key] = peer;
                savedPeerToNotify = peer;
                added = true;
                modified = false;
                UpdateCacheLocked();
            }
            else
            {
                if (wanRouteRevision > 0 && wanRouteRevision < old.WanRouteRevision) return false;
                string? mergedNostrPubKey = !string.IsNullOrWhiteSpace(nostrPubKey) ? nostrPubKey : old.NostrPubKey;
                byte[]? mergedEcdh = ecdhPublicKey is { Length: > 0 } ? ecdhPublicKey.ToArray() : old.EcdhPublicKey;
                string? mergedName = !string.IsNullOrWhiteSpace(name) ? name : old.Name;
                string? mergedOnion = !string.IsNullOrWhiteSpace(onionAddress) ? onionAddress : old.OnionAddress;
                byte[]? mergedTicket = resumptionTicket is { Length: > 0 } ? resumptionTicket.ToArray() : old.ResumptionTicket;
                var mergedFlags = connectionFlags ?? old.ConnectionFlags;

                // A full port advertisement can also withdraw the previous preferred port.
                var mergedPeer = old with
                {
                    EcdhPublicKey = mergedEcdh,
                    Name = mergedName,
                    NostrPubKey = mergedNostrPubKey,
                    ResumptionTicket = mergedTicket,
                    AutoConnect = manualEdit || !old.LockEndpoints ? autoConnect : old.AutoConnect,
                    ContinuousWanSearch = continuousWanSearch ?? old.ContinuousWanSearch,
                    LockEndpoints = lockEndpoints ?? old.LockEndpoints,
                    WanRouteRevision = Math.Max(wanRouteRevision, old.WanRouteRevision)
                };
                if (manualEdit || !old.LockEndpoints)
                {
                    var normalizedAddresses = NormalizeAddresses(addresses);
                    var flags = new ConnectionFlags(mergedFlags.RawValue);
                    if (manualEdit)
                    {
                        flags.MultipleIps = normalizedAddresses.Length > 1;
                        flags.PortMode = portMode ?? flags.PortMode;
                    }
                    var ports = PortAdvertisementCodec.Normalize(portArray);
                    flags.PortMode = PortAdvertisementCodec.ResolveMode(ports, flags.PortMode);
                    ports = PortAdvertisementCodec.NormalizeForMode(ports, flags.PortMode);
                    bool editedEndpoints = manualEdit && (!old.Addresses.SequenceEqual(normalizedAddresses) ||
                        !old.PortArray.SequenceEqual(ports) || old.ConnectionFlags.PortMode != flags.PortMode ||
                        !string.Equals(old.OnionAddress, mergedOnion, StringComparison.OrdinalIgnoreCase));
                    if (editedEndpoints) flags.HasHostPort = false;

                    mergedPeer = mergedPeer with
                    {
                        Addresses = normalizedAddresses,
                        PortArray = ports,
                        OnionAddress = mergedOnion,
                        ConnectionFlags = flags,
                        NetworkType = networkType,
                        PreferredPort = editedEndpoints ? (ushort)0 : connectionFlags != null || preferredPort > 0 ? preferredPort : old.PreferredPort,
                        WanCandidates = editedEndpoints ? null : wanCandidates ?? old.WanCandidates
                    };
                }
                if (!old.SameValue(mergedPeer))
                {
                    _peers[mergedPeer.Key] = mergedPeer;
                    savedPeerToNotify = mergedPeer;
                    added = false;
                    modified = true;
                    UpdateCacheLocked();
                }
                else return false;
            }
        }

        if (save && manualEdit)
        {
            try { Save(); }
            catch
            {
                lock (_sync)
                {
                    if (_peers.TryGetValue(savedPeerToNotify.Key, out var current) && ReferenceEquals(current, savedPeerToNotify))
                    {
                        if (old == null) _peers.Remove(savedPeerToNotify.Key);
                        else _peers[old.Key] = old;
                        UpdateCacheLocked();
                    }
                }
                throw;
            }
        }
        if (added) Safe(() => PeerAdded?.Invoke(savedPeerToNotify.Copy(), false));
        if (modified) Safe(() => PeerModified?.Invoke(savedPeerToNotify.Copy(), false));
        if (save && !manualEdit) Save();

        return true;
    }

    public bool IsConnectionPaused(Guid peerId)
    {
        lock (_sync) return _pausedSaved.Contains(peerId) || _pausedUnsaved.Contains(peerId);
    }

    // Disconnect is independent of the contact's preferred automatic connection policy.
    // Do not create a saved contact merely because a temporary peer was disconnected.
    internal void SetConnectionPaused(Guid peerId, bool paused)
    {
        ThrowIfDisposed();
        SavedPeer updated;
        lock (_sync)
        {
            if ((_pausedSaved.Contains(peerId) || _pausedUnsaved.Contains(peerId)) == paused) return;
            var contact = _peers.Values.FirstOrDefault(p => p.PeerId == peerId);
            if (contact == null)
            {
                if (paused) _pausedUnsaved.Add(peerId);
                else _pausedUnsaved.Remove(peerId);
                return;
            }
            _pausedUnsaved.Remove(peerId);
            updated = contact with { ConnectionPaused = paused };
            _peers[updated.Key] = updated;
            UpdateCacheLocked();
        }
        try { Save(); }
        catch
        {
            lock (_sync)
            {
                if (_peers.TryGetValue(updated.Key, out var current) && current.ConnectionPaused == paused)
                    _peers[updated.Key] = current with { ConnectionPaused = !paused };
                UpdateCacheLocked();
            }
            throw;
        }
        Safe(() => PeerModified?.Invoke(updated.Copy(), false));
    }

    public bool ToggleAutoConnect(byte[] certificate, bool autoConnect, bool save = true, bool? continuousWanSearch = null)
    {
        ThrowIfDisposed();
        if (certificate is null || certificate.Length == 0)
            return false;

        SavedPeer? updated = null;
        lock (_sync)
        {
            if (_peers.TryGetValue(Key(certificate), out var old))
            {
                bool continuous = old.NetworkType != QuicPunch.NetworkType.Tor &&
                    (continuousWanSearch ?? old.ContinuousWanSearch);
                if (old.AutoConnect == autoConnect && old.ContinuousWanSearch == continuous)
                    return true;

                updated = old with { AutoConnect = autoConnect, ContinuousWanSearch = continuous };
                _peers[updated.Key] = updated;
                UpdateCacheLocked();
            }
        }

        if (updated is not null)
        {
            Safe(() => PeerModified?.Invoke(updated.Copy(), false));
            if (save) Save();
            return true;
        }

        return false;
    }

    public bool Remove(byte[] certificate, bool save = true)
    {
        ThrowIfDisposed();

        if (certificate is null || certificate.Length == 0)
            return false;

        SavedPeer? removed;

        lock (_sync)
        {
            if (_peers.Remove(Key(certificate), out removed))
            {
                UpdateCacheLocked();
            }
        }

        if (removed is null)
            return false;

        Safe(() => PeerRemoved?.Invoke(removed.Copy(), false));

        if (save)
            SaveOverwrite();

        return true;
    }




    public void Load() => Reload(false, true);

    public void Save()
    {
        ThrowIfDisposed();

        try
        {
            Dictionary<string, SavedPeer> merged;
            Dictionary<string, SavedPeer> expected;

            using (FileLock())
            {
                merged = ReadUnlocked();

                lock (_sync)
                    expected = new(_peers, StringComparer.Ordinal);
                foreach (var p in expected.Values)
                    merged[p.Key] = p.Copy();

                WriteUnlocked(merged);
            }

            Apply(merged, false, expected);
            _last = Fingerprint();
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex);
            throw;
        }
    }

    public void SaveOverwrite()
    {
        ThrowIfDisposed();

        try
        {
            Dictionary<string, SavedPeer> snapshot;

            using (FileLock())
            {
                lock (_sync)
                    snapshot = _peers.ToDictionary(x => x.Key, x => x.Value.Copy(), StringComparer.Ordinal);
                WriteUnlocked(snapshot);
            }

            _last = Fingerprint();
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex);
            throw;
        }
    }

    private void Reload(bool external, bool rethrow)
    {
        try
        {
            Dictionary<string, SavedPeer> data;
            Dictionary<string, SavedPeer> expected;

            using (FileLock())
            {
                lock (_sync)
                    expected = new(_peers, StringComparer.Ordinal);
                data = ReadUnlocked();
            }

            Apply(data, external, expected);
            _last = Fingerprint();
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex);
            if (rethrow) throw;
        }
    }

    private void Apply(Dictionary<string, SavedPeer> next, bool external, Dictionary<string, SavedPeer> expected)
    {
        List<SavedPeer> added = [];
        List<SavedPeer> modified = [];
        List<SavedPeer> removed = [];

        lock (_sync)
        {
            foreach (var (k, p) in next)
            {
                expected.TryGetValue(k, out var snapshot);
                _peers.TryGetValue(k, out var old);
                // A local edit may have arrived after the disk snapshot.
                if (!ReferenceEquals(snapshot, old)) continue;
                if (old == null) added.Add(p.Copy());
                else if (!old.SameValue(p)) modified.Add(p.Copy());
                else continue;
                _peers[k] = p.Copy();
            }

            foreach (var (k, p) in expected)
            {
                if (!next.ContainsKey(k) && _peers.TryGetValue(k, out var current) && ReferenceEquals(current, p))
                {
                    removed.Add(p.Copy());
                    _peers.Remove(k);
                }
            }

            UpdateCacheLocked();
        }

        foreach (var p in added) Safe(() => PeerAdded?.Invoke(p.Copy(), external));
        foreach (var p in modified) Safe(() => PeerModified?.Invoke(p.Copy(), external));
        foreach (var p in removed) Safe(() => PeerRemoved?.Invoke(p.Copy(), external));

        Safe(() => PeersLoaded?.Invoke(SavedPeers, external));
    }

    private void UpdateCacheLocked()
    {
        _cachedPeers = _peers.Values.ToArray();
        _pausedSaved.Clear();
        foreach (var peer in _cachedPeers)
            if (peer.ConnectionPaused) _pausedSaved.Add(peer.PeerId);
    }

    private Dictionary<string, SavedPeer> ReadUnlocked()
    {
        if (!File.Exists(_path))
            return new(StringComparer.Ordinal);

        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var db = JsonSerializer.Deserialize(fs, PeerStoreJsonContext.Default.Db) ?? new Db();

        if (_name == "peers.v2.db" ? db.Version != 5 : db.Version is < 1 or > 4)
            throw new InvalidDataException($"VersiÃ³n no soportada: {db.Version}");

        var result = new Dictionary<string, SavedPeer>(StringComparer.Ordinal);

        foreach (var r in db.SavedPeers)
        {
            var ips = r.Ips is { Length: > 0 }
                ? r.Ips
                : !string.IsNullOrWhiteSpace(r.Ip)
                    ? new[] { r.Ip }
                    : r.Ips is [] && db.Version >= 4 ? [] : throw new InvalidDataException("Peer row does not contain any IP address.");

            int minP = (r.Port is not null && r.Ips is not { Length: > 0 } ? r.Port.Value : r.MinPort).GetValueOrDefault();
            int maxP = (r.Port is not null && r.Ips is not { Length: > 0 } ? r.Port.Value : r.MaxPort).GetValueOrDefault(minP);
            var certHash = Convert.FromBase64String(r.CertHash);
            var ecdhPublicKey = !string.IsNullOrWhiteSpace(r.EcdhPublicKey) ? Convert.FromBase64String(r.EcdhPublicKey) : null;
            var resumptionTicket = !string.IsNullOrWhiteSpace(r.ResumptionTicket) ? Convert.FromBase64String(r.ResumptionTicket) : null;
            var addresses = ParseAddresses(ips);

            ushort[] portArray = r.Ports is { Length: > 0 }
                ? r.Ports
                : (minP == maxP
                    ? (minP > 0 ? [(ushort)minP] : [])
                    : minP > 0 && maxP >= minP && maxP <= ushort.MaxValue
                        ? [(ushort)minP, (ushort)maxP]
                        : []);

            var legacyNetworkType = r.NetworkType;
            var flags = r.ConnectionFlags is byte rawFlags
                ? new ConnectionFlags(rawFlags)
                : new ConnectionFlags
                {
                    IsTor = !string.IsNullOrWhiteSpace(r.OnionAddress) || (db.Version == 1 && legacyNetworkType == 4),
                    MultipleIps = addresses.Length > 1 || (db.Version == 1 && legacyNetworkType is 2 or 3),
                    PortMode = db.Version == 1 && legacyNetworkType == 1
                        ? PortMode.Multiple
                        : minP == maxP ? PortMode.Single : PortMode.Range,
                    IsNat = db.Version == 1 && legacyNetworkType is 1 or 2 or 3
                };
            var netType = flags.IsTor ? QuicPunch.NetworkType.Tor : QuicPunch.NetworkType.Static;

            var p = new SavedPeer(addresses, portArray, certHash, ecdhPublicKey, r.Name, r.OnionAddress, r.AutoConnect, netType, r.NostrPubKey, resumptionTicket, flags)
            {
                PreferredPort = r.PreferredPort,
                ContinuousWanSearch = r.ContinuousWanSearch,
                ConnectionPaused = r.ConnectionPaused,
                LockEndpoints = r.LockEndpoints,
                WanCandidates = r.WanCandidates == null ? null : EndpointAddressCodec.ParseWanCandidates(r.WanCandidates),
                WanRouteRevision = Math.Max(0, r.WanRouteRevision),
                LastConnectedUtc = r.LastConnectedUtc,
                LastAuthenticatedActivityUtc = r.LastAuthenticatedActivityUtc,
                LastKnownIp = IPAddress.TryParse(r.LastKnownIp, out var lastIp) && EndpointAddressCodec.CanAdvertise(lastIp) ? lastIp.ToString() : null,
                LastUsedUtc = r.LastUsedUtc,
                UsageCount = Math.Max(0, r.UsageCount),
                Trusted = r.Trusted && !r.NeedsNewInvitation,
                NeedsNewInvitation = r.NeedsNewInvitation,
                PreviousContactId = r.PreviousContactId,
                AutomaticPermissions = (r.AutomaticPermissions ?? []).Where(SupportedAutomaticPermissions.Contains).Distinct(StringComparer.Ordinal).ToArray(),
                Profile = db.Version >= 3 && Enum.IsDefined(r.Profile) ? r.Profile : PeerProfile.Friend
            };

            result[p.Key] = p;
        }

        return result;
    }

    private void WriteUnlocked(Dictionary<string, SavedPeer> peers)
    {
        var tmp = Path.Combine(_dir, $".{_name}.{Guid.NewGuid():N}.tmp");

        var db = new Db
        {
            Version = _name == "peers.v2.db" ? 5 : 4,
            SavedPeers = peers.Values
                .OrderBy(p => p.Addresses.FirstOrDefault()?.ToString(), StringComparer.Ordinal)
                .ThenBy(p => p.PortArray.Length > 0 ? p.PortArray[0] : 0)
                .ThenBy(p => Convert.ToBase64String(p.CertHash), StringComparer.Ordinal)
                .Select(p => new Row
                {
                    Ips = p.Addresses.Where(EndpointAddressCodec.CanAdvertise).Select(a => a.ToString()).ToArray(),
                    Ports = p.PortArray,
                    PreferredPort = p.PreferredPort,
                    WanCandidates = p.WanCandidates?.Select(ep => ep.ToString()).ToArray(),
                    WanRouteRevision = p.WanRouteRevision,
                    LastConnectedUtc = p.LastConnectedUtc,
                    LastAuthenticatedActivityUtc = p.LastAuthenticatedActivityUtc,
                    LastKnownIp = p.LastKnownIp,
                    LastUsedUtc = p.LastUsedUtc,
                    UsageCount = p.UsageCount,
                    CertHash = Convert.ToBase64String(p.CertHash),
                    Name = p.Name,
                    OnionAddress = p.OnionAddress,
                    AutoConnect = p.AutoConnect,
                    ContinuousWanSearch = p.ContinuousWanSearch,
                    ConnectionPaused = p.ConnectionPaused,
                    LockEndpoints = p.LockEndpoints,
                    Trusted = p.Trusted,
                    NeedsNewInvitation = p.NeedsNewInvitation,
                    PreviousContactId = p.PreviousContactId,
                    AutomaticPermissions = p.AutomaticPermissions,
                    Profile = p.Profile,
                    EcdhPublicKey = p.EcdhPublicKey != null ? Convert.ToBase64String(p.EcdhPublicKey) : null,
                    NetworkType = (int)p.NetworkType,
                    ConnectionFlags = p.ConnectionFlags.RawValue,
                    NostrPubKey = p.NostrPubKey,
                    ResumptionTicket = p.ResumptionTicket != null ? Convert.ToBase64String(p.ResumptionTicket) : null
                })
                .ToList()
        };

        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(fs, db, PeerStoreJsonContext.Default.Db);
                fs.Flush(true);
            }

            if (File.Exists(_path))
                File.Replace(tmp, _path, null);
            else
                File.Move(tmp, _path);
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    private FileStream FileLock()
    {
        var until = DateTime.UtcNow + _lockTimeout;
        Exception? last = null;

        while (DateTime.UtcNow < until)
        {
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                Thread.Sleep(50);
            }
        }

        throw new TimeoutException($"No se pudo bloquear el almacÃ©n de peers: {_path}", last);
    }

    private void StartWatcher()
    {
        _debounce = new Timer(_ =>
        {
            if (!_disposed && Fingerprint() != _last)
                Reload(true, false);
        });

        _watcher = new FileSystemWatcher(_dir, _name)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };

        FileSystemEventHandler changed = (_, _) => _debounce.Change(300, Timeout.Infinite);
        RenamedEventHandler renamed = (_, _) => _debounce.Change(300, Timeout.Infinite);

        _watcher.Created += changed;
        _watcher.Changed += changed;
        _watcher.Deleted += changed;
        _watcher.Renamed += renamed;
        _watcher.Error += (_, e) => Error?.Invoke(e.GetException());
        _watcher.EnableRaisingEvents = true;
    }

    private (bool Exists, long Length, long Ticks) Fingerprint()
    {
        var f = new FileInfo(_path);
        return f.Exists ? (true, f.Length, f.LastWriteTimeUtc.Ticks) : default;
    }

    private static string Key(byte[] certificate) => Convert.ToBase64String(certificate);

    private static IPAddress[] ParseAddresses(IEnumerable<string> ips)
    {
        var addresses = new List<IPAddress>();

        foreach (var ip in ips)
        {
            if (!IPAddress.TryParse(ip, out var address))
                throw new InvalidDataException($"Invalid peer IP address: {ip}");

            addresses.Add(address);
        }

        return NormalizeAddresses(addresses);
    }

    private static IPAddress[] NormalizeAddresses(IEnumerable<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        var result = addresses
            .Select(a => a ?? throw new ArgumentException("IP address entries cannot be null.", nameof(addresses)))
            .GroupBy(a => a.ToString(), StringComparer.Ordinal)
            .Select(g => CloneAddress(g.First()))
            .OrderBy(a => a.ToString(), StringComparer.Ordinal)
            .ToArray();

        if (result.Length == 0)
            throw new ArgumentException("At least one IP address is required.", nameof(addresses));

        return result;
    }

    private static IPAddress CloneAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        var clone = new IPAddress(address.GetAddressBytes());

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            clone.ScopeId = address.ScopeId;

        return clone;
    }


    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { Error?.Invoke(ex); }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _watcher?.Dispose();
        _debounce?.Dispose();
    }
}
