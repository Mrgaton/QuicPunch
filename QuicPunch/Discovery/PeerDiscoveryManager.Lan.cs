using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace QuicPunch.Discovery;

public sealed partial class PeerDiscoveryManager
{
    private static readonly IPAddress LanGroupV4 = IPAddress.Parse(DefaultLanDiscoveryMulticast);
    private readonly SemaphoreSlim _lanLifecycleLock = new(1, 1);
    private LanSockets? _lanSockets;

    // Loopback is opt-in so a local test does not require a usable physical interface.
    internal bool IncludeLanLoopback { get; set; }
    internal bool IsLanDiscoveryListening => Volatile.Read(ref _lanSockets)?.IsListening == true;

    private readonly record struct LanInterface(int Index, IPAddress Address, int PrefixLength, bool Multicast)
    {
        internal IPAddress? Broadcast => Address.AddressFamily == AddressFamily.InterNetwork && PrefixLength is > 0 and < 31
            ? IPv4FromUInt32(BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes()) | (uint.MaxValue >> PrefixLength))
            : null;

        internal bool Contains(IPAddress remote)
        {
            if (remote.AddressFamily != Address.AddressFamily) return false;
            if (IPAddress.IsLoopback(Address)) return IPAddress.IsLoopback(remote);
            if (remote.AddressFamily == AddressFamily.InterNetworkV6) return remote.IsIPv6LinkLocal;
            if (PrefixLength is < 1 or > 32) return false;
            uint a = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
            uint b = BinaryPrimitives.ReadUInt32BigEndian(remote.GetAddressBytes());
            return ((a ^ b) & (uint.MaxValue << (32 - PrefixLength))) == 0;
        }

