namespace QuicPunch.Discovery.PortMapping;

/// <summary>Owns one router lease, including renewal and bounded deletion.</summary>
internal sealed class ManagedPortMapping : IAsyncDisposable
{
    private readonly PortMappingCoordinator _mapper;
    private readonly CancellationTokenSource _stop;
    private readonly int _port;
    private readonly string _purpose;
    private readonly Action<PortMappingResult?> _changed;
    private readonly TaskCompletionSource _initial = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _worker = Task.CompletedTask;
    private int _disposeStarted;
    private int _stopDisposed;
    private RouterPortLease? _lease;
    private (IPortMapper Provider, RouterPortLease Lease)? _lastGrant;
    public PortMappingCoordinator Mapper => _mapper;
    private PortMappingResult? _result;
    public PortMappingResult? Result => Volatile.Read(ref _result);
    public bool IsDisposed => Volatile.Read(ref _disposeStarted) != 0;
    public RouterPortLease? Lease => Volatile.Read(ref _lease) is { } lease &&
        (lease.ExpiresAt is not { } expiry || expiry > DateTimeOffset.UtcNow) ? lease : null;
    public Task InitialAttempt => _initial.Task;

    private ManagedPortMapping(int port, string purpose, RouterPortMappingMode mode,
        Action<PortMappingResult?> changed, CancellationToken token, PortMappingCoordinator? known)
    {
        _port = port;
        _purpose = purpose;
        _mapper = new(mode: mode);
        if (known != null) _mapper.UpnpMapper.AdoptGateway(known.UpnpMapper);
        _changed = changed;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    }

    public static async Task<ManagedPortMapping> StartAsync(int port, string purpose, RouterPortMappingMode mode,
        Action<PortMappingResult?> changed, CancellationToken token)
    {
        var lease = Start(port, purpose, mode, changed, token);
        try
        {
            await lease.InitialAttempt.ConfigureAwait(false);
            return lease;
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static ManagedPortMapping Start(int port, string purpose, RouterPortMappingMode mode,
        Action<PortMappingResult?> changed, CancellationToken token, CancellationToken initialAttempt = default,
        PortMappingCoordinator? known = null)
    {
        var lease = new ManagedPortMapping(port, purpose, mode, changed, token, known);
        lease._worker = Task.Run(() => lease.RunAsync(initialAttempt));
        return lease;
    }

    private async Task<bool> RenewAsync(CancellationToken attempt = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, attempt);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        PortMappingResult? result = null;
        try { result = await _mapper.TryMapPortAsync(_port, Result?.ExternalPort ?? _port, lifetime: TimeSpan.FromMinutes(2), ct: timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested && !attempt.IsCancellationRequested) { }
        if (result is { Success: false })
            global::QuicPunch.QuicPunchLog.Info($"[PORT-MAP] {result.ProtocolName}: {result.ErrorMessage}");
        if (result is { Success: true } granted)
        {
            RouterPortLease lease = new(_purpose, granted.ProtocolName, granted.InternalPort, granted.ExternalPort,
                granted.ExternalIp?.ToString(), granted.Lifetime > TimeSpan.Zero ? DateTimeOffset.UtcNow + granted.Lifetime : null);
            if (_mapper.ActiveMapper is { } provider) _lastGrant = (provider, lease);
            Volatile.Write(ref _lease, lease);
            Volatile.Write(ref _result, granted);
        }
        else if (Lease == null)
        {
            Volatile.Write(ref _lease, null);
            Volatile.Write(ref _result, null);
        }
        NotifyChanged(Result);
        return result is { Success: true };
    }

    private async Task RunAsync(CancellationToken initialAttempt)
    {
        try
        {
            bool renewed = await RenewAsync(initialAttempt).ConfigureAwait(false);
            _initial.TrySetResult();
            while (!_stop.IsCancellationRequested)
            {
                double seconds = renewed && Result is { Lifetime.TotalSeconds: > 0 } result
                    ? Math.Clamp(result.Lifetime.TotalSeconds / 2, 0.1, 3600) : 15;
                if (Lease?.ExpiresAt is { } expiry)
                    seconds = Math.Min(seconds, Math.Max(0.1, (expiry - DateTimeOffset.UtcNow).TotalSeconds));
                await Task.Delay(TimeSpan.FromSeconds(seconds), _stop.Token).ConfigureAwait(false);
                if (Lease == null && Result != null)
                {
                    Volatile.Write(ref _lease, null);
                    Volatile.Write(ref _result, null);
                    NotifyChanged(null);
                }
                renewed = await RenewAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested || initialAttempt.IsCancellationRequested)
        {
            _initial.TrySetCanceled();
        }
        catch (Exception ex)
        {
            if (!_initial.TrySetException(ex))
                global::QuicPunch.QuicPunchLog.Info($"[PORT-MAP] Lease worker failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _lease, null);
            Volatile.Write(ref _result, null);
            NotifyChanged(null);
            try { await DeleteAsync().ConfigureAwait(false); }
            finally { _mapper.Dispose(); }
        }
    }

    private async Task DeleteAsync()
    {
        if (_lastGrant is not { } grant ||
            (grant.Lease.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await SecureNetwork.ReleaseRouterAsync(() => grant.Provider.TryUnmapPortAsync(grant.Lease.ExternalPort, ct: timeout.Token)).ConfigureAwait(false); } catch (Exception swallowed) { QuicPunchLog.Recovered("Port mapping release failed", swallowed); }
    }

    private void NotifyChanged(PortMappingResult? result)
    {
        try { _changed(result); }
        catch (Exception ex)
        {
            global::QuicPunch.QuicPunchLog.Info($"[PORT-MAP] Mapping change callback notice: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) == 0)
        {
            try { _stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        try { await _worker.ConfigureAwait(false); }
        finally
        {
            if (Interlocked.Exchange(ref _stopDisposed, 1) == 0)
                _stop.Dispose();
        }
    }
}
