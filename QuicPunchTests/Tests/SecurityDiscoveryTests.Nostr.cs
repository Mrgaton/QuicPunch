using System.Net;
using System.Security.Cryptography;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

// Nostr discovery, the identities derived from it and spoofed announcements.
public static partial class SecurityDiscoveryTests
{
    private static async Task TestNostrDiscoveryTokenAndSchnorrRoundTrip()
    {
        Console.Write("[TEST] Nostr discovery carries full QuicPunch token and uses valid BIP-340 signatures... ");

        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_nostr_token_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 43200) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            qp.CurrentPeer.Addresses = new[]
            {
                IPAddress.Parse("198.51.100.10"),
                IPAddress.Parse("203.0.113.20")
            };
            qp.CurrentPeer.PortArray = Enumerable.Range(41000, 41999 - 41000 + 1).Select(p => (ushort)p).ToArray();

            string token = qp.GetWanToken();
            using var decoded = Utilities.DecodeEndpointToken(token);
            if (!decoded.Addresses.Contains(IPAddress.Parse("198.51.100.10")) ||
                !decoded.Addresses.Contains(IPAddress.Parse("203.0.113.20")) ||
                decoded.PortArray.Length == 0 ||
                decoded.PortArray[0] != 41000 ||
                decoded.PortArray[^1] != 41999 ||
                !decoded.TryGetCertificateHash(out var decodedHash) ||
                !CryptographicOperations.FixedTimeEquals(decodedHash, qp.CurrentPeer.CertHash))
            {
                throw new Exception("Nostr rendezvous token did not retain the complete peer identity/endpoints/range.");
            }

            // The wire count is one byte, but discovery intentionally caps the
            // public+local address set to 32. Verify truncation is clean instead
            // of allowing framing to become ambiguous on VPN-heavy hosts.
            qp.CurrentPeer.Addresses = Enumerable.Range(1, 40)
                .Select(i => IPAddress.Parse($"198.51.100.{i}"))
                .ToArray();
            qp.InvalidateTokenCache();
            string cappedToken = qp.GetWanToken();
            using var cappedDecoded = Utilities.DecodeEndpointToken(cappedToken);
            for (int i = 1; i <= 32; i++)
            {
                if (!cappedDecoded.Addresses.Contains(IPAddress.Parse($"198.51.100.{i}")))
                    throw new Exception($"Endpoint token lost advertised address #{i} before the 32-address cap.");
            }
            if (cappedDecoded.Addresses.Contains(IPAddress.Parse("198.51.100.33")))
                throw new Exception("Endpoint token exceeded the 32-address discovery cap.");
            if (cappedDecoded.PortArray.Length == 0 || cappedDecoded.PortArray[0] != 41000 || cappedDecoded.PortArray[^1] != 41999)
                throw new Exception("Endpoint token address truncation corrupted its port range.");

            byte[] privateKey = NostrSchnorr.CreatePrivateKey();
            try
            {
                byte[] publicKey = NostrSchnorr.GetPublicKeyX(privateKey);
                string publicKeyHex = Convert.ToHexString(publicKey).ToLowerInvariant();
                long createdAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string[][] tags = { new[] { "x", "test-channel" }, new[] { "t", "quicpunch" } };
                byte[] serialized = NostrDiscovery.SerializeForId(publicKeyHex, createdAt, NostrDiscovery.DiscoveryKind, tags, token);
                byte[] eventId = SHA256.HashData(serialized);
                byte[] signature = NostrSchnorr.Sign(eventId, privateKey);

                if (!NostrSchnorr.Verify(eventId, publicKey, signature))
                    throw new Exception("Generated Nostr BIP-340 signature failed verification.");

                eventId[0] ^= 0x01;
                if (NostrSchnorr.Verify(eventId, publicKey, signature))
                    throw new Exception("Tampered Nostr event ID unexpectedly verified.");

                // Verify against the official BIP-340 vector #0 as well. A
                // self-generated signature alone could hide two matching bugs
                // in Sign and Verify.
                byte[] vectorPubKey = Convert.FromHexString("F9308A019258C31049344F85F89D5229B531C845836F99B08601F113BCE036F9");
                byte[] vectorMessage = new byte[32];
                byte[] vectorSignature = Convert.FromHexString("E907831F80848D1069A5371B402410364BDF1C5F8307B0084C55F1CE2DCA821525F66A4A85EA8B71E482A74F382D2CE5EBEEE8FDB2172F477DF4900D310536C0");
                if (!NostrSchnorr.Verify(vectorMessage, vectorPubKey, vectorSignature))
                    throw new Exception("Official BIP-340 verification vector #0 failed.");

                vectorSignature[^1] ^= 0x01;
                if (NostrSchnorr.Verify(vectorMessage, vectorPubKey, vectorSignature))
                    throw new Exception("Modified BIP-340 verification vector unexpectedly passed.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKey);
            }

            Console.WriteLine("PASSED");
            await Task.CompletedTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestNostrDiscoveryConfigurationAndLifecycle()
    {
        Console.Write("[TEST] Nostr discovery configuration, dynamic enable/disable and clean lifecycle... ");

        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_builder_nostr_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            try
            {
                new QuicPunch.QuicPunchBuilder().UsePool("0123456789abcdef0123456789abcdef01234567");
                throw new Exception("A legacy SHA-1 digest silently became a new group.");
            }
            catch (ArgumentException) { }
            var customRelays = new[] { "ws://127.0.0.1:9" };
            using var qp = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDir)
                .UsePool("discovery-lifecycle-v2")
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .WithNostrRelays(customRelays)
                .Build());

