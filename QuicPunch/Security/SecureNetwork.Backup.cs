// Qué se usa cuando no contesta ningún resolutor DoH: IP incluidas de los servidores de descubrimiento, STUN y
// actualizaciones, probadas poco a poco hasta que una presenta el certificado del nombre real. Nunca con salida por Tor.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;

namespace QuicPunch;

public static partial class SecureNetwork
{
    // Cloudflare atiende cualquiera de sus dominios en muchas de sus IP. Estas sirvieron los dos relés que están allí
    // el 2026-12-23; nada garantiza que sigan valiendo, por eso son varias y de rangos distintos. Ajenas solo para
    // esos relés: el acuerdo de Cloudflare no permite dirigir un dominio propio a IP que no le haya asignado.
    private static readonly string[] SharedCloudflare =
    [
        "188.114.96.3", "162.159.140.245", "104.18.20.20", "104.16.248.249",
        "104.21.16.1", "104.26.8.197", "172.67.135.125", "162.159.207.0"
    ];

    // Las asignadas a cada servidor, leídas por DNS el 2026-12-23. Van antes que las prestadas.
    private static readonly Dictionary<string, IPAddress[]> Backups = new(StringComparer.Ordinal)
    {
        ["purplerelay.com"] = Addresses(["104.21.16.1", "104.21.32.1", "2606:4700:3030::6815:1001", "2606:4700:3030::6815:2001", .. SharedCloudflare]),
        ["relay.primal.net"] = Addresses(["104.26.8.197", "104.26.9.197", "172.67.68.169", "2606:4700:20::681a:8c5", "2606:4700:20::681a:9c5", "2606:4700:20::ac43:44a9", .. SharedCloudflare]),
        ["nostr.oxtr.dev"] = Addresses(["144.76.199.124"]),
        ["offchain.pub"] = Addresses(["23.137.254.12"]),
        ["nostr.bitcoiner.social"] = Addresses(["23.137.255.132"]),
        ["cdn.gato.ovh"] = Addresses(["104.21.6.242", "172.67.135.125", "2606:4700:3032::ac43:877d", "2606:4700:3037::6815:6f2"]),
        ["raw.githubusercontent.com"] = Addresses(["185.199.108.133", "185.199.109.133", "185.199.110.133", "185.199.111.133",
            "2606:50c0:8000::154", "2606:50c0:8001::154", "2606:50c0:8002::154", "2606:50c0:8003::154"]),
        // Sin una respuesta STUN no se conoce la dirección pública y llegar a los relés no basta.
        ["stun.cloudflare.com"] = Addresses(["162.159.207.0", "2606:4700:49::"]),
        ["stun.l.google.com"] = Addresses(["74.125.250.129", "2001:4860:4864:5:8000::1"])
    };

    private static readonly TimeSpan BackupStagger = TimeSpan.FromMilliseconds(750);
    private static readonly ConcurrentDictionary<string, int> backupTurns = new(StringComparer.Ordinal);

    private static IPAddress[] Addresses(string[] values) => [.. values.Select(IPAddress.Parse).Distinct()];

    internal static IPAddress[]? BackupAddresses(string host) => Backups.GetValueOrDefault(host);

    // Cada candidata tiene una ventaja corta sobre la siguiente: una muda, filtrada o que ya es de otro no frena a las
    // demás. Cada conexión empieza además por otra, para que un rechazo posterior al saludo (403) no se repita siempre.
    internal static async ValueTask<Stream> ConnectBackupAsync(
        SslClientAuthenticationOptions template, string host, int port, IPAddress[] addresses, CancellationToken token)
    {
        int first = (backupTurns.AddOrUpdate(host, 0, static (_, turn) => turn + 1) & int.MaxValue) % addresses.Length;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new List<Task<SslStream>>();
        Exception? failure = null;
        int started = 0;
        try
        {
            while (started < addresses.Length || pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (started < addresses.Length)
                    pending.Add(OpenVerifiedAsync(template, host, addresses[(first + started++) % addresses.Length], port, stop.Token));
                Task any = Task.WhenAny(pending);
                if (started < addresses.Length) await Task.WhenAny(any, Task.Delay(BackupStagger, stop.Token)).ConfigureAwait(false);
                else await any.ConfigureAwait(false);
                foreach (var attempt in pending.Where(task => task.IsCompleted).ToArray())
                {
                    pending.Remove(attempt);
                    if (attempt.IsCompletedSuccessfully) return attempt.Result;
                    failure = attempt.Exception?.InnerException ?? failure;
                }
            }
            token.ThrowIfCancellationRequested();
            throw new HttpRequestException($"No built-in address of {host} answered.", failure);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            foreach (var attempt in pending)
                _ = attempt.ContinueWith(static task =>
                {
                    if (task.IsCompletedSuccessfully) task.Result.Dispose();
                    else _ = task.Exception;
                }, TaskScheduler.Default);
        }
    }

    // El saludo TLS se hace aquí, con el mismo nombre y la misma validación que haría el manejador, para saber si la IP
    // sirve antes de quedarse con ella. SocketsHttpHandler usa el SslStream tal cual.
    private static async Task<SslStream> OpenVerifiedAsync(
        SslClientAuthenticationOptions template, string host, IPAddress address, int port, CancellationToken token)
    {
        var secure = new SslStream(await ConnectAsync([address], port, null, token).ConfigureAwait(false));
        try
        {
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                CertificateChainPolicy = template.CertificateChainPolicy,
                RemoteCertificateValidationCallback = template.RemoteCertificateValidationCallback
            }, token).ConfigureAwait(false);
            return secure;
        }
        catch
        {
            await secure.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
