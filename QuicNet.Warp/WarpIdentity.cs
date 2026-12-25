// Cómo se autentica el dispositivo ante el túnel y cómo se reconoce al servidor.
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace QuicNet.Warp;

internal sealed class WarpIdentity : IDisposable
{
    // La entrada de WARP para su modo proxy: CONNECT de TCP sobre HTTP/3.
    private const string ProxySni = "consumer-masque-proxy.cloudflareclient.com";

    // Y la del túnel IP, por donde va UDP.
    private const string TunnelSni = "consumer-masque.cloudflareclient.com";

    private readonly X509Certificate2 certificate;
    private readonly SslStreamCertificateContext context;
    private readonly byte[] serverPublicKey;

    internal WarpIdentity(WarpAccount account)
    {
        serverPublicKey = account.ServerPublicKey;
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(account.PrivateKey, out _);
        var request = new CertificateRequest(new X500DistinguishedName(""), key, HashAlgorithmName.SHA256);
        using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // Windows no acepta en el saludo TLS una clave que solo está en memoria: hay que pasar por PKCS#12.
        certificate = X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pfx), null);
        context = SslStreamCertificateContext.Create(certificate, additionalCertificates: null, offline: true);
    }

    internal SslClientAuthenticationOptions CreateTunnelOptions()
    {
        var options = CreateOptions();
        options.TargetHost = TunnelSni;
        options.ApplicationProtocols = [SslApplicationProtocol.Http2];
        return options;
    }

    // El certificado del túnel no lo firma ninguna autoridad pública: solo vale la clave que dio el registro.
    internal SslClientAuthenticationOptions CreateOptions() => new()
    {
        TargetHost = ProxySni,
        ApplicationProtocols = [SslApplicationProtocol.Http3],
        ClientCertificateContext = context,
        CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck },
        RemoteCertificateValidationCallback = (_, presented, _, _) => Matches(presented as X509Certificate2)
    };

    internal bool Matches(X509Certificate2? presented) =>
        presented != null && presented.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(serverPublicKey);

    public void Dispose() => certificate.Dispose();
}
