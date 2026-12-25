#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using QuicPunch.Helpers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace QuicPunch;

public sealed class TorQuicConnectionManager : IDummyQuicLaneProvider, IDisposable, IAsyncDisposable
{
    private const int DefaultMaxMessageBytes = 4 * 1024 * 1024;
    private const ushort DefaultMaxDatagramBytes = 1420;

    private readonly TorManager _tor;
    private readonly TorPeerTransportHub _hub;
    private readonly TorPeerTransportHub.RouteState _route;
    private readonly SemaphoreSlim _messageWriteLock = new(1, 1);
    private readonly Channel<byte[]> _messages;
    private readonly TorEmulatedDatagramChannel _datagramChannel;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<TorTcpConnection, byte> _openLanes = new();
    private readonly Task _messagePump;
    private readonly int _maxMessageBytes;
    private long _droppedMessages;

    private long _remoteCloseErrorCode;
    private int _closed;
    private int _disposed;

    internal TorQuicConnectionManager(
        TorManager tor,
        TorPeerTransportHub hub,
        TorPeerTransportHub.RouteState route,
        QuicConnectionRole role,
        int maxMessageBytes)
    {
        _tor = tor;
        _hub = hub;
        _route = route;
        Role = role;
        ConnectionId = route.ConnectionId;
        _maxMessageBytes = maxMessageBytes;

        _messages = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(1024)
            {
                SingleReader = false,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });

        _datagramChannel = new TorEmulatedDatagramChannel(
            DefaultMaxDatagramBytes,
            (payload, cancellationToken) => SendFrameAsync(
                TorMessageFrameType.Datagram,
                payload,
                cancellationToken));

