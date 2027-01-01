// Averigua por qué la red no deja salir. Solo observa: no cambia qué se acepta ni por dónde se conecta.
// Nunca se ejecuta con las conexiones directas desactivadas (solo Tor).
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using QuicPunch.Diagnostics;

namespace QuicPunch;

public static partial class SecureNetwork
{
    internal enum Refusal { Inspected, Replaced, Clock }

    private const string EmbeddedScts = "1.3.6.1.4.1.11129.2.4.2";
    private const string PlainServer = "1.1.1.1";
    private const string ProxyTarget = "cloudflare-dns.com:443";
    private const string NeutralHost = "www.gstatic.com";
    private static readonly TimeSpan RefusalLifetime = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, (Refusal Kind, string Issuer, long At)> refusals = new(StringComparer.OrdinalIgnoreCase);

    // Android no expone el proxy de la Wi‑Fi a .NET; el servicio lo sustituye por el suyo.
    internal static Func<Uri, Uri?> SystemProxy = static target =>
        HttpClient.DefaultProxy is { } proxy && !proxy.IsBypassed(target) && proxy.GetProxy(target) is { } found && found != target ? found : null;

    static partial void OnCertificateChecked(string host, X509Certificate2? cert, X509Chain? chain, SslPolicyErrors errors, bool accepted)
    {
        // Por Tor, un certificado raro habla del nodo de salida, no de esta red.
        if (host.Length == 0 || !DirectDatagramsAllowed) return;
        if (accepted) refusals.TryRemove(host, out _);
        else if (cert != null && Classify(cert, chain, errors) is { } kind)
        {
            if (refusals.Count >= 64) refusals.Clear();
            string issuer = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
            refusals[host] = (kind, issuer.Length > 80 ? issuer[..80] : issuer, Environment.TickCount64);
        }
    }

    internal static Refusal? Classify(X509Certificate2 cert, X509Chain? chain, SslPolicyErrors errors)
    {
        // Las CA públicas incluyen pruebas de transparencia; un proxy que firma sobre la marcha, no.
        if (cert.Extensions[EmbeddedScts] != null)
            return chain?.ChainStatus.Any(status => (status.Status & X509ChainStatusFlags.NotTimeValid) != 0) == true ? Refusal.Clock : null;
        return (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0 ? Refusal.Replaced : Refusal.Inspected;
    }

    // Un servidor suelto puede tener mal el certificado; dos distintos con el mismo problema señalan a la red.
    internal static (string? Issuer, bool Replaced, bool Clock) ReadRefusals()
    {
        long now = Environment.TickCount64;
        var recent = refusals.Values.Where(entry => now - entry.At < RefusalLifetime.TotalMilliseconds).ToArray();
        return (recent.Where(entry => entry.Kind == Refusal.Inspected).GroupBy(entry => entry.Issuer)
                .FirstOrDefault(group => group.Count() >= 2)?.Key,
            recent.Count(entry => entry.Kind == Refusal.Replaced) >= 2,
            recent.Count(entry => entry.Kind == Refusal.Clock) >= 2);
    }

    internal static void ForgetRefusals() => refusals.Clear();

    /// <summary>Checks, in about five seconds, what the network lets through. Contacts only services already in use.</summary>
    internal static async Task<NetworkEvidence> InspectAccessAsync(bool relayConnected, CancellationToken token)
    {
        RequireDirect();
        if (!NetworkInterface.GetIsNetworkAvailable()) return new() { LinkUp = false };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));

        bool trusted = relayConnected || await AnyResolverAsync(limit.Token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (trusted) return new() { TrustedHttps = true };

        // Solo si falla todo lo cifrado: así, en una red normal no se envía nada de esto.
        using var second = CancellationTokenSource.CreateLinkedTokenSource(token);
        second.CancelAfter(TimeSpan.FromSeconds(4));
        var plain = TryAsync(PlainWebAsync, second.Token);
        var other = TryAsync(OtherHttpsAsync, second.Token);
        var proxy = TryAsync(AskProxyAsync, second.Token);
        await Task.WhenAll(plain, other, proxy).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var (issuer, replaced, clock) = ReadRefusals();
        var web = await plain.ConfigureAwait(false);
        return new()
        {
            PlainWeb = web != null,
            Portal = web?.Portal,
            OtherHttps = await other.ConfigureAwait(false),
            Proxy = await proxy.ConfigureAwait(false),
            InspectionIssuer = issuer, ServersReplaced = replaced, ClockWrong = clock
        };
    }

    private static void RequireDirect()
    {
        if (!DirectDatagramsAllowed) throw new InvalidOperationException("Direct network checks are forbidden in Tor-only mode.");
    }