            if (qp.Discovery.NostrRelays == null || qp.Discovery.NostrRelays.Length != 1 || qp.Discovery.NostrRelays[0] != customRelays[0])
                throw new Exception("QuicPunchBuilder.Build did not set Nostr relays.");
            if (qp.Discovery.NostrDiscoveryEnabled)
                throw new Exception("Nostr discovery should be disabled before explicit enable.");

            await qp.StartAsync();
            if (qp.Discovery.NostrDiscovery != null)
                throw new Exception("Nostr discovery started while disabled.");

            await qp.Discovery.SetPeerDiscoveryEnabledAsync(true);
            if (!qp.Discovery.NostrDiscoveryEnabled || qp.Discovery.NostrDiscovery == null || !qp.Discovery.NostrDiscovery.IsRunning)
                throw new Exception("Nostr discovery did not enter running state after enable.");

            await qp.Discovery.SetPeerDiscoveryEnabledAsync(false);
            if (qp.Discovery.NostrDiscoveryEnabled || qp.Discovery.NostrDiscovery != null)
                throw new Exception("Nostr discovery did not stop cleanly after disable.");

            await qp.StopAsync();
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestNostrDiscoveredPeersRecordAndManualConnect()
    {
        Console.Write("[TEST] Discovered peers recorded without auto-connect & manual connection initiation... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_disc_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_disc_b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);
        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            qpA.Discovery.LanDiscoveryPort = 48123;
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            qpB.Discovery.LanDiscoveryPort = 48124;
            await qpA.StartAsync();
            await qpB.StartAsync();

            string tokenB = qpB.GetWanToken();
            using var decodedB = Utilities.DecodeEndpointToken(tokenB);

            // Record peer B as a discovered peer on node A
            qpA.Discovery.RecordDiscoveredPeer(decodedB, tokenB, "Nostr");

            if (!decodedB.TryGetCertificateHash(out var hashB))
                throw new Exception("Peer B certificate hash unavailable.");

            string hexKeyB = Convert.ToHexString(hashB);
            if (!qpA.Discovery.DiscoveredPeers.TryGetValue(hexKeyB, out var discoveredB))
                throw new Exception("Discovered peer was not stored in DiscoveredPeers.");

            if (discoveredB.Source != "Nostr")
                throw new Exception($"Expected source Nostr, got {discoveredB.Source}");

            if (discoveredB.Token != tokenB)
                throw new Exception("Discovered peer token mismatch.");

            // Verify peer B is NOT yet in AvailablePeers (no auto-connect happened)
            if (qpA.AvailablePeers.ContainsKey(qpB.CurrentPeer.Id))
                throw new Exception("Discovered peer was prematurely added to AvailablePeers!");

            // Now manually interrogate using the discovered token
            _ = qpA.PeerInterrogation(discoveredB.Token);

            int tries = 0;
            while (tries < 50 && !qpA.AvailablePeers.ContainsKey(qpB.CurrentPeer.Id))
            {
                await Task.Delay(100);
                tries++;
            }

            // Now peer B should be discovered and in AvailablePeers!
            if (!qpA.AvailablePeers.ContainsKey(qpB.CurrentPeer.Id))
                throw new Exception("Manual interrogation of discovered peer failed to add to AvailablePeers.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestWanAndTorNostrDiscoverySeparation()
    {
        Console.Write("[TEST] Nostr WAN vs Tor discovery separation, scoped channels, payload isolation & proxying... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_nostr_wan_tor_sep_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            byte[] poolBytes = new byte[48];
            RandomNumberGenerator.Fill(poolBytes);

            // 1. Channel Tag Isolation
            string wanTag = NostrDiscovery.CreateChannelTag(poolBytes, "wan");
            string torTag = NostrDiscovery.CreateChannelTag(poolBytes, "tor");
            string legacyTag = NostrDiscovery.CreateChannelTag(poolBytes, null);

            if (wanTag == torTag)
                throw new Exception("WAN and Tor channel tags must be strictly different.");
            if (wanTag == legacyTag)
                throw new Exception("Scoped WAN tag must be different from un-scoped tag.");
            if (torTag == legacyTag)
                throw new Exception("Scoped Tor tag must be different from un-scoped tag.");

            // 2. Token Separation and Leak Prevention
            using var qp = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDir)
                .UsePool(poolBytes)
                .WithWanNostrDiscovery(true)
                .WithTorNostrDiscovery(true)
                .Build());

            qp.CurrentPeer.Addresses = new[]
            {
                IPAddress.Parse("198.51.100.50"),
                IPAddress.Parse("192.168.1.100")
            };
            qp.CurrentPeer.PortArray = Enumerable.Range(35000, 35100 - 35000 + 1).Select(p => (ushort)p).ToArray();

            qp.TorCurrentPeer.OnionAddress = "vww6ybal4bd7szmgncyruucpgfkqahzddi37ktceo3ah7ngmcopnpyyd.onion";
            qp.TorCurrentPeer.PortArray = [9050];
            qp.TorCurrentPeer.NetworkType = QuicPunch.QuicPunch.NetworkType.Tor;

            string wanToken = qp.GetWanToken();
            string? torToken = qp.GetTorToken();

            if (string.IsNullOrEmpty(wanToken) || string.IsNullOrEmpty(torToken))
                throw new Exception("Generated tokens must not be empty.");

            using var decodedWan = Utilities.DecodeEndpointToken(wanToken);
            using var decodedTor = Utilities.DecodeEndpointToken(torToken);

            // WAN token MUST have WAN addresses and NOT Tor onion
            if (decodedWan.NetworkType == QuicPunch.QuicPunch.NetworkType.Tor)
                throw new Exception("WAN token has unexpected Tor network type.");
            if (decodedWan.Addresses.Length == 0)
                throw new Exception("WAN token must include IP addresses.");
            if (!string.IsNullOrEmpty(decodedWan.OnionAddress))
                throw new Exception("WAN token unexpectedly included onion address.");

            // Tor token MUST have ONLY .onion address and ZERO clearnet/LAN IPs
            if (decodedTor.NetworkType != QuicPunch.QuicPunch.NetworkType.Tor)
                throw new Exception("Tor token must have NetworkType.Tor.");
            if (string.IsNullOrEmpty(decodedTor.OnionAddress) || !decodedTor.OnionAddress.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
                throw new Exception("Tor token must contain valid .onion address.");
            if (decodedTor.Addresses != null && decodedTor.Addresses.Length > 0)
                throw new Exception("Tor token leaked IP addresses! Tor tokens must contain ZERO IP addresses.");

            // 3. NostrDiscovery Instance Scoping & Proxy Provider
            var dummyProxy = new WebProxy("socks5://127.0.0.1:9050");
            using var torDiscovery = new NostrDiscovery(
                poolBytes,
                () => torToken,
                scope: "tor",
                proxyProvider: () => dummyProxy);

            if (torDiscovery.Scope != "tor")
                throw new Exception("Tor discovery instance did not retain 'tor' scope.");
            if (torDiscovery.ChannelTag != torTag)
                throw new Exception("Tor discovery instance channel tag mismatch.");

            // 4. Independent Controls and Lifecycle
            using var customBuilderQp = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(Path.Combine(tempDir, "sub"))
                .UsePool(poolBytes)
                .WithWanNostrDiscovery(true)
                .WithTorNostrDiscovery(false)
                .Build());

            if (!customBuilderQp.Discovery.WanNostrDiscoveryEnabled)
                throw new Exception("WanNostrDiscoveryEnabled should be true from builder.");
            if (customBuilderQp.Discovery.TorNostrDiscoveryEnabled)
                throw new Exception("TorNostrDiscoveryEnabled should be false from builder.");

            await customBuilderQp.StartAsync();
            if (customBuilderQp.Discovery.WanNostrDiscovery == null || !customBuilderQp.Discovery.WanNostrDiscovery.IsRunning)
                throw new Exception("WanNostrDiscovery was not running after StartAsync.");
            if (customBuilderQp.Discovery.TorNostrDiscovery != null)
                throw new Exception("TorNostrDiscovery should not be running when disabled.");

            // Stop WAN discovery dynamically
            await customBuilderQp.Discovery.SetWanPeerDiscoveryEnabledAsync(false);
            if (customBuilderQp.Discovery.WanNostrDiscoveryEnabled || customBuilderQp.Discovery.WanNostrDiscovery != null)
                throw new Exception("WanNostrDiscovery did not stop when disabled.");

            await customBuilderQp.StopAsync();

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestNostrDiscoveryUpdatesSavedPeerInPeerStoreAndTriggersReconnect()
    {
        Console.Write("[TEST] Nostr discovery auto-updates saved peer in PeerStore & peers.db on port/IP change... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_nostr_update_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_nostr_update_b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);
        try
        {
            using var qpA = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirA)
                .WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());

            using var qpB = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirB)
                .WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());

            await qpA.StartAsync();
            await qpB.StartAsync();

            // 1. Peer B has old port 40001
            qpB.CurrentPeer.PortArray = [40001];
            qpB.CurrentPeer.Addresses = new[] { IPAddress.Parse("127.0.0.1") };
            qpB.InvalidateTokenCache();
            string oldTokenB = qpB.GetWanToken();

            // Peer A saves Peer B with the old port
            bool added = qpA.PeerStore.AddOrUpdate(oldTokenB, autoConnect: true, save: true);
            if (!added)
                throw new Exception("Failed to add initial peer B to qpA.PeerStore.");

            if (!qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var savedInitial) || savedInitial == null)
                throw new Exception("qpA.PeerStore did not contain peer B.");
            if (savedInitial.PortArray.Length != 1 || savedInitial.PortArray[0] != 40001)
                throw new Exception($"Expected initial port 40001, got {string.Join(", ", savedInitial.PortArray)}");

            // 2. Peer B updates port (e.g. CGNAT change) to 50002
            qpB.CurrentPeer.PortArray = [50002];
            qpB.InvalidateTokenCache();
            string newTokenB = qpB.GetWanToken();

            // 3. Inject new Nostr discovery token into qpA via Discovery
            qpA.Discovery.ProcessWanNostrEndpointToken(newTokenB, qpB.CertManager.NostrPublicKeyHex,
                qpB.CertManager.ExportPublicDevice(), Utilities.SignToken(newTokenB, qpB.CertManager, qpB.CertManager.NostrPublicKeyHex));

            // 4. Verify PeerStore in memory was updated to new port 50002
            if (!qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var savedUpdated) || savedUpdated == null)
                throw new Exception("qpA.PeerStore lost peer B after Nostr discovery update.");

