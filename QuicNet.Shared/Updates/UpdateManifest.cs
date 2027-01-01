using System.Globalization;
using QuicPunch.Helpers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuicNet.Updates;

public sealed record CompressedUpdate(Uri Url, string Sha256, long Size, int WindowLog, string? Sha3_384 = null);
public sealed record UpdateArtifact(string Version, long Build, Uri Url, string Sha256, long Size, string Channel = "stable", CompressedUpdate? Compressed = null, string? Sha3_384 = null)
{
    /// <summary>Data generation that release writes. Null in releases that predate version pinning.</summary>
    public int? DataFormat { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
}
public sealed record UpdateStatus(string CurrentVersion, long CurrentBuild, string Platform, bool Automatic,
    string Stage = "idle", string? LatestVersion = null, long? LatestBuild = null,
    long Downloaded = 0, long Total = 0, string? Message = null, DateTimeOffset? LastCheck = null,
    string Channel = "stable", string CurrentChannel = "stable", string? LatestChannel = null, long Revision = 0,
    string? DownloadPhase = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConfirmEndCalls { get; init; }
    public string? ExecutablePath { get; init; }
    public bool CanInstallForUser { get; init; }
    public string? ErrorKind { get; init; }
    public string? LastInstallResult { get; init; }
    /// <summary>Set while the update offered at startup counts down.</summary>
    public int? RestartInSeconds { get; init; }
    /// <summary>Version chosen by the user. While set, nothing is downloaded or installed on its own.</summary>
    public long? PinnedBuild { get; init; }
    public string? PinnedVersion { get; init; }
    /// <summary>Published versions to choose from; null until asked for.</summary>
    public ReleaseList? Versions { get; init; }
    internal bool FeedCheckComplete { get; init; }
}

public static class ReleaseIdentity
{
    public const string FeedUrl = "https://cdn.gato.ovh/QuicNet/latest-v2.json";
    public static string Channel => typeof(ReleaseIdentity).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "ReleaseChannel")?.Value == "beta" ? "beta" : "stable";
    /// <summary>Data generation of this build. See ReleaseDataFormat in Release.props.</summary>
    public static int DataFormat => int.Parse(typeof(ReleaseIdentity).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .First(a => a.Key == "ReleaseDataFormat").Value!, CultureInfo.InvariantCulture);
    /// <summary>Oldest data generation able to open what this build saves. Raise it with a change that breaks older readers.</summary>
    public const int DataFloor = 1;
    /// <summary>First release with the current profile and signatures (1.2.19). Earlier ones cannot be chosen.</summary>
    public const long OldestPinnableBuild = 50;
    public static bool IsValidChannel(string? channel) => channel is "stable" or "beta";
    public static string GetFeedUrl(string channel) => channel switch
    {
        "stable" => FeedUrl,
        "beta" => "https://cdn.gato.ovh/QuicNet/latest-v2-beta.json",
        _ => throw new ArgumentException("Canal de actualización desconocido.", nameof(channel))
    };
    /// <summary>
    /// Package of this desktop process. It follows the process, not the machine: an x64 build that runs emulated on ARM64
    /// is replaced by another x64 build. Null when no package exists for this architecture.
    /// </summary>
    public static string? DesktopPlatform => GetDesktopPlatform(OperatingSystem.IsWindows(), RuntimeInformation.ProcessArchitecture);
    internal static string? GetDesktopPlatform(bool windows, Architecture architecture) => (windows, architecture) switch
    {
        (true, Architecture.X64) => "win-x64",
        (false, Architecture.X64) => "linux-x64",
        (false, Architecture.Arm64) => "linux-arm64",
        _ => null
    };
    public static string Version => typeof(ReleaseIdentity).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.1.0";
    public static long Build => long.Parse(typeof(ReleaseIdentity).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .First(a => a.Key == "ReleaseNumber").Value!, CultureInfo.InvariantCulture);
}

public static class UpdateManifest
{
    public const int MaximumManifestBytes = 64 * 1024;
    public const long MaximumArtifactBytes = 512L * 1024 * 1024;

