// El certificado web que se enseña en cada momento: propio, pedido y renovado solo, o autofirmado. Identifica al servidor
// web, no al relé: nada del protocolo depende de él.
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace QuicNet.Relay;

internal sealed class RelayCertificates : IAsyncDisposable
{
    private readonly RelayOptions _options;
    private readonly string _folder;
    private readonly HttpClient? _http;
    private readonly CancellationTokenSource _stop = new();
    private Task _worker = Task.CompletedTask;
    private SslStreamCertificateContext _current = null!;
    private SslStreamCertificateContext? _challenge;
    private X509Certificate2 _leaf = null!;
    private DateTime _fileTime;

    /// <summary>Lee lo que haya. No pide nada hasta <see cref="Start"/>, cuando el puerto ya atiende.</summary>
    internal RelayCertificates(RelayOptions options, HttpClient? http = null)
    {
        (_options, _http) = (options, http);
        _folder = options.DataDirectory;
        if (options.Certificate != "") LoadOwn();
        else if (options.Domain != "" && LoadIssued()) { }
        else Use(LoadSelfSigned(), []);
    }

    internal SslStreamCertificateContext Current => Volatile.Read(ref _current);
    /// <summary>Solo mientras la autoridad comprueba el puerto.</summary>
    internal SslStreamCertificateContext? Challenge => Volatile.Read(ref _challenge);
    internal string? Problem { get; private set; }
    internal string Description
    {
        get
        {
            var leaf = Volatile.Read(ref _leaf);
            string name = leaf.GetNameInfo(X509NameType.DnsName, false);
            if (name == "") name = Name;
            return $"{(leaf.Issuer == leaf.Subject ? "self-signed" : name)}, valid until {leaf.NotAfter.ToUniversalTime():yyyy-MM-dd HH:mm} UTC";
        }
    }

    // Los certificados sin nombre común dejan vacío el dato anterior.
    private string Name => _options.Domain != "" ? _options.Domain : "custom";

    private void Use(X509Certificate2 leaf, X509Certificate2Collection chain)
    {
        // Se envía la cadena entera: sin los intermedios, muchos cortafuegos y clientes la rechazan.
        var context = SslStreamCertificateContext.Create(leaf, chain, offline: true);
        Volatile.Write(ref _leaf, leaf);
        Volatile.Write(ref _current, context);
    }

    private void LoadOwn()
    {
        _fileTime = Stamp();
        if (_options.CertificateKey == "")
        {
            var all = X509CertificateLoader.LoadPkcs12CollectionFromFile(_options.Certificate, null);
            var leaf = all.FirstOrDefault(item => item.HasPrivateKey) ?? throw new InvalidDataException($"{_options.Certificate} has no private key. For PEM files set also \"certificateKey\".");
            all.Remove(leaf);
            Use(leaf, all);
        }
        else UsePem(File.ReadAllText(_options.Certificate), File.ReadAllText(_options.CertificateKey));
    }

    private DateTime Stamp() => new[] { _options.Certificate, _options.CertificateKey }.Where(path => path != "").Max(File.GetLastWriteTimeUtc);

    private void UsePem(string chain, string key)
    {
        var all = new X509Certificate2Collection();
        all.ImportFromPem(chain);
        if (all.Count == 0) throw new InvalidDataException("The certificate file contains no certificate.");
        using var leaf = X509Certificate2.CreateFromPem(chain, key);
        // Windows no acepta en un servidor TLS una clave que solo está en memoria.
        Use(X509CertificateLoader.LoadPkcs12(leaf.Export(X509ContentType.Pfx), null), [.. all.Skip(1)]);
    }

    private string IssuedPath => Path.Combine(_folder, "certificate.pem");

    private bool LoadIssued()
    {
        if (!File.Exists(IssuedPath)) return false;
        try
        {
            string saved = File.ReadAllText(IssuedPath);
            UsePem(saved, saved);
            return _leaf.NotAfter > DateTime.Now;
        }
        catch (Exception e) when (e is CryptographicException or InvalidDataException) { return false; } // Se pide otro.
    }

    private X509Certificate2 LoadSelfSigned()
    {
        if (_folder == "") return X509CertificateLoader.LoadPkcs12(CreateSelfSigned("localhost"), null); // Sin carpeta no se guarda nada.
        string path = Path.Combine(_folder, "self-signed.pfx");
        if (File.Exists(path) && X509CertificateLoader.LoadPkcs12FromFile(path, null) is { } saved && saved.NotAfter > DateTime.Now.AddDays(30)) return saved;
        byte[] created = CreateSelfSigned("localhost");
        WritePrivate(path, created);
        return X509CertificateLoader.LoadPkcs12(created, null);
    }

