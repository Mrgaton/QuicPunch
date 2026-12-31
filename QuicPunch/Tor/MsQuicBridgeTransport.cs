using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using QuicPunch.Datagrams;
using QuicPunch.Helpers;

namespace QuicPunch;

/// <summary>
/// Owned Windows/Linux/Android transport backed by the public MsQuic API. Pins peers by
/// the scoped ML-DSA root and authorizes stream zero before exposing the transport.
/// </summary>
internal sealed partial class MsQuicBridgeTransport : IQuicConnectionTransport
{
    internal AuthorizedPeer? Authorization { get; private set; }
    internal IAsyncDisposable? Tunnel { get; set; }
    /// <summary>Set when this connection travels over several paths. MsQuic itself then only uses loopback.</summary>
    internal Multipath.MultipathLink? Paths { get; private init; }
    /// <summary>False while the connection attempt may still reuse them.</summary>
    internal bool OwnsPaths { get; set; }
    public QuicPunch.TransportType TransportType => Tunnel == null ? QuicPunch.TransportType.Wan : QuicPunch.TransportType.Tor;
    private PqIdentity? _device;
    private byte[]? _remoteDer;
    private Timer? _deadline;
    private void Recheck(string? changed)
    {
        var local = _device;
        if (local == null || _remoteDer == null || (changed != null && changed != Convert.ToHexString(_pin) &&
            changed != Convert.ToHexString(local.Pin))) return;
        try { if (local.Accepts(_pin,_remoteDer) && local.Accepts(local.Pin,local.Certificate)) return; }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException or InvalidDataException) { }
        _ = DisposeAsync();
    }
    private PeerAuthentication? _authentication;
    private byte[] _pin = [];
    private nint _context;
    private readonly IPEndPoint? _remote;
    private IPEndPoint? _currentRemote;
    private readonly string _targetHost;
    private X509Certificate2? _peerCertificate;
    private readonly ConcurrentDictionary<MsQuicBridgeStream, byte> _streams = new();
    private readonly object _nativeGate = new();
    private readonly NativeWaitSignal? _connectionSignal;
    private MsQuicBridgeDatagramChannel? _datagramChannel;
    private readonly CategorizedDatagramProtocol _datagrams = new();

    private MsQuicBridgeTransport(nint context, IPEndPoint? remote, string targetHost)
    {
        _context = context;
        _remote = remote;
        _targetHost = targetHost;
        _connectionSignal = NativeWaitSignal.TryRegister(context, MsQuicBridgeNative.SetConnectionSignal);
    }

    private static readonly Lazy<bool> _maskSupported = new(() =>
    {
        try { return MsQuicBridgeNative.MaskSupported() == 1; }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return false; }
    });
    /// <summary>The native libraries can hide QUIC headers from observers (msquic-mask.patch).</summary>
    internal static bool MaskSupported => _maskSupported.Value;

    public static MsQuicBridgeTransport Create(PqIdentity ownCertificate, byte[] peerCertificateHash,
        IPEndPoint? remote = null, string targetHost = QuicPunchConnection.NoServerName, PeerAuthentication? authentication = null, byte[]? mask = null,
        Multipath.MultipathLink? paths = null)
    {
        ArgumentNullException.ThrowIfNull(peerCertificateHash);
        if (peerCertificateHash.Length != 32)
            throw new ArgumentException("The peer certificate hash must be 32 bytes.", nameof(peerCertificateHash));
        byte[] pfx = ownCertificate.ExportDevicePfx();
        nint context;
        try { context = MsQuicBridgeNative.Create(pfx, (uint)pfx.Length, peerCertificateHash, (uint)peerCertificateHash.Length, remote == null ? 1 : 0, ownCertificate.Scope); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(pfx); }
        if (context == 0) throw new InvalidOperationException("MsQuic could not initialize its TLS credentials.");
        var policy = MsQuicTuner.DefaultPolicy;
        if (ownCertificate.Scope==2) policy = policy with { MigrationEnabled=false };
        // Loopback accepts any size, but the packets must fit in every path: 1220 bytes of UDP, and with the number
        // that the link adds when it shares the load, the 1232 that every IPv6 network accepts.
        if (paths != null) policy = policy with { MinimumMtu=1248, MaximumMtu=1248, EcnEnabled=false, MigrationEnabled=false };
        var requested = policy.Native;
        if (MsQuicBridgeNative.Configure(context, in requested)==0 ||
            MsQuicBridgeNative.ReadPolicy(context,0,out var actual,requested.Size)==0 ||
            !requested.Values().SequenceEqual(actual.Values()))
        {
            MsQuicBridgeNative.Close(context);
            throw new InvalidOperationException("Native QUIC configuration rejected.");
        }
        if (mask != null && (mask.Length != 32 || MsQuicBridgeNative.SetMask(context, mask) == 0))
        {
            MsQuicBridgeNative.Close(context);
            throw new InvalidOperationException("Native QUIC masking rejected.");
        }
        return new MsQuicBridgeTransport(context, remote, targetHost)
        {
            InitialPolicy = policy, Paths = paths, _device = ownCertificate, _pin = peerCertificateHash.ToArray(),
            _authentication = authentication ?? PeerAuthentication.Direct
        };
    }

    public void Listen(ushort port)
    {
        int status;
        // Con el certificado de Tor (ámbito 2), la biblioteca nativa solo escucha en este equipo.
        if (_device?.Scope != 2) SecureNetwork.GuardDirect(this, CloseDirect);
        lock (_nativeGate) status = MsQuicBridgeNative.Listen(Context, port);
        if (status != 0) throw new IOException($"MsQuic listener failed: 0x{status:X8}.");
    }

    /// <summary>The network side belongs to <see cref="Paths"/>.</summary>
    internal void ListenLocal()
    {
        int status;
        SecureNetwork.GuardDirect(this, CloseDirect);
        lock (_nativeGate) status = MsQuicBridgeNative.ListenLocal(Context, 0);
        if (status != 0) throw new IOException($"MsQuic local listener failed: 0x{status:X8}.");
    }

    private static void CloseDirect(MsQuicBridgeTransport transport) => _ = transport.DisposeAsync().AsTask();

    public void Connect(IPEndPoint remote, ushort localPort)
    {
        int status;
        // Normalize mapped IPv4 before selecting the native socket family.
        IPAddress address = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
        if (Paths != null || !IPAddress.IsLoopback(address)) SecureNetwork.GuardDirect(this, CloseDirect);
        lock (_nativeGate)
            status = address.IsIPv6LinkLocal
                ? MsQuicBridgeNative.ConnectScoped(Context, address.GetAddressBytes(), (uint)address.ScopeId, (ushort)remote.Port, localPort, _targetHost)
                : MsQuicBridgeNative.Connect(Context, address.ToString(), (ushort)remote.Port, localPort, _targetHost);
        if (status != 0) throw ConnectionFailure("start", status);
    }

    public async Task WaitConnectedAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int status;
            Task? changed;
            lock (_nativeGate)
            {
                changed = _connectionSignal?.WaitTask;
                status = MsQuicBridgeNative.WaitConnected(Context, 0);
            }
            if (status == 0)
            {
                if (Authorization != null) return;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                var binding = new byte[32];
                try
                {
                    byte[] der;
                    lock (_nativeGate)
                    {
                        if (NegotiatedTlsGroup != 4588 || NegotiatedApplicationProtocol.ToString() != "quicnet/2" ||
                            MsQuicBridgeNative.Binding(Context, binding) != 1)
                            throw new CryptographicException("Missing hybrid TLS channel binding.");
                        der = MsQuicBridgeNative.TryGetPeerCertificate(Context) ?? throw new CryptographicException("Missing credential.");
                    }
                    bool server = _remote == null;
                    await using var lane = server ? await AcceptCoreAsync(deadline.Token).ConfigureAwait(false)
                        : await OpenCoreAsync(QuicStreamType.Bidirectional,deadline.Token).ConfigureAwait(false);
                    var (authorized, signingDevice) = await _authentication!.AuthenticateAsync(lane, server, _device!, der, _pin, binding, deadline.Token).ConfigureAwait(false);
                    lock (_nativeGate)
                    {
                        _remoteDer = signingDevice;
                        _device!.TrustChanged += Recheck;
                        if (!_device.Accepts(_pin,signingDevice,commit:true) || !_device.Accepts(_device.Pin,_device.Certificate) ||
                            _authentication.StillAllowed?.Invoke() == false)
                            throw new CryptographicException("Revoked peer.");
                        _deadline = new Timer(_ => Recheck(null),null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(1));
                        if (MsQuicBridgeNative.Authorize(Context) != 1) throw new CryptographicException("Stale session.");
                        Authorization = authorized;
                        LastSettings = ApplyPolicy(InitialPolicy);
                        var channel = new MsQuicBridgeDatagramChannel(Context, Paths);
                        channel.OnDatagramReceived += OnRawDatagramReceived;
                        channel.OnPeerAddressChanged += address => Volatile.Write(ref _currentRemote, address);
                        _datagramChannel = channel;
                    }
                    QuicPunchLog.Info("[QUIC TLS] quicnet/2 X25519MLKEM768, ML-DSA-65 and channel binding verified.");
                    return;
                }
                catch { await DisposeAsync().ConfigureAwait(false); throw; }
                finally
                {
                    CryptographicOperations.ZeroMemory(binding);
                    _authentication = null;
                }
            }
            if (status != -3) throw ConnectionFailure("establishment", status);
            await (changed?.WaitAsync(token) ?? Task.Delay(10, token)).ConfigureAwait(false);
        }
    }

    internal sealed class AddressUnavailableException(string message) : IOException(message);

    internal static IOException ConnectionFailure(string stage, int status)
    {
        const int windowsUnreachable = unchecked((int)0x800704D0);
        const int posixUnreachable = 113;
        string detail = status is windowsUnreachable or posixUnreachable ? "UDP destination unreachable, " : "";
        string message = $"MsQuic connection {stage} failed ({detail}status 0x{status:X8}).";
        // HRESULT_FROM_WIN32(WSAEADDRNOTAVAIL) or EADDRNOTAVAIL on Linux/Android.
        return status is unchecked((int)0x80072741) or 99
            ? new AddressUnavailableException(message) : new IOException(message);
    }

    public EndPoint? LocalEndPoint => Paths != null ? Paths.LocalEndPoint : NativeLocalEndPoint;
    internal IPEndPoint? NativeLocalEndPoint
    {
        get { lock (_nativeGate) return _context == 0 ? null : MsQuicBridgeNative.TryGetAddress(_context, remote: false); }
    }
    public EndPoint? RemoteEndPoint
    {
        get { if (Paths != null) return Paths.RemoteEndPoint; lock (_nativeGate) return (_context == 0 ? null : MsQuicBridgeNative.TryGetAddress(_context, remote: true)) ?? Volatile.Read(ref _currentRemote) ?? _remote; }
    }
    public string TargetHostName => _targetHost;
    public bool IsClosed { get { lock (_nativeGate) return _context == 0 || MsQuicBridgeNative.IsStopped(_context) != 0; } }
    public SslApplicationProtocol NegotiatedApplicationProtocol =>
        TryReadTls(out string alpn, out _) && !string.IsNullOrEmpty(alpn) ? new(alpn) : default;
    public System.Security.Authentication.SslProtocols SslProtocol => System.Security.Authentication.SslProtocols.Tls13;
    public System.Net.Security.TlsCipherSuite NegotiatedCipherSuite =>
        TryReadTls(out _, out ushort cipher) ? (System.Net.Security.TlsCipherSuite)cipher : default;
    /// <summary>The certificate the peer actually presented and that passed pinning.</summary>
    public X509Certificate? RemoteCertificate
    {
        get
        {
            if (Volatile.Read(ref _peerCertificate) is { } cached) return cached;
            byte[]? der;
            lock (_nativeGate) der = _context == 0 ? null : MsQuicBridgeNative.TryGetPeerCertificate(_context);
            if (der == null) return null;
            var certificate = X509CertificateLoader.LoadCertificate(der);
            return Interlocked.CompareExchange(ref _peerCertificate, certificate, null) ?? certificate;
        }
    }
    internal uint NegotiatedTlsGroup
    {
        get { lock (_nativeGate) return _context == 0 ? 0 : MsQuicBridgeNative.GetTlsGroup(_context); }
    }
    private bool TryReadTls(out string alpn, out ushort cipher)
    {
        byte[] bytes = new byte[32];
        int result;
        lock (_nativeGate)
        {
            if (_context == 0) { cipher = 0; alpn = string.Empty; return false; }
            result = MsQuicBridgeNative.GetTls(_context, bytes, bytes.Length, out cipher);
        }
        if (result == 0) { alpn = string.Empty; return false; }
        int length = Array.IndexOf(bytes, (byte)0);
        if (length < 0) length = bytes.Length;
        alpn = Encoding.ASCII.GetString(bytes, 0, length);
        return true;
    }
    public bool TryGetTelemetry(out QuicConnectionTelemetry telemetry)
    {
        ulong[] stats = new ulong[30];
        int result;
        lock (_nativeGate) result = _context == 0 ? 0 : MsQuicBridgeNative.GetStats(_context, stats, stats.Length);
        if (result == 0) { telemetry = null!; return false; }
        bool extended = result >= 2;
        telemetry = new QuicConnectionTelemetry
        {
            RttMs = stats[0] / 1000.0,
            MinRttMs = stats[1] / 1000.0,
            MaxRttMs = stats[2] / 1000.0,
            RttVarianceMs = stats[3] / 1000.0,
            PathMtu = (ushort)stats[4],
            SendTotalPackets = stats[5],
            SendSuspectedLostPackets = stats[6],
            SendSpuriousLostPackets = stats[7],
            SendTotalBytes = stats[8],
            RecvTotalPackets = stats[9],
            RecvTotalBytes = stats[10],
            RecvDroppedPackets = stats[11],
            RecvDecryptionFailures = stats[12],
            SendCongestionWindow = (uint)stats[13],
            CongestionAlgorithm = stats[20] <= 1 ? (QuicCongestionAlgorithm)stats[20] : null,
            XdpRequested = MsQuicTuner.IsXdpRequested,
            EcnCapable = extended ? stats[21] != 0 : null,
            EcnEnabled = extended && stats[22] <= 1 ? stats[22] != 0 : null,
            SendEcnCongestionCount = extended ? (uint)stats[23] : 0,
            SendRetransmittablePackets = extended ? stats[24] : 0,
            SendPersistentCongestionCount = extended ? (uint)stats[25] : 0,
            CorrelationId = extended ? stats[26] : null,
            PacingEnabled = extended && stats[27] <= 1 ? stats[27] != 0 : null,
            GreaseBitNegotiated = extended ? stats[28] != 0 : null,
            EncryptionOffloaded = extended ? stats[29] != 0 : null,
            SendCongestionCount = (uint)stats[14],
            RecvValidAckFrames = stats[15],
            RecvReorderedPackets = stats[16],
            RecvDuplicatePackets = stats[17],
            SendTotalStreamBytes = stats[18],
            RecvTotalStreamBytes = stats[19],
            SslProtocol = "Tls13",
            NegotiatedTlsGroup = NegotiatedTlsGroup,
            CipherSuite = NegotiatedCipherSuite.ToString(),
            Alpn = TryReadTls(out string alpn, out _) ? alpn : null,
            NativeLocalEndPoint = LocalEndPoint as IPEndPoint,
            NativeRemoteEndPoint = RemoteEndPoint as IPEndPoint
        };
        return true;
    }
    public IQuicDatagramChannel? DatagramChannel => Authorization == null ? null : _datagramChannel;
    internal bool UsesNativeReceiveSignals => _connectionSignal != null && _datagramChannel?.UsesNativeReceiveSignal == true;
    internal unsafe bool TryGetNative<T>(uint parameter, out T value) where T : unmanaged
    {
        T data = default; uint length = (uint)sizeof(T);
        lock (_nativeGate)
        {
            bool ok = _context != 0 && MsQuicBridgeNative.GetParam(_context, parameter, ref length, (nint)(&data)) != 0;
            value = data;
            return ok && length <= sizeof(T);
        }
    }
    internal unsafe bool TrySetNative<T>(uint parameter, T value) where T : unmanaged
    {
        lock (_nativeGate) return _context != 0 && MsQuicBridgeNative.SetParam(_context, parameter, (uint)sizeof(T), (nint)(&value)) != 0 &&
            TryGetNative<T>(parameter,out var actual) && EqualityComparer<T>.Default.Equals(value,actual);
    }
    internal bool Tune(int option, ulong a, ulong b = 0, ulong c = 0, ulong d = 0)
    {
        lock (_nativeGate)
        {
            if (_context==0 || MsQuicBridgeNative.Tune(_context,option,a,b,c,d)==0 || !ReadSettings(out var v)) return false;
            return option switch
            {
                0 => v.KeepAliveIntervalMs==a,
                1 => v.ConnFlowControlWindow==a && v.StreamRecvWindowDefault==b,
                2 => v.MinimumMtu==a && v.MaximumMtu==b && v.MtuDiscoverySearchCompleteTimeoutUs==c && v.MtuDiscoveryMissingProbeCount==d,
                _ => false
            };
        }
    }
    public bool TrySetDscp(QuicDscpPriority priority) => (byte)priority <= 63 && TrySetNative(MsQuicTuner.QuicParamConnSendDscp, (byte)priority);
    public bool TrySetCongestionControl(QuicCongestionAlgorithm algorithm) => TryGetTelemetry(out var t) && t.CongestionAlgorithm == algorithm;
    private void OnRawDatagramReceived(byte[] data)
    {
        // The multiplexer consumes the raw channel. Only decode application envelopes
        // here when the direct native datagram API actually has a receiver.
        if (!_datagrams.HasReceivers) return;
        if (Authorization is not { } authorization || _remoteDer is not { } signingDevice) return;
        var peer = new PeerInfo()
        {
            ActiveEndPoint = RemoteEndPoint as IPEndPoint
        };
        peer.SetDevice(signingDevice, _pin, authorization.Scope);
        _datagrams.Receive(data, peer);
    }

    public bool SendDatagram(ReadOnlySpan<byte> datagram) => DatagramChannel?.Send(datagram) ?? false;

    public bool SendCategorizedDatagram(byte category, ReadOnlySpan<byte> payload,
        Datagrams.QuicDatagramFlags flags = Datagrams.QuicDatagramFlags.None, uint sequenceNumber = 0) =>
        _datagrams.SendDatagram(DatagramChannel, category, payload, flags, sequenceNumber);

    public bool SendFrame(byte category, ReadOnlySpan<byte> frameData, bool isKeyFrame = false, int maxFragmentSize = 1200) =>
        _datagrams.SendFrame(DatagramChannel, category, frameData, isKeyFrame, maxFragmentSize);

    public void RegisterDatagramCategory(byte category, Action<PeerInfo, Datagrams.QuicDatagramMessage> handler) =>
        _datagrams.RegisterCategory(category, handler);

    public event Action<PeerInfo, Datagrams.QuicDatagramMessage>? OnCategorizedDatagramReceived
    {
        add => _datagrams.OnDatagramReceived += value;
        remove => _datagrams.OnDatagramReceived -= value;
    }

    public event Action<PeerInfo, byte, ReadOnlyMemory<byte>, bool>? OnFrameReceived
    {
        add => _datagrams.OnFrameReceived += value;
        remove => _datagrams.OnFrameReceived -= value;
    }

    public ValueTask<IQuicStreamTransport> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken = default) =>
        Authorization != null ? OpenCoreAsync(type,cancellationToken) : throw new InvalidOperationException("Not authenticated.");

    private async ValueTask<IQuicStreamTransport> OpenCoreAsync(QuicStreamType type, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MsQuicBridgeStream wrapper;
        lock (_nativeGate)
        {
            nint stream = MsQuicBridgeNative.OpenStream(Context, type == QuicStreamType.Bidirectional ? 1 : 0);
            if (stream == 0) throw new IOException("MsQuic could not open a stream.");
            wrapper = new MsQuicBridgeStream(this, stream, type, inbound: false);
            _streams.TryAdd(wrapper, 0);
        }
        try { await wrapper.WaitStartedAsync(cancellationToken).ConfigureAwait(false); return wrapper; }
        catch { wrapper.Abort(QuicAbortDirection.Both, 0); throw; }
    }

    public ValueTask<IQuicStreamTransport> AcceptInboundStreamAsync(CancellationToken cancellationToken = default) =>
        Authorization != null ? AcceptCoreAsync(cancellationToken) : throw new InvalidOperationException("Not authenticated.");

    private async ValueTask<IQuicStreamTransport> AcceptCoreAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? changed;
            lock (_nativeGate)
            {
                changed = _connectionSignal?.WaitTask;
                nint stream = MsQuicBridgeNative.AcceptStream(Context, 0);
                if (stream != 0)
                {
                    var type = MsQuicBridgeNative.StreamBidi(stream) != 0 ? QuicStreamType.Bidirectional : QuicStreamType.Unidirectional;
                    var wrapper = new MsQuicBridgeStream(this, stream, type, inbound: true);
                    _streams.TryAdd(wrapper, 0);
                    return wrapper;
                }
                if (MsQuicBridgeNative.IsStopped(Context) != 0) throw new IOException("MsQuic connection closed.");
            }
            await (changed?.WaitAsync(cancellationToken) ?? Task.Delay(10, cancellationToken)).ConfigureAwait(false);
        }
    }

    public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken = default) =>
        CloseCoreAsync(unchecked((ulong)errorCode));

    public ValueTask DisposeAsync() => CloseCoreAsync(0);

    private async ValueTask CloseCoreAsync(ulong errorCode)
    {
        nint context;
        MsQuicBridgeStream[] streams;
        lock (_nativeGate)
        {
            context = _context;
            if (context == 0) return;
            _context = 0;
            Authorization = null;
            _deadline?.Dispose();
            if (_device != null) _device.TrustChanged -= Recheck;
            _device = null;
            _connectionSignal?.Unregister(context, MsQuicBridgeNative.SetConnectionSignal);
            streams = _streams.Keys.ToArray();
        }
        // Streams already closed by their owner may still be delivering their last data.
        for (long started = Environment.TickCount64; MsQuicBridgeNative.ClosingStreams(context) > 0 &&
            Environment.TickCount64 - started < 1000;) await Task.Delay(10).ConfigureAwait(false);
        MsQuicBridgeNative.BeginClose(context, errorCode);
        foreach (MsQuicBridgeStream stream in streams) stream.Abort(QuicAbortDirection.Both, 0);
        if (_datagramChannel != null)
        {
            _datagramChannel.OnDatagramReceived -= OnRawDatagramReceived;
            await _datagramChannel.StopAsync().ConfigureAwait(false);
        }
        if (Tunnel != null) await Tunnel.DisposeAsync().ConfigureAwait(false);
        MsQuicBridgeNative.Close(context);
        if (Paths != null && OwnsPaths) await Paths.DisposeAsync().ConfigureAwait(false);
        _datagrams.Clear();
    }

    internal void Forget(MsQuicBridgeStream stream) => _streams.TryRemove(stream, out _);
    private nint Context => Volatile.Read(ref _context) is var value && value != 0 ? value : throw new ObjectDisposedException(nameof(MsQuicBridgeTransport));
}