    private static async Task<T?> TryAsync<T>(Func<CancellationToken, Task<T>> check, CancellationToken token)
    {
        // Algunas llamadas del sistema (scripts PAC, DNS) no admiten cancelación: no se las espera más del límite.
        try { return await Task.Run(() => check(token), token).WaitAsync(token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceInformation($"[NETWORK CHECK] {check.Method.Name}: {ex.GetType().Name}.");
            return default;
        }
    }

    private static async Task<bool> AnyResolverAsync(CancellationToken token)
    {
        using var done = CancellationTokenSource.CreateLinkedTokenSource(token);
        done.CancelAfter(TimeSpan.FromSeconds(3));
        var pending = Enumerable.Range(0, 7).Select(async index =>
        {
            try { return (await QueryAsync(index, NeutralHost, 1, null, done.Token).ConfigureAwait(false)).Addresses.Length > 0; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException) { return false; }
        }).ToList();
        bool reached = false;
        while (!reached && pending.Count > 0)
        {
            var next = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(next);
            reached = await next.ConfigureAwait(false);
        }
        await done.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(pending).ConfigureAwait(false);
        return reached;
    }

    private sealed record WebAnswer(string? Portal);

    // El servidor real responde redirigiendo a https://1.1.1.1/. Un portal cautivo redirige a su propia página.
    private static async Task<WebAnswer> PlainWebAsync(CancellationToken token)
    {
        RequireDirect();
        await using var stream = await ConnectAsync([IPAddress.Parse(PlainServer)], 80, null, token).ConfigureAwait(false);
        var (status, headers) = await ExchangeAsync(stream, $"GET / HTTP/1.1\r\nHost: {PlainServer}\r\nConnection: close\r\n\r\n", token).ConfigureAwait(false);
        return new(PortalOf(status, headers));
    }

    internal static string? PortalOf(int status, ILookup<string, string> headers)
    {
        if (status is not (511 or >= 300 and < 400)) return null;
        // Se resuelve contra el servidor: en Unix «/ruta» por sí sola se toma por un archivo local, no por una dirección relativa.
        string? host = headers["location"].FirstOrDefault() is { Length: > 0 } location &&
            Uri.TryCreate(new Uri($"http://{PlainServer}/"), location, out var target) && target.Scheme is "http" or "https" ? target.IdnHost : null;
        bool genuine = host is null or "" or PlainServer or "one.one.one.one";
        return genuine ? status == 511 ? "" : null : host;
    }

    // Con el DNS del sistema: si esto funciona y el cifrado no, lo bloqueado es el DNS cifrado.
    private static async Task<bool> OtherHttpsAsync(CancellationToken token)
    {
        RequireDirect();
        var addresses = await Dns.GetHostAddressesAsync(NeutralHost, token).ConfigureAwait(false);
        RequireDirect();
        await using var stream = await ConnectAsync(addresses, 443, null, token).ConfigureAwait(false);
        // Abrir TCP no basta: hay filtros que aceptan y cortan en cuanto ven TLS. Cuenta que llegue un certificado.
        bool answered = false;
        await using var secure = new SslStream(stream);
        try
        {
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = NeutralHost,
                RemoteCertificateValidationCallback = (sender, cert, chain, errors) =>
                {
                    answered = cert != null;
                    return VerifyObserved(sender, cert, chain, errors);
                }
            }, token).ConfigureAwait(false);
        }
        catch (System.Security.Authentication.AuthenticationException) { }
        return answered;
    }

    private static Task<ProxyAnswer?> AskProxyAsync(CancellationToken token)
    {
        RequireDirect();
        return SystemProxy(new Uri("https://" + ProxyTarget)) is { } proxy ? AskProxyAsync(proxy, token) : Task.FromResult<ProxyAnswer?>(null);
    }

    // Pide el túnel sin credenciales y lo cierra. Un proxy configurado que no responde también se comunica.
    internal static async Task<ProxyAnswer?> AskProxyAsync(Uri proxy, CancellationToken token)
    {
        string address = $"{proxy.Host}:{proxy.Port}";
        if (proxy.Scheme != "http") return new(address, 0, []);
        try
        {
            // El nombre del proxy suele ser interno y solo lo conoce el DNS de esa red.
            var addresses = IPAddress.TryParse(proxy.Host, out var literal) ? [literal]
                : await Dns.GetHostAddressesAsync(proxy.IdnHost, token).ConfigureAwait(false);
            RequireDirect();
            await using var stream = await ConnectAsync(addresses, proxy.Port, null, token).ConfigureAwait(false);
            var (status, headers) = await ExchangeAsync(stream, $"CONNECT {ProxyTarget} HTTP/1.1\r\nHost: {ProxyTarget}\r\n\r\n", token).ConfigureAwait(false);
            string[] schemes = [.. headers["proxy-authenticate"].Select(value => value.Split(' ', 2)[0])
                .Where(name => name.Length is > 0 and <= 20 && name.All(char.IsAsciiLetterOrDigit)).Distinct(StringComparer.OrdinalIgnoreCase).Take(5)];
            return new(address, status, schemes);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or InvalidDataException or OperationCanceledException)
        {
            return new(address, 0, []);
        }
    }

    private static async Task<(int Status, ILookup<string, string> Headers)> ExchangeAsync(Stream stream, string request, CancellationToken token)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), token).ConfigureAwait(false);
        byte[] buffer = new byte[8192];
        int length = 0;
        while (length < buffer.Length && buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
        }
        string[] lines = Encoding.Latin1.GetString(buffer, 0, length).Split("\r\n\r\n", 2)[0].Split("\r\n");
        string[] first = lines[0].Split(' ', 3);
        if (first.Length < 2 || !first[0].StartsWith("HTTP/1.", StringComparison.Ordinal) || !int.TryParse(first[1], out int status))
            throw new InvalidDataException("Not an HTTP response.");
        return (status, lines.Skip(1).Select(line => line.Split(':', 2)).Where(pair => pair.Length == 2)
            .ToLookup(pair => pair[0].Trim().ToLowerInvariant(), pair => pair[1].Trim()));
    }
}