    public static string ReadPublicKey()
    {
        using var stream = typeof(UpdateManifest).Assembly.GetManifestResourceStream("QuicNet.Updates.release-public.pem")
            ?? throw new InvalidOperationException("Falta la clave pública de actualizaciones.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // A missing anchor must fail the build or the reader, never select RSA-only mode.
    internal static readonly byte[] ReleaseAnchor = ReadAnchor();
    private static byte[] ReadAnchor()
    {
        using var stream = typeof(UpdateManifest).Assembly.GetManifestResourceStream("QuicNet.Updates.release-mldsa65.der")
            ?? throw new InvalidDataException("Falta el ancla ML-DSA-65 de publicación.");
        if (stream.Length != 1974) throw new InvalidDataException("Ancla ML-DSA-65 no válida.");
        byte[] key = new byte[(int)stream.Length];
        stream.ReadExactly(key);
        if (!key.AsSpan().StartsWith(Convert.FromHexString("308207B2300B0609608648016503040312038207A100")))
            throw new InvalidDataException("El ancla de publicación no es ML-DSA-65.");
        return key;
    }

    private static string Digest(JsonElement artifact)
    {
        if (!artifact.TryGetProperty("sha3_384", out var field) || field.GetString() is not { Length: 96 } hash ||
            !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Falta un SHA3-384 válido.");
        return hash;
    }

    // The signature covers the EXACT payload bytes. No JSON reserialization/canonicalization.
    public static UpdateArtifact Parse(ReadOnlyMemory<byte> envelope, Uri feed, string platform, string publicKey, string expectedChannel = "stable")
        => ParseWithAnchor(envelope,feed,platform,publicKey,expectedChannel,ReleaseAnchor);

    internal static UpdateArtifact ParseWithAnchor(ReadOnlyMemory<byte> envelope, Uri feed, string platform, string publicKey,
        string expectedChannel, byte[]? anchor)
    {
        if (envelope.Length > MaximumManifestBytes) throw new InvalidDataException("Manifiesto demasiado grande.");
        using var document = JsonDocument.Parse(envelope);
        byte[] payload = Convert.FromBase64String(document.RootElement.GetProperty("payload").GetString()!);
        byte[] signature = Convert.FromBase64String(document.RootElement.GetProperty("signature").GetString()!);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKey);
        if (!rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("La firma de la actualización no es válida.");
        using var manifest = JsonDocument.Parse(payload);
        var root = manifest.RootElement;
        if (anchor == null || !root.TryGetProperty("signaturePolicy", out var policy) || policy.GetString() != "rsa+mldsa65-v2" ||
            !document.RootElement.TryGetProperty("mlDsa65", out var field) || !field.TryGetBytesFromBase64(out var pq) ||
            pq.Length != PqIdentity.SignatureBytes || PqNative.VerifySpki(anchor, anchor.Length, payload, payload.Length, pq, pq.Length) != 1)
            throw new InvalidDataException("Falta una firma ML-DSA-65 de publicación válida.");
        string? channel = root.TryGetProperty("channel", out var channelElement) ? channelElement.GetString() : null;
        if (!ReleaseIdentity.IsValidChannel(expectedChannel) || !ReleaseIdentity.IsValidChannel(channel) || channel != expectedChannel)
            throw new InvalidDataException("El manifiesto no pertenece al canal seleccionado.");
        if (root.GetProperty("schema").GetInt32() != 1) throw new InvalidDataException("Versión de manifiesto desconocida.");
        string version = root.GetProperty("version").GetString()!;
        if (!System.Version.TryParse(version, out _)) throw new InvalidDataException("Versión inválida.");
        long build = root.GetProperty("build").GetInt64();
        var artifact = root.GetProperty("artifacts").GetProperty(platform);
        var url = new Uri(feed, artifact.GetProperty("url").GetString());
        ValidateDownloadUri(feed, url);
        string hash = artifact.GetProperty("sha256").GetString()!;
        long size = artifact.GetProperty("size").GetInt64();
        if (build <= 0 || size <= 0 || size > MaximumArtifactBytes || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Metadatos de actualización inválidos.");
        string extension = PlatformExtension(platform);
        if (!url.AbsolutePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Formato de actualización incorrecto.");
        RejectOtherArchitecture(platform, url);
        CompressedUpdate? compressed = null;
        if (artifact.TryGetProperty("compressed", out var zstd))
        {
            var compressedUrl = new Uri(feed, zstd.GetProperty("url").GetString());
            ValidateDownloadUri(feed, compressedUrl);
            string compressedHash = zstd.GetProperty("sha256").GetString()!;
            long compressedSize = zstd.GetProperty("size").GetInt64();
            int windowLog = zstd.GetProperty("windowLog").GetInt32();
            if (zstd.GetProperty("algorithm").GetString() != "zstd" || !compressedUrl.AbsolutePath.EndsWith(extension + ".zst", StringComparison.OrdinalIgnoreCase) ||
                compressedSize <= 0 || compressedSize > MaximumArtifactBytes || compressedHash.Length != 64 || !compressedHash.All(Uri.IsHexDigit) || windowLog is < 10 or > 27)
                throw new InvalidDataException("Metadatos Zstandard inválidos.");
            RejectOtherArchitecture(platform, compressedUrl);
            compressed = new(compressedUrl, compressedHash, compressedSize, windowLog, Digest(zstd));
        }
        int? dataFormat = root.TryGetProperty("dataFormat", out var format) && format.TryGetInt32(out int number) && number > 0 ? number : null;
        DateTimeOffset? published = root.TryGetProperty("publishedAt", out var date) && date.TryGetDateTimeOffset(out var when) ? when : null;
        return new(version, build, url, hash, size, channel!, compressed, Digest(artifact)) { DataFormat = dataFormat, PublishedAt = published };
    }

    /// <summary>Channel the payload claims. Only chooses what to expect: <see cref="Parse"/> still has to verify it.</summary>
    internal static string ClaimedChannel(ReadOnlyMemory<byte> envelope)
    {
        using var document = JsonDocument.Parse(envelope);
        using var payload = JsonDocument.Parse(Convert.FromBase64String(document.RootElement.GetProperty("payload").GetString()!));
        return payload.RootElement.TryGetProperty("channel", out var channel) ? channel.GetString() ?? "" : "";
    }

    public static string PlatformExtension(string platform) => platform switch
    {
        "win-x64" => ".exe", "android-arm64" => ".apk", "linux-x64" or "linux-arm64" or "ffmpeg-linux-x64" or "ffmpeg-linux-arm64" => ".bin",
        _ => throw new InvalidDataException("Plataforma de actualización no compatible.")
    };

    // Both Linux architectures use the same extension, so a mistaken entry would only show up when the program fails to start.
    private static void RejectOtherArchitecture(string platform, Uri url)
    {
        string? other = platform.EndsWith("linux-x64", StringComparison.Ordinal) ? "linux-arm64"
            : platform.EndsWith("linux-arm64", StringComparison.Ordinal) ? "linux-x64" : null;
        if (other != null && Path.GetFileName(url.AbsolutePath).Contains(other, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("El paquete publicado es de otra arquitectura.");
    }

    public static void ValidateDownloadUri(Uri feed, Uri url)
    {
        string directory = feed.AbsolutePath[..(feed.AbsolutePath.LastIndexOf('/') + 1)];
        if (feed.Scheme != "https" || url.Scheme != "https" || url.Authority != feed.Authority ||
            !url.AbsolutePath.StartsWith(directory, StringComparison.Ordinal) || !string.IsNullOrEmpty(url.UserInfo) ||
            !string.IsNullOrEmpty(url.Fragment) || !string.IsNullOrEmpty(url.Query) ||
            Uri.UnescapeDataString(url.AbsolutePath).Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException("La descarga debe pertenecer al CDN HTTPS configurado.");
    }

    public static async Task VerifyFileAsync(string path, UpdateArtifact artifact, CancellationToken token = default)
    {
        using var file = File.OpenRead(path);
        if (file.Length != artifact.Size) throw new InvalidDataException("Tamaño de actualización incorrecto.");
        byte[] actual = await SHA256.HashDataAsync(file, token);
        VerifyHash(actual, artifact.Sha256);
        if (artifact.Sha3_384 != null)
        {
            file.Position = 0;
            byte[] digest = await Sha3Crypto.Hash384Async(file,token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(digest,Convert.FromHexString(artifact.Sha3_384)))
                throw new InvalidDataException("El SHA3-384 de la actualización no coincide.");
        }
        else throw new InvalidDataException("Falta el SHA3-384 de la actualización.");
    }

    internal static void VerifyHash(ReadOnlySpan<byte> actual, string expected)
    {
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expected)))
            throw new InvalidDataException("El SHA-256 de la actualización no coincide.");
    }
}