internal sealed class MsQuicBridgeStream : Stream, IQuicStreamTransport
{
    internal unsafe bool TryGetStatistics(out QuicStreamStatistics stats)
    {
        QuicStreamStatistics value = default; uint length = (uint)sizeof(QuicStreamStatistics);
        lock (_nativeGate)
        {
            bool ok = _stream != 0 && MsQuicBridgeNative.StreamGetStats(_stream, ref length, (nint)(&value)) != 0;
            stats = value; return ok;
        }
    }
    internal async Task WaitStartedAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int status;
            Task progress;
            lock (_nativeGate)
            {
                progress = _writeSignal.WaitTask;
                status = MsQuicBridgeNative.StreamStartStatus(Handle);
            }
            if (status == 0) return;
            if (status != -3) throw new IOException("Native stream start failed or was blocked by peer flow control.");
            await progress.WaitAsync(ct).ConfigureAwait(false);
        }
    }
    private readonly MsQuicBridgeTransport _owner;
    private nint _stream;
    private readonly TaskCompletionSource _readsClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _writesClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly QuicStreamType _type;
    private readonly bool _inbound;
    private readonly object _nativeGate = new();
    private readonly NativeWaitSignal? _readSignal;
    private readonly NativeWaitSignal _writeSignal;
    private ushort _priority16 = 0x7fff;
    private int _writeCompletionStarted;

    internal MsQuicBridgeStream(MsQuicBridgeTransport owner, nint stream, QuicStreamType type, bool inbound)
    {
        _owner = owner; _stream = stream; _type = type; _inbound = inbound;
        _writeSignal = NativeWaitSignal.TryRegister(stream,MsQuicBridgeNative.SetStreamWriteSignal)
            ?? throw new PlatformNotSupportedException("Missing native write notification.");
        _readSignal = NativeWaitSignal.TryRegister(stream, MsQuicBridgeNative.SetStreamReadSignal);
    }

    public long Id { get { lock (_nativeGate) return (long)MsQuicBridgeNative.StreamId(Handle); } }
    public QuicStreamType Type => _type;
    public Stream Stream => this;
    public Task ReadsClosed => _readsClosed.Task;
    public Task WritesClosed => _writesClosed.Task;
    public byte Priority
    {
        get => (byte)(Priority16 >> 8);
        set => Priority16 = (ushort)((value << 8) | value);
    }
    public ushort Priority16
    {
        get
        {
            lock (_nativeGate) return _stream == 0 ? _priority16 : MsQuicBridgeNative.StreamGetPriority(_stream);
        }
        set
        {
            lock (_nativeGate)
            {
                _priority16 = value;
                if (_stream != 0) MsQuicBridgeNative.StreamSetPriority(_stream, value);
            }
        }
    }
    public override bool CanRead => _stream != 0 && (_type == QuicStreamType.Bidirectional || _inbound);
    public override bool CanWrite => _stream != 0 && (_type == QuicStreamType.Bidirectional || !_inbound);
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public void CompleteWrites()
    {
        lock (_nativeGate) MsQuicBridgeNative.StreamComplete(Handle);
        if (Interlocked.Exchange(ref _writeCompletionStarted, 1) == 0) _ = ObserveWritesClosedAsync();
    }

    private async Task ObserveWritesClosedAsync()
    {
        while (!_writesClosed.Task.IsCompleted)
        {
            int status;
            Task progress;
            lock (_nativeGate)
            {
                progress = _writeSignal.WaitTask;
                status = _stream == 0 ? -1 : MsQuicBridgeNative.StreamWritesClosed(_stream);
            }
            if (status > 0) { _writesClosed.TrySetResult(); return; }
            if (status < 0) { _writesClosed.TrySetCanceled(); return; }
            await progress.ConfigureAwait(false);
        }
    }

    public void Abort(QuicAbortDirection abortDirection, long errorCode)
    {
        // This bridge closes the stream as a unit. Mark the native abort first so
        // disposal does not keep sending stale media.
        lock (_nativeGate) { if (_stream != 0) MsQuicBridgeNative.StreamAbort(_stream, unchecked((ulong)errorCode)); }
        Dispose();
    }
    public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_nativeGate) { _ = Handle; }
        // StreamWrite already copied the caller's bytes into the bounded native
        // send queue. As with System.Net.Quic.QuicStream, there is no additional
        // managed buffer to flush. Draining SEND_COMPLETE here serializes every
        // application frame through the 5 ms poll timer and starves QUIC.
        // CompleteWrites / protocol acknowledgments provide ordered completion.
        return Task.CompletedTask;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count;
            Task? changed;
            lock (_nativeGate)
            {
                changed = _readSignal?.WaitTask;
                count = MsQuicBridgeNative.StreamRead(Handle, buffer.Span);
            }
            if (count == -3)
            {
                await (changed?.WaitAsync(cancellationToken) ?? Task.Delay(5, cancellationToken)).ConfigureAwait(false);
                continue;
            }
            if (count == -5)
            {
                // Other streams hold all the shared memory. The data waits in QUIC until some of it is free again.
                await Task.WhenAny(changed ?? Task.Delay(15, cancellationToken), Task.Delay(15, cancellationToken)).ConfigureAwait(false);
                continue;
            }
            if (count < 0) throw new IOException($"MsQuic stream read failed: {count}.");
            if (count == 0) _readsClosed.TrySetResult();
            return count;
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int length = Math.Min(64*1024,buffer.Length-offset);
            int written;
            Task progress;
            lock (_nativeGate)
            {
                progress = _writeSignal.WaitTask;
                written = MsQuicBridgeNative.WriteBlock(Handle,buffer.Span.Slice(offset,length));
            }
            if (written == -3)
            {
                await progress.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (written == -5)
            {
                // Other streams hold all the shared memory. Nothing announces to this one that it is free again.
                await Task.WhenAny(progress, Task.Delay(15, cancellationToken)).ConfigureAwait(false);
                continue;
            }
            if (written != length) throw new IOException($"MsQuic stream write failed: 0x{written:X8}.");
            offset += written;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        lock (_nativeGate)
        {
            nint handle = Interlocked.Exchange(ref _stream, 0);
            if (handle != 0) _writeSignal.Unregister(handle, MsQuicBridgeNative.SetStreamWriteSignal);
            if (handle != 0) _readSignal?.Unregister(handle, MsQuicBridgeNative.SetStreamReadSignal);
            if (handle != 0) MsQuicBridgeNative.StreamClose(handle);
        }
        _readsClosed.TrySetResult(); _writesClosed.TrySetCanceled();
        _owner.Forget(this);
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    private nint Handle => Volatile.Read(ref _stream) is var value && value != 0 ? value : throw new ObjectDisposedException(nameof(MsQuicBridgeStream));
}