            if (savedUpdated.PortArray.Length != 1 || savedUpdated.PortArray[0] != 50002)
                throw new Exception($"Expected updated port 50002 in PeerStore, got {string.Join(", ", savedUpdated.PortArray)}");

            // 5. Verify peers.db on disk was persisted with the new port 50002
            string peersDbPath = Path.Combine(tempDirA, "peers.v2.db");
            using (var diskStore = new PeerStore(peersDbPath))
            {
                if (!diskStore.TryGet(qpB.CurrentPeer.CertHash, out var diskPeer) || diskPeer == null)
                    throw new Exception("Disk peers.db did not contain updated peer B.");

                if (diskPeer.PortArray.Length != 1 || diskPeer.PortArray[0] != 50002)
                    throw new Exception($"Expected port 50002 in persisted peers.db, got {string.Join(", ", diskPeer.PortArray)}");
            }

            await qpA.StopAsync();
            await qpB.StopAsync();
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestDeterministicNostrIdentityDerivation()
    {
        Console.Write("Running TestDeterministicNostrIdentityDerivation... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "qp_nostr_det_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var cm1 = new CertManager(tempDir, "node");
            byte[] nostrPriv1 = cm1.NostrPrivateKey;
            string nostrPub1 = cm1.NostrPublicKeyHex;

            if (nostrPriv1 == null || nostrPriv1.Length != 32)
                throw new Exception("Nostr private key is not 32 bytes.");

            if (string.IsNullOrEmpty(nostrPub1) || nostrPub1.Length != 64)
                throw new Exception("Nostr public key hex is not 64 characters.");

            // Reload from disk and verify identity is 100% deterministic and procedural
            var cm2 = new CertManager(tempDir, "node");
            byte[] nostrPriv2 = cm2.NostrPrivateKey;
            string nostrPub2 = cm2.NostrPublicKeyHex;

            if (!nostrPriv1.AsSpan().SequenceEqual(nostrPriv2))
                throw new Exception("Nostr private key was not deterministic across CertManager reload.");

            if (nostrPub1 != nostrPub2)
                throw new Exception("Nostr public key hex was not deterministic across CertManager reload.");

            // Verify signing and verification with procedural key
            byte[] testMsg = SHA256.HashData("ProceduralNostrTest"u8);
            byte[] sig = NostrSchnorr.Sign(testMsg, nostrPriv1);
            byte[] pubKeyBytes = Convert.FromHexString(nostrPub1);
            if (!NostrSchnorr.Verify(testMsg, pubKeyBytes, sig))
                throw new Exception("BIP-340 verification failed with procedurally derived key.");

            Console.WriteLine("PASSED");
            await Task.CompletedTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestNostrSpoofingRejectedForSavedPeer()
    {
        Console.Write("Running TestNostrSpoofingRejectedForSavedPeer... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_spoof_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_spoof_b_" + Guid.NewGuid().ToString("N"));
        string tempDirAttacker = Path.Combine(Path.GetTempPath(), "qp_spoof_att_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);
        Directory.CreateDirectory(tempDirAttacker);

        try
        {
            var poolBytes = new byte[48];
            RandomNumberGenerator.Fill(poolBytes);

            using var qpA = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirA)
                .UsePool(poolBytes)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());

            using var qpB = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirB)
                .UsePool(poolBytes)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());

            using var qpAttacker = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirAttacker)
                .UsePool(poolBytes)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());

            await qpA.StartAsync();
            await qpB.StartAsync();
            await qpAttacker.StartAsync();

            qpB.CurrentPeer.PortArray = [40001];
            qpB.CurrentPeer.Addresses = new[] { IPAddress.Parse("127.0.0.1") };
            string validTokenB = qpB.GetWanToken();

            // Peer A saves Peer B along with B's Nostr public key
            qpA.PeerStore.AddOrUpdate(validTokenB, autoConnect: true, save: true);
            if (!qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var savedInitial) || savedInitial == null)
                throw new Exception("qpA.PeerStore did not contain peer B.");

            // Register B's Nostr public key in PeerStore
            qpA.PeerStore.AddOrUpdate(qpB.CurrentPeer, autoConnect: true, save: true, nostrPubKey: qpB.CertManager.NostrPublicKeyHex);

            // 1. Attacker tries to publish a fake update for Peer B using Attacker's Nostr key
            // Attacker creates a token that has B's CertHash but a malicious port (e.g. 6666)
            using var spoofedPeer = new PeerInfo(qpB.CertManager.PeerCertificate, qpB.CertManager.EcdhPublicKeyRaw)
            {
                Addresses = new[] { IPAddress.Parse("198.51.100.99") },
                PortArray = [6666],
                Name = "SpoofedB"
            };
            string spoofedToken = Utilities.EncodeEndpointToken(spoofedPeer);

            // Attacker sends event with Attacker's Nostr public key
            qpA.Discovery.ProcessWanNostrEndpointToken(spoofedToken, qpAttacker.CertManager.NostrPublicKeyHex);

            // Verify PeerStore was NOT modified by the spoofed event
            if (!qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var savedAfterAttack) || savedAfterAttack == null)
                throw new Exception("qpA.PeerStore lost peer B.");

            if (savedAfterAttack.PortArray.Contains((ushort)6666))
                throw new Exception("SECURITY VULNERABILITY: Spoofed Nostr event updated saved peer in PeerStore!");

            if (savedAfterAttack.PortArray.Length != 1 || savedAfterAttack.PortArray[0] != 40001)
                throw new Exception($"Expected port 40001 to remain intact, got {string.Join(", ", savedAfterAttack.PortArray)}");

            // Even an announcement from the known Nostr author cannot replace a saved endpoint
            // unless the token itself is signed by the certificate it claims to represent.
            qpA.Discovery.ProcessWanNostrEndpointToken(spoofedToken, qpB.CertManager.NostrPublicKeyHex);
            if (!qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var savedAfterUnsigned) ||
                savedAfterUnsigned == null || savedAfterUnsigned.PortArray.Contains((ushort)6666))
                throw new Exception("Unsigned Nostr token changed a trusted peer's saved endpoint.");

            // 2. Legitimate Peer B publishes an update (port 50005) with B's legitimate Nostr key
            qpB.CurrentPeer.PortArray = [50005];
            qpB.InvalidateTokenCache();
            string legitimateUpdateToken = qpB.GetWanToken();

            qpA.Discovery.ProcessWanNostrEndpointToken(legitimateUpdateToken, qpB.CertManager.NostrPublicKeyHex,
                qpB.CertManager.ExportPublicDevice(), Utilities.SignToken(legitimateUpdateToken, qpB.CertManager, qpB.CertManager.NostrPublicKeyHex));

            // Verify PeerStore WAS updated by the legitimate event
            if (!qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var savedAfterLegit) || savedAfterLegit == null)
                throw new Exception("qpA.PeerStore lost peer B after legitimate update.");

            if (savedAfterLegit.PortArray.Length != 1 || savedAfterLegit.PortArray[0] != 50005)
                throw new Exception($"Expected legitimate update to port 50005, got {string.Join(", ", savedAfterLegit.PortArray)}");

            await qpA.StopAsync();
            await qpB.StopAsync();
            await qpAttacker.StopAsync();
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
            try { Directory.Delete(tempDirAttacker, true); } catch { }
        }
    }

    private static async Task TestNostrCertificateVerificationAndValidation()
    {
        Console.Write("[TEST] Nostr certificate public key verification & token validation... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_cert_val_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_cert_val_b_" + Guid.NewGuid().ToString("N"));
        string tempDirC = Path.Combine(Path.GetTempPath(), "qp_test_cert_val_c_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);
        Directory.CreateDirectory(tempDirC);

        try
        {
            using var qpA = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirA)
                .WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());

            using var qpB = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirB)
                .WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());

            using var qpAttacker = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirC)
                .WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());

            await qpA.StartAsync();
            await qpB.StartAsync();
            await qpAttacker.StartAsync();

            qpB.CurrentPeer.Addresses = new[] { IPAddress.Parse("198.51.100.22") };
            qpB.CurrentPeer.PortArray = [45000];
            qpB.InvalidateTokenCache();

            string tokenB = qpB.GetWanToken();
            byte[] certPubKeyB = qpB.CertManager.ExportPublicDevice();
            byte[] sigB = Utilities.SignToken(tokenB, qpB.CertManager, qpB.CertManager.NostrPublicKeyHex);

            // 1. Direct Utilities verification
            if (!Utilities.TryVerifyTokenCertificate(tokenB, certPubKeyB, sigB, out var verifiedHash, qpB.CertManager.NostrPublicKeyHex) || verifiedHash == null)
                throw new Exception("Utilities.TryVerifyTokenCertificate failed for valid WAN token, key and signature.");

            if (!CryptographicOperations.FixedTimeEquals(verifiedHash, qpB.CurrentPeer.CertHash))
                throw new Exception("Verified cert hash did not match expected peer cert hash.");

            // 2. Direct verification with wrong public key (Attacker's key) must fail
            byte[] attackerPubKey = qpAttacker.CertManager.ExportPublicDevice();
            if (Utilities.TryVerifyTokenCertificate(tokenB, attackerPubKey, sigB, out _))
                throw new Exception("SECURITY VULNERABILITY: Token verified successfully with attacker's public key!");

            // 2b. Direct verification with tampered signature must fail
            byte[] tamperedSig = (byte[])sigB.Clone();
            tamperedSig[0] ^= 0xFF;
            if (Utilities.TryVerifyTokenCertificate(tokenB, certPubKeyB, tamperedSig, out _))
                throw new Exception("SECURITY VULNERABILITY: Token verified successfully with tampered signature!");

            // 3. Process WAN Nostr discovery JSON payload on qpA
            qpA.Discovery.WanNostrDiscoveryEnabled = true;
            string nostrPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                wan = tokenB,
                certPubKey = Convert.ToBase64String(certPubKeyB),
                sig = Convert.ToBase64String(sigB)
            });

            qpA.Discovery.OnWanNostrEventDiscovered(qpB.CertManager.NostrPublicKeyHex, nostrPayload);

            string hexKeyB = Convert.ToHexString(qpB.CurrentPeer.CertHash);
            if (!qpA.Discovery.DiscoveredPeers.TryGetValue(hexKeyB, out var discB) || discB == null)
                throw new Exception("Discovered peer B was not added to qpA.DiscoveredPeers.");

            if (!discB.IsCertVerified)
                throw new Exception("Discovered peer B was not marked as IsCertVerified!");

            if (discB.CertPublicKey == null || !CryptographicOperations.FixedTimeEquals(discB.CertPublicKey, certPubKeyB))
                throw new Exception("Discovered peer B did not retain valid CertPublicKey bytes.");

            // 4. Test that forged certPubKey on Nostr payload is rejected
            string forgedNostrPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                wan = tokenB,
                certPubKey = Convert.ToBase64String(attackerPubKey),
                sig = Convert.ToBase64String(sigB)
            });

            qpA.Discovery.DiscoveredPeers.TryRemove(hexKeyB, out _);
            qpA.Discovery.OnWanNostrEventDiscovered(qpAttacker.CertManager.NostrPublicKeyHex, forgedNostrPayload);

            if (qpA.Discovery.DiscoveredPeers.ContainsKey(hexKeyB))
                throw new Exception("SECURITY VULNERABILITY: Forged Nostr payload with invalid certPubKey was accepted into DiscoveredPeers!");

            // 5. Test that forged signature on Nostr payload is rejected
            string forgedSigPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                wan = tokenB,
                certPubKey = Convert.ToBase64String(certPubKeyB),
                sig = Convert.ToBase64String(tamperedSig)
            });

            qpA.Discovery.DiscoveredPeers.TryRemove(hexKeyB, out _);
            qpA.Discovery.OnWanNostrEventDiscovered(qpB.CertManager.NostrPublicKeyHex, forgedSigPayload);

            if (qpA.Discovery.DiscoveredPeers.ContainsKey(hexKeyB))
                throw new Exception("SECURITY VULNERABILITY: Forged Nostr payload with invalid sig was accepted into DiscoveredPeers!");

            // A trusted but unsaved peer becomes a saved auto-connect contact only after
            // the token signature proves ownership of its certificate.
            qpA.TrustPeer(qpB.CurrentPeer.CertHash);
            qpB.CurrentPeer.PortArray = [45001];
            qpB.InvalidateTokenCache();
            string trustedToken = qpB.GetWanToken();
            qpA.Discovery.OnWanNostrEventDiscovered(qpB.CertManager.NostrPublicKeyHex,
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    wan = trustedToken,
                    certPubKey = Convert.ToBase64String(certPubKeyB),
                    sig = Convert.ToBase64String(Utilities.SignToken(trustedToken, qpB.CertManager, qpB.CertManager.NostrPublicKeyHex))
                }));
            if (!qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var newlySaved) ||
                newlySaved == null || !newlySaved.AutoConnect || !newlySaved.PortArray.Contains((ushort)45001))
                throw new Exception("Verified trusted peer was not saved for automatic reconnection.");

            qpB.CurrentPeer.PortArray = [45002];
            qpB.InvalidateTokenCache();
            qpA.Discovery.ProcessWanNostrEndpointToken(qpB.GetWanToken(), qpB.CertManager.NostrPublicKeyHex);
            if (!qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var afterUnsigned) ||
                afterUnsigned == null || afterUnsigned.PortArray.Contains((ushort)45002))
                throw new Exception("Unsigned token replaced a verified trusted endpoint.");

            await qpA.StopAsync();
            await qpB.StopAsync();
            await qpAttacker.StopAsync();
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
            try { Directory.Delete(tempDirC, true); } catch { }
        }
    }
}
