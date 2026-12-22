using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace QuicPunch;

public static partial class SecureNetwork
{
    internal sealed record Resolver(string Name, string Address)
    {
        internal readonly IPAddress Ip = IPAddress.Parse(Address);
        internal readonly Uri Url = new($"https://{Name}/dns-query");
    }

    internal static readonly Resolver[] Providers =
    [
        new("cloudflare-dns.com", "1.1.1.1"),
        new("dns.google", "8.8.8.8"),
        new("unfiltered.joindns4.eu", "86.54.11.100"),
        new("doh.dns.sb", "185.222.222.222"),
        new("dns.mullvad.net", "194.242.2.2"),
        new("cloudflare-dns.com", "2606:4700:4700::1111"),
        new("dns.google", "2001:4860:4860::8888"),
        new("unfiltered.joindns4.eu", "2a13:1001::86:54:11:100"),
        new("dns.mullvad.net", "2a07:e340::2"),
        new("cloudflare-dns.com", "1.0.0.1"),
        new("dns.google", "8.8.4.4"),
        new("cloudflare-dns.com", "2606:4700:4700::1001"),
        new("dns.google", "2001:4860:4860::8844")
    ];

    private static readonly HttpClient[] Clients = Providers.Select(p => CreateClient(p, null)).ToArray();
    private static readonly ConcurrentDictionary<(string, ushort), (IPAddress[] Addresses, long Until)> Cache = new();
    private static int preferred;

    private delegate ValueTask<Stream> Tunnel(string host, int port, CancellationToken token);

    // Fijado por SecureNetwork.Egress cuando algún nodo tiene las conexiones directas desactivadas.
    // QuicNet.ReleaseTools enlaza este archivo sin él y siempre sale directamente.
    private static volatile Func<Tunnel?>? egress;

    // direct solo es para lo imprescindible antes de que Tor exista (descargar el propio Tor).
    internal static SocketsHttpHandler CreateHandler(bool redirect = false, bool direct = false) => CreateHandler(null, redirect, direct);

    private static SocketsHttpHandler CreateHandler(Func<Uri, Tunnel>? route, bool redirect, bool direct = false)
    {
        var handler = NewHandler();
        handler.AllowAutoRedirect = redirect;
        handler.ConnectCallback = async (context, token) =>
        {
            var endpoint = context.DnsEndPoint;
            var uri = context.InitialRequestMessage.RequestUri!;
            if (uri.Scheme is not ("https" or "wss") && !uri.IsLoopback)
                throw new HttpRequestException("Public connections require TLS.");
            var tunnel = route?.Invoke(uri) ?? (direct || uri.IsLoopback ? null : egress?.Invoke());
            if (tunnel != null && endpoint.Host.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
                return await tunnel(endpoint.Host, endpoint.Port, token).ConfigureAwait(false);
            var addresses = await ResolveCoreAsync(endpoint.Host, tunnel, token).ConfigureAwait(false);
            return await ConnectAsync(addresses, endpoint.Port, tunnel, token).ConfigureAwait(false);
        };
        return handler;
    }

    private static SocketsHttpHandler NewHandler() => new()
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(20),
        SslOptions =
        {
            RemoteCertificateValidationCallback = CertificateTransparencyLog.Verify,
            // Prevent the platform chain builder from doing its own DNS/HTTP fetches.
            // Reject known revocations even when offline status is unavailable for another issuer.
            CertificateChainPolicy = new X509ChainPolicy
            {
                DisableCertificateDownloads = true,
                ApplicationPolicy = { new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1") },
                RevocationMode = X509RevocationMode.Offline,
                VerificationFlags = X509VerificationFlags.IgnoreEndRevocationUnknown |
                                    X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown |
                                    X509VerificationFlags.IgnoreRootRevocationUnknown
            }
        }
    };

    private static async ValueTask<Stream> ConnectAsync(IPAddress[] addresses, int port, Tunnel? tunnel, CancellationToken token)
    {
        if (tunnel != null)
        {
            foreach (var address in addresses)
            {
                try
                {
                    return await tunnel(address.ToString(), port, token).ConfigureAwait(false);
                }
                catch (IOException ex) when (!address.Equals(addresses[^1]))
                {
                    // QuicNet.ReleaseTools links this file without QuicPunchLog.
                    System.Diagnostics.Trace.TraceWarning($"[TOR] Tunnel to a resolved address failed ({ex.GetType().Name}).");
                }
            }
            throw new IOException("Tor connection failed.");
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, token).ConfigureAwait(false);
            Track(socket);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Las conexiones directas quedan en los pools; hay que cerrarlas al pasar a solo Tor.
    private static readonly List<WeakReference<Socket>> directSockets = [];

    private static void Track(Socket socket)
    {
        if (socket.RemoteEndPoint is IPEndPoint endpoint && IPAddress.IsLoopback(endpoint.Address)) return;
        lock (directSockets)
        {
            directSockets.RemoveAll(entry => !entry.TryGetTarget(out var open) || !open.Connected);
            directSockets.Add(new(socket));
        }
    }

    internal static void DropDirectConnections()
    {
        lock (directSockets)
        {
            foreach (var entry in directSockets)
                if (entry.TryGetTarget(out var socket)) socket.Dispose();
            directSockets.Clear();
        }
    }

    private static HttpClient CreateClient(Resolver resolver, Tunnel? tunnel)
    {
        var handler = NewHandler();
        handler.ConnectCallback = (_, token) => ConnectAsync([resolver.Ip], 443, tunnel, token);
        return new HttpClient(handler) { MaxResponseContentBufferSize = 65535 };
    }

    public static Task<IPAddress[]> ResolveAsync(string host, CancellationToken token = default) =>
        ResolveCoreAsync(host, egress?.Invoke(), token);

    private static async Task<IPAddress[]> ResolveCoreAsync(string host, Tunnel? tunnel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host, out var address)) return [address];
        host = new IdnMapping().GetAscii(host.TrimEnd('.')).ToLowerInvariant();
        if (host == "localhost") return [IPAddress.Loopback];
        if (host.Length > 253 || !host.Contains('.') || host.EndsWith(".onion", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal) || Uri.CheckHostName(host) != UriHostNameType.Dns)
            throw new SocketException((int)SocketError.HostNotFound);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(tunnel != null ? 18 : 8));
        var ipv4 = LookupAsync(host, 1, tunnel, deadline.Token);
        var ipv6 = LookupAsync(host, 28, tunnel, deadline.Token);
        await Task.WhenAll(ipv4, ipv6).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        IPAddress[] result = [.. await ipv4.ConfigureAwait(false), .. await ipv6.ConfigureAwait(false)];
        if (result.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        return result;
    }

