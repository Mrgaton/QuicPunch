using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using QuicPunch.Discovery.PortMapping;

namespace QuicPunch;

public partial class QuicPunch
{
    private readonly SemaphoreSlim _mappingGate = new(1, 1);
    private ManagedPortMapping? _controlMapping;
    private PortMappingResult? _advertisedMapping;
    private long _controlMappingGeneration;
    private readonly ConcurrentDictionary<int, ManagedPortMapping> _tunnelMappings = new();
    private readonly ConcurrentDictionary<ManagedPortMapping, Task> _mappingMonitors = new();
    private int _portMappingMode;

    /// <summary>Sets the startup policy. Use <see cref="SetRouterPortMappingModeAsync"/> to change it while running.</summary>
    public RouterPortMappingMode PortMappingMode
    {
        get => (RouterPortMappingMode)Volatile.Read(ref _portMappingMode);
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref _portMappingMode, (int)value);
        }
    }

    public event Action? RouterPortMappingsChanged;

    public RouterPortMappingStatus GetRouterPortMappingStatus()
    {
        var mode = PortMappingMode;
        bool wan = IsWanStarted;
        bool allowed = wan && CanAccessLocalNetwork;
        var control = Volatile.Read(ref _controlMapping);
        var controlLease = control?.Lease;
        string state = mode == RouterPortMappingMode.Disabled ? "disabled"
            : !wan ? "wan-off"
            : !allowed ? "permission-required"
            : controlLease != null ? "mapped"
            : control == null ? "checking"
            : "unavailable";
        RouterPortLease[] leases = allowed && mode != RouterPortMappingMode.Disabled
            ? [.. new[] { controlLease }.Concat(_tunnelMappings.Values.Select(mapping => mapping.Lease))
                .OfType<RouterPortLease>().OrderBy(lease => lease.Purpose).ThenBy(lease => lease.InternalPort)]
            : [];
        return new(mode.ToString().ToLowerInvariant(), state, wan ? LocalDiscoveryPort : null, leases,
            allowed && mode != RouterPortMappingMode.Disabled ? control?.Mapper.GetAttempts() ?? [] : []);
    }

    public async Task SetRouterPortMappingModeAsync(RouterPortMappingMode mode, CancellationToken token = default)
    {
        await _mappingGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (PortMappingMode == mode) return;
            PortMappingMode = mode;
            await StopPortMappingsCoreAsync().ConfigureAwait(false);
            await ReplaceControlMappingAsync(udp, _wanLoopCts?.Token ?? LifecycleToken).ConfigureAwait(false);
        }
        finally { _mappingGate.Release(); }
    }

    public async Task RetryRouterPortMappingAsync(CancellationToken token = default)
    {
        await _mappingGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!EnableUpnp || !IsWanStarted || !CanAccessLocalNetwork || _controlMapping?.Lease != null) return;
            await ReplaceControlMappingAsync(udp, _wanLoopCts?.Token ?? LifecycleToken).ConfigureAwait(false);
        }
        finally { _mappingGate.Release(); }
    }

    private async Task StartControlMappingAsync(UdpClient expectedSocket, CancellationToken token)
    {
        await _mappingGate.WaitAsync(token).ConfigureAwait(false);
        try { await ReplaceControlMappingAsync(expectedSocket, token).ConfigureAwait(false); }
        finally { _mappingGate.Release(); }
    }

    private async Task ReplaceControlMappingAsync(UdpClient? expectedSocket, CancellationToken token)
    {
        if (expectedSocket != null && !ReferenceEquals(udp, expectedSocket)) return;
        try
        {
            await ClearControlMappingAsync().ConfigureAwait(false);
            if (expectedSocket == null || token.IsCancellationRequested || !EnableUpnp || !CanAccessLocalNetwork ||
                !ReferenceEquals(udp, expectedSocket)) return;
            if (expectedSocket.Client?.LocalEndPoint is not IPEndPoint endpoint) return;
            long networkGeneration = Volatile.Read(ref _networkGeneration);
            long mappingGeneration = _controlMappingGeneration;
            _controlMapping = await ManagedPortMapping.StartAsync(endpoint.Port, "listener", PortMappingMode, result =>
            {
                lock (_tokenCacheLock)
                {
                    if (mappingGeneration != _controlMappingGeneration || !ReferenceEquals(udp, expectedSocket) ||
                        !EnableUpnp || token.IsCancellationRequested || networkGeneration != Volatile.Read(ref _networkGeneration)) return;
                    PublishControlMapping(result);
                }
                RouterPortMappingsChanged?.Invoke();
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (!ReferenceEquals(udp, expectedSocket) || token.IsCancellationRequested) { }
        finally { RouterPortMappingsChanged?.Invoke(); }
    }

    private void PublishControlMapping(PortMappingResult? result)
    {
        _advertisedMapping = result;
        IsUpnpMapped = result != null;
        ActivePortMappingProtocol = result?.ProtocolName;
        UpdateNatAdvertisement(NatCoordinator.CurrentMapping);
        InvalidateTokenCache();
    }

    private async Task<PortMappingResult?> MapTunnelAsync(int port, CancellationToken token)
    {
        if (token.IsCancellationRequested || !EnableUpnp || !CanAccessLocalNetwork || !_mappingGate.Wait(0)) return null;
        ManagedPortMapping lease;
        long networkGeneration = Volatile.Read(ref _networkGeneration);
        try
        {
            if (!IsWanStarted || _controlMapping is not { Lease: not null, Mapper: { ActiveMode: { } provider } router }) return null;
            if (_tunnelMappings.TryGetValue(port, out var existing)) lease = existing;
            else
            {
                CancellationToken wanToken = _wanLoopCts?.Token ?? LifecycleToken;
                lease = ManagedPortMapping.Start(port, "tunnel", provider,
                    _ => RouterPortMappingsChanged?.Invoke(), wanToken, token, router);
                _tunnelMappings[port] = lease;
                var monitor = MonitorTunnelMappingAsync(port, lease, networkGeneration, wanToken);
                _mappingMonitors[lease] = monitor;
                if (monitor.IsCompleted) _mappingMonitors.TryRemove(lease, out _);
            }
        }
        finally { _mappingGate.Release(); }

        try { await lease.InitialAttempt.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            QuicPunchLog.Info($"[PORT-MAP] Tunnel mapping unavailable: {ex.Message}");
            return null;
        }
        return networkGeneration == Volatile.Read(ref _networkGeneration) &&
            _tunnelMappings.TryGetValue(port, out var current) && ReferenceEquals(lease, current) && lease.Lease != null
            ? lease.Result : null;
    }

    private static bool UsesPort(Multiplexer.QuicPeerMultiplexer mux, int port) => mux.PhysicalConnection.BridgeTransport?.Paths is { } paths
        ? paths.OwnsPort(port) : mux.LocalEndPoint is IPEndPoint endpoint && endpoint.Port == port;

    private async Task MonitorTunnelMappingAsync(int port, ManagedPortMapping lease, long generation, CancellationToken token)
    {
        long started = Environment.TickCount64;
        bool connected = false;
        try
        {
            await lease.InitialAttempt.ConfigureAwait(false);
            if (lease.Lease == null) return;
            while (!token.IsCancellationRequested && !lease.IsDisposed && generation == Volatile.Read(ref _networkGeneration))
            {
                bool active = _peerMultiplexers.Values.Any(m => !m.IsDisposed && UsesPort(m, port));
                if (!active)
                    lock (HandshakeCoordinationLock)
                        active = _overlaps.Values.Any(m=>!m.IsDisposed && UsesPort(m, port));
                if (active) connected = true;
                else if (connected || Environment.TickCount64 - started > 90000) break;
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { QuicPunchLog.Info($"[PORT-MAP] Tunnel lease ended: {ex.Message}"); }
        finally
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _tunnelMappings.TryRemove(new KeyValuePair<int, ManagedPortMapping>(port, lease));
                _mappingMonitors.TryRemove(lease, out _);
                RouterPortMappingsChanged?.Invoke();
            }
        }
    }

    private async Task RefreshPortMappingsForNetworkChangeAsync(CancellationToken token)
    {
        await _mappingGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await StopPortMappingsCoreAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await ReplaceControlMappingAsync(udp, _wanLoopCts?.Token ?? token).ConfigureAwait(false);
        }
        finally { _mappingGate.Release(); }
    }

    private Task StopPortMappingsCoreAsync() => Task.WhenAll(_tunnelMappings.ToArray()
        .Where(entry => _tunnelMappings.TryRemove(entry))
        .Select(entry => entry.Value.DisposeAsync().AsTask()).Append(ClearControlMappingAsync()));

    private async Task ClearControlMappingAsync()
    {
        var control = _controlMapping;
        _controlMapping = null;
        lock (_tokenCacheLock)
        {
            _controlMappingGeneration++;
            if (_advertisedMapping != null) PublishControlMapping(null);
        }
        if (control != null) await control.DisposeAsync().ConfigureAwait(false);
    }

    private async Task StopPortMappingsAsync()
    {
        await _mappingGate.WaitAsync().ConfigureAwait(false);
        try { await StopPortMappingsCoreAsync().ConfigureAwait(false); }
        finally { _mappingGate.Release(); }
        RouterPortMappingsChanged?.Invoke();
    }
}
