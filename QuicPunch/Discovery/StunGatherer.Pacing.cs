// Ritmo de la resolución del catálogo STUN: pocos nombres a la vez, cada vez más despacio si ningún DNS
// contesta y sin repetirla mientras la del día siga sirviendo.
using System.Net;
using QuicPunch.Helpers;

namespace QuicPunch
{
    public static partial class StunGatherer
    {
        private const int CatalogDnsConcurrency = 6;
        private const int MaxUnansweredRetries = 5;

        private static string CompleteCatalogMarker => StunEndpointsCachePath + ".complete";

        // El catálogo entero ya se resolvió hace poco: no se vuelven a consultar cientos de nombres.
        private static bool TryReadCompleteCatalog(out List<IPEndPoint> endpoints)
        {
            endpoints = [];
            try
            {
                if (!File.Exists(CompleteCatalogMarker)) return false;
                TimeSpan age = DateTime.UtcNow - File.GetLastWriteTimeUtc(CompleteCatalogMarker);
                return age >= TimeSpan.Zero && age < CacheTtl &&
                    EndpointCache.TryRead(StunEndpointsCachePath, CacheTtl, out endpoints, checkTtl: true);
            }
            catch (Exception swallowed) when (swallowed is IOException or UnauthorizedAccessException)
            {
                QuicPunchLog.Recovered("STUN catalog marker not read", swallowed);
                return false;
            }
        }

        private static void MarkCatalogComplete()
        {
            try { File.WriteAllBytes(CompleteCatalogMarker, []); }
            catch (Exception swallowed) when (swallowed is IOException or UnauthorizedAccessException)
            {
                QuicPunchLog.Recovered("STUN catalog marker not saved", swallowed);
            }
        }

        /// <summary>
        /// Resolves the catalog a few names at a time. A null answer means that no resolver replied; when a whole
        /// group gets none, the same group is retried after a pause that doubles. Returns the names left unresolved.
        /// </summary>
        internal static async Task<int> ResolveHostsAsync(
            IReadOnlyList<(string Host, int Port)> hosts,
            Func<string, CancellationToken, Task<IPAddress[]?>> resolve,
            Action<IPEndPoint[]> onResolved,
            Func<TimeSpan, CancellationToken, Task> pause,
            CancellationToken ct)
        {
            TimeSpan delay = InitialCatalogRetryDelay;
            int next = 0, retries = 0, skipped = 0;
            while (next < hosts.Count)
            {
                ct.ThrowIfCancellationRequested();
                var group = hosts.Skip(next).Take(CatalogDnsConcurrency).ToArray();
                var answers = await Task.WhenAll(group.Select(item => resolve(item.Host, ct))).ConfigureAwait(false);

                if (answers.All(answer => answer == null))
                {
                    if (retries == 0) QuicPunchLog.Info("[STUN] No DNS resolver answers. The catalog waits and retries more slowly.");
                    await pause(delay, ct).ConfigureAwait(false);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaximumCatalogRetryDelay.Ticks));
                    if (++retries <= MaxUnansweredRetries) continue;
                    skipped += group.Length;
                }
                else
                {
                    delay = InitialCatalogRetryDelay;
                    var endpoints = group.Zip(answers).SelectMany(pair => (pair.Second ?? [])
                        .Where(address => EndpointAddressCodec.CanAdvertise(address) && !SimpleStunClient.IsBogonOrLocalhost(address))
                        .Select(address => new IPEndPoint(address, pair.First.Port))).ToArray();
                    if (endpoints.Length > 0) onResolved(endpoints);
                }

                retries = 0;
                next += group.Length;
            }
            return skipped;
        }
    }
}
