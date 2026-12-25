// Nombres a direcciones preguntando a 1.1.1.1 por HTTPS a través del propio túnel.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuicNet.Warp;

internal sealed class WarpResolver : IDisposable
{
    private static readonly IPAddress[] Servers = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("1.0.0.1")];
    private const int Capacity = 256;

    private readonly HttpClient http;
    private readonly ConcurrentDictionary<string, (IPAddress[] Addresses, long Until)> cache = new(StringComparer.Ordinal);

    internal WarpResolver(WarpClient warp)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // Se conecta por IP, así que resolver no necesita resolver nada. El certificado se valida contra el nombre.
            ConnectCallback = async (_, token) =>
            {
                try { return await warp.OpenAsync(new IPEndPoint(Servers[0], 443), token).ConfigureAwait(false); }
                catch (WarpConnectException) { return await warp.OpenAsync(new IPEndPoint(Servers[1], 443), token).ConfigureAwait(false); }
            }
        };
        http = new HttpClient(handler) { MaxResponseContentBufferSize = 65535 };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/dns-json");
    }

    internal async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        if (cache.TryGetValue(host, out var cached) && cached.Until > Environment.TickCount64) return cached.Addresses;

        var v4 = QueryAsync(host, "A", 1, token);
        var v6 = QueryAsync(host, "AAAA", 28, token);
        await Task.WhenAll(v4, v6).ConfigureAwait(false);
        // IPv4 primero: es lo que antes funciona en más destinos.
        IPAddress[] addresses = [.. v4.Result.Addresses, .. v6.Result.Addresses];
        if (addresses.Length > 0)
        {
            int ttl = Math.Clamp(Math.Min(v4.Result.Ttl, v6.Result.Ttl), 30, 3600);
            if (cache.Count >= Capacity) cache.Clear();
            cache[host] = (addresses, Environment.TickCount64 + ttl * 1000L);
        }
        return addresses;
    }

    private async Task<(IPAddress[] Addresses, int Ttl)> QueryAsync(string host, string type, int code, CancellationToken token)
    {
        var answer = await http.GetFromJsonAsync(
            $"https://cloudflare-dns.com/dns-query?name={Uri.EscapeDataString(host)}&type={type}", DnsJson.Default.DnsAnswer, token).ConfigureAwait(false);
        return Read(answer, code);
    }

    internal static (IPAddress[] Addresses, int Ttl) Read(DnsAnswer? answer, int code)
    {
        // Las cadenas de CNAME vienen mezcladas con las direcciones: solo cuentan los registros del tipo pedido.
        var records = answer?.Answer?.Where(record => record.Type == code).ToArray() ?? [];
        IPAddress[] addresses = [.. records.Select(record => IPAddress.TryParse(record.Data, out var address) ? address : null).OfType<IPAddress>()];
        return (addresses, records.Length > 0 ? records.Min(record => record.Ttl) : 3600);
    }

    public void Dispose() => http.Dispose();
}

internal sealed record DnsAnswer(int Status, DnsRecord[]? Answer);
internal sealed record DnsRecord(int Type, int Ttl, string? Data);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DnsAnswer))]
internal sealed partial class DnsJson : JsonSerializerContext;
