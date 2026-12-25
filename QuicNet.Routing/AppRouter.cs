// Aplica la política: elige túnel, abre la conexión, la cuenta y no la deja escapar si el túnel falla.
using System.Diagnostics;
using System.Net.Sockets;

namespace QuicNet.Routing;

public sealed class AppRouter
{
    private readonly Dictionary<string, IAppTunnel> tunnels;

    public AppRouter(params IEnumerable<IAppTunnel> tunnels) =>
        this.tunnels = tunnels.ToDictionary(tunnel => tunnel.Name, StringComparer.OrdinalIgnoreCase);

    public RouteMetrics Metrics { get; } = new();

    /// <summary>How long opening a connection may take before it counts as failed.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public IReadOnlyCollection<IAppTunnel> Tunnels => tunnels.Values;

    /// <summary>Fails early on a profile that names a tunnel that does not exist.</summary>
    public void Validate(RouteProfile profile)
    {
        foreach (string name in profile.Rules.Select(rule => rule.Tunnel).Append(profile.Tunnel))
            if (!name.Equals(RouteProfile.Block, StringComparison.OrdinalIgnoreCase) && !tunnels.ContainsKey(name))
                throw new ArgumentException($"The profile {profile.Name} uses the unknown tunnel '{name}'.", nameof(profile));
        if (profile.AllowDirectFallback && !tunnels.ContainsKey(RouteProfile.Direct))
            throw new ArgumentException("Direct fallback needs a 'direct' tunnel.", nameof(profile));
    }

    /// <exception cref="TunnelRefusedException">The policy or the exit does not allow the destination.</exception>
    public async ValueTask<(TunnelConnection Connection, RouteFlow Flow)> ConnectAsync(
        RouteProfile profile, string host, int port, CancellationToken token)
    {
        string name = profile.Select(host, port);
        var flow = new RouteFlow { Profile = profile.Name, Protocol = "tcp", Destination = $"{host}:{port}", Tunnel = name };
        if (name.Equals(RouteProfile.Block, StringComparison.OrdinalIgnoreCase) || !tunnels.TryGetValue(name, out var tunnel))
        {
            Fail(flow, FlowState.Blocked, "Blocked by the policy.");
            throw new TunnelRefusedException($"{flow.Destination} is blocked by the policy of {profile.Name}.");
        }

        long start = Stopwatch.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(ConnectTimeout);
        try
        {
            TunnelConnection connection;
            try { connection = await tunnel.ConnectAsync(host, port, limit.Token).ConfigureAwait(false); }
            catch (Exception ex) when (profile.AllowDirectFallback && ex is not TunnelRefusedException && !token.IsCancellationRequested)
            {
                flow.Tunnel = RouteProfile.Direct;
                flow.Error = $"{name} failed: {ex.Message}";
                using var direct = CancellationTokenSource.CreateLinkedTokenSource(token);
                direct.CancelAfter(ConnectTimeout);
                connection = await tunnels[RouteProfile.Direct].ConnectAsync(host, port, direct.Token).ConfigureAwait(false);
            }
            flow.ConnectMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Metrics.Add(flow);
            return (connection, flow);
        }
        catch (Exception ex)
        {
            Fail(flow, ex is TunnelRefusedException ? FlowState.Blocked : FlowState.Failed, ex.Message);
            if (ex is OperationCanceledException && !token.IsCancellationRequested)
                throw new TimeoutException($"{name} did not connect to {flow.Destination} in time.");
            throw;
        }
    }

    // UDP no abre conexión: se elige túnel por destino. Sin salida directa de rescate salvo que el perfil la admita.
    internal async ValueTask<(ITunnelDatagrams? Socket, string Tunnel)> OpenDatagramsAsync(
        RouteProfile profile, string name, CancellationToken token)
    {
        if (!tunnels.TryGetValue(name, out var tunnel)) return (null, name);
        try
        {
            var socket = await tunnel.OpenDatagramsAsync(token).ConfigureAwait(false);
            if (socket != null || !profile.AllowDirectFallback) return (socket, name);
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
        {
            if (!profile.AllowDirectFallback) return (null, name);
        }
        return (await tunnels[RouteProfile.Direct].OpenDatagramsAsync(token).ConfigureAwait(false), RouteProfile.Direct);
    }

    internal void Fail(RouteFlow flow, FlowState state, string error)
    {
        flow.State = state;
        flow.Error = error;
        Metrics.Add(flow);
    }

    // Cada sentido termina por su cuenta, para respetar los cierres a medias; un error corta los dos.
    internal async Task RelayAsync(Stream local, Action completeLocal, TunnelConnection remote, RouteFlow flow, CancellationToken token)
    {
        using var broken = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await Task.WhenAll(
                PumpAsync(local, remote.Stream, remote.CompleteWrites, up: true),
                PumpAsync(remote.Stream, local, completeLocal, up: false)).ConfigureAwait(false);
        }
        finally { Metrics.Close(flow); }

        async Task PumpAsync(Stream from, Stream to, Action finished, bool up)
        {
            byte[] buffer = new byte[64 * 1024];
            try
            {
                int read;
                while ((read = await from.ReadAsync(buffer, broken.Token).ConfigureAwait(false)) > 0)
                {
                    await to.WriteAsync(buffer.AsMemory(0, read), broken.Token).ConfigureAwait(false);
                    Interlocked.Add(ref up ? ref flow.up : ref flow.down, read);
                }
                finished();
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException
                                        or InvalidOperationException or System.Net.Quic.QuicException)
            {
                await broken.CancelAsync().ConfigureAwait(false);
            }
        }
    }
}
