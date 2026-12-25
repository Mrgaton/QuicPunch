// Estado de la red para explicárselo al usuario: comprueba solo si algo falla y alguien lo está mirando.
using QuicPunch.Diagnostics;

namespace QuicPunch;

public partial class QuicPunch
{
    private const long AccessGraceMilliseconds = 8000, AccessRetryMilliseconds = 25000;
    private readonly Lock _accessGate = new();
    private NetworkProblem[] _accessProblems = [];
    private long _accessGeneration = -1, _accessChecked;
    private TaskCompletionSource _accessWake = new();
    private Task _accessCheck = Task.CompletedTask;
    private volatile bool _captivePortal;

    /// <summary>Raised when the explanation of the current network changes.</summary>
    internal event Action? NetworkAccessChanged;

    /// <summary>Android knows by itself when a Wi-Fi asks to sign in.</summary>
    internal void SetCaptivePortal(bool active)
    {
        if (_captivePortal == active) return;
        _captivePortal = active;
        NetworkAccessChanged?.Invoke();
    }

    private bool CanInspectNetwork => IsWanStarted && SecureNetwork.DirectDatagramsAllowed;
    private bool RelayConnected => Discovery.WanNostrDiscovery?.ConnectedRelayCount > 0;
    private bool NetworkWorks => NatCoordinator.CurrentMapping.HasMapping && (RelayConnected || !Discovery.WanNostrDiscoveryEnabled);

    /// <summary>What is known now. If something fails, reading it schedules a check; the event announces the result.</summary>
    internal NetworkProblem[] ReadNetworkAccess()
    {
        // Solo Tor: comprobar la red directa sería precisamente tráfico fuera de Tor.
        if (!CanInspectNetwork) return [];
        if (_captivePortal) return [new(NetworkObstacle.CaptivePortal)];
        long generation = Volatile.Read(ref _networkGeneration);
        lock (_accessGate)
        {
            if (generation != _accessGeneration)
            {
                (_accessGeneration, _accessProblems, _accessChecked) = (generation, [], 0);
                SecureNetwork.ForgetRefusals();
            }
            if (NetworkWorks)
            {
                (_accessProblems, _accessChecked) = ([], 0);
                return [];
            }
            if (_accessCheck.IsCompleted &&
                (_accessChecked == 0 || Environment.TickCount64 - _accessChecked >= AccessRetryMilliseconds))
            {
                var wake = _accessWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                // La primera vez se espera un poco: recién arrancado, todavía no ha contestado nadie.
                long grace = _accessChecked == 0 ? AccessGraceMilliseconds : 0;
                _accessCheck = Task.Run(() => CheckNetworkAccessAsync(generation, grace, wake.Task));
            }
            return _accessProblems;
        }
    }

    /// <summary>Checks now, without the initial wait, and returns the result.</summary>
    internal async Task<NetworkProblem[]> RefreshNetworkAccessAsync(CancellationToken token)
    {
        Task check;
        lock (_accessGate) if (_accessCheck.IsCompleted) _accessChecked = 0;
        ReadNetworkAccess();
        lock (_accessGate) { _accessWake.TrySetResult(); check = _accessCheck; }
        await check.WaitAsync(token).ConfigureAwait(false);
        return ReadNetworkAccess();
    }

    private async Task CheckNetworkAccessAsync(long generation, long grace, Task wake)
    {
        NetworkProblem[] found = [];
        try
        {
            if (grace > 0) await Task.WhenAny(wake, Task.Delay(TimeSpan.FromMilliseconds(grace), LifecycleToken)).ConfigureAwait(false);
            LifecycleToken.ThrowIfCancellationRequested();
            if (!CanInspectNetwork) return;
            if (!NetworkWorks)
            {
                var seen = await SecureNetwork.InspectAccessAsync(RelayConnected, LifecycleToken).ConfigureAwait(false);
                found = NetworkAccess.Evaluate(seen with
                {
                    UdpAnswered = NatCoordinator.CurrentMapping.HasMapping,
                    UdpTested = StunServerEndpoints is { Count: > 0 }
                });
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { return; }
        catch (Exception ex) { QuicPunchLog.Info($"[NETWORK CHECK] {ex.GetType().Name}: {ex.Message}"); }

        lock (_accessGate)
        {
            if (generation != _accessGeneration) return;
            _accessChecked = Environment.TickCount64;
            if (found.SequenceEqual(_accessProblems)) return;
            _accessProblems = found;
        }
        QuicPunchLog.Info("[NETWORK CHECK] " + (found.Length == 0 ? "No obstacle found." : string.Join(", ", found.Select(problem => problem.Kind))));
        NetworkAccessChanged?.Invoke();
    }
}
