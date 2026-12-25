// La puerta de una aplicación: un puerto de 127.0.0.1 que habla SOCKS5 y HTTP y solo admite a quien debe.
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace QuicNet.Routing;

public sealed record GatewayOptions
{
    /// <summary>
    /// Admits a client without credentials, for programs that cannot send them. It receives the client's endpoint,
    /// so the host can check which process owns it.
    /// </summary>
    public Func<IPEndPoint, bool>? Authorize { get; init; }

    public int Port { get; init; }
}

/// <summary>
/// The proxy of one application. Each application gets its own gateway, port and credentials, so the profile that
/// applies to a connection never depends on anything the application says.
/// </summary>
public sealed partial class LocalGateway : IAsyncDisposable
{
    private static readonly TimeSpan Handshake = TimeSpan.FromSeconds(15);

    private readonly AppRouter router;
    private readonly GatewayOptions options;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();
    private readonly string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private int disposed;

    public LocalGateway(AppRouter router, RouteProfile profile, GatewayOptions? options = null)
    {
        router.Validate(profile);
        this.router = router;
        this.options = options ?? new GatewayOptions();
        Profile = profile;
        listener = new TcpListener(IPAddress.Loopback, this.options.Port);
        listener.Start(512);
        Endpoint = (IPEndPoint)listener.LocalEndpoint;
        _ = AcceptAsync();
    }

    public RouteProfile Profile { get; }
    public IPEndPoint Endpoint { get; }

    public NetworkCredential Credential => new("route", password);

    /// <summary>For HTTP_PROXY and HTTPS_PROXY. It carries the password: keep it out of logs.</summary>
    public string HttpProxyUrl => $"http://route:{password}@{Endpoint}";

    /// <summary>For ALL_PROXY. "socks5h" asks the proxy to resolve the names.</summary>
    public string SocksProxyUrl => $"socks5h://route:{password}@{Endpoint}";

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = ServeClientAsync(await listener.AcceptSocketAsync(stop.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeClientAsync(Socket client)
    {
        using (client)
        {
            client.NoDelay = true;
            await using var stream = new NetworkStream(client, ownsSocket: false);
            var remote = (IPEndPoint)client.RemoteEndPoint!;
            bool? authorized = null;
            await ServeAsync(stream, () => client.Shutdown(SocketShutdown.Send),
                () => authorized ??= options.Authorize?.Invoke(remote) == true, stop.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Serves a client that the caller already authenticated, such as the other end of a private Unix socket.</summary>
    public async Task ServeTrustedAsync(Stream client, Action completeWrites, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        await ServeAsync(client, completeWrites, static () => true, linked.Token).ConfigureAwait(false);
    }

    private async Task ServeAsync(Stream client, Action completeWrites, Func<bool> authorized, CancellationToken token)
    {
        try
        {
            byte[] first = new byte[1];
            if (await client.ReadAsync(first, token).ConfigureAwait(false) == 0) return;
            if (first[0] == 5) await ServeSocksAsync(client, completeWrites, authorized, token).ConfigureAwait(false);
            else await ServeHttpAsync(client, completeWrites, authorized, first[0], token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException
                                    or TimeoutException or System.Net.Quic.QuicException) { }
    }

    private bool Valid(string user, string secret) =>
        user == "route" && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(password));

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            stop.Cancel();
            listener.Stop();
        }
        return ValueTask.CompletedTask;
    }
}
