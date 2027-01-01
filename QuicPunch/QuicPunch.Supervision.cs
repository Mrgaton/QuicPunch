// Lo que permite dejar el nodo encendido sin nadie delante: las tareas internas se reinician si fallan, WAN y Tor
// vuelven a arrancar mientras deban estar en marcha y GetHealth cuenta lo que pasa a quien vigile el proceso.
using System.Collections.Concurrent;
using System.Diagnostics;

namespace QuicPunch;

/// <param name="Running">False while it waits to start again after a failure.</param>
/// <param name="Idle">Time since it last completed a pass. It keeps growing if the worker is stuck.</param>
public sealed record NodeWorkerHealth(string Name, bool Running, int Restarts, string? LastError, TimeSpan Idle);

/// <param name="Wanted">The node has to keep it running: starting it asks for it and stopping it withdraws that.</param>
/// <param name="Failures">Consecutive failed starts.</param>
/// <param name="NextAttempt">Time left until the next start, if one is pending.</param>
public sealed record NodeTransportHealth(string Name, bool Wanted, bool Running, int Failures, string? LastError, TimeSpan? NextAttempt);

/// <param name="Responsive">
/// The node itself works. Having no Internet, or a transport that cannot start, does not change it: restarting the
/// process would not help and would close the sessions that still work.
/// </param>
public sealed record NodeHealth(bool Started, bool Responsive, NodeWorkerHealth[] Workers, NodeTransportHealth[] Transports);

/// <summary>Starts a transport again while it is wanted, waiting longer after each failure.</summary>
internal sealed class TransportKeeper(string name, Func<bool> running, Func<CancellationToken, Task> start, Func<bool>? canStart = null)
{
    private readonly object _gate = new();
    private bool _wanted;
    private int _failures;
    private long _dueAt;
    private string? _error;
    private CancellationTokenSource? _attempt;