    internal static byte[] CreateSelfSigned(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(name, out var address)) names.AddIpAddress(address); else names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(395));
        return certificate.Export(X509ContentType.Pfx);
    }

    internal static void WritePrivate(string path, ReadOnlySpan<byte> data)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Options = FileOptions.WriteThrough };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(path + ".tmp", options)) file.Write(data);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <param name="publicAddress">La IP pública conocida, para "auto". Se vuelve a preguntar cada vez porque puede cambiar.</param>
    internal void Start(Func<IPAddress?> publicAddress, Action<string> log)
    {
        if (_options.Certificate != "") _worker = WatchAsync(log);
        else if (_options.Domain != "") _worker = RenewAsync(publicAddress, log);
    }

    private async Task WatchAsync(Action<string> log)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), _stop.Token).ConfigureAwait(false);
                try
                {
                    if (Stamp() != _fileTime) { LoadOwn(); log($"Certificate reloaded: {Description}."); }
                    Problem = _leaf.NotAfter < DateTime.Now.AddDays(3) ? $"The certificate expires on {_leaf.NotAfter:yyyy-MM-dd}. Renew the file; it is read again by itself." : null;
                }
                // El programa que renueva puede estar a medias: se sigue con el anterior y se prueba al minuto siguiente.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException) { Problem = $"The new certificate cannot be used: {e.Message}"; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RenewAsync(Func<IPAddress?> publicAddress, Action<string> log)
    {
        int failures = 0;
        try
        {
            while (true)
            {
                string? name = _options.Domain != "auto" ? _options.Domain : publicAddress()?.ToString();
                TimeSpan wait;
                if (name == null)
                {
                    Problem = "The public address of this computer is not known, so there is no certificate for it. Set \"domain\" (RELAY_DOMAIN) to your public IP address or to a name that points to it.";
                    wait = TimeSpan.FromMinutes(1);
                }
                else if (Covers(name) && Remaining() is var remaining && remaining > TimeSpan.Zero)
                {
                    Problem = null;
                    failures = 0;
                    // De vez en cuando, por si la IP pública cambia.
                    wait = remaining < TimeSpan.FromMinutes(10) ? remaining : TimeSpan.FromMinutes(10);
                }
                else
                    try
                    {
                        await IssueAsync(name).ConfigureAwait(false);
                        log($"Certificate obtained: {Description}.");
                        continue;
                    }
                    catch (Exception e) when (e is AcmeException or HttpRequestException or IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException || e is OperationCanceledException && !_stop.IsCancellationRequested)
                    {
                        // Las autoridades bloquean a quien insiste: unos pocos intentos por hora como mucho.
                        wait = TimeSpan.FromMinutes(failures++ switch { 0 => 2, 1 => 10, 2 => 30, 3 => 60, _ => 180 });
                        Problem = $"No certificate for {name}: {e.Message} Check that {(IPAddress.TryParse(name, out _) ? "it is your public address" : "the name points to this computer")} and that TCP port 443 reaches it from the Internet. Next attempt in {wait.TotalMinutes:0} minutes.";
                    }
                await Task.Delay(wait, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private bool Covers(string name) => _leaf.Issuer != _leaf.Subject && _leaf.MatchesHostname(name);

    // Se renueva al consumirse dos tercios de su vida: a los 60 días de 90 o a los 4 y medio de 160 horas.
    private TimeSpan Remaining() => _leaf.NotBefore + (_leaf.NotAfter - _leaf.NotBefore) * 2 / 3 - DateTime.Now;

    private async Task IssueAsync(string name)
    {
        string path = Path.Combine(_folder, "acme-account.pem");
        using var account = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(path)) account.ImportFromPem(File.ReadAllText(path));
        else WritePrivate(path, System.Text.Encoding.ASCII.GetBytes(account.ExportPkcs8PrivateKeyPem()));
        using var own = _http == null ? new HttpClient { Timeout = TimeSpan.FromSeconds(30) } : null;
        var http = _http ?? own!;
        if (http.DefaultRequestHeaders.UserAgent.Count == 0) http.DefaultRequestHeaders.UserAgent.ParseAdd("quicnet-relay");
        var client = new AcmeClient(http, new Uri(_options.AcmeDirectory), account,
            certificate => Volatile.Write(ref _challenge, certificate == null ? null : SslStreamCertificateContext.Create(certificate, null, offline: true)));
        var (chain, key) = await client.RequestAsync(name, _stop.Token).ConfigureAwait(false);
        using (key)
        {
            string pem = key.ExportPkcs8PrivateKeyPem();
            UsePem(chain, pem);
            // Sin esto, un reloj mal puesto haría pedir certificados sin parar.
            if (!Covers(name) || Remaining() <= TimeSpan.Zero) throw new AcmeException("The certificate received is not valid now. Check the clock of this computer.");
            WritePrivate(IssuedPath, System.Text.Encoding.ASCII.GetBytes(chain.TrimEnd() + "\n" + pem + "\n"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _worker.ConfigureAwait(false);
    }
}