        _messagePump = Task.Run(MessagePumpAsync);
    }

    // Both endpoints must select the same physical lane when their onion dials cross.
    internal static bool PreferCandidate(Guid local, Guid remote, QuicConnectionRole currentRole, Guid currentId,
        QuicConnectionRole candidateRole, Guid candidateId)
    {
        if (currentRole == candidateRole) return candidateId.CompareTo(currentId) > 0;
        return candidateRole == (local.CompareTo(remote) > 0 ? QuicConnectionRole.Client : QuicConnectionRole.Server);
    }

    internal bool HasSecureTunnel => !_secure.IsEmpty;
    public Guid ConnectionId { get; }
    public QuicConnectionRole Role { get; }
    public string RemoteOnion => _route.RemoteOnion;
    public int RemoteVirtualPort => _route.RemotePort;
    public bool IsClosed => Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _closed) != 0;
    public long RemoteCloseErrorCode => Interlocked.Read(ref _remoteCloseErrorCode);

    public EndPoint? LocalEndPoint => new DnsEndPoint(_hub.OnionAddress, _hub.VirtualPort);
    public EndPoint? RemoteEndPoint => new DnsEndPoint(RemoteOnion, RemoteVirtualPort);
    public Helpers.IQuicDatagramChannel? DatagramChannel => _datagramChannel;

    public static async ValueTask<TorQuicConnectionManager> ConnectAsync(
        TorManager tor,
        TorPeerTransportHub hub,
        string remoteOnion,
        int remoteVirtualPort,
        int maxMessageBytes = DefaultMaxMessageBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tor);
        ArgumentNullException.ThrowIfNull(hub);
        remoteOnion = TorManager.NormalizeOnion(remoteOnion);
        if (remoteVirtualPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(remoteVirtualPort));
        ValidateMessageLimit(maxMessageBytes);

        Guid connectionId = Guid.NewGuid();
        byte[] token = RandomNumberGenerator.GetBytes(32);
        TorPeerTransportHub.RouteState? route = null;
        TorTcpConnection? message = null;

        try
        {
            route = hub.RegisterOutgoing(connectionId, token, remoteOnion, remoteVirtualPort);

            message = await ConnectMessageLaneAsync(tor,
                    remoteOnion,
                    remoteVirtualPort,
                    IsolationKey(connectionId),
                    cancellationToken)
                .ConfigureAwait(false);

            TorLanePreface preface = TorPeerTransportProtocol.Create(
                TorLaneKind.Message,
                connectionId,
                streamId: -1,
                QuicStreamType.Bidirectional,
                token,
                hub.OnionService);

            await TorPeerTransportProtocol
                .WritePrefaceAsync(message, preface, cancellationToken)
                .ConfigureAwait(false);

            if (!route.TryAttachMessageLane(message))
                throw new InvalidOperationException("Could not attach the outgoing Tor message lane.");

            message = null;
            return new TorQuicConnectionManager(
                tor,
                hub,
                route,
                QuicConnectionRole.Client,
                maxMessageBytes);
        }
        catch
        {
            message?.Dispose();
            if (route is not null)
                hub.Unregister(route);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(token);
        }
    }

    private static async ValueTask<TorTcpConnection> ConnectMessageLaneAsync(TorManager tor, string onion, int port,
        string isolationKey, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return await tor.ConnectOnionAsync(onion, port, isolationKey, deadline.Token).ConfigureAwait(false); }
                catch (TorSocksException ex) when (attempt < 2 && ex.ReplyCode is 0xF0 or 0xF2 or 0xF3 or 0xF6)
                {
                    // A peer can share its code while Tor is still publishing its descriptor.
                    await Task.Delay(TimeSpan.FromSeconds(3 * (attempt + 1)), deadline.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Tor no pudo alcanzar el servicio onion del contacto. Revisa que siga conectado y vuelve a intentarlo.");
        }
    }

    public static async ValueTask<TorQuicConnectionManager> AcceptAsync(
        TorPeerTransportHub hub,
        int maxMessageBytes = DefaultMaxMessageBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ValidateMessageLimit(maxMessageBytes);

        TorIncomingPeerConnection incoming =
            await hub.AcceptPeerConnectionAsync(cancellationToken).ConfigureAwait(false);

        return new TorQuicConnectionManager(
            hub.Tor,
            hub,
            incoming.Route,
            QuicConnectionRole.Server,
            maxMessageBytes);
    }

    private readonly ConcurrentDictionary<Guid, SecureTunnel> _secure = new();

    // Application streams and datagrams share the same end-to-end TLS session.
    // The local loopback endpoint never appears in Tor control messages.
    internal async Task<QuicConnection> OpenSecureAsync(QuicPunch node, PeerInfo peer, Guid attempt, CancellationToken token)
    {
        if (attempt == Guid.Empty || peer.DeviceScope != 2 || peer.DeviceCertificate == null ||
            !ReferenceEquals(peer.TorChannel,this)) throw new CryptographicException("Invalid Tor session scope.");
        bool server = QuicPunchConnection.AmIServer(node.TorCurrentPeer,peer);
        var auth = new PeerAuthentication(attempt,node.PasswordHash,node.PoolId,peer.DeviceCertificate,
            () => !IsClosed && !node.IsConnectionPaused(peer.Id) && !node.AccessController.IsExplicitlyDenied(peer.CertHash));
        var tunnel = new SecureTunnel(this,attempt);
        MsQuicBridgeTransport? native = null;
        try
        {
            native = MsQuicBridgeTransport.Create(node.TorCertManager.Device,peer.CertHash,server ? null : tunnel.Local,
                "localhost",auth);
            native.Tunnel = tunnel;
            if (server) native.Listen(0);
            else native.Connect(tunnel.Local,0);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token,_shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            while (native.LocalEndPoint is not IPEndPoint { Port: > 0 })
                await Task.Delay(10,timeout.Token).ConfigureAwait(false);
            tunnel.Start((IPEndPoint)native.LocalEndPoint!);
            await native.WaitConnectedAsync(timeout.Token).ConfigureAwait(false);
            return QuicConnection.FromTransport(native);
        }
        catch
        {
            if (native != null) await native.DisposeAsync().ConfigureAwait(false);
            else await tunnel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class SecureTunnel(TorQuicConnectionManager owner, Guid attempt) : IAsyncDisposable
    {
        private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback,0));
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(owner._shutdown.Token);
        private Task? _pump;
        internal IPEndPoint Local => (IPEndPoint)_socket.Client.LocalEndPoint!;
        internal void Start(IPEndPoint target)
        {
            if (!target.Address.Equals(IPAddress.Loopback) || target.Port <= 0)
                throw new CryptographicException("Tor must stay on loopback.");
            _socket.Connect(target);
            if (!owner._secure.TryAdd(attempt,this)) throw new IOException("Duplicate Tor connection.");
            _pump = PumpAsync();
        }

        internal async ValueTask DeliverAsync(ReadOnlyMemory<byte> packet)
        {
            try { await _socket.SendAsync(packet,_stop.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException) { QuicPunchLog.Recovered("Tor datagram not sent", e); }
        }

        private async Task PumpAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var udp = await _socket.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                    if (udp.Buffer.Length > 2032) continue;
                    byte[] message = [.. attempt.ToByteArray(), .. udp.Buffer];
                    await owner.SendFrameAsync(TorMessageFrameType.SecureQuic,message,_stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { QuicPunchLog.Recovered("Tor datagram receive stopped", e); }
        }

        public async ValueTask DisposeAsync()
        {
            owner._secure.TryRemove(new KeyValuePair<Guid,SecureTunnel>(attempt,this));
            _stop.Cancel();
            _socket.Dispose();
            if (_pump != null) await _pump.ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    public QuicConnection CreateQuicConnection(bool leaveOpen = true) =>
        QuicConnection.CreateDummy(this, Role, ConnectionId, leaveProviderOpen: leaveOpen);

    public static async ValueTask<(QuicConnection Connection, TorQuicConnectionManager Manager)>
        AcceptQuicConnectionAsync(
            TorPeerTransportHub hub,
            int maxMessageBytes = DefaultMaxMessageBytes,
            CancellationToken cancellationToken = default)
    {
        TorQuicConnectionManager manager =
            await AcceptAsync(hub, maxMessageBytes, cancellationToken).ConfigureAwait(false);
        return (manager.CreateQuicConnection(), manager);
    }

    public async ValueTask SendDatagramAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        if (payload.Length > DefaultMaxDatagramBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Datagram exceeds {DefaultMaxDatagramBytes} bytes.");

        await SendFrameAsync(
            TorMessageFrameType.Datagram,
            payload,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask SendMessageAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        if (payload.Length > _maxMessageBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Message exceeds {_maxMessageBytes} bytes.");

        await SendFrameAsync(
            TorMessageFrameType.Message,
            payload,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        byte[] datagram = await _datagramChannel.IncomingDatagrams.Reader
            .ReadAsync(cancellationToken)
            .ConfigureAwait(false);
        return datagram;
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveMessageAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        byte[] message = await _messages.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return message;
    }

    public async ValueTask<TorTcpConnection> OpenTcpConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        TorTcpConnection connection = await OpenRoutedConnectionAsync(
            TorLaneKind.RawTcp,
            streamId: -1,
            QuicStreamType.Bidirectional,
            cancellationToken).ConfigureAwait(false);

        _openLanes.TryAdd(connection, 0);
        return connection;
    }

    public async ValueTask<TorTcpConnection> AcceptTcpConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        TorTcpConnection connection =
            await _route.AcceptRawLaneAsync(cancellationToken).ConfigureAwait(false);
        _openLanes.TryAdd(connection, 0);
        return connection;
    }

    public async ValueTask<IDummyQuicLane> OpenOutboundLaneAsync(
        DummyQuicOpenLaneRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        if (request.ConnectionId != ConnectionId)
            throw new InvalidOperationException("Dummy QUIC request belongs to a different Tor logical connection.");

        TorTcpConnection connection = await OpenRoutedConnectionAsync(
            TorLaneKind.QuicStream,
            request.StreamId,
            request.Type,
            cancellationToken).ConfigureAwait(false);

        _openLanes.TryAdd(connection, 0);

        return new StreamDummyQuicLane(
            connection,
            request.Type,
            openedByRemote: false,
            completeWrites: connection.ShutdownSend,
            abort: (direction, errorCode) => connection.Abort(direction, errorCode));
    }

    public async ValueTask<DummyQuicInboundLane> AcceptInboundLaneAsync(
        Guid connectionId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        if (connectionId != ConnectionId)
            throw new InvalidOperationException("Requested ConnectionId does not match this Tor peer connection.");

        HubInboundQuicLane inbound =
            await _route.AcceptQuicLaneAsync(cancellationToken).ConfigureAwait(false);

        _openLanes.TryAdd(inbound.Connection, 0);

        IDummyQuicLane lane = new StreamDummyQuicLane(
            inbound.Connection,
            inbound.StreamType,
            openedByRemote: true,
            completeWrites: inbound.Connection.ShutdownSend,
            abort: (direction, errorCode) => inbound.Connection.Abort(direction, errorCode));

        return new DummyQuicInboundLane(
            inbound.StreamId,
            inbound.StreamType,
            lane);
    }

    public async ValueTask CloseAsync(
        long errorCode,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        byte[] closePayload = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(closePayload, errorCode);

        try
        {
            await SendFrameCoreAsync(
                TorMessageFrameType.ConnectionClose,
                closePayload,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort graceful signal; closing the TCP lanes is authoritative.
        }

        _shutdown.Cancel();
        _datagramChannel.Dispose();
        _messages.Writer.TryComplete();

        foreach (TorTcpConnection lane in _openLanes.Keys)
        {
            try { lane.Dispose(); } catch { }
        }
        _openLanes.Clear();

        _hub.Unregister(_route);
    }

    public void Dispose()
    {
        try
        {
            _ = DisposeAsync().AsTask();
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (Volatile.Read(ref _closed) == 0)
                await CloseCoreDuringDisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _shutdown.Cancel();
            _datagramChannel.Dispose();
            try { await _messagePump.ConfigureAwait(false); } catch (Exception swallowed) { QuicPunchLog.Recovered("Tor message pump failed", swallowed); }
            _messages.Writer.TryComplete();
            _messageWriteLock.Dispose();
            _shutdown.Dispose();
        }
    }

    private async ValueTask CloseCoreDuringDisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        try
        {
            byte[] payload = new byte[8];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SendFrameCoreAsync(TorMessageFrameType.ConnectionClose, payload, timeout.Token).ConfigureAwait(false);
        }
        catch { }

        _shutdown.Cancel();
        foreach (TorTcpConnection lane in _openLanes.Keys)
        {
            try { lane.Dispose(); } catch { }
        }
        _openLanes.Clear();
        _hub.Unregister(_route);
    }

    private async ValueTask<TorTcpConnection> OpenRoutedConnectionAsync(
        TorLaneKind kind,
        long streamId,
        QuicStreamType streamType,
        CancellationToken cancellationToken)
    {
        TorTcpConnection connection = await _tor.ConnectOnionAsync(
                RemoteOnion,
                RemoteVirtualPort,
                IsolationKey(ConnectionId),
                cancellationToken)
            .ConfigureAwait(false);

        try
        {
            TorLanePreface preface = TorPeerTransportProtocol.Create(
                kind,
                ConnectionId,
                streamId,
                streamType,
                _route.Token.ToArray(),
                _hub.OnionService);

            await TorPeerTransportProtocol
                .WritePrefaceAsync(connection, preface, cancellationToken)
                .ConfigureAwait(false);

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task MessagePumpAsync()
    {
        try
        {
            TorTcpConnection stream = _route.GetMessageLane();
            byte[] header = new byte[5];

            while (!_shutdown.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(header, _shutdown.Token).ConfigureAwait(false);

                TorMessageFrameType type = header[0] switch
                {
                    (byte)TorMessageFrameType.Message => TorMessageFrameType.Message,
                    (byte)TorMessageFrameType.ConnectionClose => TorMessageFrameType.ConnectionClose,
                    (byte)TorMessageFrameType.SecureQuic => TorMessageFrameType.SecureQuic,
                    (byte)TorMessageFrameType.Datagram => TorMessageFrameType.Datagram,
                    _ => throw new InvalidDataException("Unknown Tor message-lane frame type.")
                };

                int length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4)));
                int maxPayloadBytes = type == TorMessageFrameType.Datagram
                    ? DefaultMaxDatagramBytes
                    : type == TorMessageFrameType.SecureQuic ? 2048 : _maxMessageBytes;
                if (length < 0 || length > maxPayloadBytes)
                    throw new InvalidDataException("Tor message-lane frame exceeds configured maximum.");

                byte[] payload = new byte[length];
                await stream.ReadExactlyAsync(payload, _shutdown.Token).ConfigureAwait(false);

                if (type == TorMessageFrameType.ConnectionClose)
                {
                    if (payload.Length != 8)
                        throw new InvalidDataException("Invalid connection-close frame length.");

                    Interlocked.Exchange(
                        ref _remoteCloseErrorCode,
                        BinaryPrimitives.ReadInt64BigEndian(payload));
                    CloseFromRemoteOrFailure(error: null);
                    break;
                }

                if (type == TorMessageFrameType.SecureQuic)
                {
                    if (payload.Length > 16 && _secure.TryGetValue(new Guid(payload.AsSpan(0,16)),out var tunnel))
                        await tunnel.DeliverAsync(payload.AsMemory(16)).ConfigureAwait(false);
                    continue;
                }

                if (type == TorMessageFrameType.Datagram)
                {
                    _datagramChannel.Dispatch(payload);
                    continue;
                }

                // These are control packets that are sent again if they get no answer, as over UDP.
                // A burst must not close the lane that also carries the QUIC session.
                if (!_messages.Writer.TryWrite(payload) && Interlocked.Increment(ref _droppedMessages) == 1)
                    QuicPunchLog.Info($"[TOR] Control queue full on role {Role}; discarding packets until it drains.");
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (EndOfStreamException)
        {
            CloseFromRemoteOrFailure(error: null);
        }
        catch (Exception ex)
        {
            if (!_shutdown.IsCancellationRequested && Volatile.Read(ref _closed) == 0)
                QuicPunchLog.Info($"[TorQuicConnectionManager Notice] MessagePumpAsync closed on role {Role}: {ex.Message}");
            CloseFromRemoteOrFailure(ex);
        }
    }

    private void CloseFromRemoteOrFailure(Exception? error)
    {
        Interlocked.Exchange(ref _closed, 1);
        _shutdown.Cancel();

        _datagramChannel.Dispose();

        if (error is null)
            _messages.Writer.TryComplete();
        else
            _messages.Writer.TryComplete(error);

        foreach (TorTcpConnection lane in _openLanes.Keys)
        {
            try { lane.Dispose(); } catch { }
        }
        _openLanes.Clear();

        _hub.Unregister(_route);
    }

    private ValueTask SendFrameAsync(
        TorMessageFrameType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        ThrowIfUnavailable();
        return SendFrameCoreAsync(type, payload, cancellationToken);
    }

    private async ValueTask SendFrameCoreAsync(
        TorMessageFrameType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        if (payload.Length > _maxMessageBytes)
            throw new InvalidDataException("Message frame exceeds configured maximum.");

        await _messageWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TorTcpConnection stream = _route.GetMessageLane();
            byte[] frame = GC.AllocateUninitializedArray<byte>(checked(5 + payload.Length));
            frame[0] = (byte)type;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), checked((uint)payload.Length));
            payload.Span.CopyTo(frame.AsSpan(5));

            // Once admitted to the shared lane, finish the frame even if the caller yields
            // its handshake. Aborting a partial write would also kill the winning tunnel.
            using var write = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            write.CancelAfter(TimeSpan.FromSeconds(20));
            await stream.WriteAsync(frame, write.Token).ConfigureAwait(false);
            await stream.FlushAsync(write.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CloseFromRemoteOrFailure(ex);
            throw;
        }
        finally
        {
            _messageWriteLock.Release();
        }
    }

    private static string IsolationKey(Guid connectionId) =>
        "quicpunch:" + connectionId.ToString("N");

    private static void ValidateMessageLimit(int maxMessageBytes)
    {
        if (maxMessageBytes is < 1024 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(
                nameof(maxMessageBytes),
                "Message lane limit must be between 1 KiB and 64 MiB.");
    }

    private void ThrowIfUnavailable()
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _closed) != 0)
            throw new IOException("The Tor logical peer connection is closed.");
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private enum TorMessageFrameType : byte
    {
        Message = 1,
        ConnectionClose = 2,
        Datagram = 3,
        SecureQuic = 4
    }
}