// Callbacks complete an asynchronous task without entering a managed transport
// lock. Taking the task before inspecting native state avoids losing arrivals.
internal sealed class NativeWaitSignal
{
    private static int _unavailable;
    private GCHandle _handle;
    private TaskCompletionSource? _waiter;
    internal delegate void Register(nint native, nint notify, nint state);

    internal Task WaitTask =>
        (Volatile.Read(ref _waiter) ?? CreateWaiter()).Task;

    private TaskCompletionSource CreateWaiter()
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return Interlocked.CompareExchange(ref _waiter, waiter, null) ?? waiter;
    }

    internal static unsafe NativeWaitSignal? TryRegister(nint native, Register register)
    {
        if (Volatile.Read(ref _unavailable) != 0) return null;
        var signal = new NativeWaitSignal();
        signal._handle = GCHandle.Alloc(signal);
        try
        {
            register(native, (nint)(delegate* unmanaged<nint, void>)&Notify, GCHandle.ToIntPtr(signal._handle));
            return signal;
        }
        catch (EntryPointNotFoundException)
        {
            signal._handle.Free();
            Volatile.Write(ref _unavailable, 1);
            return null;
        }
    }

    internal void Unregister(nint native, Register register)
    {
        register(native, 0, 0);
        _handle.Free();
        Signal();
    }

    [UnmanagedCallersOnly]
    private static void Notify(nint state) => ((NativeWaitSignal)GCHandle.FromIntPtr(state).Target!).Signal();

    private void Signal() => Interlocked.Exchange(ref _waiter, null)?.TrySetResult();
}

