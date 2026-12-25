// El servidor: entrada HTTPS, saludo de cada canal y mantenimiento. Todo entra por el mismo puerto y con forma de web; el
// relé no abre ninguna conexión hacia fuera.
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace QuicNet.Relay;

public sealed class RelayServer : IAsyncDisposable
{
    private static readonly TimeSpan GreetingTime = TimeSpan.FromSeconds(10), SilentTime = TimeSpan.FromSeconds(75);
    private readonly RelayOptions _options;
    private readonly RelayStatistics _statistics;
    private readonly CircuitTable _circuits;
    private readonly Meetings _meetings;
    private readonly HttpSessions _sessions;
    private readonly AddressLimiter _connections, _channels;
    private readonly SemaphoreSlim _handshakes = new(Math.Max(2, Environment.ProcessorCount));
    private readonly byte[] _accessKey, _page;
    private readonly CancellationTokenSource _stopping = new();
    private readonly long _started = Environment.TickCount64;
    private readonly RelayCertificates _certificates;
    private readonly IPNetwork[] _proxies;
    private WebApplication? _web, _admin;
    private Task _maintenance = Task.CompletedTask;
    private int _open, _faults;
    private long _internalVisits, _publicVisits;

    internal RelayServer(RelayOptions options, RelayIdentity identity, RelayCertificates certificates)
    {
        _options = options.Checked();
        Identity = identity;
        _certificates = certificates;
        _proxies = options.Proxies;
        _statistics = new(options.DataDirectory == "" ? null : Path.Combine(options.DataDirectory, "traffic.json"));
        _circuits = new(options.Limits, _statistics);
        _meetings = new(options.Limits, _circuits, _statistics);
        _sessions = new(this, options.Limits);
        _connections = new(options.Limits.ConnectionsPerAddress);
        _channels = new(options.Limits.ChannelsPerAddress, options.Limits.NewChannelsPerMinute);
        _accessKey = SHA256.HashData(Encoding.UTF8.GetBytes(options.AccessKey));
        string contact = options.Contact == "" ? "" : $"<p>Contact: {WebUtility.HtmlEncode(options.Contact)}</p>";
        _page = Encoding.UTF8.GetBytes($"<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>QuicNet relay</title>" +
            $"<body style=\"font:16px system-ui;max-width:40rem;margin:4rem auto;padding:0 1rem\"><h1>QuicNet relay</h1><p>This server passes encrypted traffic between two QuicNet devices that cannot reach each other directly. It cannot read it, does not store it and never connects to other sites.</p>{contact}</body></html>");
    }

    public RelayIdentity Identity { get; }
    public int Port { get; private set; }
    public int AdminPort { get; private set; }
    /// <summary>Control de congestión que usan de verdad las conexiones del relé.</summary>
    public string CongestionControl { get; private set; } = "";
    /// <summary>Lo que hay que enseñar al administrador en el estado.</summary>
    internal Func<string[]> Problems { get; init; } = () => [];
    /// <summary>Ya ha entrado alguien desde Internet.</summary>
    internal bool Reached => Interlocked.Read(ref _publicVisits) > 0;
    /// <summary>Han entrado muchos y todos con una dirección interna: algo por delante oculta la verdadera.</summary>
    internal bool Masked => !_options.Http && !Reached && Interlocked.Read(ref _internalVisits) > 200;
    internal long MonthBytes => _statistics.MonthBytes;

