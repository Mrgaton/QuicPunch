using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using QuicPunch;
using QuicPunch.Discovery;
using QuicPunch.Helpers;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunchTests.Tests;
    public static class NatPinCoordinatorTests
    {
        public static async Task RunAsync()
        {
            Console.WriteLine("==================================================");
            Console.WriteLine("   NAT PIN COORDINATOR & 3-BURST STUN TESTS       ");
            Console.WriteLine("==================================================");

            // Test 1: Bombardeo de 16 servidores por rÃ¡faga y rotaciÃ³n justa
            Console.Write("[TEST 1] 16-server burst bombing and fair randomized rotation... ");
            var dummyServers = new List<IPEndPoint>();
            for (int i = 1; i <= 48; i++)
            {
                dummyServers.Add(new IPEndPoint(IPAddress.Parse($"192.0.2.{i}"), 3478));
            }

            var coordinator = new NatPinCoordinator(dummyServers);
            if (coordinator.Servers.Count != 48)
                throw new Exception($"Expected 48 servers, found {coordinator.Servers.Count}");

            var batch1 = coordinator.GetNextBurstBatch(16);
            if (batch1.Count != 16)
                throw new Exception($"Expected batch size 16, got {batch1.Count}");
            if (batch1.Distinct().Count() != 16)
                throw new Exception("Batch 1 contains duplicate server endpoints.");

            var batch2 = coordinator.GetNextBurstBatch(16);
            if (batch2.Count != 16)
                throw new Exception($"Expected batch size 16, got {batch2.Count}");
            if (batch1.Intersect(batch2).Any())
                throw new Exception("Batch 2 overlaps with Batch 1 before exhausting catalog!");

            var batch3 = coordinator.GetNextBurstBatch(16);
            if (batch3.Count != 16)
                throw new Exception($"Expected batch size 16, got {batch3.Count}");
            if (batch3.Intersect(batch1).Any() || batch3.Intersect(batch2).Any())
                throw new Exception("Batch 3 overlaps with previous batches before cycle completion!");

            // Total consumed so far: 48 servers without repetition
            var allCombined = batch1.Concat(batch2).Concat(batch3).Distinct().ToList();
            if (allCombined.Count != 48)
                throw new Exception("Full rotation did not cover all 48 servers in catalog.");

            // Batch 4 should re-shuffle and start next fair cycle
            var batch4 = coordinator.GetNextBurstBatch(16);
            if (batch4.Count != 16)
                throw new Exception($"Expected batch size 16 for cycle 2, got {batch4.Count}");

            Console.WriteLine("PASSED");

            Console.Write("[TEST 1B] Weighted STUN classification and exact 1/2-8/9+ port policy... ");
            var weightedTwoPorts = new Dictionary<IPEndPoint, int>
            {
                [new IPEndPoint(IPAddress.Parse("93.184.216.34"), 41000)] = 15,
                [new IPEndPoint(IPAddress.Parse("93.184.216.34"), 51000)] = 14
            };
            var twoPortFlags = Utilities.GetConnectionFlags(weightedTwoPorts, 40000);
            if (twoPortFlags.PortMode != PortMode.Multiple)
                throw new Exception($"Expected two recurrent ports to use Multiple, got {twoPortFlags.PortMode}.");

            var fourPorts = Enumerable.Range(0, 4).ToDictionary(
                i => new IPEndPoint(IPAddress.Parse("93.184.216.34"), 42000 + (i * 1000)),
                _ => 10);
            var fourPortFlags = Utilities.GetConnectionFlags(fourPorts, 40000);
            if (fourPortFlags.PortMode != PortMode.Multiple)
                throw new Exception($"Expected four ports to use Multiple, got {fourPortFlags.PortMode}.");

            var dominantPort = new Dictionary<IPEndPoint, int>
            {
                [new IPEndPoint(IPAddress.Parse("93.184.216.34"), 43000)] = 100,
                [new IPEndPoint(IPAddress.Parse("93.184.216.34"), 53000)] = 1
            };
            if (Utilities.GetConnectionFlags(dominantPort, 40000).PortMode != PortMode.Multiple)
                throw new Exception("A rarely observed exact port was dropped from the list.");
            Console.WriteLine("PASSED");

            Console.Write("[TEST 1C] Sparse port codec, endpoint token and bounded probing round-trips... ");
            ushort[] sparsePorts = [1000, 7042, 20000, 33000, 40000, 50000, 60000, 65310];
            var eightPorts = sparsePorts.ToDictionary(p => new IPEndPoint(IPAddress.Parse("93.184.216.34"), p), p => p == 1000 ? 100 : 1);
            if (Utilities.GetConnectionFlags(eightPorts, 40000).PortMode != PortMode.Multiple)
                throw new Exception("Eight observed ports must remain explicit, regardless of hit distribution.");
            eightPorts.Add(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 65400), 1);
            if (Utilities.GetConnectionFlags(eightPorts, 40000).PortMode != PortMode.Range)
                throw new Exception("Nine distinct ports must switch to Range.");
            var structuredFlags = new ConnectionFlags
            {
                PortMode = PortMode.Multiple,
                UsesStructuredPorts = true
            };
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                    PortAdvertisementCodec.WriteDiscovery(writer, PortMode.Multiple, sparsePorts);
                stream.Position = 0;
                using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                ushort[] decodedPorts = PortAdvertisementCodec.ReadDiscovery(reader, structuredFlags, "test");
                if (!decodedPorts.SequenceEqual(sparsePorts))
                    throw new Exception($"Sparse discovery ports changed to {string.Join(", ", decodedPorts)}.");
            }

            using (var legacyStream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(legacyStream, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write((ushort)40000);
                    writer.Write((ushort)40002);
                }
                legacyStream.Position = 0;
                var legacyFlags = new ConnectionFlags { PortMode = PortMode.Multiple };
                using var reader = new BinaryReader(legacyStream, System.Text.Encoding.UTF8, leaveOpen: true);
                ushort[] legacyPorts = PortAdvertisementCodec.ReadDiscovery(reader, legacyFlags, "legacy test");
                if (legacyFlags.PortMode != PortMode.Range || !legacyPorts.SequenceEqual(new ushort[] { 40000, 40002 }))
                    throw new Exception("Legacy min/max packet compatibility was not retained.");
            }

            using (var tokenPeer = new PeerInfo
            {
                Addresses = [IPAddress.Parse("1.2.3.4")],
                PortArray = sparsePorts,
                ConnectionFlags = new ConnectionFlags { PortMode = PortMode.Multiple }
            })
            {
                tokenPeer.SetCertificateHash(RandomNumberGenerator.GetBytes(32));
                string token = Utilities.EncodeEndpointToken(tokenPeer);
                using PeerInfo decodedTokenPeer = Utilities.DecodeEndpointToken(token);
                if (decodedTokenPeer.ConnectionFlags.PortMode != PortMode.Multiple || !decodedTokenPeer.PortArray.SequenceEqual(sparsePorts))
                    throw new Exception("Sparse endpoint token did not retain Multiple mode and its exact ports.");
            }

            using (var rangePeer = new PeerInfo
            {
                Addresses = [IPAddress.Parse("1.2.3.4"), IPAddress.Parse("192.168.5.47")],
                PortArray = Enumerable.Range(1000, 60000).Select(static port => (ushort)port).ToArray(),
                ConnectionFlags = new ConnectionFlags { PortMode = PortMode.Range },
                PreferredPort = 45000
            })
            {
                var probeTargets = QuicPunchConnection.BuildProbeTargets(rangePeer, null, 0);
                if (probeTargets.Count > PortAdvertisementCodec.MaxProbeEndpoints)
                    throw new Exception($"Probe target cap was exceeded: {probeTargets.Count}.");
                if (!probeTargets.Any(endpoint => endpoint.Port == 1000) || !probeTargets.Any(endpoint => endpoint.Port == 60999))
                    throw new Exception("Bounded range probing omitted its boundary ports.");
                if (!probeTargets.Any(endpoint => endpoint.Address.Equals(IPAddress.Parse("192.168.5.47")) && endpoint.Port == 45000))
                    throw new Exception("Bounded range probing omitted its exact preferred port.");

                rangePeer.SetCertificateHash(RandomNumberGenerator.GetBytes(32));
                string rangeToken = Utilities.EncodeEndpointToken(rangePeer);
                using PeerInfo decodedRangePeer = Utilities.DecodeEndpointToken(rangeToken);
                if (decodedRangePeer.ConnectionFlags.PortMode != PortMode.Range ||
                    decodedRangePeer.PreferredPort != 45000 ||
                    !decodedRangePeer.PortArray.SequenceEqual(new ushort[] { 1000, 60999 }))
                {
                    throw new Exception("Range token did not retain compact bounds and its preferred exact port.");
                }
            }

            if (Utilities.HasExactAdvertisedPort(
                    new ConnectionFlags { PortMode = PortMode.Range },
                    Enumerable.Range(40000, 10001).Select(static port => (ushort)port),
                    45000))
            {
                throw new Exception("An inferred range member was incorrectly treated as an exact advertised port.");
            }

            if (!Utilities.HasExactAdvertisedPort(
                    new ConnectionFlags { PortMode = PortMode.Multiple },
                    sparsePorts,
                    50000))
            {
                throw new Exception("An explicitly advertised port was not recognized as exact.");
            }
            Console.WriteLine("PASSED");

            await LanPortAdvertisementTests.RunAsync();

            // Test 2: BÃºfer de 3 chequeos anteriores (FIFO sliding capacity)
            Console.Write("[TEST 2] 3-burst history sliding buffer capacity (FIFO retention)... ");
            var testCoord = new NatPinCoordinator();

            var ep1 = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 40001);
            var ep2 = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 40002);
            var ep3 = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 40003);
            var ep4 = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 40004);
            var ep5 = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 40005);

            testCoord.AddManualSample(ep1);
            if (testCoord.CurrentMapping.HistorySamplesCount != 1)
                throw new Exception("Expected 1 history sample.");

            testCoord.AddManualSample(ep2);
            testCoord.AddManualSample(ep3);
            if (testCoord.CurrentMapping.HistorySamplesCount != 3)
                throw new Exception($"Expected 3 history samples, got {testCoord.CurrentMapping.HistorySamplesCount}");

            // Adding 4th sample should evict ep1
            testCoord.AddManualSample(ep4);
            if (testCoord.CurrentMapping.HistorySamplesCount != 3)
                throw new Exception("Buffer exceeded maximum 3-burst capacity.");

            var hits = testCoord.CurrentMapping.AggregatedHits;
            if (hits.ContainsKey(ep1))
                throw new Exception("Sample 1 was not evicted after 4th burst.");
            if (!hits.ContainsKey(ep2) || !hits.ContainsKey(ep3) || !hits.ContainsKey(ep4))
                throw new Exception("Recent samples (2, 3, 4) were not retained in 3-burst buffer.");

            // Adding 5th sample should evict ep2
            testCoord.AddManualSample(ep5);
            hits = testCoord.CurrentMapping.AggregatedHits;
            if (hits.ContainsKey(ep2))
                throw new Exception("Sample 2 was not evicted after 5th burst.");
            if (!hits.ContainsKey(ep3) || !hits.ContainsKey(ep4) || !hits.ContainsKey(ep5))
                throw new Exception("Recent samples (3, 4, 5) were not retained in 3-burst buffer.");

            Console.WriteLine("PASSED");

            // Test 3: FusiÃ³n histÃ³rica de consenso NAT (Cone vs Symmetric)
            Console.Write("[TEST 3] 3-burst aggregated NAT consensus (Cone vs Symmetric NAT)... ");
            var coneCoord = new NatPinCoordinator();
            var stableEp = new IPEndPoint(IPAddress.Parse("93.184.216.34"), 55000);

            // 3 consecutive identical samples -> Full Cone / Static NAT
            coneCoord.AddManualSample(stableEp, 16);
            coneCoord.AddManualSample(stableEp, 16);
            coneCoord.AddManualSample(stableEp, 16);

            var coneMap = coneCoord.CurrentMapping;
            if (coneMap.ConnectionFlags.IsNat || coneMap.ConnectionFlags.MultipleIps || coneMap.ConnectionFlags.PortMode != PortMode.Single)
                throw new Exception($"Expected a direct single-endpoint mapping, got {coneMap.ConnectionFlags}");
            if (coneMap.MostUsedPort != 55000 || coneMap.PortArray.Length != 1 || coneMap.PortArray[0] != 55000)
                throw new Exception("Port array did not match single stable port.");
            if (coneMap.DiscoveredAddresses.Length != 1 || !coneMap.DiscoveredAddresses[0].Equals(stableEp.Address))
                throw new Exception("Discovered IP addresses mismatch for stable cone mapping.");

            // Symmetric / Dynamic Port NAT scenario
            var symCoord = new NatPinCoordinator();
            symCoord.AddManualSample(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 55001), 1);
            symCoord.AddManualSample(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 55002), 1);
            symCoord.AddManualSample(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 55003), 1);

            var symMap = symCoord.CurrentMapping;
            if (!symMap.ConnectionFlags.IsNat || symMap.ConnectionFlags.PortMode != PortMode.Multiple)
                throw new Exception($"Expected a NAT mapping with multiple ports, got {symMap.ConnectionFlags}");
            if (symMap.PortArray.Length != 3 || symMap.PortArray[0] != 55001 || symMap.PortArray[2] != 55003)
                throw new Exception($"Port array was expected to span 55001..55003, got {string.Join(", ", symMap.PortArray)}");

            Console.WriteLine("PASSED");

            // Test 4: Reset mapping clears history and restores clean state
            Console.Write("[TEST 4] ResetMapping cleanly wipes 3-burst history and restores clean state... ");
            symCoord.ResetMapping();
            if (symCoord.CurrentMapping.HasMapping)
                throw new Exception("ResetMapping did not clear active mapping state.");
            if (symCoord.CurrentMapping.HistorySamplesCount != 0)
                throw new Exception("HistorySamplesCount was not reset to 0.");
            if (symCoord.GetStunHitsSnapshot().Count != 0)
                throw new Exception("GetStunHitsSnapshot still contains hits after ResetMapping.");

            Console.WriteLine("PASSED");

            // Test 5: Dynamic catalog expansion via AddServerEndpoints retains rotation continuity
            Console.Write("[TEST 5] Dynamic AddServerEndpoints preserves rotation cycle without resetting cursor... ");
            var dynCoord = new NatPinCoordinator();
            var initialSeedList = Enumerable.Range(1, 16)
                .Select(i => new IPEndPoint(IPAddress.Parse($"198.51.100.{i}"), 3478))
                .ToList();
            dynCoord.SetServerEndpoints(initialSeedList);

            // Fetch first batch of 8
            var firstBatch = dynCoord.GetNextBurstBatch(8);
            if (firstBatch.Count != 8)
                throw new Exception($"Expected initial batch of 8, got {firstBatch.Count}");

            // Now dynamically add 16 more discovered servers
            var discoveredBatch = Enumerable.Range(17, 16)
                .Select(i => new IPEndPoint(IPAddress.Parse($"198.51.100.{i}"), 3478))
                .ToList();
            dynCoord.AddServerEndpoints(discoveredBatch);

            if (dynCoord.Servers.Count != 32)
                throw new Exception($"Expected 32 total servers after dynamic expansion, got {dynCoord.Servers.Count}");

            // Fetch second batch of 8; it MUST NOT repeat any servers from firstBatch
            var secondBatch = dynCoord.GetNextBurstBatch(8);
            if (secondBatch.Count != 8)
                throw new Exception($"Expected second batch of 8, got {secondBatch.Count}");
            if (firstBatch.Intersect(secondBatch).Any())
                throw new Exception("Cursor was improperly reset by AddServerEndpoints: secondBatch overlaps with firstBatch!");

            Console.WriteLine("PASSED");

            // Test 6: StunGatherer endpoint parsing & fast initial resolution
            Console.Write("[TEST 6] StunGatherer robust parsing, seed gathering & background streaming... ");
            if (!StunGatherer.TryParseStunEndpoint("stun:stun.l.google.com:19302", out var host1, out var port1) || host1 != "stun.l.google.com" || port1 != 19302)
                throw new Exception("Failed to parse stun: scheme prefix.");

            if (!StunGatherer.TryParseStunEndpoint("turn:relay.example.com:3478", out var host2, out var port2) || host2 != "relay.example.com" || port2 != 3478)
                throw new Exception("Failed to parse turn: scheme prefix.");

            if (!StunGatherer.TryParseStunEndpoint("stun.nextcloud.com", out var host3, out var port3) || host3 != "stun.nextcloud.com" || port3 != 3478)
                throw new Exception("Failed to default omitted port to 3478.");

            if (!StunGatherer.TryParseStunEndpoint("[2001:db8::1]:3478", out var host4, out var port4) || host4 != "2001:db8::1" || port4 != 3478)
                throw new Exception("Failed to parse IPv6 bracketed endpoint.");

            // Serve a deterministic mixed-family catalog; never rely on public catalog uptime.
            var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            socket.Start(); int port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
            using var catalog = new HttpListener();
            string url = $"http://127.0.0.1:{port}/";
            catalog.Prefixes.Add(url); catalog.Start();
            using var catalogStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task serving = Task.Run(async () =>
            {
                try
                {
                    while (!catalogStop.IsCancellationRequested)
                    {
                        var request = await catalog.GetContextAsync().WaitAsync(catalogStop.Token);
                        byte[] body = System.Text.Encoding.UTF8.GetBytes("8.8.8.8:3478\n1.1.1.1:3478\n[2001:4860:4860::8888]:3478\n");
                        request.Response.ContentLength64 = body.Length;
                        await request.Response.OutputStream.WriteAsync(body, catalogStop.Token);
                        request.Response.Close();
                    }
                }
                catch (OperationCanceledException) when (catalogStop.IsCancellationRequested) { }
            });
            string[] urls = StunGatherer.RemoteStunUrls.ToArray(), seeds = StunGatherer.BuiltInStunHosts.ToArray();
            string originalCache = StunGatherer.StunEndpointsCachePath;
            string fixtureCache = Path.Combine(Path.GetTempPath(), "qp-stun-catalog-" + Guid.NewGuid().ToString("N"));
            try
            {
                Array.Fill(StunGatherer.RemoteStunUrls, url);
                Array.Fill(StunGatherer.BuiltInStunHosts, "8.8.8.8:3478");
                StunGatherer.StunEndpointsCachePath = fixtureCache;
                var initialEndpoints = await StunGatherer.GatherInitialEndpointsAsync(ct: catalogStop.Token);
                if (initialEndpoints.IsEmpty) throw new Exception("Initial seed catalog was empty.");
                var batches = new System.Collections.Concurrent.ConcurrentBag<IPEndPoint>();
                await StunGatherer.StartBackgroundCatalogFetchAsync(batch =>
                { foreach (var endpoint in batch) batches.Add(endpoint); }, catalogStop.Token);
                if (!batches.Any(e => e.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) ||
                    !batches.Any(e => e.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6))
                    throw new Exception("The streamed STUN catalog lost an address family.");
                Console.WriteLine($"PASSED (streamed {batches.Count} fixture endpoints)");

                // El catálogo completo de hoy se entrega desde la caché, sin volver a descargar ni resolver.
                Array.Fill(StunGatherer.RemoteStunUrls, "http://127.0.0.1:9/unreachable");
                var reused = new System.Collections.Concurrent.ConcurrentBag<IPEndPoint>();
                await StunGatherer.StartBackgroundCatalogFetchAsync(batch =>
                { foreach (var endpoint in batch) reused.Add(endpoint); }, catalogStop.Token);
                var forced = await StunGatherer.GatherStunEndpoints(forceRefresh: true, ct: catalogStop.Token);
                if (reused.Count == 0 || forced.Count != reused.Count)
                    throw new Exception("A complete catalog from today was resolved again.");
                Console.WriteLine("PASSED (today's catalog is reused)");
                await CheckOfflinePacingAsync(catalogStop.Token);
            }
            finally
            {
                catalogStop.Cancel(); await serving;
                urls.CopyTo(StunGatherer.RemoteStunUrls, 0); seeds.CopyTo(StunGatherer.BuiltInStunHosts, 0);
                StunGatherer.StunEndpointsCachePath = originalCache;
                File.Delete(fixtureCache);
                File.Delete(fixtureCache + ".complete");
            }

            var probeIntervals = new[] { 0, 7, 8, 9, 10, 11, 12, 1000 }
                .Select(probes => NatPinCoordinator.SamplingIntervalForUnanswered(probes).TotalSeconds).ToArray();
            if (!probeIntervals.SequenceEqual([0d, 0, 3, 6, 12, 24, 30, 30]))
                throw new Exception("Unanswered STUN probes did not slow down to the 30-second ceiling.");
            Console.WriteLine("PASSED (unanswered probes slow down)");

            Console.WriteLine("==================================================");
            Console.WriteLine("   ALL NAT PIN COORDINATOR TESTS PASSED!          ");
            Console.WriteLine("==================================================");
            await Task.CompletedTask;
        }

        // Sin DNS espera cada vez más sin avanzar; al volver la red sigue por donde iba.
        private static async Task CheckOfflinePacingAsync(CancellationToken ct)
        {
            var hosts = Enumerable.Range(0, 14).Select(i => ($"stun{i}.example.com", 3478)).ToArray();
            var pauses = new List<double>();
            var asked = new System.Collections.Concurrent.ConcurrentBag<string>();
            int online = 0, resolved = 0, running = 0, peak = 0;
            int left = await StunGatherer.ResolveHostsAsync(hosts, async (host, _) =>
            {
                asked.Add(host);
                int now = Interlocked.Increment(ref running);
                lock (hosts) peak = Math.Max(peak, now);
                await Task.Yield();
                Interlocked.Decrement(ref running);
                if (Volatile.Read(ref online) == 0) return null;
                return host == "stun1.example.com" ? [] : [IPAddress.Parse("93.184.216.34")];
            }, endpoints => resolved += endpoints.Length, (delay, _) =>
            {
                pauses.Add(delay.TotalSeconds);
                if (pauses.Count == 3) Volatile.Write(ref online, 1);
                return Task.CompletedTask;
            }, ct);
            if (!pauses.SequenceEqual([10d, 20, 40]) || left != 0 || resolved != 13 || peak > 6 ||
                asked.Count(host => host == "stun13.example.com") != 1)
                throw new Exception("The offline STUN catalog did not slow down and resume.");

            pauses.Clear();
            left = await StunGatherer.ResolveHostsAsync(hosts, (_, _) => Task.FromResult<IPAddress[]?>(null), _ => { },
                (delay, _) => { pauses.Add(delay.TotalSeconds); return Task.CompletedTask; }, ct);
            if (left != hosts.Length || pauses.Max() != 300)
                throw new Exception("A permanently offline catalog did not stay slow.");
            Console.WriteLine("PASSED (offline catalog slows down and resumes)");
        }
    }
