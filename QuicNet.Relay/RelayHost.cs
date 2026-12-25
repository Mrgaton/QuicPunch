// Pone el relé en marcha en una máquina real: decide el puerto, pide al router que lo abra, mantiene el certificado y dice al
// administrador, con palabras, qué falta.
using System.Net;
using System.Net.Sockets;

namespace QuicNet.Relay;

internal sealed class RelayHost : IAsyncDisposable
{
    private static readonly TimeSpan RenewPort = TimeSpan.FromMinutes(30), RetryPort = TimeSpan.FromMinutes(5);
    private readonly RelayOptions _options;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly RelayCertificates _certificates;
    private readonly RelayServer _server;
    private readonly RouterPort? _router;
    private readonly IPAddress? _local;
    private Task _worker = Task.CompletedTask;
    private IPAddress? _external;
    private string? _portProblem;
    private bool _opened;

    internal RelayServer Server => _server;

    private RelayHost(RelayOptions options, RelayIdentity identity, IPAddress? local, RouterPort? router, Action<string> log, HttpClient? acme)
    {
        (_options, _local, _router, _log) = (options, local, router, log);
        _certificates = new(options, acme);
        _server = new(options, identity, _certificates) { Problems = Problems };
    }

    internal static async Task<RelayHost> StartAsync(RelayOptions options, RelayIdentity identity, Action<string> log, CancellationToken token = default, IPEndPoint? multicast = null, HttpClient? acme = null)
    {
        IPAddress? local = LocalAddress();
        RouterPort? router = null;
        if (options.OpenPort && !options.Http && options.Address == "" && local != null && !IsPublic(local))
            router = await RouterPort.FindAsync(local, token, multicast).ConfigureAwait(false);
        // Muchos routers se niegan a mandar tráfico a un puerto interior por debajo del 1024. El de fuera no cambia.
        options = options with { Port = options.Port ?? (router != null ? 7443 : options.PublicPort) };
        var host = new RelayHost(options, identity, local, router, log, acme);
        try { await host._server.StartAsync(token).ConfigureAwait(false); }
        catch (IOException e) when (e.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw new IOException($"A port the relay needs is in use by another program ({options.Port}{(options.AdminPort > 0 ? $" or {options.AdminPort}" : "")}). If it is a web server, either set \"port\" (RELAY_PORT) to another one or put the relay behind it with \"http\" and \"trustedProxies\".", e);
        }
        catch (Exception e) when (e is SocketException { SocketErrorCode: SocketError.AccessDenied } || e.InnerException is SocketException { SocketErrorCode: SocketError.AccessDenied })
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw new IOException($"This user cannot listen on port {options.Port}. Install the relay as a service, or set \"port\" (RELAY_PORT) to one above 1023.", e);
        }
        catch { await host.DisposeAsync().ConfigureAwait(false); throw; }
        host._worker = host.RunAsync();
        return host;
    }

    private async Task RunAsync()
    {
        string last = "";
        bool certificate = false;
        try
        {
            for (long port = 0; ;)
            {
                if (_router != null && Environment.TickCount64 >= port)
                {
                    await OpenPortAsync().ConfigureAwait(false);
                    port = Environment.TickCount64 + (long)(_opened ? RenewPort : RetryPort).TotalMilliseconds;
                }
                if (!certificate) { certificate = true; _certificates.Start(PublicAddress, _log); }
                string problems = string.Join("\n", Problems());
                if (problems != last) { last = problems; if (problems != "") _log("Needs attention:\n  - " + problems.Replace("\n", "\n  - ")); else _log("No problems."); }
                await Task.Delay(5000, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task OpenPortAsync()
    {
        string? refused = await _router!.OpenAsync(_options.PublicPort, _server.Port, _stop.Token).ConfigureAwait(false);
        _external = await _router.ExternalAddressAsync(_stop.Token).ConfigureAwait(false);
        if (refused == null && !_opened) _log($"The router ({_router.Router}) sends TCP port {_options.PublicPort} to {_local}, port {_server.Port}.");
        _opened = refused == null;
        _portProblem = refused != null
            ? $"The router ({_router.Router}) did not open TCP port {_options.PublicPort}: {refused}. Create this rule in its settings: TCP {_options.PublicPort} -> {_local} port {_server.Port}, and reserve the address {_local} for this computer."
            : _external != null && !IsPublic(_external)
                ? $"The router has no public address of its own ({_external}): either it is behind another router, which also needs the rule, or your provider shares one address among customers (CGNAT). In that case ask them for a public address or use a rented server."
                : null;
    }

    private IPAddress? PublicAddress() => _external != null && IsPublic(_external) ? _external : _local != null && IsPublic(_local) ? _local : null;

    private string[] Problems()
    {
        var all = new List<string>();
        if (_portProblem != null) all.Add(_portProblem);
        else if (_router == null && _options is { OpenPort: true, Http: false, Address: "" } && _local != null && !IsPublic(_local) && !_server.Reached)
            all.Add($"This computer has no public address and no router answered to UPnP. Make sure TCP port {_options.PublicPort} reaches port {_server.Port} here{(RunningInContainer ? " (in Docker, network_mode: host lets the relay ask the router)" : "")}. This notice goes away with the first visit from the Internet.");
        if (_certificates.Problem is { } certificate) all.Add(certificate);
        else if (_options is { Domain: "", Certificate: "", Http: false }) all.Add("The certificate is self-signed and strict firewalls will refuse it. Set \"domain\" (RELAY_DOMAIN) to a name, to your public address or to \"auto\" to get one from Let's Encrypt, accepting its terms.");
        if (_options.Domain != "" && _options.PublicPort != 443) all.Add("Automatic certificates need public port 443.");
        if (_server.Masked) all.Add("Every visitor seems to come from the same internal address, so the limits for one apply to all. In Docker use network_mode: host; behind a web server use \"http\" and \"trustedProxies\".");
        if (OperatingSystem.IsLinux() && _server.CongestionControl is not ("bbr" or "")) all.Add($"BBR is not available, so speed drops a lot on lossy networks. As root{(RunningInContainer ? ", outside the container," : "")} run: modprobe tcp_bbr && echo tcp_bbr > /etc/modules-load.d/quicnet-relay.conf, and restart the relay.");
        if (_options.Limits.MonthlyGigabytes > 0 && _server.MonthBytes > _options.Limits.MonthlyGigabytes * 0.8e9) all.Add($"{_server.MonthBytes / 1e9:0} of the {_options.Limits.MonthlyGigabytes:0} GB for this month are used. Past the limit circuits drop to 128 kbit/s.");
        return [.. all];
    }

    internal static bool RunningInContainer => Environment.GetEnvironmentVariable("RELAY_IN_CONTAINER") == "1";

    /// <summary>La dirección con la que este equipo saldría a Internet. No envía nada.</summary>
    private static IPAddress? LocalAddress()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { socket.Connect(IPAddress.Parse("1.1.1.1"), 443); return (socket.LocalEndPoint as IPEndPoint)?.Address; }
        catch (SocketException) { return null; }
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        byte[] b = address.GetAddressBytes();
        if (b.Length == 16) return (b[0] & 0xe0) == 0x20;
        return (b[0], b[1]) is not ((0 or 10 or 127 or >= 224, _) or (100, >= 64 and < 128) or (169, 254) or (172, >= 16 and < 32) or (192, 168) or (198, 18 or 19));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _worker.ConfigureAwait(false);
        if (_opened) await _router!.CloseAsync(_options.PublicPort).ConfigureAwait(false);
        _router?.Dispose();
        await _certificates.DisposeAsync().ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
    }
}
