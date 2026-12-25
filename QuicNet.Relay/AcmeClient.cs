// Pide certificados gratuitos por ACME (RFC 8555) demostrando el control del puerto 443 con TLS-ALPN-01 (RFC 8737). No hace
// falta abrir el 80 ni tocar el DNS. Sirve para nombres y para direcciones IP (RFC 8738).
using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QuicNet.Relay;

internal sealed class AcmeException(string message) : Exception(message);

internal sealed class AcmeClient(HttpClient http, Uri directory, ECDsa account, Action<X509Certificate2?> challenge)
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);
    private string? _nonce, _accountUrl;
    private JsonNode _directory = new JsonObject();

    private static string Encode(ReadOnlySpan<byte> data) => Base64Url.EncodeToString(data);
    private static string Encode(JsonNode node) => Encode(Encoding.UTF8.GetBytes(node.ToJsonString()));

    /// <summary>Devuelve la cadena en PEM y la clave del certificado.</summary>
    internal async Task<(string Chain, ECDsa Key)> RequestAsync(string name, CancellationToken token)
    {
        using (var response = await http.GetAsync(directory, token).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            _directory = await ReadAsync(response, token).ConfigureAwait(false);
        }
        var (_, location) = await PostAsync(Url(_directory, "newAccount"), new JsonObject { ["termsOfServiceAgreed"] = true }, token).ConfigureAwait(false);
        _accountUrl = location ?? throw new AcmeException("The certificate authority did not return an account.");

        bool ip = IPAddress.TryParse(name, out var address);
        var order = new JsonObject { ["identifiers"] = new JsonArray(new JsonObject { ["type"] = ip ? "ip" : "dns", ["value"] = name }) };
        // Los certificados para direcciones IP solo se emiten con el perfil de corta duración.
        if (ip && _directory["meta"]?["profiles"]?["shortlived"] != null) order["profile"] = "shortlived";
        var (placed, orderUrl) = await PostAsync(Url(_directory, "newOrder"), order, token).ConfigureAwait(false);
        if (orderUrl == null) throw new AcmeException("The certificate authority did not return an order.");

        foreach (var url in placed["authorizations"]?.AsArray() ?? []) await AuthorizeAsync(url!.GetValue<string>(), name, address, token).ConfigureAwait(false);

        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var request = new CertificateRequest(new X500DistinguishedName(""), key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(Names(name, address));
            await PostAsync(Url(placed, "finalize"), new JsonObject { ["csr"] = Encode(request.CreateSigningRequest()) }, token).ConfigureAwait(false);
            var ready = await WaitAsync(orderUrl, "valid", token).ConfigureAwait(false);
            using var chain = await SendAsync(Url(ready, "certificate"), null, token).ConfigureAwait(false);
            return (await chain.Content.ReadAsStringAsync(token).ConfigureAwait(false), key);
        }
        catch { key.Dispose(); throw; }
    }

    private async Task AuthorizeAsync(string url, string name, IPAddress? address, CancellationToken token)
    {
        var (authorization, _) = await PostAsync(url, null, token).ConfigureAwait(false);
        if (authorization["status"]?.GetValue<string>() == "valid") return;
        var offered = authorization["challenges"]?.AsArray().FirstOrDefault(item => item?["type"]?.GetValue<string>() == "tls-alpn-01")
            ?? throw new AcmeException("The certificate authority does not offer validation through port 443 (tls-alpn-01).");
        string proof = $"{offered["token"]!.GetValue<string>()}.{Encode(SHA256.HashData(Encoding.UTF8.GetBytes(Jwk().ToJsonString())))}";
        using var certificate = CreateChallenge(name, address, proof);
        challenge(certificate);
        try
        {
            await PostAsync(Url(offered, "url"), new JsonObject(), token).ConfigureAwait(false);
            await WaitAsync(url, "valid", token).ConfigureAwait(false);
        }
        finally { challenge(null); }
    }

    private static X509Extension Names(string name, IPAddress? address)
    {
        var names = new SubjectAlternativeNameBuilder();
        if (address != null) names.AddIpAddress(address); else names.AddDnsName(name);
        return names.Build(critical: true);
    }

    private static X509Certificate2 CreateChallenge(string name, IPAddress? address, string proof)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=acme", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(Names(name, address));
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(proof));
        request.CertificateExtensions.Add(new X509Extension("1.3.6.1.5.5.7.1.31", [4, 32, .. digest], critical: true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    private async Task<JsonNode> WaitAsync(string url, string wanted, CancellationToken token)
    {
        long until = Environment.TickCount64 + (long)Patience.TotalMilliseconds;
        while (true)
        {
            using var response = await SendAsync(url, null, token).ConfigureAwait(false);
            var state = await ReadAsync(response, token).ConfigureAwait(false);
            string status = state["status"]?.GetValue<string>() ?? "";
            if (status == wanted) return state;
            if (status is "invalid" or "expired" or "revoked" or "deactivated") throw new AcmeException(Reason(state));
            if (Environment.TickCount64 > until) throw new AcmeException("The certificate authority did not answer in time.");
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(response.Headers.RetryAfter?.Delta?.TotalSeconds ?? 2, 1, 15)), token).ConfigureAwait(false);
        }
    }

    // La causa puede venir en el pedido o en la prueba fallida.
    private static string Reason(JsonNode state) =>
        state["error"]?["detail"]?.GetValue<string>() ??
        state["challenges"]?.AsArray().Select(item => item?["error"]?["detail"]?.GetValue<string>()).FirstOrDefault(detail => detail != null) ??
        "The certificate authority rejected the request.";

    private JsonObject Jwk()
    {
        var point = account.ExportParameters(false).Q;
        return new() { ["crv"] = "P-256", ["kty"] = "EC", ["x"] = Encode(point.X), ["y"] = Encode(point.Y) }; // En orden alfabético: así lo exige la huella.
    }

    private static string Url(JsonNode node, string name) => node[name]?.GetValue<string>() ?? throw new AcmeException($"The certificate authority did not return \"{name}\".");

    private async Task<(JsonNode Body, string? Location)> PostAsync(string url, JsonObject? payload, CancellationToken token)
    {
        using var response = await SendAsync(url, payload, token).ConfigureAwait(false);
        return (await ReadAsync(response, token).ConfigureAwait(false), response.Headers.Location?.ToString());
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response, CancellationToken token)
    {
        try { return JsonNode.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)) ?? new JsonObject(); }
        catch (JsonException) { throw new AcmeException($"Unexpected answer from the certificate authority (HTTP {(int)response.StatusCode})."); }
    }

    // Todo va firmado con la clave de la cuenta. Un payload nulo es la forma de ACME de leer.
    private async Task<HttpResponseMessage> SendAsync(string url, JsonObject? payload, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (_nonce == null)
            {
                using var fresh = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, Url(_directory, "newNonce")), token).ConfigureAwait(false);
                _nonce = Nonce(fresh) ?? throw new AcmeException("The certificate authority did not return a nonce.");
            }
            var header = new JsonObject { ["alg"] = "ES256", ["nonce"] = _nonce, ["url"] = url };
            if (_accountUrl != null) header["kid"] = _accountUrl; else header["jwk"] = Jwk();
            _nonce = null;
            string head = Encode(header), body = payload == null ? "" : Encode(payload);
            string signature = Encode(account.SignData(Encoding.ASCII.GetBytes($"{head}.{body}"), HashAlgorithmName.SHA256));
            var content = new StringContent(new JsonObject { ["protected"] = head, ["payload"] = body, ["signature"] = signature }.ToJsonString());
            content.Headers.ContentType = new("application/jose+json");
            var response = await http.PostAsync(url, content, token).ConfigureAwait(false);
            _nonce = Nonce(response);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var problem = await ReadAsync(response, token).ConfigureAwait(false);
                if (attempt < 3 && problem["type"]?.GetValue<string>() == "urn:ietf:params:acme:error:badNonce") continue;
                throw new AcmeException(problem["detail"]?.GetValue<string>() ?? $"HTTP {(int)response.StatusCode}");
            }
        }
    }

    private static string? Nonce(HttpResponseMessage response) => response.Headers.TryGetValues("Replay-Nonce", out var values) ? values.First() : null;
}
