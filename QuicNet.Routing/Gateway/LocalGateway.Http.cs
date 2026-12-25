// Proxy HTTP: CONNECT y peticiones en claro con URL absoluta, para quien solo entiende HTTP_PROXY.
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace QuicNet.Routing;

public sealed partial class LocalGateway
{
    private const int MaxHeader = 32 * 1024;

    private async Task ServeHttpAsync(Stream client, Action completeWrites, Func<bool> authorized, byte first, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Handshake);
        var head = new List<byte>(512) { first };
        byte[] one = new byte[1];
        while (!(head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            // Byte a byte: nada de lo que venga detrás de la cabecera se queda en un búfer.
            if (head.Count >= MaxHeader || await client.ReadAsync(one, limit.Token).ConfigureAwait(false) == 0) return;
            head.Add(one[0]);
        }

        string[] lines = Encoding.Latin1.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        string[] request = lines[0].Split(' ');
        if (request.Length != 3 || !request[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
        {
            await AnswerAsync(client, "400 Bad Request", token).ConfigureAwait(false);
            return;
        }
        if (!Authenticated(lines) && !authorized())
        {
            await AnswerAsync(client, "407 Proxy Authentication Required", token, "Proxy-Authenticate: Basic realm=\"route\"\r\n").ConfigureAwait(false);
            return;
        }

        bool tunnel = request[0] == "CONNECT";
        if (!Uri.TryCreate(tunnel ? "http://" + request[1] : request[1], UriKind.Absolute, out var uri) || uri.Scheme != "http")
        {
            await AnswerAsync(client, "400 Bad Request", token).ConfigureAwait(false);
            return;
        }
        // Una CONNECT sin puerto explícito no es válida; Uri pondría el 80.
        int port = uri.Port;

        TunnelConnection remote;
        RouteFlow flow;
        try { (remote, flow) = await router.ConnectAsync(Profile, uri.IdnHost, port, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await AnswerAsync(client, ex is TunnelRefusedException ? "403 Forbidden" : "502 Bad Gateway", token).ConfigureAwait(false);
            return;
        }
        await using (remote)
        {
            if (tunnel) await client.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), token).ConfigureAwait(false);
            else
            {
                var forwarded = new StringBuilder().Append(request[0]).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(request[2]).Append("\r\n");
                foreach (string line in lines.Skip(1))
                    if (!line.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase))
                        forwarded.Append(line).Append("\r\n");
                // Una petición por conexión: la siguiente puede ir a otro servidor y volver a pasar por la política.
                forwarded.Append("Connection: close\r\n\r\n");
                byte[] bytes = Encoding.Latin1.GetBytes(forwarded.ToString());
                await remote.Stream.WriteAsync(bytes, token).ConfigureAwait(false);
                Interlocked.Add(ref flow.up, bytes.Length);
            }
            await router.RelayAsync(client, completeWrites, remote, flow, token).ConfigureAwait(false);
        }
    }

    private bool Authenticated(string[] lines)
    {
        const string prefix = "Proxy-Authorization: Basic ";
        string? line = lines.FirstOrDefault(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (line == null) return false;
        Span<byte> decoded = stackalloc byte[256];
        if (!Convert.TryFromBase64String(line[prefix.Length..].Trim(), decoded, out int length)) return false;
        string[] parts = Encoding.UTF8.GetString(decoded[..length]).Split(':', 2);
        return parts.Length == 2 && Valid(parts[0], parts[1]);
    }

    private static ValueTask AnswerAsync(Stream client, string status, CancellationToken token, string headers = "") =>
        client.WriteAsync(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"HTTP/1.1 {status}\r\n{headers}Content-Length: 0\r\nConnection: close\r\n\r\n")), token);
}
