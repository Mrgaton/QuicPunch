using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace QuicNet.WebUi;

// Loopback is reachable by every process on the computer and by every app on Android.
// Origin and CSRF checks only stop other web pages; this decides who may talk at all.
public sealed partial class WebUiServer
{
    internal const string AccessHeader = "X-QuicNet-Access";
    private const string TicketParameter = "qk";
    private const long TicketLifetimeMilliseconds = 120_000;
    private const int MaxPendingTickets = 32;
    private const int MaxInvitationChars = 8192;
    private readonly string _accessKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly ConcurrentDictionary<string, long> _tickets = new(StringComparer.Ordinal);

    internal string AccessKey => _accessKey;
    // Cookies are shared by every port of a host, so the name keeps instances apart.
    internal string SessionCookie => $"quicnet_{_port}={_accessKey}";

    /// <summary>A second launch of the application asks this one to show its window.</summary>
    internal Action<string>? OpenRequested { get; set; }

    internal static string InvitationRoute(string? link) =>
        string.IsNullOrWhiteSpace(link) || link.Length > MaxInvitationChars ? "/" : "/#invite=" + Uri.EscapeDataString(link.Trim());

    /// <summary>
    /// URL that signs one browser in. The ticket works once, so reading it later from
    /// a command line or the browser history grants nothing.
    /// </summary>
    internal string CreateLaunchUrl(string? route = null)
    {
        var origin = new Uri(Url);
        var target = new Uri(origin, route ?? "/");
        if (target.Authority != origin.Authority) target = origin;

        long now = Environment.TickCount64;
        foreach (var ticket in _tickets)
            if (ticket.Value <= now) _tickets.TryRemove(ticket.Key, out _);
        while (_tickets.Count >= MaxPendingTickets && _tickets.MinBy(entry => entry.Value).Key is { } oldest)
            _tickets.TryRemove(oldest, out _);

        string value = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _tickets[value] = now + TicketLifetimeMilliseconds;
        string query = target.Query.Length > 1 ? target.Query + "&" : "?";
        return target.GetLeftPart(UriPartial.Path) + query + TicketParameter + "=" + value + target.Fragment;
    }

    private bool IsAllowedHost(HttpListenerRequest req) =>
        string.Equals(req.UserHostName, $"127.0.0.1:{_port}", StringComparison.Ordinal) ||
        string.Equals(req.UserHostName, $"localhost:{_port}", StringComparison.OrdinalIgnoreCase);

    private bool TryRedeemTicket(HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (req.HttpMethod != "GET" || req.Url is not { } url || req.QueryString[TicketParameter] is not { } ticket ||
            !_tickets.TryRemove(ticket, out long expires) || expires <= Environment.TickCount64) return false;

        string query = string.Join('&', url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith(TicketParameter + "=", StringComparison.Ordinal)));
        resp.Headers.Add("Set-Cookie", SessionCookie + "; Path=/; HttpOnly; SameSite=Strict");
        // The browser keeps the fragment of the original URL across this redirect.
        resp.Redirect("/" + url.AbsolutePath.TrimStart('/') + (query.Length == 0 ? "" : "?" + query));
        return true;
    }

    private bool IsAuthorized(HttpListenerRequest req)
    {
        if (MatchesAccessKey(req.Headers[AccessHeader])) return true;
        string prefix = $"quicnet_{_port}=";
        foreach (string part in (req.Headers["Cookie"] ?? "").Split([';', ','], StringSplitOptions.TrimEntries))
            if (part.StartsWith(prefix, StringComparison.Ordinal) && MatchesAccessKey(part[prefix.Length..])) return true;
        return false;
    }

    private bool MatchesAccessKey(string? value) => value != null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes(_accessKey));

    /// <summary>Returns true when the request has been fully answered.</summary>
    private async Task<bool> HandleAccessAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (TryRedeemTicket(req, resp)) return true;
        // Windows probes with OPTIONS before mounting a drive. It returns no data.
        if (req.HttpMethod == "OPTIONS")
        {
            resp.StatusCode = 204;
            return true;
        }
        if (!IsAuthorized(req))
        {
            // Other verbs come from the Windows drive client probing parent folders.
            if (req.HttpMethod is not ("GET" or "HEAD" or "POST"))
            {
                resp.StatusCode = 404;
                return true;
            }
            await WebUiContext.WriteJsonAsync(resp, new global::QuicNet.Serialization.WebUiServerMessage2(false,
                "Abre QuicNet desde la aplicación."), 401).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    /// <summary>Only another launch of this user's application knows the access key.</summary>
    private async Task HandleInstanceOpenAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        if (req.HttpMethod != "POST" || !MatchesAccessKey(req.Headers[AccessHeader]) || OpenRequested is not { } open)
        {
            resp.StatusCode = 404;
            return;
        }
        byte[] body = await WebUiContext.ReadRequestBytesAsync(req, MaxInvitationChars * 4).ConfigureAwait(false);
        open(InvitationRoute(Encoding.UTF8.GetString(body)));
        resp.StatusCode = 204;
    }
}