    internal Func<int, TimeSpan> Delay { get; init; } = static failures =>
        TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(failures, 8))));

    internal bool Wanted { get { lock (_gate) return _wanted; } }

    /// <summary>An explicit start or stop decides from now on, so it also ends the automatic attempt in progress.</summary>
    internal void Want(bool wanted)
    {
        CancellationTokenSource? attempt;
        lock (_gate)
        {
            _wanted = wanted;
            _failures = 0;
            _error = null;
            _dueAt = After(0);
            attempt = _attempt;
        }
        try { attempt?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>The network changed: what failed before may work now.</summary>
    internal void Hurry()
    {
        lock (_gate)
        {
            _failures = 0;
            if (_dueAt - Environment.TickCount64 > 1000) _dueAt = Environment.TickCount64 + 1000;
        }
    }

    /// <summary>Time until something may have to be done. Null if nothing is pending.</summary>
    internal TimeSpan? Pending
    {
        get
        {
            lock (_gate)
                return _wanted && !running() && canStart?.Invoke() != false
                    ? TimeSpan.FromMilliseconds(Math.Max(0, _dueAt - Environment.TickCount64)) : null;
        }
    }

    internal async Task CheckAsync(CancellationToken token)
    {
        CancellationTokenSource attempt;
        lock (_gate)
        {
            if (Pending is not { } wait || wait > TimeSpan.Zero) return;
            attempt = _attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        }
        try
        {
            QuicPunchLog.Info($"[{name}] Not running. Starting it again.");
            await start(attempt.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _failures = 0;
                _error = null;
                // Un arranque correcto que se cae enseguida tampoco se repite sin pausa.
                _dueAt = After(0);
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { token.ThrowIfCancellationRequested(); }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (attempt.IsCancellationRequested) return;
                _error = ex.Message;
                _dueAt = After(++_failures);
                QuicPunchLog.Info($"[{name}] Could not start ({ex.Message}). Next attempt in {Delay(_failures).TotalSeconds:0} s.");
            }
        }
        finally
        {
            lock (_gate) { if (_attempt == attempt) _attempt = null; }
            attempt.Dispose();
        }
    }

    internal NodeTransportHealth Health()
    {
        lock (_gate) return new(name, _wanted, running(), _failures, _error, Pending);
    }

    private long After(int failures) => Environment.TickCount64 + (long)Delay(failures).TotalMilliseconds;
}

public partial class QuicPunch
{
    private sealed class WorkerState
    {
        internal long Beat = Stopwatch.GetTimestamp();
        internal volatile bool Running;
        internal int Restarts;
        internal volatile string? Error;
    }

    // Una pasada normal dura segundos, también con contactos que no responden.
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, WorkerState> _workers = new(StringComparer.Ordinal);
    private readonly TransportKeeper _wanKeeper, _torKeeper;
    private readonly SemaphoreSlim _keeperWake = new(0, 1);
    private Task? _keeperTask;
    private volatile bool _wanReady;
    private CancellationToken _wanLifetime;
    private (int Port, TorRuntimeOptions? Options, TorTransportMode? Mode, CancellationToken Lifetime) _torStart;
    internal Func<int, TimeSpan> WorkerRestartDelay { get; init; } = static failures =>
        TimeSpan.FromMilliseconds(Math.Min(30_000, 250 * Math.Pow(2, Math.Min(failures - 1, 10))));

    public NodeHealth GetHealth()
    {
        var workers = _workers.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => new NodeWorkerHealth(entry.Key,
            entry.Value.Running, Volatile.Read(ref entry.Value.Restarts), entry.Value.Error,
            Stopwatch.GetElapsedTime(Volatile.Read(ref entry.Value.Beat)))).ToArray();
        return new(IsStarted, !IsStarted || workers.All(worker => worker.Idle < StuckAfter), workers, [_wanKeeper.Health(), _torKeeper.Health()]);
    }

    /// <summary>Each pass of a worker says that it is not stuck.</summary>
    private void Beat(string worker)
    {
        if (_workers.TryGetValue(worker, out var state)) Volatile.Write(ref state.Beat, Stopwatch.GetTimestamp());
    }

    // Un error que nadie esperaba terminaba la tarea para siempre y el nodo seguía diciendo que estaba en marcha.
    private async Task RunWorkerAsync(string name, long generation, CancellationToken token, Func<Task> run)
    {
        var state = _workers[name] = new();
        int failures = 0;
        while (IsLifecycleWorkerCurrent(generation, token))
        {
            long started = Stopwatch.GetTimestamp();
            Volatile.Write(ref state.Beat, started);
            state.Running = true;
            Exception? error = null;
            try { await run().ConfigureAwait(false); }
            catch (Exception ex) { error = ex; }
            state.Running = false;
            if (!IsLifecycleWorkerCurrent(generation, token)) return;

            if (Stopwatch.GetElapsedTime(started) > StuckAfter) failures = 0;
            var delay = WorkerRestartDelay(++failures);
            state.Error = error?.Message ?? "It ended without an error.";
            Interlocked.Increment(ref state.Restarts);
            string message = $"[SUPERVISOR] \"{name}\" stopped. Starting it again in {delay.TotalSeconds:0.##} s.";
            // El detalle completo solo la primera vez: si se repite, llenaría el registro.
            if (failures == 1) QuicPunchLog.Error(message, error);
            else QuicPunchLog.Info(message + " " + state.Error);
            try { await Task.Delay(delay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task TransportKeeperLoopAsync(long generation, CancellationToken token)
    {
        try
        {
            while (IsLifecycleWorkerCurrent(generation, token))
            {
                // Arrancar Tor puede tardar minutos y no debe retrasar WAN ni parecer un bloqueo.
                var checks = Task.WhenAll(_wanKeeper.CheckAsync(token), _torKeeper.CheckAsync(token));
                while (await Task.WhenAny(checks, Task.Delay(TimeSpan.FromSeconds(15), token)).ConfigureAwait(false) != checks)
                {
                    token.ThrowIfCancellationRequested();
                    Beat("transports");
                }
                await checks.ConfigureAwait(false);
                Beat("transports");

                var wait = TimeSpan.FromSeconds(15);
                foreach (var pending in new[] { _wanKeeper.Pending, _torKeeper.Pending })
                    if (pending is { } next && next < wait) wait = next;
                if (wait < TimeSpan.FromMilliseconds(100)) wait = TimeSpan.FromMilliseconds(100);
                await _keeperWake.WaitAsync(wait, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal void HurryTransports()
    {
        _wanKeeper.Hurry();
        _torKeeper.Hurry();
        try { _keeperWake.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task RestartWanAsync(CancellationToken attempt)
    {
        await _wanLifecycleLock.WaitAsync(attempt).ConfigureAwait(false);
        try
        {
            if (_wanReady || !IsStarted || !WanEnabled || !_wanKeeper.Wanted) return;
            // Un arranque a medias deja el puerto abierto sin descubrimiento ni STUN: se empieza de cero.
            await StopWanCoreAsync().ConfigureAwait(false);
            try { await StartWanCoreAsync(LocalPort, _wanLifetime, attempt).ConfigureAwait(false); }
            catch (Exception ex)
            {
                await StopWanCoreAsync().ConfigureAwait(false);
                if (ex is not OperationCanceledException || !attempt.IsCancellationRequested) WanLastError = ex.Message;
                throw;
            }
        }
        finally { _wanLifecycleLock.Release(); }
        await RestoreMailboxAsync(attempt).ConfigureAwait(false);
    }

    private async Task RestoreMailboxAsync(CancellationToken attempt)
    {
        if (!RunNostrMailbox) return;
        try { await StartMailboxRelaysAsync(LifecycleToken).WaitAsync(attempt).ConfigureAwait(false); }
        catch (Exception ex) when (!attempt.IsCancellationRequested) { QuicPunchLog.Info($"[NOSTR-MAILBOX] Startup warning: {ex.Message}"); }
    }

    // Tor es otro proceso: puede cerrarse sin que el nodo haga nada.
    private bool IsTorWorking => TorManager is { } tor && TorHub != null && (!_ownsTorManager || tor.Runtime.IsRunning) &&
        _torAcceptLoopTask is not { IsCompleted: true };

    private async Task RestartTorAsync(CancellationToken attempt)
    {
        await _torLifecycleLock.WaitAsync(attempt).ConfigureAwait(false);
        try
        {
            if (IsTorWorking || !IsStarted || !_torKeeper.Wanted) return;
            string? previous = TorLastError;
            await StopTorCoreAsync().ConfigureAwait(false);
            TorLastError = previous;
            var (port, options, mode, lifetime) = _torStart;
            try { await StartTorCoreAsync(port, options, null, lifetime, attempt, mode).ConfigureAwait(false); }
            catch (Exception ex)
            {
                await StopTorCoreAsync().ConfigureAwait(false);
                if (ex is not OperationCanceledException || !attempt.IsCancellationRequested) ReportTorFailure(ex);
                throw;
            }
        }
        finally { _torLifecycleLock.Release(); }
        await RestoreMailboxAsync(attempt).ConfigureAwait(false);
        // Los contactos por Tor solo se buscan al arrancar: con el servicio nuevo hay que volver a llamarlos.
        await AutoConnectSavedPeersAsync(attempt).ConfigureAwait(false);
    }
}