        private static IPAddress IPv4FromUInt32(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return new IPAddress(bytes);
        }
    }

    private sealed record LanSockets(int Port, LanInterface[] Interfaces, IPAddress GroupV6,
        UdpClient? IPv4, UdpClient? IPv6, Task? ReceiveV4, Task? ReceiveV6)
    {
        internal bool IsListening => ReceiveV4 is { IsCompleted: false } || ReceiveV6 is { IsCompleted: false };

        internal void Close()
        {
            IPv4?.Dispose();
            IPv6?.Dispose();
        }

        internal Task WaitAsync() => Task.WhenAll(ReceiveV4 ?? Task.CompletedTask, ReceiveV6 ?? Task.CompletedTask);
    }

    public async Task StartLanDiscoveryAsync(CancellationToken token)
    {
        ThrowIfDisposed();
        await _lanLifecycleLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (LanDiscoveryPort == 0 || !_context.CanAccessLocalNetwork) return;
            LanInterface[] interfaces = GetLanInterfaces(IncludeLanLoopback);
            LanSockets? previous = Volatile.Read(ref _lanSockets);
            bool needsV4 = interfaces.Any(path => path.Address.AddressFamily == AddressFamily.InterNetwork);
            bool needsV6 = Socket.OSSupportsIPv6 && interfaces.Any(path => path.Address.AddressFamily == AddressFamily.InterNetworkV6);
            if (previous != null && previous.Port == LanDiscoveryPort && previous.Interfaces.SequenceEqual(interfaces) &&
                previous.GroupV6.Equals(GetLanGroupV6(_context.PoolId)) &&
                (!needsV4 || previous.ReceiveV4 is { IsCompleted: false }) &&
                (!needsV6 || previous.ReceiveV6 is { IsCompleted: false })) return;

            await CloseLanSocketsAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!_context.CanAccessLocalNetwork) return;
            int port = LanDiscoveryPort;
            IPAddress groupV6 = GetLanGroupV6(_context.PoolId);
            UdpClient? ipv4 = StartLanReceiver(AddressFamily.InterNetwork, port, LanGroupV4, interfaces);
            UdpClient? ipv6 = Socket.OSSupportsIPv6
                ? StartLanReceiver(AddressFamily.InterNetworkV6, port, groupV6, interfaces) : null;
            if (ipv4 == null && ipv6 == null) return;

            var receiveV4 = ipv4 == null ? null : ReceiveLanDiscoveryLoopAsync(ipv4, interfaces, token);
            var receiveV6 = ipv6 == null ? null : ReceiveLanDiscoveryLoopAsync(ipv6, interfaces, token);
            Volatile.Write(ref _lanSockets, new LanSockets(port, interfaces, groupV6, ipv4, ipv6, receiveV4, receiveV6));
        }
        finally { _lanLifecycleLock.Release(); }
    }

    public async Task StopLanDiscoveryAsync()
    {
        await _lanLifecycleLock.WaitAsync().ConfigureAwait(false);
        try { await CloseLanSocketsAsync().ConfigureAwait(false); }
        finally { _lanLifecycleLock.Release(); }
    }

    private async Task CloseLanSocketsAsync()
    {
        if (Interlocked.Exchange(ref _lanSockets, null) is not { } sockets) return;
        sockets.Close();
        await sockets.WaitAsync().ConfigureAwait(false);
    }

    internal async Task RefreshLanDiscoveryAsync(CancellationToken lifetime, CancellationToken operation)
    {
        operation.ThrowIfCancellationRequested();
        await StartLanDiscoveryAsync(lifetime).ConfigureAwait(false);
        operation.ThrowIfCancellationRequested();
        await SendLocalLanDiscoveryAsync().ConfigureAwait(false);
    }

    internal bool IsOnLocalLink(IPAddress address)
    {
        if (!_context.CanAccessLocalNetwork || Volatile.Read(ref _lanSockets) is not { IsListening: true } lan) return false;
        return lan.Interfaces.Any(path => path.Contains(address) &&
            (!address.IsIPv6LinkLocal || address.ScopeId == path.Index));
    }

    internal IPAddress[] GetLocalInvitationAddresses()
    {
        var lan = Volatile.Read(ref _lanSockets);
        return !_context.CanAccessLocalNetwork || lan == null ? [] : lan.Interfaces.Select(path => path.Address)
            .Where(address => !IPAddress.IsLoopback(address)).Distinct().ToArray();
    }

    internal IPEndPoint[] ResolveLocalInvitation(IPEndPoint route)
    {
        var lan = Volatile.Read(ref _lanSockets);
        if (!_context.CanAccessLocalNetwork || lan == null) return [];
        return lan.Interfaces.Where(path => path.Contains(route.Address) && !route.Address.Equals(path.Address) &&
            !route.Address.Equals(path.Broadcast)).Select(path => route.Address.IsIPv6LinkLocal
            ? new IPEndPoint(new IPAddress(route.Address.GetAddressBytes(), path.Index), route.Port) : route).Distinct().ToArray();
    }

    internal static IPAddress GetLanGroupV6(ReadOnlySpan<byte> poolId)
    {
        // Transient multicast group in the application pool, scoped to one link.
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        bytes[0] = 0xff;
        bytes[1] = 0x12;
        uint group = BinaryPrimitives.ReadUInt32BigEndian(Helpers.Sha3Crypto.Hash384(
            [.. "QuicNet/lan/v2"u8, .. poolId])) | 0x8000_0000;
        BinaryPrimitives.WriteUInt32BigEndian(bytes[12..], group);
        return new IPAddress(bytes);
    }

    private UdpClient? StartLanReceiver(AddressFamily family, int port, IPAddress group, LanInterface[] interfaces)
    {
        var paths = interfaces.Where(path => path.Address.AddressFamily == family).ToArray();
        if (paths.Length == 0) return null;
        UdpClient? receiver = null;
        try
        {
            receiver = SecureNetwork.OpenUdp(family, loopback: paths.All(path => IPAddress.IsLoopback(path.Address)));
            _context.ConfigureUdpSocket(receiver);
            bool v6 = family == AddressFamily.InterNetworkV6;
            if (v6) receiver.Client.DualMode = false;
            var level = v6 ? SocketOptionLevel.IPv6 : SocketOptionLevel.IP;
            receiver.Client.SetSocketOption(level, SocketOptionName.PacketInformation, true);
            receiver.Client.Bind(new IPEndPoint(v6 ? IPAddress.IPv6Any : IPAddress.Any, port));

            foreach (LanInterface path in paths.Where(path => path.Multicast).DistinctBy(path => path.Index))
            {
                try
                {
                    if (v6) receiver.JoinMulticastGroup(path.Index, group);
                    else receiver.JoinMulticastGroup(group, path.Address);
                }
                catch (SocketException ex)
                {
                    QuicPunchLog.Info($"[LAN DISCOVERY] Cannot join {group} on interface {path.Index}: {ex.SocketErrorCode}.");
                }
            }

            QuicPunchLog.Info($"[LAN DISCOVERY] {family} listening on UDP {port} ({paths.Length} local addresses).");
            return receiver;
        }
        catch (Exception ex)
        {
            receiver?.Dispose();
            QuicPunchLog.Info($"[LAN DISCOVERY] Cannot listen on {family} UDP {port}: {ex.Message}");
            return null;
        }
    }

    private async Task ReceiveLanDiscoveryLoopAsync(UdpClient udp, LanInterface[] interfaces, CancellationToken token)
    {
        Socket socket = udp.Client;
        EndPoint wildcard = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (!token.IsCancellationRequested)
            {
                SocketReceiveMessageFromResult datagram = await socket.ReceiveMessageFromAsync(
                    buffer.AsMemory(0, 65536), SocketFlags.None, wildcard, token).ConfigureAwait(false);
                if (datagram.ReceivedBytes <= 0 || (datagram.SocketFlags & SocketFlags.Truncated) != 0 ||
                    !_context.CanAccessLocalNetwork || datagram.RemoteEndPoint is not IPEndPoint remote) continue;

                int index = datagram.PacketInformation.Interface;
                if (index == 0 && remote.Address.IsIPv6LinkLocal) index = (int)remote.Address.ScopeId;
                if (!interfaces.Any(path => path.Index == index && path.Contains(remote.Address))) continue;
                if (remote.Address.IsIPv6LinkLocal && remote.Address.ScopeId != index)
                    remote = new IPEndPoint(new IPAddress(remote.Address.GetAddressBytes(), index), remote.Port);
                await _context.ProcessIncomingLanPacketAsync(buffer, datagram.ReceivedBytes, remote).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted) { QuicPunchLog.Recovered("LAN discovery receive stopped", ex); }
        catch (Exception ex) { QuicPunchLog.Info($"[LAN DISCOVERY] Receive stopped: {ex.Message}"); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public async Task SendLocalLanDiscoveryAsync()
    {
        if (!_context.CanAccessLocalNetwork || _context.WanUdpClient == null ||
            Volatile.Read(ref _lanSockets) is not { } sockets) return;
        byte[] payload;
        try { payload = _context.GenerateLanBeaconPayload(); }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[LAN DISCOVERY] Could not create a beacon: {ex.Message}");
            return;
        }

        var multicast = new HashSet<(AddressFamily, int)>();
        foreach (LanInterface path in sockets.Interfaces)
        {
            bool v6 = path.Address.AddressFamily == AddressFamily.InterNetworkV6;
            if (v6 ? sockets.IPv6 == null : sockets.IPv4 == null) continue;
            try
            {
                using var sender = SecureNetwork.OpenUdp(new IPEndPoint(path.Address, 0));
                var level = v6 ? SocketOptionLevel.IPv6 : SocketOptionLevel.IP;
                if (!v6) sender.EnableBroadcast = true;

                if (path.Multicast && multicast.Add((path.Address.AddressFamily, path.Index)))
                {
                    try
                    {
                        sender.Client.SetSocketOption(level, SocketOptionName.MulticastTimeToLive, 1);
                        if (v6) sender.Client.SetSocketOption(level, SocketOptionName.MulticastInterface, path.Index);
                        else sender.Client.SetSocketOption(level, SocketOptionName.MulticastInterface, path.Address.GetAddressBytes());
                        var group = v6 ? new IPAddress(sockets.GroupV6.GetAddressBytes(), path.Index) : LanGroupV4;
                        await sender.SendAsync(payload, new IPEndPoint(group, sockets.Port)).ConfigureAwait(false);
                    }
                    catch (SocketException swallowed) { /* The same IPv4 link may still support broadcast. */ QuicPunchLog.Recovered("LAN multicast not sent", swallowed); }
                }

                if (IPAddress.IsLoopback(path.Address))
                    await sender.SendAsync(payload, new IPEndPoint(path.Address, sockets.Port)).ConfigureAwait(false);
                else if (!v6)
                    await sender.SendAsync(payload, new IPEndPoint(path.Broadcast ?? IPAddress.Broadcast, sockets.Port)).ConfigureAwait(false);
            }
            catch (SocketException swallowed) { /* The address may have changed since this snapshot. */ QuicPunchLog.Recovered("LAN broadcast not sent", swallowed); }
        }
    }

    // Windows can throw ProtocolNotSupported for just one family on an otherwise usable adapter.
    internal static (int V4, int V6) LanInterfaceIndices(Func<int?> ipv4, Func<int?> ipv6)
    {
        static int Index(Func<int?> read)
        {
            try { return read() ?? 0; }
            catch (NetworkInformationException) { return 0; }
        }
        return (Index(ipv4), Index(ipv6));
    }

    private static LanInterface[] GetLanInterfaces(bool includeLoopback)
    {
        var paths = new List<LanInterface>();
        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp ||
                (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback && !includeLoopback) ||
                adapter.Name is "QuicPunchAdapter" or "qp-tun0") continue;

            try
            {
                IPInterfaceProperties properties = adapter.GetIPProperties();
                var (indexV4, indexV6) = LanInterfaceIndices(
                    () => properties.GetIPv4Properties()?.Index, () => properties.GetIPv6Properties()?.Index);
                foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                {
                    IPAddress address = unicast.Address;
                    if (OperatingSystem.IsWindows() && unicast.DuplicateAddressDetectionState is
                        DuplicateAddressDetectionState.Tentative or DuplicateAddressDetectionState.Duplicate or DuplicateAddressDetectionState.Invalid)
                        continue;
                    if (address.AddressFamily == AddressFamily.InterNetwork && indexV4 > 0 &&
                        Helpers.Utilities.IsValidPeerAddress(address))
                        paths.Add(new LanInterface(indexV4, address, unicast.PrefixLength, adapter.SupportsMulticast));
                    else if (indexV6 > 0 && address.IsIPv6LinkLocal && adapter.SupportsMulticast)
                        paths.Add(new LanInterface(indexV6, new IPAddress(address.GetAddressBytes(), indexV6), unicast.PrefixLength, true));
                }
            }
            catch (NetworkInformationException swallowed) { /* The interface went away while enumerating it. */ QuicPunchLog.Recovered("LAN interface skipped", swallowed); }
        }

        return paths.Distinct().OrderBy(path => path.Index).ThenBy(path => path.Address.ToString(), StringComparer.Ordinal).ToArray();
    }
}