    public async Task StartAsync(CancellationToken token = default)
    {
        _web = Build(kestrel =>
        {
            kestrel.Limits.MaxConcurrentConnections = _options.Limits.MaxConnections;
            kestrel.Limits.MaxConcurrentUpgradedConnections = _options.Limits.MaxConnections;
            kestrel.Limits.RequestHeadersTimeout = GreetingTime;
            kestrel.Limits.MaxRequestBodySize = PollingChannel.MaxBatch;
            var address = _options.Address == "" ? Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any : IPAddress.Parse(_options.Address);
            kestrel.Listen(address, _options.Port ?? _options.PublicPort, listen =>
            {
                listen.Protocols = _options.Http ? HttpProtocols.Http1 : HttpProtocols.Http1AndHttp2;
                listen.Use(next => connection => LimitAsync(next, connection)); // Antes de TLS, que es lo que cuesta.
                if (_options.Http) return;
                listen.UseHttps(new TlsHandshakeCallbackOptions
                {
                    HandshakeTimeout = GreetingTime,
                    OnConnection = context => new(context.Connection.Items.ContainsKey(ChallengeMark) && _certificates.Challenge is { } challenge
                        ? new SslServerAuthenticationOptions { ServerCertificateContext = challenge, ApplicationProtocols = [ChallengeProtocol] }
                        : new SslServerAuthenticationOptions { ServerCertificateContext = _certificates.Current, ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11] })
                });
            });
        }, sockets => sockets.CreateBoundListenSocket = endpoint =>
        {
            var socket = Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
            CongestionControl = RelaySockets.Tune(socket); // Las conexiones aceptadas lo heredan.
            return socket;
        });
        _web.Use(async (context, next) =>
        {
            if (_options.Http && !Trusted(context.Connection.RemoteIpAddress)) { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
            try { await next(context).ConfigureAwait(false); }
            catch (Exception e) when (!RelayCircuit.IsClosure(e) && e is not Microsoft.AspNetCore.Http.BadHttpRequestException) { Fault(e); throw; }
        });
        _web.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(25), KeepAliveTimeout = TimeSpan.FromSeconds(20) });
        _web.MapGet("/", context => { context.Response.ContentType = "text/html; charset=utf-8"; return context.Response.Body.WriteAsync(_page).AsTask(); });
        _web.MapGet("/ws", WebSocketAsync);
        _web.MapPost("/u/{session}", context => _sessions.UploadAsync(context, Session(context)));
        _web.MapGet("/d/{session}", context => _sessions.DownloadAsync(context, Session(context)));
        _web.MapPost("/u/{session}/{number}", context => _sessions.PollAsync(context, Session(context), upload: true));
        _web.MapGet("/d/{session}/{number}", context => _sessions.PollAsync(context, Session(context), upload: false));
        static string Session(HttpContext context) => context.Request.RouteValues["session"] as string ?? "";
        await _web.StartAsync(token).ConfigureAwait(false);
        Port = new Uri(_web.Urls.First()).Port;

        if (_options.AdminPort > 0)
        {
            _admin = Build(kestrel => kestrel.Listen(IPAddress.Loopback, _options.AdminPort));
            _admin.Use((context, next) =>
            {
                // Una página web que apunte su dominio a 127.0.0.1 no debe poder leerlo.
                if (context.Request.Host.Host is "127.0.0.1" or "localhost") return next(context);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            });
            _admin.MapGet("/status", context => context.Response.WriteAsJsonAsync(Status(), RelayJson.Default.RelayStatus));
            _admin.MapGet("/metrics", context => { context.Response.ContentType = "text/plain; version=0.0.4"; return context.Response.WriteAsync(RelayStatistics.Prometheus(Status())); });
            await _admin.StartAsync(token).ConfigureAwait(false);
            AdminPort = new Uri(_admin.Urls.First()).Port;
        }
        _maintenance = MaintainAsync();
    }

    private static WebApplication Build(Action<KestrelServerOptions> configure, Action<Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.SocketTransportOptions>? sockets = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear(); // ASPNETCORE_URLS o un appsettings.json ajeno no abren puertos.
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        if (sockets != null) builder.WebHost.UseSockets(sockets);
        builder.WebHost.ConfigureKestrel(kestrel => { kestrel.AddServerHeader = false; configure(kestrel); });
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(3));
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>(); // Las señales las atiende Program.
        return builder.Build();
    }

    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }

    internal static string Version => typeof(RelayServer).Assembly.GetName().Version?.ToString(3) ?? "";

    public RelayStatus Status() => new(Convert.ToHexStringLower(Identity.Id), Version,
        (Environment.TickCount64 - _started) / 1000, Problems(), _options.Http ? "provided by the proxy" : _certificates.Description, Port, _meetings.Sessions, _meetings.Listening, _circuits.Count, _statistics.CircuitsTotal,
        _statistics.BytesRelayed, _statistics.PacketsDropped, _statistics.MonthBytes / 1e9, _options.Limits.MonthlyGigabytes, CongestionControl,
        _statistics.Channels, _statistics.Refusals);

    private async Task LimitAsync(ConnectionDelegate next, ConnectionContext connection)
    {
        var address = (connection.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
        if (_options.Http && Trusted(address)) { await next(connection).ConfigureAwait(false); return; } // Aquí llega todo el mundo.
        if (!_connections.TryTake(address)) { _statistics.Refused("connections"); connection.Abort(); return; }
        try
        {
            if (_certificates.Challenge != null) await MarkChallengeAsync(connection).ConfigureAwait(false);
            await next(connection).ConfigureAwait(false);
        }
        finally { _connections.Release(address); }
    }

    private const string ChallengeMark = "acme";
    private static readonly SslApplicationProtocol ChallengeProtocol = new("acme-tls/1");

    // La autoridad de certificados se distingue por el protocolo que pide en su saludo TLS. Se mira sin consumirlo.
    private static async Task MarkChallengeAsync(ConnectionContext connection)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed);
        stop.CancelAfter(GreetingTime);
        var input = connection.Transport.Input;
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(stop.Token).ConfigureAwait(false);
                byte[] hello = System.Buffers.BuffersExtensions.ToArray(read.Buffer.Slice(0, Math.Min(read.Buffer.Length, 16 * 1024)));
                bool complete = read.IsCompleted || hello.Length >= 16 * 1024 || hello.Length >= 5 && hello.Length >= 5 + (hello[3] << 8 | hello[4]);
                input.AdvanceTo(read.Buffer.Start, complete ? read.Buffer.Start : read.Buffer.End);
                if (!complete) continue;
                if (hello.AsSpan().IndexOf("\u000aacme-tls/1"u8) >= 0) connection.Items[ChallengeMark] = true;
                return;
            }
        }
        catch (OperationCanceledException) { connection.Abort(); }
    }

    private bool Trusted(IPAddress? address)
    {
        if (address == null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return _proxies.Any(network => network.Contains(address));
    }

    /// <summary>De quién viene la petición. Detrás de un proxy, la última dirección que él no reconoce como suya.</summary>
    internal IPAddress AddressOf(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress ?? IPAddress.None;
        if (_options.Http)
            foreach (string item in context.Request.Headers["X-Forwarded-For"].SelectMany(line => (line ?? "").Split(',')).Reverse())
            {
                if (!Trusted(address) || !IPAddress.TryParse(item.Trim(), out var previous)) break;
                address = previous;
            }
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    private void Fault(Exception e)
    {
        _statistics.Refused("fault");
        // Se enseñan los primeros: bastan para saber qué pasa y no llenan el disco.
        if (Interlocked.Increment(ref _faults) <= 20) Console.Error.WriteLine($"Unexpected error: {e}");
    }

    internal bool HasRoom(int sessions) => sessions < _options.Limits.MaxConnections && !_stopping.IsCancellationRequested;

    internal bool TryEnter(HttpContext context, out IPAddress address)
    {
        address = AddressOf(context);
        if (RelayHost.IsPublic(address)) Interlocked.Increment(ref _publicVisits);
        else if (!IPAddress.IsLoopback(address)) Interlocked.Increment(ref _internalVisits);
        if (Interlocked.Increment(ref _open) <= _options.Limits.MaxConnections && !_stopping.IsCancellationRequested && _channels.TryTake(address)) return true;
        Interlocked.Decrement(ref _open);
        _statistics.Refused("channels");
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        return false;
    }

    internal void Leave(IPAddress address)
    {
        Interlocked.Decrement(ref _open);
        _channels.Release(address);
    }

    private async Task WebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        // Una web abierta en un navegador no es un cliente: así no puede usar a sus visitantes para gastar el relé.
        if (context.Request.Headers.Origin.Count > 0) { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        if (!TryEnter(context, out var address)) return;
        try
        {
            await using var channel = new WebSocketChannel(await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false));
            await RunAsync(channel, address, context.RequestAborted).ConfigureAwait(false);
        }
        finally { Leave(address); }
    }

    /// <summary>
    /// Atiende un canal hasta que termina. El primer mensaje dice qué es por su largo: 1 byte pide las claves del relé, 32
    /// son el billete de un circuito y lo demás, un saludo.
    /// </summary>
    internal async Task RunAsync(RelayChannel channel, IPAddress address, CancellationToken aborted)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(aborted, _stopping.Token);
        byte[] buffer = new byte[RelayChannel.MaxMessage];
        try
        {
            using var greeting = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            greeting.CancelAfter(GreetingTime);
            int length = await channel.ReceiveAsync(buffer, greeting.Token).ConfigureAwait(false);
            if (length == 1)
            {
                await channel.SendAsync(Identity.PublicKey, greeting.Token).ConfigureAwait(false);
                length = await channel.ReceiveAsync(buffer, greeting.Token).ConfigureAwait(false);
            }
            if (length == RelayMessage.TicketBytes)
            {
                if (_circuits.Find(buffer.AsSpan(0, length)) is not { } joined) { _statistics.Refused("ticket"); return; }
                _statistics.Channel(channel.Transport);
                await joined.Circuit.RunAsync(joined.Side, channel, _statistics).ConfigureAwait(false);
                return;
            }
            if (length < RelayHandshake.HelloBytes) { _statistics.Refused("greeting"); return; }

            byte[] reply;
            RelaySealer sealer;
            await _handshakes.WaitAsync(greeting.Token).ConfigureAwait(false);
            try { (reply, sealer) = RelayHandshake.Accept(Identity, buffer.AsSpan(0, length)); }
            finally { _handshakes.Release(); }
            using (sealer)
            {
                await channel.SendAsync(reply, greeting.Token).ConfigureAwait(false);
                length = await channel.ReceiveAsync(buffer, greeting.Token).ConfigureAwait(false);
                if (length == 0) return;
                var session = new ControlSession(channel, sealer, address);
                if (session.Open(buffer.AsSpan(0, length)) is not RelayMessage.Open open) throw new InvalidDataException("Expected an opening message.");
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(open.AccessKey)), _accessKey))
                {
                    _statistics.Refused(nameof(RelayReason.AccessKey));
                    await session.SendAsync(new RelayMessage.Rejected(RelayReason.AccessKey)).ConfigureAwait(false);
                    return;
                }
                await session.SendAsync(new RelayMessage.Welcome(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), address, (uint)(_options.Limits.CircuitMbps * 1000),
                    ControlSession.MaxListening)).ConfigureAwait(false);
                _statistics.Channel(channel.Transport);
                _meetings.Add(session);
                try
                {
                    using var silence = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                    while (true)
                    {
                        silence.CancelAfter(SilentTime);
                        length = await channel.ReceiveAsync(buffer, silence.Token).ConfigureAwait(false);
                        if (length == 0) return;
                        await _meetings.HandleAsync(session, session.Open(buffer.AsSpan(0, length))).ConfigureAwait(false);
                    }
                }
                finally { _meetings.Remove(session); }
            }
        }
        catch (Exception e) when (e is CryptographicException or InvalidDataException) { _statistics.Refused("malformed"); }
        catch (Exception e) when (RelayCircuit.IsClosure(e)) { }
    }

    private async Task MaintainAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        long last = Environment.TickCount64, saved = last;
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
                // Un fallo aquí no puede dejar al relé sin límites ni caducidades.
                try
                {
                    long now = Environment.TickCount64;
                    _circuits.Maintain(Math.Max(0.05, (now - last) / 1000.0), _options.Limits.MonthlyGigabytes > 0 && _statistics.MonthBytes > _options.Limits.MonthlyGigabytes * 1e9);
                    last = now;
                    _meetings.Maintain();
                    _sessions.Maintain(now);
                    if (now - saved < 30_000) continue;
                    saved = now;
                    Save();
                }
                catch (Exception e) when (e is not OperationCanceledException) { Fault(e); }
        }
        catch (OperationCanceledException) { }
    }

    private void Save()
    {
        try { _statistics.Save(DateTime.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not save the traffic count: {e.Message}"); }
    }

    /// <summary>Avisa a los equipos, cierra y guarda el recuento.</summary>
    public async Task StopAsync()
    {
        if (_stopping.IsCancellationRequested) return;
        await Task.WhenAny(_meetings.AnnounceAsync(new RelayMessage.Draining(5)), Task.Delay(1000)).ConfigureAwait(false);
        await _stopping.CancelAsync().ConfigureAwait(false);
        _circuits.EndAll();
        await _maintenance.ConfigureAwait(false);
        Save();
        foreach (var app in new[] { _web, _admin })
            if (app != null) { await app.StopAsync().ConfigureAwait(false); await app.DisposeAsync().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
