// La puerta de entrada de la librería: conecta con WARP, mantiene la sesión y abre conexiones por ella.
using System.Globalization;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;

namespace QuicNet.Warp;

/// <summary>WARP answered, but refused to open a connection to the destination.</summary>
public sealed class WarpConnectException(string authority, int status) : IOException($"WARP could not connect to {authority} (status {status}).")
{
    public int Status { get; } = status;
}

public sealed class WarpOptions
{
    /// <summary>How long opening one connection may take, the tunnel included.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Turns host names into addresses. By default they are asked to 1.1.1.1 over HTTPS through WARP, so the local
    /// network sees neither the names nor the queries.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<IPAddress[]>>? Resolve { get; init; }

    internal IPEndPoint[]? Endpoints { get; init; }
    internal IPEndPoint[]? TunnelEndpoints { get; init; }
}

/// <summary>
/// Sends the application's TCP connections and UDP datagrams through Cloudflare WARP. Nothing is installed and the
/// network of the device is not touched: only what goes through this object uses WARP.
/// </summary>
public sealed partial class WarpClient : IAsyncDisposable
{
    // El registro no da puertos fijos: 443 es el habitual y los demás son las alternativas que documenta Cloudflare.
    private static readonly int[] Ports = [443, 500, 1701, 4500, 4443, 8443, 8095];
    private static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(800);
    private const int MaxSessions = 4;

    private readonly WarpOptions options;
    private readonly WarpIdentity identity;
    private readonly IPAddress[] addresses;
    private readonly string[] interfaceAddresses;
    private readonly WarpResolver resolver;
    private readonly SemaphoreSlim connecting = new(1, 1);
    private readonly List<Http3Session> sessions = [];
    private bool disposed;

    public WarpClient(WarpAccount account, WarpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        this.options = options ?? new WarpOptions();
        identity = new WarpIdentity(account);
        addresses = [.. account.Endpoints.Select(value => IPAddress.TryParse(value, out var address) ? address : null).OfType<IPAddress>()];
        interfaceAddresses = account.Addresses;
        resolver = new WarpResolver(this);
    }

    /// <summary>False where .NET has no QUIC (Android, or Linux without libmsquic): WARP cannot be used there yet.</summary>
    public static bool IsSupported => QuicConnection.IsSupported;

    /// <summary>The WARP server of the current session, or null while there is none.</summary>
    public IPEndPoint? Server { get; private set; }

    /// <summary>Connects to WARP ahead of time. <see cref="ConnectAsync"/> does it on its own when needed.</summary>
    public async Task OpenAsync(CancellationToken token = default)
    {
        using var limit = Limit(token);
        try { await GetSessionAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("WARP did not answer in time.");
        }
    }

