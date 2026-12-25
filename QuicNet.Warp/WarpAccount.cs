// El dispositivo registrado en Cloudflare: claves, direcciones de entrada y su forma guardada en JSON.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuicNet.Warp;

/// <summary>
/// A registered WARP device. It contains a private key and an API token: the host must keep it in private storage,
/// never in logs, caches or the repository.
/// </summary>
public sealed record WarpAccount
{
    public required string DeviceId { get; init; }
    public required string Token { get; init; }

    /// <summary>ECDSA P-256 private key (PKCS#8) used as TLS client certificate.</summary>
    public required byte[] PrivateKey { get; init; }

    /// <summary>Public key (SubjectPublicKeyInfo) that the tunnel server must present.</summary>
    public required byte[] ServerPublicKey { get; init; }

    /// <summary>Addresses of the tunnel server, as returned by the registration.</summary>
    public string[] Endpoints { get; init; } = [];

    /// <summary>Addresses of this device inside the tunnel, used as the source of its UDP datagrams.</summary>
    public string[] Addresses { get; init; } = [];

    public DateTimeOffset Created { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, WarpJson.Default.WarpAccount);

    public static WarpAccount FromJson(string json) =>
        JsonSerializer.Deserialize(json, WarpJson.Default.WarpAccount) is { DeviceId.Length: > 0, Token.Length: > 0, PrivateKey.Length: > 0, ServerPublicKey.Length: > 0 } account
            ? account
            : throw new JsonException("Not a WARP account.");

    public override string ToString() => $"WARP device {DeviceId}";
}

internal sealed record RegisterRequest(
    string Key, string InstallId, string FcmToken, string Tos, string Model, string SerialNumber,
    string OsVersion, string KeyType, string TunnelType, string Locale);

internal sealed record EnrollRequest(string Key, string KeyType, string TunnelType);

internal sealed record ApiFailure(ApiError[]? Errors);
internal sealed record ApiError(int Code, string? Message);
internal sealed record ApiDevice(string? Id, string? Token, ApiConfig? Config);
internal sealed record ApiConfig(ApiPeer[]? Peers, ApiInterface? Interface);
internal sealed record ApiInterface(ApiEndpoint? Addresses);
internal sealed record ApiPeer(string? PublicKey, ApiEndpoint? Endpoint);
internal sealed record ApiEndpoint(string? V4, string? V6);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(WarpAccount))]
[JsonSerializable(typeof(RegisterRequest))]
[JsonSerializable(typeof(EnrollRequest))]
[JsonSerializable(typeof(ApiDevice))]
[JsonSerializable(typeof(ApiFailure))]
internal sealed partial class WarpJson : JsonSerializerContext;