    private static async Task<IPAddress[]> LookupAsync(string host, ushort type, Tunnel? tunnel, CancellationToken token)
    {
        var key = (host, type);
        if (tunnel == null && Cache.TryGetValue(key, out var entry) && entry.Until > Environment.TickCount64)
            return entry.Addresses;

        var answer = await QueryWithFallbackAsync(
            (index, ct) => QueryAsync(index, host, type, tunnel, ct),
            tunnel == null ? Volatile.Read(ref preferred) : 0,
            TimeSpan.FromMilliseconds(tunnel == null ? 1200 : 4000), token).ConfigureAwait(false);

        if (tunnel == null && answer.Index >= 0)
        {
            Volatile.Write(ref preferred, answer.Index);
            CertificateTransparencyLog.ScheduleRefresh();
            if (answer.Ttl > 0 && answer.Addresses.Length != 0)
            {
                if (Cache.Count >= 4096) Cache.Clear();
                Cache[key] = (answer.Addresses, Environment.TickCount64 + answer.Ttl * 1000L);
            }
        }
        return answer.Addresses;
    }

    internal static async Task<(int Index, IPAddress[] Addresses, uint Ttl)> QueryWithFallbackAsync(
        Func<int, CancellationToken, Task<(IPAddress[] Addresses, uint Ttl)>> query,
        int start, TimeSpan attemptTimeout, CancellationToken token)
    {
        for (int attempt = 0; attempt < Providers.Length && !token.IsCancellationRequested; attempt++)
        {
            int index = (start + attempt) % Providers.Length;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(attemptTimeout);
            try
            {
                var answer = await query(index, timeout.Token).ConfigureAwait(false);
                return (index, answer.Addresses, answer.Ttl);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                if (!token.IsCancellationRequested)
                    System.Diagnostics.Trace.TraceWarning($"[DoH] {Providers[index].Name} failed ({ex.GetType().Name}).");
            }
        }
        return (-1, [], 0);
    }

    private static async Task<(IPAddress[] Addresses, uint Ttl)> QueryAsync(
        int index, string host, ushort type, Tunnel? tunnel, CancellationToken token)
    {
        var provider = Providers[index];
        using var isolated = tunnel != null ? CreateClient(provider, tunnel) : null;
        using var request = new HttpRequestMessage(HttpMethod.Post, provider.Url)
        {
            Version = HttpVersion.Version20,
            Content = new ByteArrayContent(DnsMessage.Query(host, type))
        };
        const string media = "application/dns-message";
        request.Content.Headers.ContentType = new(media);
        request.Headers.Accept.ParseAdd(media);
        using var response = await (isolated ?? Clients[index]).SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != media) throw new InvalidDataException();
        return DnsMessage.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false), host, type);
    }
}