    /// <summary>
    /// Opens a TCP connection to the destination from Cloudflare's network. The stream is raw TCP: use TLS on top,
    /// because WARP can read whatever travels in the clear.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort);
        using var limit = Limit(token);
        try
        {
            // WARP no resuelve nombres en este modo (responde 403): hay que pedirle una dirección.
            IPAddress[] targets = IPAddress.TryParse(host, out var literal) ? [literal] : await ResolveAsync(host, limit.Token).ConfigureAwait(false);
            WarpConnectException? refused = null;
            foreach (var target in targets.Take(4))
            {
                try { return await OpenAsync(new IPEndPoint(target, port), limit.Token).ConfigureAwait(false); }
                catch (WarpConnectException ex) { refused = ex; }
            }
            throw refused ?? throw new SocketException((int)SocketError.HostNotFound);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"WARP did not connect to {host}:{port.ToString(CultureInfo.InvariantCulture)} in time.");
        }
    }

    /// <summary>A callback for <see cref="SocketsHttpHandler.ConnectCallback"/>; works for HttpClient and ClientWebSocket.</summary>
    public Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> ConnectCallback =>
        (context, token) => ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, token);

    /// <summary>A handler whose requests leave through WARP. TLS to each server is end to end, validated as usual.</summary>
    public SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = ConnectCallback
    };

    private async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        host = new IdnMapping().GetAscii(host.TrimEnd('.')).ToLowerInvariant();
        if (Uri.CheckHostName(host) != UriHostNameType.Dns) throw new ArgumentException("Not a host name or address.", nameof(host));
        return options.Resolve is { } custom
            ? await custom(host, token).ConfigureAwait(false)
            : await resolver.ResolveAsync(host, token).ConfigureAwait(false);
    }

    internal async ValueTask<Stream> OpenAsync(IPEndPoint target, CancellationToken token)
    {
        string authority = target.ToString();
        var session = await GetSessionAsync(token).ConfigureAwait(false);
        try { return await session.OpenAsync(authority, token).ConfigureAwait(false); }
        catch (IOException ex) when (ex is not WarpConnectException)
        {
            // La sesión podía estar muerta sin saberlo (cambio de red, reposo): una nueva, una sola vez.
            await DropAsync(session).ConfigureAwait(false);
            session = await GetSessionAsync(token).ConfigureAwait(false);
            return await session.OpenAsync(authority, token).ConfigureAwait(false);
        }
    }

    private CancellationTokenSource Limit(CancellationToken token)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(options.ConnectTimeout);
        return limit;
    }

    private async Task<Http3Session> GetSessionAsync(CancellationToken token)
    {
        await connecting.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (sessions.Find(session => session.IsOpen) is { } open) return open;
            // Las cerradas se retiran; el límite evita acumular las que quedaron a medias.
            while (sessions.Count >= MaxSessions)
            {
                await sessions[0].DisposeAsync().ConfigureAwait(false);
                sessions.RemoveAt(0);
            }
            var (session, server) = await RaceAsync(Candidates(), token).ConfigureAwait(false);
            sessions.Add(session);
            Server = server;
            return session;
        }
        finally { connecting.Release(); }
    }

    private async Task DropAsync(Http3Session session)
    {
        await connecting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!sessions.Remove(session)) return;
            if (sessions.Count == 0) Server = null;
        }
        finally { connecting.Release(); }
        await session.DisposeAsync().ConfigureAwait(false);
    }

    internal IPEndPoint[] Candidates()
    {
        if (options.Endpoints is { } given) return given;
        if (!IsSupported) throw new PlatformNotSupportedException("QUIC is not available on this system.");
        var usable = UsableAddresses();
        IPEndPoint[] candidates = [.. Ports.SelectMany(port => usable.Select(address => new IPEndPoint(address, port)))];
        return candidates.Length > 0 ? candidates : throw new IOException("The account has no usable WARP server address.");
    }

    private IPAddress[] UsableAddresses() =>
        [.. addresses.Where(address => address.AddressFamily != AddressFamily.InterNetworkV6 || Socket.OSSupportsIPv6)];

    // Cada candidata tiene una ventaja corta sobre la siguiente; un fallo da paso a la siguiente sin esperar.
    private async Task<(Http3Session, IPEndPoint)> RaceAsync(IPEndPoint[] candidates, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new Dictionary<Task<Http3Session>, IPEndPoint>();
        Exception? failure = null;
        int next = 0;
        try
        {
            while (next < candidates.Length || pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (next < candidates.Length)
                {
                    var server = candidates[next++];
                    pending.Add(Task.Run(() => Http3Session.ConnectAsync(server, identity.CreateOptions(), stop.Token), stop.Token), server);
                }
                Task finished = Task.WhenAny(pending.Keys);
                if (next < candidates.Length) await Task.WhenAny(finished, Task.Delay(Stagger, stop.Token)).ConfigureAwait(false);
                else await finished.ConfigureAwait(false);
                foreach (var attempt in pending.Keys.Where(task => task.IsCompleted).ToArray())
                {
                    var server = pending[attempt];
                    pending.Remove(attempt);
                    if (attempt.IsCompletedSuccessfully) return (attempt.Result, server);
                    failure = attempt.Exception?.InnerException ?? failure;
                }
            }
            token.ThrowIfCancellationRequested();
            throw new IOException("No WARP server answered.", failure);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            foreach (var attempt in pending.Keys)
                _ = attempt.ContinueWith(static async task =>
                {
                    if (task.IsCompletedSuccessfully) await task.Result.DisposeAsync().ConfigureAwait(false);
                    else _ = task.Exception;
                }, TaskScheduler.Default);
        }
    }

    public async ValueTask DisposeAsync()
    {
        resolver.Dispose();
        await CloseTunnelAsync().ConfigureAwait(false);
        await connecting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            foreach (var session in sessions) await session.DisposeAsync().ConfigureAwait(false);
            sessions.Clear();
            Server = null;
            identity.Dispose();
        }
        finally { connecting.Release(); }
    }
}