internal static partial class MsQuicBridgeNative
{
    private const string Library = "qp_transport";
    [LibraryImport(Library, EntryPoint = "qp_initialize")] internal static partial int Initialize(int requestXdp);
    [LibraryImport(Library, EntryPoint = "qp_mask_supported")] internal static partial int MaskSupported();
    [LibraryImport(Library, EntryPoint = "qp_set_mask")] internal static partial int SetMask(nint context, byte[] key);
    [LibraryImport(Library, EntryPoint = "qp_stream_get_stats")] internal static partial int StreamGetStats(nint stream, ref uint length, nint output);
    [LibraryImport(Library, EntryPoint = "qp_configure_v2")] internal static partial int Configure(nint context, in NativePolicy policy);
    [LibraryImport(Library, EntryPoint = "qp_read_policy")] internal static partial int ReadPolicy(nint context,int active,out NativePolicy policy,uint size);
    [LibraryImport(Library, EntryPoint = "qp_get_param")] internal static partial int GetParam(nint context, uint parameter, ref uint length, nint value);
    [LibraryImport(Library, EntryPoint = "qp_set_param")] internal static partial int SetParam(nint context, uint parameter, uint length, nint value);
    [LibraryImport(Library, EntryPoint = "qp_global_get_param")] internal static partial int GlobalGetParam(uint parameter, ref uint length, nint value);
    [LibraryImport(Library, EntryPoint = "qp_tune")] internal static partial int Tune(nint context, int option, ulong a, ulong b, ulong c, ulong d);
    [LibraryImport(Library, EntryPoint = "qp_create_v2")] internal static partial nint Create(byte[] pfx, uint pfxLength, byte[] expected, uint expectedLength, int server, int scope);
    [LibraryImport(Library, EntryPoint = "qp_binding")] internal static partial int Binding(nint context, [Out] byte[] binding);
    [LibraryImport(Library, EntryPoint = "qp_authorize")] internal static partial int Authorize(nint context);
    [LibraryImport(Library, EntryPoint = "qp_listen")] internal static partial int Listen(nint context, ushort port);
    [LibraryImport(Library, EntryPoint = "qp_listen_local")] internal static partial int ListenLocal(nint context, ushort port);
    [LibraryImport(Library, EntryPoint = "qp_connect", StringMarshalling = StringMarshalling.Utf8)] internal static partial int Connect(nint context, string host, ushort port, ushort localPort, string? serverName);
    [LibraryImport(Library, EntryPoint = "qp_connect_scoped", StringMarshalling = StringMarshalling.Utf8)] internal static partial int ConnectScoped(nint context, byte[] address, uint scope, ushort port, ushort localPort, string serverName);
    [LibraryImport(Library, EntryPoint = "qp_get_peer_certificate")] private static partial int GetPeerCertificate(nint context, byte[]? output, int capacity);
    internal static byte[]? TryGetPeerCertificate(nint context)
    {
        int length = GetPeerCertificate(context, null, 0);
        if (length == 0 || length < -PqIdentity.MaxCertificate || length > PqIdentity.MaxCertificate) return null;
        byte[] der = new byte[Math.Abs(length)];
        return GetPeerCertificate(context, der, der.Length) == der.Length ? der : null;
    }
    [LibraryImport(Library, EntryPoint = "qp_wait_connected")] internal static partial int WaitConnected(nint context, int timeoutMs);
    [LibraryImport(Library, EntryPoint = "qp_migrate")] internal static partial int Migrate(nint context,ulong generation,byte[] address,uint length);
    [LibraryImport(Library, EntryPoint = "qp_set_path_signal")] internal static partial void SetPathSignal(nint context,nint notify,nint state);
    [LibraryImport(Library, EntryPoint = "qp_path_revision")] internal static partial ulong PathRevision(nint context);
    [LibraryImport(Library, EntryPoint = "qp_set_connection_signal")] internal static partial void SetConnectionSignal(nint context, nint notify, nint state);
    [LibraryImport(Library, EntryPoint = "qp_open_stream")] internal static partial nint OpenStream(nint context, int bidi);
    [LibraryImport(Library, EntryPoint = "qp_accept_stream")] internal static partial nint AcceptStream(nint context, int timeoutMs);
    [LibraryImport(Library, EntryPoint = "qp_stream_read")] private static unsafe partial int StreamRead(nint stream, byte* data, int capacity, int timeoutMs);
    internal static unsafe int StreamRead(nint stream, Span<byte> buffer)
    {
        fixed (byte* data = buffer) return StreamRead(stream, data, buffer.Length, 0);
    }
    [LibraryImport(Library, EntryPoint = "qp_set_stream_read_signal")] internal static partial void SetStreamReadSignal(nint stream, nint notify, nint state);
    [LibraryImport(Library, EntryPoint = "qp_stream_start_status")] internal static partial int StreamStartStatus(nint stream);
    [LibraryImport(Library, EntryPoint = "qp_set_stream_write_signal")] internal static partial void SetStreamWriteSignal(nint stream,nint notify,nint state);
    [LibraryImport(Library, EntryPoint = "qp_stream_write")] private static partial int StreamWrite(nint stream, nint data, int length);
    [LibraryImport(Library, EntryPoint = "qp_memory_stats")] internal static partial int MemoryStats([Out] ulong[] data,uint length);
    internal static unsafe int WriteBlock(nint handle, ReadOnlySpan<byte> block)
    {
        fixed (byte* bytes=block) return StreamWrite(handle,(nint)bytes,block.Length);
    }
    [LibraryImport(Library, EntryPoint = "qp_stream_complete")] internal static partial void StreamComplete(nint stream);
    [LibraryImport(Library, EntryPoint = "qp_stream_writes_closed")] internal static partial int StreamWritesClosed(nint stream);
    [LibraryImport(Library, EntryPoint = "qp_stream_abort")] internal static partial void StreamAbort(nint stream, ulong error);
    [LibraryImport(Library, EntryPoint = "qp_stream_flush")] internal static partial int StreamFlush(nint stream, int timeoutMs);
    [LibraryImport(Library, EntryPoint = "qp_stream_close")] internal static partial void StreamClose(nint stream);
    [LibraryImport(Library, EntryPoint = "qp_closing_streams")] internal static partial int ClosingStreams(nint context);
    [LibraryImport(Library, EntryPoint = "qp_stream_id")] internal static partial ulong StreamId(nint stream);
    [LibraryImport(Library, EntryPoint = "qp_stream_bidi")] internal static partial int StreamBidi(nint stream);
    [LibraryImport(Library, EntryPoint = "qp_stream_set_priority")] internal static partial int StreamSetPriority(nint stream, ushort priority);
    [LibraryImport(Library, EntryPoint = "qp_stream_get_priority")] internal static partial ushort StreamGetPriority(nint stream);
    [LibraryImport(Library, EntryPoint = "qp_is_stopped")] internal static partial int IsStopped(nint context);
    [LibraryImport(Library, EntryPoint = "qp_begin_close")] internal static partial void BeginClose(nint context, ulong error);
    [LibraryImport(Library, EntryPoint = "qp_close")] internal static partial void Close(nint context);
    [LibraryImport(Library, EntryPoint = "qp_send_datagram")] internal static partial int SendDatagram(nint context, nint data, int length);
    [LibraryImport(Library, EntryPoint = "qp_receive_datagram")] internal static partial int ReceiveDatagram(nint context, byte[] data, int capacity, int timeoutMs);
    [LibraryImport(Library, EntryPoint = "qp_set_datagram_signal")] internal static partial void SetDatagramSignal(nint context, nint notify, nint state);
    [LibraryImport(Library, EntryPoint = "qp_datagram_state")] internal static partial int DatagramState(nint context);
    [LibraryImport(Library, EntryPoint = "qp_get_stats")] internal static partial int GetStats(nint context, [Out] ulong[] output, int capacity);
    [LibraryImport(Library, EntryPoint = "qp_get_tls")] internal static partial int GetTls(nint context, [Out] byte[] alpn, int capacity, out ushort cipher);
    [LibraryImport(Library, EntryPoint = "qp_get_tls_group")] internal static partial uint GetTlsGroup(nint context);
    [LibraryImport(Library, EntryPoint = "qp_get_endpoint")] private static partial int GetEndpoint(nint context, int remote, [Out] byte[] output, out ushort port, out uint scope);
    internal static IPEndPoint? TryGetAddress(nint context, bool remote)
    {
        byte[] output = new byte[16];
        int length = GetEndpoint(context, remote ? 1 : 0, output, out ushort port, out uint scope);
        return length switch
        {
            4 => new IPEndPoint(new IPAddress(output.AsSpan(0, 4)), port),
            16 => EndpointAddressCodec.Normalize(new IPEndPoint(new IPAddress(output, scope), port)),
            _ => null
        };
    }
}

