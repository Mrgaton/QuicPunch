// Una conexión QUIC sobre varios caminos a la vez.
// MsQuic no tiene multipath: habla en loopback con esta pieza, que es la dueña de los sockets de red y lleva sus paquetes,
// ya cifrados, por el camino que mejor funciona. Para QUIC nada cambia cuando un camino cae, así que la conexión, sus
// flujos y sus datagramas siguen. Aquí: creación, cierre y paso de paquetes en los dos sentidos.
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using QuicPunch.Helpers;

namespace QuicPunch.Multipath;

/// <summary>What the node lends to the link.</summary>
internal sealed record MultipathHost(Func<IReadOnlyList<NetworkUplink>> Uplinks, Func<IReadOnlyList<IPEndPoint>> StunServers,
    Func<int, CancellationToken, Task<IPEndPoint?>>? MapPort = null, Func<IPEndPoint, IPEndPoint>? Translate = null,
    Func<bool>? Busy = null, bool Mirror = true,
    bool Aggregate = true, Func<bool>? AggregateMobileData = null, Func<bool>? Realtime = null);

internal sealed partial class MultipathLink : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly MultipathHost _host;
    private readonly bool _server;
    private readonly AesGcm _seal, _open;
    private readonly List<Task> _pumps = [];
    private readonly SemaphoreSlim _wake = new(0, 1);
    private UdpClient? _local;
    private Task? _maintenance;
    private int _disposed;
    private volatile bool _sleeping;

    /// <summary>The path in use moved to another remote address.</summary>
    internal event Action<IPEndPoint>? RemoteChanged;
    /// <summary>Tests: true for the traffic of an uplink that must disappear without any error.</summary>
    internal Func<string, bool>? Blackout { get; set; }

    /// <param name="socket">The socket that passed the hole punching. The link owns it from now on.</param>
    internal MultipathLink(UdpClient socket, IPEndPoint remote, IPEndPoint? alternate, byte[] secret, bool server, MultipathHost host)
    {
        _host = host;
        _server = server;
        byte[] client = Sha3Crypto.Hmac256(secret, "QuicNet/paths/1/client"u8), listener = Sha3Crypto.Hmac256(secret, "QuicNet/paths/1/server"u8);
        _seal = new AesGcm(server ? listener : client, TagSize);
        _open = new AesGcm(server ? client : listener, TagSize);
        byte[] mask = Sha3Crypto.Hmac256(secret, "QuicNet/paths/1/number"u8);
        (_maskOut, _maskIn) = (Aes.Create(), Aes.Create());
        _maskOut.Key = _maskIn.Key = mask;
        CryptographicOperations.ZeroMemory(mask);
        CryptographicOperations.ZeroMemory(client);
        CryptographicOperations.ZeroMemory(listener);
        var primary = new Uplink(PrimaryId, socket, primary: true) { Translate = host.Translate };
        _uplinks = [primary];
        _active = AddPath(primary, EndpointAddressCodec.Normalize(remote), verified: true)!;
        if (alternate != null) AddPath(primary, EndpointAddressCodec.Normalize(alternate), verified: true);
        _activeLocal = LocalOf(_active);
        StartUplink(primary);
        _maintenance = Task.Run(MaintainAsync);
    }

    /// <summary>Opens the loopback address where MsQuic connects. Each attempt of the client uses a new one.</summary>
    internal IPEndPoint OpenLocal()
    {
        var local = SecureNetwork.OpenUdp(AddressFamily.InterNetwork, loopback: true);
        try
        {
            global::QuicPunch.QuicPunch.ConfigureUdpSocket(local);
            local.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            SizeBuffers(local.Client);
            local.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        }
        catch { local.Dispose(); throw; }
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) { local.Dispose(); throw new ObjectDisposedException(nameof(MultipathLink)); }
            _local?.Dispose();
            _local = local;
        }
        return (IPEndPoint)local.Client.LocalEndPoint!;
    }

    /// <summary>From here on only the port of MsQuic can use the loopback side.</summary>
    internal async Task AttachAsync(MsQuicBridgeTransport native, CancellationToken token)
    {
        while (native.NativeLocalEndPoint is not { Port: > 0 }) await Task.Delay(5, token).ConfigureAwait(false);
        var local = Volatile.Read(ref _local) ?? throw new ObjectDisposedException(nameof(MultipathLink));
        local.Client.Connect(new IPEndPoint(IPAddress.Loopback, native.NativeLocalEndPoint!.Port));
        lock (_gate)
        {
            _pumps.RemoveAll(pump => pump.IsCompleted);
            _pumps.Add(Task.Run(() => PumpOutAsync(local.Client)));
        }
    }

    internal static void SizeBuffers(Socket socket)
    {
        // MsQuic hands over whole bursts; the default buffers lose part of them.
        try { socket.ReceiveBufferSize = socket.SendBufferSize = 4 << 20; }
        catch (SocketException swallowed) { QuicPunchLog.Recovered("UDP buffer size not applied", swallowed); }
    }

    private async Task PumpOutAsync(Socket local)
    {
        byte[] buffer = GC.AllocateUninitializedArray<byte>(65536, pinned: true);
        while (!_stop.IsCancellationRequested)
        {
            int length;
            try { length = await local.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, _stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted or SocketError.NotSocket) { return; }
            catch (SocketException) { continue; } // MsQuic may not be listening yet, or may have just closed.
            if (length > 0) Accept(buffer.AsSpan(0, length));
        }
    }

    private void Forward(ReadOnlySpan<byte> packet)
    {
        long now = Environment.TickCount64;
        var active = Volatile.Read(ref _active);
        Measure(packet.Length, now);
        var chosen = Choose(active, packet.Length, now, out uint sequence);
        if (chosen != active && Send(chosen, packet, sequence, now)) Keep(packet, chosen, sequence, copied: false, now);
        else if (!Send(active, packet, sequence, now))
        {
            active = LeaveBrokenPath(active);
            if (active != null) Send(active, packet, sequence, now);
        }
        else if (_suspect)
        {
            // Something is wrong but not yet proven: QUIC discards the copy that arrives second.
            foreach (var path in Volatile.Read(ref _standby)) if (path != active) Send(path, packet, sequence, now);
        }
        else Protect(packet, active, sequence, now);
        if (Volatile.Read(ref _awaitingSince) == 0) Volatile.Write(ref _awaitingSince, now);
        Volatile.Write(ref _lastTraffic, now);
        if (_sleeping) Wake();
    }

    /// <returns>False only when this way out no longer exists. A lost datagram is not a failure.</returns>
    private bool TrySend(NetworkPath path, ReadOnlySpan<byte> packet, long now)
    {
        if (Blackout?.Invoke(path.Uplink.Id) == true) return true;
        try
        {
            path.Uplink.Socket.SendTo(packet, SocketFlags.None, path.Address);
            if (path.BrokenAt != 0) path.BrokenAt = 0;
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.MessageSize or SocketError.WouldBlock or SocketError.IOPending or
            SocketError.NoBufferSpaceAvailable or SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.Interrupted) { return true; }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            path.BrokenAt = now;
            return false;
        }
    }

    private async Task PumpInAsync(Uplink uplink)
    {
        byte[] buffer = GC.AllocateUninitializedArray<byte>(65536, pinned: true);
        var from = new SocketAddress(uplink.Socket.AddressFamily);
        while (!_stop.IsCancellationRequested && !uplink.Closed)
        {
            int length;
            try { length = await uplink.Socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, from, _stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException ex) when (uplink.Closed || ex.SocketErrorCode is SocketError.OperationAborted or SocketError.NotSocket) { return; }
            catch (SocketException)
            {
                try { await Task.Delay(20, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            if (length <= 0 || Blackout?.Invoke(uplink.Id) == true) continue;
            try { Receive(uplink, buffer.AsSpan(0, length), from); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } // The loopback side is closing.
            catch (Exception ex) { QuicPunchLog.Info($"[PATHS] Packet ignored: {ex.GetType().Name}"); }
        }
    }

    private void Receive(Uplink uplink, ReadOnlySpan<byte> packet, SocketAddress from)
    {
        var path = uplink.Find(from);
        if (packet.Length == ControlSize && TryOpen(packet, out var message))
        {
            OnControl(uplink, path, path?.Remote ?? EndpointOf(from), message);
            return;
        }
        if (path is { Accepted: true })
        {
            long now = Environment.TickCount64;
            path.LastReceived = now;
            if (path == Volatile.Read(ref _active)) Volatile.Write(ref _awaitingSince, 0);
            Volatile.Write(ref _lastTraffic, now);
            Interlocked.Add(ref _receivedBytes, packet.Length);
            Deliver(path, packet);
            if (_sleeping) Wake();
            return;
        }
        // Only the peer can prove an address; anything else that is not an answer from STUN is noise.
        if (path == null) uplink.Stun?.TryProcessIncoming(packet, EndpointOf(from));
    }

    private static IPEndPoint EndpointOf(SocketAddress address) => EndpointAddressCodec.Normalize((IPEndPoint)
        new IPEndPoint(address.Family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0).Create(address));

    private void Wake()
    {
        _sleeping = false;
        try { _wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // The last packets of MsQuic tell the peer that the connection ends.
        for (int i = 0; i < 20 && Pending(); i++) await Task.Delay(5).ConfigureAwait(false);
        Task[] pumps;
        lock (_gate)
        {
            _stop.Cancel();
            _local?.Dispose();
            foreach (var uplink in _uplinks) uplink.Dispose();
            pumps = [.. _pumps, _maintenance ?? Task.CompletedTask];
        }
        try { await Task.WhenAll(pumps).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) { QuicPunchLog.Info($"[PATHS] Closed with a pending task: {ex.GetType().Name}"); }
        lock (_reorderGate) { _releaseTimer?.Dispose(); _maskIn.Dispose(); }
        lock (_sentGate) _maskOut.Dispose();
        lock (_sealGate) _seal.Dispose();
        lock (_openGate) _open.Dispose();

        bool Pending()
        {
            try { return Volatile.Read(ref _local) is { } local && local.Available > 0; }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return false; }
        }
    }
}
