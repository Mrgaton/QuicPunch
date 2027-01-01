using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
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
    private static long unansweredUntil;

    private delegate ValueTask<Stream> Tunnel(string[] hosts, int port, CancellationToken token);

    // Fijado por SecureNetwork.Egress cuando algún nodo tiene las conexiones directas desactivadas.
    // QuicNet.ReleaseTools enlaza este archivo sin él y siempre sale directamente.
    private static volatile Func<Tunnel?>? egress;

    // Fijado por SecureNetwork.Route: el túnel elegido para las conexiones propias. El modo solo Tor manda sobre él.
    private static volatile Tunnel? outbound = null; // Lo asigna SecureNetwork.Route.cs, que ReleaseTools no compila.

    internal static SocketsHttpHandler CreateHandler(bool redirect = false) => CreateHandler(null, redirect);

    private static SocketsHttpHandler CreateHandler(Func<Uri, Tunnel>? route, bool redirect)
    {
        var handler = NewHandler();
        handler.AllowAutoRedirect = redirect;
        if (route == null) handler.SslOptions.RemoteCertificateValidationCallback = VerifyObserved;
        handler.ConnectCallback = async (context, token) =>
        {
            var endpoint = context.DnsEndPoint;
            var uri = context.InitialRequestMessage.RequestUri!;
            if (uri.Scheme is not ("https" or "wss") && !uri.IsLoopback)
                throw new HttpRequestException("Public connections require TLS.");
            var tunnel = route?.Invoke(uri) ?? (uri.IsLoopback ? null : egress?.Invoke() ?? outbound);
            if (tunnel != null && endpoint.Host.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
                return await tunnel([endpoint.Host], endpoint.Port, token).ConfigureAwait(false);
            var (addresses, backup) = await ResolveCoreAsync(endpoint.Host, tunnel, token).ConfigureAwait(false);
            if (backup && uri.Scheme is "https" or "wss")
                return await ConnectBackupAsync(handler.SslOptions, endpoint.Host.ToLowerInvariant(), endpoint.Port, addresses, token).ConfigureAwait(false);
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

    // La misma comprobación de siempre; además deja constancia del motivo para poder explicarlo.
    private static bool VerifyObserved(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        bool accepted = CertificateTransparencyLog.Verify(sender, cert, chain, errors);
        OnCertificateChecked((sender as SslStream)?.TargetHostName ?? "", cert as X509Certificate2, chain, errors, accepted);
        return accepted;
    }

    // Implementado en SecureNetwork.Access.cs; QuicNet.ReleaseTools no lo enlaza y la llamada desaparece.
    static partial void OnCertificateChecked(string host, X509Certificate2? cert, X509Chain? chain, SslPolicyErrors errors, bool accepted);

    private static async ValueTask<Stream> ConnectAsync(IPAddress[] addresses, int port, Tunnel? tunnel, CancellationToken token)
    {
        if (tunnel != null)
            return await tunnel(Array.ConvertAll(addresses, address => address.ToString()), port, token).ConfigureAwait(false);

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            OnDirectConnection(socket, addresses);
            await socket.ConnectAsync(addresses, port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Implementado en SecureNetwork.Egress: anota el socket para cerrarlo al pasar a solo Tor y lo rechaza si ese
    // modo ya está activo. QuicNet.ReleaseTools no lo enlaza y la llamada desaparece.
    static partial void OnDirectConnection(Socket socket, IPAddress[] addresses);

    private static HttpClient CreateClient(Resolver resolver, Tunnel? tunnel)
    {
        var handler = NewHandler();
        if (tunnel == null) handler.SslOptions.RemoteCertificateValidationCallback = VerifyObserved;
        handler.ConnectCallback = (_, token) => ConnectAsync([resolver.Ip], 443, tunnel, token);
        return new HttpClient(handler) { MaxResponseContentBufferSize = 65535 };
    }

    public static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token = default) =>
        (await ResolveCoreAsync(host, egress?.Invoke() ?? outbound, token).ConfigureAwait(false)).Addresses;

    // Para listas largas con nombres que ya no existen: sin excepción por cada uno.
    // Vacío si el nombre no tiene direcciones y null si ningún resolutor contestó.
    internal static async Task<IPAddress[]?> TryResolveAsync(string host, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var address)) return [address];
        if (!host.Contains('.') || Uri.CheckHostName(host) != UriHostNameType.Dns) return [];
        var tunnel = egress?.Invoke() ?? outbound;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(tunnel != null ? 18 : 8));
        var name = new IdnMapping().GetAscii(host.TrimEnd('.')).ToLowerInvariant();
        var answers = await Task.WhenAll(LookupAsync(name, 1, tunnel, deadline.Token),
            LookupAsync(name, 28, tunnel, deadline.Token)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return answers.Any(answer => answer.Answered) ? [.. answers.SelectMany(answer => answer.Addresses)] : null;
    }

    // Backup indica que ningún resolutor contestó y las direcciones son las incluidas (SecureNetwork.Backup.cs).
    private static async Task<(IPAddress[] Addresses, bool Backup)> ResolveCoreAsync(string host, Tunnel? tunnel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host, out var address)) return ([address], false);
        host = new IdnMapping().GetAscii(host.TrimEnd('.')).ToLowerInvariant();
        if (host == "localhost") return ([IPAddress.Loopback], false);
        if (host.Length > 253 || !host.Contains('.') || host.EndsWith(".onion", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal) || Uri.CheckHostName(host) != UriHostNameType.Dns)
            throw new SocketException((int)SocketError.HostNotFound);

        var backup = tunnel == null ? BackupAddresses(host) : null;
        // Recién comprobado que el DoH no contesta: no se vuelve a esperar por cada reconexión.
        if (backup != null && Environment.TickCount64 < Volatile.Read(ref unansweredUntil)) return (backup, true);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Con respaldo se espera menos: los relés solo dan 10 s para resolver y conectar.
        deadline.CancelAfter(TimeSpan.FromSeconds(tunnel != null ? 18 : backup != null ? 4 : 8));
        var ipv4 = LookupAsync(host, 1, tunnel, deadline.Token);
        var ipv6 = LookupAsync(host, 28, tunnel, deadline.Token);
        await Task.WhenAll(ipv4, ipv6).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var (v4, v6) = (await ipv4.ConfigureAwait(false), await ipv6.ConfigureAwait(false));
        IPAddress[] result = [.. v4.Addresses, .. v6.Addresses];
        if (result.Length != 0) return (result, false);
        // Solo si nadie contestó: un «no existe» de un resolutor se respeta.
        if (backup == null || v4.Answered || v6.Answered) throw new SocketException((int)SocketError.HostNotFound);
        System.Diagnostics.Trace.TraceWarning($"[DoH] No resolver answered. Using the built-in addresses of {host}.");
        Volatile.Write(ref unansweredUntil, Environment.TickCount64 + 60_000);
        return (backup, true);
    }

    private static async Task<(IPAddress[] Addresses, bool Answered)> LookupAsync(string host, ushort type, Tunnel? tunnel, CancellationToken token)
    {
        var key = (host, type);
        if (tunnel == null && Cache.TryGetValue(key, out var entry) && entry.Until > Environment.TickCount64)
            return (entry.Addresses, true);

        var answer = await QueryWithFallbackAsync(
            (index, ct) => QueryAsync(index, host, type, tunnel, ct),
            tunnel == null ? Volatile.Read(ref preferred) : 0,
            TimeSpan.FromMilliseconds(tunnel == null ? 1200 : 4000), token).ConfigureAwait(false);

        if (tunnel == null && answer.Index >= 0)
        {
            Volatile.Write(ref preferred, answer.Index);
            Volatile.Write(ref unansweredUntil, 0);
            CertificateTransparencyLog.ScheduleRefresh();
            if (answer.Ttl > 0 && answer.Addresses.Length != 0)
            {
                if (Cache.Count >= 4096) Cache.Clear();
                Cache[key] = (answer.Addresses, Environment.TickCount64 + answer.Ttl * 1000L);
            }
        }
        return (answer.Addresses, answer.Index >= 0);
    }

    private static readonly bool[] Failing = new bool[Providers.Length];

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
                Volatile.Write(ref Failing[index], false);
                return (index, answer.Addresses, answer.Ttl);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                // Una vez por caída: un nodo encendido sin Internet llenaría el registro del sistema.
                if (!token.IsCancellationRequested && !Interlocked.Exchange(ref Failing[index], true))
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
