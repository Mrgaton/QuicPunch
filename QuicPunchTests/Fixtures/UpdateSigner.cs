using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.Loader;
using QuicNet.Updates;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

// Test identities live in memory only. Neither release private key is needed.
internal sealed class UpdateSigner : IDisposable
{
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly PqIdentity _identity = PqIdentity.Ephemeral();
    internal AutoUpdateService.TrustedKeys Keys { get; }

    internal UpdateSigner()
    {
        byte[] key = new byte[4096];
        var cert = _identity.Certificate;
        int n = PqNative.CredentialKey(cert, cert.Length, 0, key, key.Length);
        if (n != 1974) throw new CryptographicException("Unexpected ML-DSA-65 public key");
        Keys = new(_rsa.ExportSubjectPublicKeyInfoPem(), key[..n]);
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexString(Sha3Crypto.Hash384(bytes));
    internal byte[] Sign(byte[] payload) => JsonSerializer.SerializeToUtf8Bytes(new {
        payload, signature = _rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
        mlDsa65 = _identity.Sign(payload)
    });

    internal static UpdateArtifact Parse(byte[] bytes, Uri feed, string platform, AutoUpdateService.TrustedKeys keys, string channel = "stable") =>
        UpdateManifest.ParseWithAnchor(bytes, feed, platform, keys.RsaPem, channel, keys.MlDsa65);

    // Optional compatibility check against a locally retained release assembly.
    internal void VerifyPreviousReader(byte[] bridge, string channel, string platform)
    {
        string? path = Environment.GetEnvironmentVariable("QUICNET_LEGACY_UPDATE_ASSEMBLY");
        if (string.IsNullOrEmpty(path)) return;
        var context = new AssemblyLoadContext("legacy-update-reader", isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(path));
            var reader = assembly.GetType("QuicNet.Updates.UpdateManifest", true)!;
            var identity = assembly.GetType("QuicNet.Updates.ReleaseIdentity", true)!;
            var url = (string)identity.GetMethod("GetFeedUrl")!.Invoke(null, [channel])!;
            var expected = channel == "beta" ? "latest-beta.json" : "latest.json";
            if (!url.EndsWith("/" + expected, StringComparison.Ordinal)) throw new Exception("Expected a v1 reader");
            var artifact = reader.GetMethod("Parse")!.Invoke(null, [new ReadOnlyMemory<byte>(bridge), new Uri(url), platform, Keys.RsaPem, channel])!;
            var current = Parse(bridge, new Uri(ReleaseIdentity.GetFeedUrl(channel)), platform, Keys, channel);
            foreach (string field in new[] { "Build", "Channel", "Url", "Sha256", "Size" })
                if (!Equals(artifact.GetType().GetProperty(field)!.GetValue(artifact), typeof(UpdateArtifact).GetProperty(field)!.GetValue(current)))
                    throw new Exception("Legacy reader disagrees on " + field);
            Console.WriteLine($"PASS legacy {assembly.GetName().Version} -> v2, {channel} {platform}");
        }
        finally { context.Unload(); }
    }

    public void Dispose() { _identity.Dispose(); _rsa.Dispose(); }
}
