// Alta y baja de un dispositivo en la API de Cloudflare, la misma que usa su aplicación 1.1.1.1. No está documentada:
// puede cambiar sin aviso. Solo hace falta una vez; después la cuenta guardada basta.
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace QuicNet.Warp;

public sealed class WarpRegistrationException(string message, HttpStatusCode status) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

public static class WarpRegistration
{
    private const string Api = "https://api.cloudflareclient.com/v0a4471/reg";

    // La API exige la versión de cliente. El agente se deja genérico: no dice qué aplicación es ni se hace pasar por otra.
    private const string ClientVersion = "a-6.35-4471";
    private const string UserAgent = "warp-client/1.0";

    // La API rechazó un «+» escrito como \u002B, que es lo normal en System.Text.Json, y las claves en base64 los llevan.
    private static readonly WarpJson Requests = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    /// <summary>
    /// Creates an anonymous WARP device. <paramref name="http"/> decides how the API is reached; register while it is
    /// reachable, because the saved account keeps working without it.
    /// </summary>
    /// <param name="acceptTermsOfService">
    /// Registering accepts Cloudflare's application terms (https://www.cloudflare.com/application/terms/) for the user,
    /// so the host has to say so explicitly.
    /// </param>
    public static async Task<WarpAccount> RegisterAsync(HttpClient http, bool acceptTermsOfService, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!acceptTermsOfService) throw new InvalidOperationException("Cloudflare's terms of service have not been accepted.");

        // La primera petición pide una clave WireGuard. No se usará ese protocolo: basta con 32 bytes cualesquiera.
        var register = new RegisterRequest(
            Key: Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), InstallId: "", FcmToken: "",
                Tos: DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            Model: "PC", SerialNumber: Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
            OsVersion: "", KeyType: "curve25519", TunnelType: "wireguard", Locale: "en_US");
        var device = await SendAsync(http, HttpMethod.Post, Api, null, register, Requests.RegisterRequest, token).ConfigureAwait(false);
        if (device is not { Id.Length: > 0, Token.Length: > 0 }) throw new WarpRegistrationException("Cloudflare did not return a device.", HttpStatusCode.OK);

        // La segunda cambia el dispositivo a MASQUE y registra la clave con la que se autentica el túnel.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var enroll = new EnrollRequest(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), "secp256r1", "masque");
        var enrolled = await SendAsync(http, HttpMethod.Patch, $"{Api}/{Uri.EscapeDataString(device.Id)}", device.Token,
            enroll, Requests.EnrollRequest, token).ConfigureAwait(false);

        return CreateAccount(device.Id, device.Token, key.ExportPkcs8PrivateKey(), enrolled);
    }

    /// <summary>Removes the device from Cloudflare.</summary>
    public static async Task DeleteAsync(HttpClient http, WarpAccount account, CancellationToken token = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"{Api}/{Uri.EscapeDataString(account.DeviceId)}", account.Token);
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        await EnsureAsync(response, token).ConfigureAwait(false);
    }

    internal static WarpAccount CreateAccount(string id, string bearer, byte[] privateKey, ApiDevice? enrolled)
    {
        var peer = enrolled?.Config?.Peers is [var first, ..] ? first : null;
        if (peer?.PublicKey is not { Length: > 0 } pem || !PemEncoding.TryFind(pem, out var fields))
            throw new WarpRegistrationException("Cloudflare did not return the tunnel public key.", HttpStatusCode.OK);

        return new WarpAccount
        {
            DeviceId = id,
            Token = bearer,
            PrivateKey = privateKey,
            ServerPublicKey = Convert.FromBase64String(pem[fields.Base64Data]),
            Endpoints = [.. new[] { peer.Endpoint?.V4, peer.Endpoint?.V6 }.Select(ParseAddress).OfType<string>()],
            Addresses = [.. new[] { enrolled?.Config?.Interface?.Addresses?.V4, enrolled?.Config?.Interface?.Addresses?.V6 }
                .Where(value => IPAddress.TryParse(value, out _)).OfType<string>()],
            Created = DateTimeOffset.UtcNow
        };
    }

    // La API devuelve «162.159.198.2:0» o «[2606:4700:103::2]:0»; el puerto no significa nada.
    internal static string? ParseAddress(string? value) =>
        value != null && IPEndPoint.TryParse(value, out var endpoint) && !endpoint.Address.Equals(IPAddress.Any) && !endpoint.Address.Equals(IPAddress.IPv6Any)
            ? endpoint.Address.ToString()
            : null;

    private static async Task<ApiDevice?> SendAsync<T>(
        HttpClient http, HttpMethod method, string url, string? bearer, T body, JsonTypeInfo<T> type, CancellationToken token)
    {
        using var request = CreateRequest(method, url, bearer);
        // La API rechaza los cuerpos sin longitud declarada, así que no vale JsonContent.
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, type));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        await EnsureAsync(response, token).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(WarpJson.Default.ApiDevice, token).ConfigureAwait(false);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? bearer)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("CF-Client-Version", ClientVersion);
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new WarpRegistrationException("Cloudflare is rate limiting registrations from this address. Try again later.", response.StatusCode);

        // El motivo de Cloudflare (código y texto) es lo único útil si un día cambian la API. No lleva credenciales.
        string reason = "";
        try
        {
            var body = await response.Content.ReadFromJsonAsync(WarpJson.Default.ApiFailure, token).ConfigureAwait(false);
            if (body?.Errors is [var error, ..]) reason = $": {error.Code} {error.Message}";
        }
        catch (JsonException) { }
        throw new WarpRegistrationException($"Cloudflare rejected the request ({(int)response.StatusCode}{reason}).", response.StatusCode);
    }
}