internal sealed class MsQuicBridgeDatagramChannel : IQuicDatagramChannel
{
    private readonly nint _context;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private NativeWaitSignal? _datagramSignal;
    private readonly Channel<(byte[] Data, long Created)> _dispatch =
        Channel.CreateBounded<(byte[] Data,long Created)>(new BoundedChannelOptions(128)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true },
            _=>Interlocked.Increment(ref OverflowDatagrams));
    private readonly object _nativeGate = new();
    private IPEndPoint? _lastRemoteAddress;
    private readonly NativeWaitSignal? _pathSignal;
    private readonly Task _paths;
    internal static long ExpiredDatagrams, OverflowDatagrams;
    private async Task WatchPathsAsync(NativeWaitSignal signal)
    {
        ulong revision=ulong.MaxValue;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                Task changed = signal.WaitTask;
                ulong next = MsQuicBridgeNative.PathRevision(_context);
                if (revision!=next)
                {
                    revision=next;
                    var address=MsQuicBridgeNative.TryGetAddress(_context,true);
                    if (address!=null && !address.Equals(_lastRemoteAddress))
                    {
                        bool moved=_lastRemoteAddress!=null;
                        _lastRemoteAddress=address;
                        if (moved) MobilityLog.Record("rebinding",0);
                        try { OnPeerAddressChanged?.Invoke(address); } catch (Exception ex) { QuicPunchLog.Info(ex.GetType().Name); }
                    }
                }
                await changed.WaitAsync(_stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    internal bool UsesNativeReceiveSignal => _datagramSignal != null;
    public MsQuicBridgeDatagramChannel(nint context, Multipath.MultipathLink? paths = null)
    {
        _context = context;
        // The native address is always loopback here: the link knows the real one.
        if (paths != null) paths.RemoteChanged += address => { if (!_stop.IsCancellationRequested) OnPeerAddressChanged?.Invoke(address); };
        else _pathSignal = NativeWaitSignal.TryRegister(context,MsQuicBridgeNative.SetPathSignal);
        _paths = _pathSignal is {} path ? Task.Run(()=>WatchPathsAsync(path)) : Task.CompletedTask;
        _datagramSignal = NativeWaitSignal.TryRegister(context, MsQuicBridgeNative.SetDatagramSignal);
        _pump = _datagramSignal is { } signal
            ? Task.Run(() => PumpAsync(signal))
            : Task.Factory.StartNew(() => PumpAsync(null), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        _ = Task.Run(DispatchAsync);
    }
    public bool IsSendEnabled { get { lock (_nativeGate) return !_stop.IsCancellationRequested && MsQuicBridgeNative.DatagramState(_context) > 0; } }
    public bool IsReceiveEnabled => !_stop.IsCancellationRequested;
    public ushort MaxSendDatagramLength { get { lock (_nativeGate) return _stop.IsCancellationRequested ? (ushort)0 : (ushort)Math.Clamp(MsQuicBridgeNative.DatagramState(_context), 0, ushort.MaxValue); } }
    public Channel<byte[]> IncomingDatagrams { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false, SingleWriter = true
    });
    public event Action<byte[]>? OnDatagramReceived;
    public event Action<IPEndPoint>? OnPeerAddressChanged;
    public bool Send(ReadOnlySpan<byte> datagram)
    {
        if (_stop.IsCancellationRequested || datagram.Length == 0 || datagram.Length > MaxSendDatagramLength) return false;
        unsafe
        {
            fixed (byte* bytes=datagram)
                lock (_nativeGate) return !_stop.IsCancellationRequested &&
                    MsQuicBridgeNative.SendDatagram(_context,(nint)bytes,datagram.Length)==datagram.Length;
        }
    }
    private async Task PumpAsync(NativeWaitSignal? signal)
    {
        byte[] buffer = new byte[65535];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                Task? changed = signal?.WaitTask;
                int length = MsQuicBridgeNative.ReceiveDatagram(_context, buffer, buffer.Length, signal == null ? 250 : 0);
                if (length == -2) break;
                if (length <= 0)
                {
                    if (changed != null) await changed.WaitAsync(_stop.Token).ConfigureAwait(false);
                    continue;
                }
                byte[] data = buffer.AsSpan(0, length).ToArray();
                IncomingDatagrams.Writer.TryWrite(data);
                _dispatch.Writer.TryWrite((data, Environment.TickCount64));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            IncomingDatagrams.Writer.TryComplete();
            _dispatch.Writer.TryComplete();
        }
    }
    private async Task DispatchAsync()
    {
        try
        {
            await foreach (var item in _dispatch.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                if (_stop.IsCancellationRequested) break;
                try
                {
                    if (Environment.TickCount64 - item.Created <= 250) OnDatagramReceived?.Invoke(item.Data);
                    else Interlocked.Increment(ref ExpiredDatagrams);
                }
                catch (Exception ex) { QuicPunchLog.Info($"[QUIC datagram handler] {ex.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    public async Task StopAsync()
    {
        _stop.Cancel();
        _dispatch.Writer.TryComplete();
        await Task.WhenAll(_paths,_pump).ConfigureAwait(false);
        lock (_nativeGate)
        {
            _pathSignal?.Unregister(_context,MsQuicBridgeNative.SetPathSignal);
            _datagramSignal?.Unregister(_context, MsQuicBridgeNative.SetDatagramSignal);
            _datagramSignal = null;
        }
    }
    public void Dispose() => _stop.Cancel();
}
