using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;
    public static partial class SecurityDiscoveryTests
    {
        private static QuicPunch.QuicPunch Isolate(QuicPunch.QuicPunch node)
        { node.EnableUpnp = false; node.Discovery.LanDiscoveryPort = 0; return node; }

        public static async Task RunNostrTrustTestsAsync()
        {
            Fixtures.LoopbackOnlyNetwork.Configure();
            await TestNostrDiscoveryUpdatesSavedPeerInPeerStoreAndTriggersReconnect();
            await TestNostrSpoofingRejectedForSavedPeer();
            await TestNostrCertificateVerificationAndValidation();
        }

        public static async Task RunAsync()
        {
            Fixtures.LoopbackOnlyNetwork.Configure();
            Console.WriteLine("==================================================");
            Console.WriteLine("   SECURITY & DISCOVERY MODEL VERIFICATION TESTS  ");
            Console.WriteLine("==================================================");

            await TestTorTokenFixedOffsetEncodingAndDecoding();
            await TestTokenMlDsaSignatureVerification();
            await TestDeterministicNostrIdentityDerivation();
            await TestTokenCachingAndStability();
            await TestNostrDiscoveryUpdatesSavedPeerInPeerStoreAndTriggersReconnect();
            await TestNostrSpoofingRejectedForSavedPeer();
            await TestNostrDiscoveredPeersRecordAndManualConnect();
            await TestHelloDiscoversWithoutAutoPinningOrAutoSaving();
            await TestPingIgnoredForUnknownPeers();
            await TestExplicitSaveAndTrustPeer();
            await TestHandshakeDirectionalKeysAndLegacyDataIgnored();
            await TestAtomicIdentityPersistenceAndPermissions();
            await TestIPAddressValidationAndFiltering();
            await TestBigSendZeroAllocStochasticSampling();
            await TestDeterministicRoleAssignmentAndPreciseTimeResilience();
            await TestQuicConnectionTransportIntrospectionAndStunBatching();
            await TestHelloAntiReplayAndSaltDerivation();
            await TestPeerTrustAndTransportPolicy();
            await TestAsymmetricUnrelatedPortHolePunch();
            await TestLanDiscoveryWithDifferentControlPorts();
            await TestIdempotentHandshakeRetransmissions();
            await TestClockSkewResilienceWithChallengeResponse();
            await TestStunAutoRecoveryAfterNetworkRestoration();
            await TestNostrDiscoveryTokenAndSchnorrRoundTrip();
            await TestSessionKeyUniquenessAndNoNonceReuseAcrossRestarts();
            await TestInvalidHandshakeCannotMutatePeerEndpointState();
            await TestFullLifecycleStartStopRestartAndUnconditionalDispose();
            await TestHelloHandlerNoCertificateLeaksOnInvalidOrRepeatedPackets();
            await TestIpRateLimiterEvictionAndBoundedCardinality();
            await TestDiscoveredPeerPruningAndBoundedAdmission();
            await TestMultiPeerIsolationAndNoDesynchronizationOnPeerRemoval();
            await TestApplicationSessionSurvivesUnrelatedPeerRemoval();
            await TestEndpointOnlyInterrogationDiscoversPeerBidirectionally();
            await TestMultiPeerAsymmetricReconnectDerivesFreshMatchingSession();
            await TestUnilateralInterrogationDiscoversPeerBidirectionally();
            await TestUntrustedDiscoveredPeerCannotOpenProtocols();
            await TestQuicReadyIsAuthenticatedAndBounded();
            await TestPingCannotRefreshDiscoveredPeerLiveness();
            TestHandshakeCandidateFramingIsBounded();
            await TestIncomingHandshakeSessionsLifecycleAndHardCap();
            await TestNostrDiscoveryConfigurationAndLifecycle();
            await TestWanAndTorNostrDiscoverySeparation();
            await TestBuilderAutoDiscoveryFlagIsAuthoritative();
            await TestRebindCannotResurrectWorkersAfterStop();
            await TestEndpointCacheBinaryProtocolSerializationAndLoading();
            await TestSingleFlightConcurrentInitQuicConnection();
            await TestSingleFlightFailureCompletesFollowers();
            await TestActiveSessionReuse();
            await TestTorTokenFixedOffsetEncodingAndDecoding();
            await TestNostrCertificateVerificationAndValidation();
            await TestReconnectingDiscoveredPeerWhenEndpointChanges();
            await TestSavedPeerUpdatedWhenConnectedWithNewEndpoints();
            await TestWanServiceStartStopDynamicLifecycle();
            await TestDummyQuicConnectionTransportLeaveOpen();
            await TestTorTokenInterrogationDoesNotDisposeActiveChannel();
            await TestRandomIdentityNamesAndCertificateSanitization();
            await TestAckSharePeersTransportIsolation();
            await TestPingTimestampDriftAndFutureDrop();

            Console.WriteLine("==================================================");
            Console.WriteLine("   ALL SECURITY & DISCOVERY TESTS PASSED!         ");
            Console.WriteLine("==================================================");
        }

        private static async Task TestExplicitSaveAndTrustPeer()
        {
            Console.Write("[TEST] Explicit untrusted -> TrustPeer -> SavePeer lifecycle... ");

            string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_save_a_" + Guid.NewGuid().ToString("N"));
            string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_save_b_" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(tempDirA);
            Directory.CreateDirectory(tempDirB);

            try
            {
                using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

                await qpA.StartAsync();
                await qpB.StartAsync();

                qpB.CurrentPeer.Addresses = new[] { IPAddress.Parse("127.0.0.1") };
                qpB.CurrentPeer.PortArray = [50000];

                var bCertHash = qpB.CurrentPeer.CertHash;

                bool savedBeforeTrust = qpA.SavePeer(qpB.CurrentPeer);
                if (savedBeforeTrust)
                    throw new Exception("SavePeer must not silently trust an untrusted PeerInfo.");

                if (qpA.PeerStore.TryGet(bCertHash, out _))
                    throw new Exception("Untrusted peer was persisted before explicit TrustPeer.");

                qpA.TrustPeer(bCertHash);
                if (!qpA.IsTrustedPeer(bCertHash))
                    throw new Exception("TrustPeer did not mark certificate identity as trusted.");

                bool saved = qpA.SavePeer(qpB.CurrentPeer);
                if (!saved)
                    throw new Exception("SavePeer returned false after explicit TrustPeer.");

                if (!qpA.PeerStore.TryGet(bCertHash, out _))
                    throw new Exception("PeerStore does not contain peer after TrustPeer + SavePeer.");

                bool removed = qpA.RemoveSavedPeer(bCertHash);
                if (!removed)
                    throw new Exception("RemoveSavedPeer returned false for existing saved peer.");

                if (!qpA.IsTrustedPeer(bCertHash))
                    throw new Exception("Removing persistence must not silently revoke an independently trusted identity.");

                if (qpA.PeerStore.TryGet(bCertHash, out _))
                    throw new Exception("PeerStore still contains peer after RemoveSavedPeer.");

                qpA.UntrustPeer(bCertHash);
                if (qpA.IsTrustedPeer(bCertHash))
                    throw new Exception("UntrustPeer did not revoke trust after the peer was removed from persistence.");

                Console.WriteLine("PASSED");
            }
            finally
            {
                try { Directory.Delete(tempDirA, true); } catch { }
                try { Directory.Delete(tempDirB, true); } catch { }
            }
        }

        private static async Task TestAtomicIdentityPersistenceAndPermissions()
        {
            Console.Write("[TEST] Atomic identity persistence, cross-platform permissions & ECDH agreement... ");

            string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_ident_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                byte[] hash1, ecdhPub1, curveHash1;
                byte[] sharedSecret1, sharedSecret2;

                using (var cm1 = new CertManager(tempDir, "wan"))
                {
                    var cert1 = cm1.PeerCertificate;
                    if (!File.Exists(cm1.IdentityPath))
                        throw new Exception("Identity bundle was not created on first access.");

                    hash1 = cm1.CertPublicHash;
                    ecdhPub1 = cm1.EcdhPublicKeyRaw;
                    curveHash1 = cm1.CurveHash;

                    var ext = cm1.PeerCertificate.Extensions[CertManager.EcdhExtensionOid];
                    if (ext == null || !CryptographicOperations.FixedTimeEquals(ext.RawData, ecdhPub1))
                        throw new Exception("Certificate ECDH extension does not match ECDH public key raw data.");

                    if (!OperatingSystem.IsWindows())
                    {
                        var mode = File.GetUnixFileMode(cm1.IdentityPath);
                        if (!mode.HasFlag(UnixFileMode.UserRead) || !mode.HasFlag(UnixFileMode.UserWrite))
                            throw new Exception($"Unexpected UnixFileMode on identity file: {mode}");
                    }

                    using var otherEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                    sharedSecret1 = cm1.EcdhKey.DeriveRawSecretAgreement(otherEcdh.PublicKey);
                    sharedSecret2 = otherEcdh.DeriveRawSecretAgreement(cm1.EcdhKey.PublicKey);

                    if (!CryptographicOperations.FixedTimeEquals(sharedSecret1, sharedSecret2))
                        throw new Exception("ECDH secret agreement failed with freshly generated identity.");
                }

                using (var cm2 = new CertManager(tempDir, "wan"))
                {
                    if (!CryptographicOperations.FixedTimeEquals(cm2.CertPublicHash, hash1))
                        throw new Exception("CertPublicHash changed after reloading from atomic identity bundle.");

                    if (!CryptographicOperations.FixedTimeEquals(cm2.EcdhPublicKeyRaw, ecdhPub1))
                        throw new Exception("EcdhPublicKeyRaw changed after reloading from atomic identity bundle.");

                    if (!CryptographicOperations.FixedTimeEquals(cm2.CurveHash, curveHash1))
                        throw new Exception("CurveHash changed after reloading from atomic identity bundle.");
                }

                Console.WriteLine("PASSED");
                await Task.CompletedTask;
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static async Task TestIPAddressValidationAndFiltering()
        {
            Console.Write("[TEST] IP address validation rules & token filtering... ");

            if (!Utilities.IsValidPeerAddress(IPAddress.Parse("127.0.0.1")))
                throw new Exception("IsValidPeerAddress incorrectly rejected localhost 127.0.0.1.");

            if (!Utilities.IsValidPeerAddress(IPAddress.Parse("10.0.0.1")))
                throw new Exception("IsValidPeerAddress incorrectly rejected private IP 10.0.0.1.");

            if (!Utilities.IsValidPeerAddress(IPAddress.Parse("192.168.1.100")))
                throw new Exception("IsValidPeerAddress incorrectly rejected private IP 192.168.1.100.");

            if (!Utilities.IsValidPeerAddress(IPAddress.Parse("8.8.8.8")))
                throw new Exception("IsValidPeerAddress incorrectly rejected public IP 8.8.8.8.");

            if (!Utilities.IsValidPeerAddress(IPAddress.IPv6Loopback))
                throw new Exception("IsValidPeerAddress incorrectly rejected IPv6 loopback ::1.");

            if (Utilities.IsValidPeerAddress(IPAddress.Any))
                throw new Exception("IsValidPeerAddress failed to reject 0.0.0.0.");

            if (Utilities.IsValidPeerAddress(IPAddress.Parse("0.1.2.3")))
                throw new Exception("IsValidPeerAddress failed to reject 0.1.2.3.");

            if (Utilities.IsValidPeerAddress(IPAddress.Broadcast))
                throw new Exception("IsValidPeerAddress failed to reject broadcast 255.255.255.255.");

            if (Utilities.IsValidPeerAddress(IPAddress.Parse("224.0.0.1")))
                throw new Exception("IsValidPeerAddress failed to reject multicast 224.0.0.1.");

            if (Utilities.IsValidPeerAddress(IPAddress.Parse("239.255.255.250")))
                throw new Exception("IsValidPeerAddress failed to reject multicast 239.255.255.250.");

            if (Utilities.IsValidPeerAddress(IPAddress.Parse("240.0.0.1")))
                throw new Exception("IsValidPeerAddress failed to reject reserved 240.0.0.1.");

            byte[] fakeHash = new byte[32];
            var validPeer = new PeerInfo
            {
                NetworkType = QuicPunch.QuicPunch.NetworkType.DynamicAddress,
                PortArray = [5000],
                Addresses = new[] { IPAddress.Parse("127.0.0.1") }
            };
            validPeer.SetCertificateHash(fakeHash);

            string validToken = Utilities.EncodeEndpointToken(validPeer);
            var decoded = Utilities.DecodeEndpointToken(validToken);
            if (!decoded.Addresses.Contains(IPAddress.Parse("127.0.0.1")))
                throw new Exception("Valid token was not decoded properly.");

            var badPeer = new PeerInfo
            {
                NetworkType = QuicPunch.QuicPunch.NetworkType.DynamicAddress,
                PortArray = [5000],
                Addresses = new[] { IPAddress.Parse("255.255.255.255") }
            };
            badPeer.SetCertificateHash(fakeHash);

            bool caught = false;
            try
            {
                Utilities.EncodeEndpointToken(badPeer);
            }
            catch (InvalidOperationException)
            {
                caught = true;
            }

            if (!caught)
                throw new Exception("EncodeEndpointToken failed to reject an address list containing only broadcast.");

            Console.WriteLine("PASSED");
            await Task.CompletedTask;
        }

        private static async Task TestBigSendZeroAllocStochasticSampling()
        {
            Console.Write("[TEST] BigSendAsync zero-allocation & stochastic port sampling... ");

            using var udp = new System.Net.Sockets.UdpClient(0);
            var dummyPayload = new byte[] { 1, 2, 3, 4 };

            var peerInfo = new PeerInfo
            {
                Addresses = new[] { IPAddress.Parse("127.0.0.1") },
                PortArray = Enumerable.Range(1000, 60000 - 1000 + 1).Select(p => (ushort)p).ToArray()
            };

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await udp.BigSendAsync(dummyPayload, peerInfo);
            sw.Stop();

            if (sw.ElapsedMilliseconds > 1500)
                throw new Exception($"BigSendAsync took too long ({sw.ElapsedMilliseconds}ms), indicating unbounded flood.");

            peerInfo.ActiveEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), ((IPEndPoint)udp.Client.LocalEndPoint!).Port);
            sw.Restart();
            await udp.BigSendAsync(dummyPayload, peerInfo);
            sw.Stop();

            if (sw.ElapsedMilliseconds > 500)
                throw new Exception("BigSendAsync ActiveEndPoint fast-path was too slow.");

            Console.WriteLine("PASSED");
        }

        private static async Task TestDeterministicRoleAssignmentAndPreciseTimeResilience()
        {
            Console.Write("[TEST] Deterministic QUIC role assignment & PreciseTime resilience... ");

            byte[] hashA = new byte[32];
            hashA[0] = 0xAA;
            var peerA = new PeerInfo();
            peerA.SetCertificateHash(hashA);

            byte[] hashB = new byte[32];
            hashB[0] = 0xBB;
            var peerB = new PeerInfo();
            peerB.SetCertificateHash(hashB);

            bool aIsServer = QuicPunchConnection.AmIServer(peerA, peerB);
            bool bIsServer = QuicPunchConnection.AmIServer(peerB, peerA);

            if (aIsServer == bIsServer)
                throw new Exception("AmIServer failed: both peers calculated identical roles!");

            if (!aIsServer && !bIsServer)
                throw new Exception("AmIServer failed: neither peer is server!");

            var time = PreciseTime.GetCorrectTime();
            if (time.Year < 2024)
                throw new Exception("PreciseTime.GetCorrectTime returned an invalid year.");

            await PreciseTime.WaitNextTrigger(10);
            await PreciseTime.WaitNextTrigger(-5);
            await PreciseTime.WaitNextTrigger(0);

            Console.WriteLine("PASSED");
        }

        private static async Task TestQuicConnectionTransportIntrospectionAndStunBatching()
        {
            Console.Write("[TEST] QuicConnection TransportType introspection & STUN batching... ");

            using var ms = new MemoryStream();
            var dummyConn = QuicConnection.CreateDummy(ms, QuicConnectionRole.Client);
            if (dummyConn.TransportType != QuicPunch.QuicPunch.TransportType.Tor)
                throw new Exception($"Expected Tor transport type on dummy connection, got {dummyConn.TransportType}");

            if (!dummyConn.IsTor || dummyConn.IsNativeQuic)
                throw new Exception("IsTor or IsNativeQuic helper flags incorrect on dummy connection.");

            using var udp = new System.Net.Sockets.UdpClient();
            var serverList = Enumerable.Range(1, 120)
                .Select(i => new IPEndPoint(IPAddress.Parse($"10.0.0.{i % 250 + 1}"), 3478))
                .ToList();

            var stunClient = new SimpleStunClient(udp, serverList)
            {
                DefaultBatchSize = 50
            };

            if (stunClient.DefaultBatchSize != 50)
                throw new Exception("DefaultBatchSize on SimpleStunClient failed to set.");

            var epFresh = new IPEndPoint(IPAddress.Parse("203.0.113.1"), 5001);
            var epStale = new IPEndPoint(IPAddress.Parse("203.0.113.2"), 5002);

            stunClient.StunResponseEndpointHits[epFresh] = new StunEndpointHit(3, Environment.TickCount64);
            stunClient.StunResponseEndpointHits[epStale] = new StunEndpointHit(1, Environment.TickCount64 - 10000);

            stunClient.PruneExpiredHits(TimeSpan.FromSeconds(4));

            if (!stunClient.StunResponseEndpointHits.ContainsKey(epFresh))
                throw new Exception("Fresh STUN response was unexpectedly pruned from sliding buffer.");

            if (stunClient.StunResponseEndpointHits.ContainsKey(epStale))
                throw new Exception("Stale STUN response was NOT pruned from sliding buffer.");

            var activeHits = stunClient.GetActiveHitsSnapshot();
            if (activeHits.Count != 1 || !activeHits.ContainsKey(epFresh) || activeHits[epFresh] != 3)
                throw new Exception("GetActiveHitsSnapshot returned invalid snapshot of active hits.");

            Console.WriteLine("PASSED");
        }

        private static async Task TestPeerTrustAndTransportPolicy()
        {
            Console.Write("[TEST] Transport defaults do not grant application trust... ");
            var access = new QuicPunch.Security.PeerAccessController();
            using var peer = new PeerInfo();
            peer.SetCertificateHash(RandomNumberGenerator.GetBytes(32));
            if (!new PeerTransportOptions().AutoConnectDiscoveredPeers)
                throw new Exception("Discovered transport must be automatic by default.");
            if (access.IsTrusted(peer)) throw new Exception("Transport policy granted trust.");
            access.TrustPeer(peer.CertHash);
            access.EnsureAllowedForApplication(peer);
            access.UntrustPeer(peer.CertHash);
            if (access.IsTrusted(peer)) throw new Exception("Revoked identity remained trusted.");
            Console.WriteLine("PASSED");
            await Task.CompletedTask;
        }

        private static async Task TestAsymmetricUnrelatedPortHolePunch()
        {
            Console.Write("[TEST] Asymmetric unrelated port candidate hole punch (A:61017 <-> B:42891)... ");

            string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_asym_a_" + Guid.NewGuid().ToString("N"));
            string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_asym_b_" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(tempDirA);
            Directory.CreateDirectory(tempDirB);

            try
            {
                using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

                await qpA.StartAsync();
                await qpB.StartAsync();

                var epA = new IPEndPoint(IPAddress.Loopback, 40010);
                var epB = new IPEndPoint(IPAddress.Loopback, 40020);

                byte[] helloB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpA.ProcessIncomingPacketAsync(helloB, epB, QuicPunch.QuicPunch.TransportType.Wan);

                byte[] helloA = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpB.ProcessIncomingPacketAsync(helloA, epA, QuicPunch.QuicPunch.TransportType.Wan);

                var peerAInB = qpB.AvailablePeers[qpA.CurrentPeer.Id];
                var peerBInA = qpA.AvailablePeers[qpB.CurrentPeer.Id];

                ushort portA = 61017;
                ushort portB = 42891;

                using var nudpA = new System.Net.Sockets.UdpClient();
                using var nudpB = new System.Net.Sockets.UdpClient();

                nudpA.Client.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
                nudpB.Client.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);

                nudpA.Client.Bind(new IPEndPoint(IPAddress.Loopback, portA));
                nudpB.Client.Bind(new IPEndPoint(IPAddress.Loopback, portB));

                var candidateA = new CandidateEndpoint(new IPEndPoint(IPAddress.Loopback, portA), CandidateType.ServerReflexive, 100);
                var candidateB = new CandidateEndpoint(new IPEndPoint(IPAddress.Loopback, portB), CandidateType.ServerReflexive, 100);

                var connectionGuid = Guid.NewGuid();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                var probeSecret = RandomNumberGenerator.GetBytes(32);
                var punchTaskA = QuicPunch.QuicPunchConnection.OpenPortCore(
                    qpA.CurrentPeer, nudpA, peerBInA, new[] { candidateB }, portB, connectionGuid, cts.Token, null, probeSecret);

                var punchTaskB = QuicPunch.QuicPunchConnection.OpenPortCore(
                    qpB.CurrentPeer, nudpB, peerAInB, new[] { candidateA }, portA, connectionGuid, cts.Token, null, probeSecret);

                await Task.WhenAll(punchTaskA, punchTaskB);

                var resA = await punchTaskA;
                var resB = await punchTaskB;

                if (!resA.Success || resA.remoteEndpoint == null)
                    throw new Exception("Hole punch on Node A failed.");

                if (!resB.Success || resB.remoteEndpoint == null)
                    throw new Exception("Hole punch on Node B failed.");

                if (resA.remoteEndpoint.Port != portB)
                    throw new Exception($"Node A nominated endpoint port mismatch: got {resA.remoteEndpoint.Port}, expected {portB}");

                if (resB.remoteEndpoint.Port != portA)
                    throw new Exception($"Node B nominated endpoint port mismatch: got {resB.remoteEndpoint.Port}, expected {portA}");

                Console.WriteLine("PASSED");
            }
            finally
            {
                try { Directory.Delete(tempDirA, true); } catch { }
                try { Directory.Delete(tempDirB, true); } catch { }
            }
        }

        internal static async Task TestLanDiscoveryWithDifferentControlPorts()
        {
            Console.Write("[TEST] LAN multicast/broadcast discovery across different control ports (41892 vs 52713)... ");

            string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_lan_a_" + Guid.NewGuid().ToString("N"));
            string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_lan_b_" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(tempDirA);
            Directory.CreateDirectory(tempDirB);

            try
            {
                bool allowLanA = false;
                using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 41892) { LocalNetworkAccessAllowed = () => Volatile.Read(ref allowLanA), Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 52713) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

                // An installed node may already own the standard discovery port.
                // Keep this test's shared beacon socket isolated from real contacts.
                using var beaconPort = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                int discoveryPort = ((IPEndPoint)beaconPort.Client.LocalEndPoint!).Port;
                beaconPort.Close();
                qpA.Discovery.LanDiscoveryPort = discoveryPort;
                qpB.Discovery.LanDiscoveryPort = discoveryPort;
                qpA.Discovery.IncludeLanLoopback = qpB.Discovery.IncludeLanLoopback = true;
                qpA.EnableUpnp = qpB.EnableUpnp = false;
                qpA.Discovery.NostrRelays = qpB.Discovery.NostrRelays = ["ws://127.0.0.1:9"];
                await qpA.StartAsync();
                await qpB.StartAsync();
                if (!qpA.IsWanStarted || qpA.Discovery.IsLanDiscoveryListening)
                    throw new Exception("Denied local access must prevent LAN listening while WAN remains active.");

                Volatile.Write(ref allowLanA, true);
                await qpA.RefreshLocalNetworkAccessAsync(CancellationToken.None);
                if (!qpA.Discovery.IsLanDiscoveryListening)
                    throw new Exception("Granting local access did not start the discovery listener.");

                await qpA.SendLocalLanDiscoveryAsync();
                await qpB.SendLocalLanDiscoveryAsync();

                int tries = 0;
                while (tries < 40 && (!qpA.AvailablePeers.ContainsKey(qpB.CurrentPeer.Id) || !qpB.AvailablePeers.ContainsKey(qpA.CurrentPeer.Id)))
                {
                    tries++;
                    await Task.Delay(50);
                    if (tries % 5 == 0)
                    {
                        await qpA.SendLocalLanDiscoveryAsync();
                        await qpB.SendLocalLanDiscoveryAsync();
                    }
                }

                if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerBInA))
                    throw new Exception("Node A failed to discover Node B via LAN discovery.");

                if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerAInB))
                    throw new Exception("Node B failed to discover Node A via LAN discovery.");

                if (peerBInA.ActiveEndPoint == null || peerBInA.ActiveEndPoint.Port != qpB.LocalDiscoveryPort)
                    throw new Exception($"Node A mapped Node B to port {peerBInA.ActiveEndPoint?.Port}, expected {qpB.LocalDiscoveryPort}");

                if (peerAInB.ActiveEndPoint == null || peerAInB.ActiveEndPoint.Port != qpA.LocalDiscoveryPort)
                    throw new Exception($"Node B mapped Node A to port {peerAInB.ActiveEndPoint?.Port}, expected {qpA.LocalDiscoveryPort}");

                Volatile.Write(ref allowLanA, false);
                await qpA.RefreshLocalNetworkAccessAsync(CancellationToken.None);
                if (qpA.Discovery.IsLanDiscoveryListening || !qpA.IsWanStarted)
                    throw new Exception("Revoking local access must stop LAN listening without stopping WAN.");

                Console.WriteLine("PASSED");
            }
            finally
            {
                try { Directory.Delete(tempDirA, true); } catch { }
                try { Directory.Delete(tempDirB, true); } catch { }
            }
        }

        private sealed class DummyProtocolHandler : QuicPunch.QuicPunch.IProtocolHandler
        {
            public Guid ProtocolId { get; }
            public string ProtocolName => "DummyTestProtocol";

            private readonly Action? _onHandle;
            private readonly Func<Task>? _onHandleAsync;

            public DummyProtocolHandler(Guid protocolId, Action onHandle)
            {
                ProtocolId = protocolId;
                _onHandle = onHandle;
            }

            public DummyProtocolHandler(Guid protocolId, Func<Task> onHandleAsync)
            {
                ProtocolId = protocolId;
                _onHandleAsync = onHandleAsync;
            }

            public async Task HandleAsync(QuicPunch.QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
            {
                _onHandle?.Invoke();
                if (_onHandleAsync != null)
                {
                    await _onHandleAsync().ConfigureAwait(false);
                }
            }

            public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
        }

        private static async Task TestStunAutoRecoveryAfterNetworkRestoration()
        {
            Console.Write("[TEST] STUN auto-recovery and bootstrap resilience (offline cache -> valid seeds)... ");

            string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_bootstrap_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            string customStunCache = Path.Combine(tempDir, "test_stun_cache.epl");
            string originalCachePath = QuicPunch.StunGatherer.StunEndpointsCachePath;
            string[] originalSeeds = QuicPunch.StunGatherer.BuiltInStunHosts.ToArray();

            try
            {
                QuicPunch.StunGatherer.StunEndpointsCachePath = customStunCache;
                // Literal catalog fixtures need neither DNS nor a running external STUN server.
                Array.Fill(QuicPunch.StunGatherer.BuiltInStunHosts, "8.8.8.8:3478");

                File.WriteAllText(customStunCache, "");
                var gathered = await QuicPunch.StunGatherer.GatherStunEndpoints(forceRefresh: false);
                if (gathered.IsEmpty)
                    throw new Exception("StunGatherer failed to fallback to seeds when cache file was empty.");

                if (new FileInfo(customStunCache).Length == 0)
                    throw new Exception("StunGatherer retained an empty cache file instead of writing valid seeds.");

                using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 43123) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                bool refreshed = await qp.RefreshStunEndpointsAsync(force: false, cancellationToken: deadline.Token);
                if (!refreshed || qp.StunServerEndpoints.Count == 0)
                    throw new Exception("QuicPunch dynamic STUN endpoint refresh failed to populate endpoints.");

                Console.WriteLine("PASSED");
            }
            finally
            {
                originalSeeds.CopyTo(QuicPunch.StunGatherer.BuiltInStunHosts, 0);
                QuicPunch.StunGatherer.StunEndpointsCachePath = originalCachePath;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        // Probe the handshake-derived ciphers directly. Application delivery belongs
        // to QUIC; these assertions deliberately do not recreate a UDP data channel.
        private static readonly byte[] SessionProbePlaintext = "retired data"u8.ToArray();

        private static byte[] AssertProbe(PeerInfo peer, PqIdentity receiver, PqIdentity wrongReceiver)
        {
            byte[] ciphertext = new byte[1088];
            byte[] secret = PqIdentity.Encapsulate(peer.ProbePublicKey!, ciphertext);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(secret, receiver.Decapsulate(ciphertext)) ||
                    CryptographicOperations.FixedTimeEquals(secret, wrongReceiver.Decapsulate(ciphertext)))
                    throw new Exception("Probe not bound to the advertised peer.");
                ciphertext[^1] ^= 1;
                if (CryptographicOperations.FixedTimeEquals(secret, receiver.Decapsulate(ciphertext)))
                    throw new Exception("Tampered probe decrypted.");
                return Sha3Crypto.Hash384(secret);
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }

        private static void AssertMatchingSession(PeerInfo sender, PeerInfo receiver)
        {
            foreach (var peer in new[] { sender, receiver })
                if (!peer.IsSessionReady || peer.DeviceCertificate is not { } der ||
                    !PqIdentity.Validate(der, 1, peer.CertHash, out _) ||
                    peer.ProbePublicKey is not { Length: > 0 } ||
                    peer.TxCipher != null || peer.RxCipher != null || peer.ActiveSessionKeyId != null)
                    throw new Exception("Invalid v2 control identity or premature application keys.");
            if (sender.CertHash.SequenceEqual(receiver.CertHash))
                throw new Exception("Unexpected reflection of the local device.");
        }

        private static byte[] BuildLegacyDataPacket(QuicPunch.QuicPunch sender, PeerInfo target, ulong sequence)
        {
            int headerLength = QuicPunch.QuicPunch.MagicHeader.Length + 1 + 2 + 4 + 8;
            byte[] packet = new byte[headerLength + 16 + SessionProbePlaintext.Length];
            QuicPunch.QuicPunch.MagicHeader.CopyTo(packet, 0);
            int offset = QuicPunch.QuicPunch.MagicHeader.Length;
            packet[offset++] = (byte)'D'; // Reserved retired wire discriminator.
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset, 2), 100);
            offset += 2;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(offset, 4), sender.CurrentPeer.ShortId);
            offset += 4;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(offset, 8), sequence);
            byte[] nonce = new byte[12];
            RandomNumberGenerator.Fill(nonce.AsSpan(0, 4));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), sequence);
            using var legacy = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
            legacy.Encrypt(nonce, SessionProbePlaintext, packet.AsSpan(headerLength + 16), packet.AsSpan(headerLength, 16), packet.AsSpan(0, headerLength));
            return packet;
        }

        private sealed class StreamProbeProtocolHandler(Guid protocolId, Func<Stream, CancellationToken, Task> handle)
            : QuicPunch.QuicPunch.IProtocolHandler
        {
            public Guid ProtocolId => protocolId;
            public string ProtocolName => "Session isolation probe";
            public Task HandleAsync(QuicPunch.QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct) => handle(stream, ct);
            public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;
        }

        private static async Task TestBuilderAutoDiscoveryFlagIsAuthoritative()
        {
            Console.Write("[TEST] Builder WithAutoDiscovery(false) keeps PoolId without starting Nostr discovery... ");
            string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_no_nostr_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                using var qp = Isolate(new QuicPunch.QuicPunchBuilder()
                    .WithAppDataPath(tempDir)
                    .UsePool("minimal-discovery-pool")
                    .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                    .Build());

                if (qp.PoolId.Length != 48)
                    throw new Exception("PoolId should remain available when Nostr discovery is disabled.");
                await qp.StartAsync();
                if (qp.Discovery.NostrDiscovery != null || qp.Discovery.NostrDiscoveryEnabled)
                    throw new Exception("Nostr discovery started even though WithAutoDiscovery(false) was requested.");
                await qp.StopAsync();
                Console.WriteLine("PASSED");
            }
            finally { try { Directory.Delete(tempDir, true); } catch { } }
        }

        private static async Task TestEndpointCacheBinaryProtocolSerializationAndLoading()
        {
            Console.Write("[TEST] EndpointCache raw static binary protocol ('QPEP') & legacy upgrade... ");

            string tempFile = Path.Combine(Path.GetTempPath(), "qp_test_raw_cache_" + Guid.NewGuid().ToString("N") + ".epl");
            try
            {
                var originalEndpoints = new List<IPEndPoint>
                {
                    new IPEndPoint(IPAddress.Parse("192.168.1.100"), 3478),
                    new IPEndPoint(IPAddress.Parse("10.0.0.1"), 19302),
                    new IPEndPoint(IPAddress.Parse("172.16.254.1"), 443),
                    new IPEndPoint(IPAddress.Parse("127.0.0.1"), 55555),
                    new IPEndPoint(IPAddress.Parse("2001:db8::1"), 3478),
                    new IPEndPoint(IPAddress.IPv6Loopback, 8080)
                };

                // 1. Save endpoints in raw binary format
                QuicPunch.EndpointCache.Save(tempFile, originalEndpoints);

                if (!File.Exists(tempFile))
                    throw new Exception("Cache file was not created by EndpointCache.Save.");

                byte[] bytes = await File.ReadAllBytesAsync(tempFile);
                if (bytes.Length < 18)
                    throw new Exception($"Cache file is too small for QPEP header: {bytes.Length} bytes.");

                // Assert magic 'Q', 'P', 'E', 'P'
                if (bytes[0] != (byte)'Q' || bytes[1] != (byte)'P' || bytes[2] != (byte)'E' || bytes[3] != (byte)'P')
                    throw new Exception("Cache file header missing 'QPEP' binary magic signature.");

                // 2. Load endpoints using TryRead
                if (!QuicPunch.EndpointCache.TryRead(tempFile, TimeSpan.FromHours(1), out var loaded, checkTtl: true))
                    throw new Exception("EndpointCache.TryRead failed to read raw binary cache.");

                if (loaded.Count != originalEndpoints.Count)
                    throw new Exception($"Endpoint count mismatch: expected {originalEndpoints.Count}, got {loaded.Count}");

                for (int i = 0; i < originalEndpoints.Count; i++)
                {
                    if (!originalEndpoints[i].Equals(loaded[i]))
                        throw new Exception($"Endpoint mismatch at index {i}: expected {originalEndpoints[i]}, got {loaded[i]}");
                }

                // 3. Test legacy plain-text fallback and automatic upgrade
                string legacyFile = Path.Combine(Path.GetTempPath(), "qp_test_legacy_cache_" + Guid.NewGuid().ToString("N") + ".epl");
                try
                {
                    await File.WriteAllLinesAsync(legacyFile, new[]
                    {
                        "1.2.3.4:1234",
                        "8.8.8.8:53"
                    });

                    if (!QuicPunch.EndpointCache.TryRead(legacyFile, TimeSpan.FromHours(1), out var legacyLoaded, checkTtl: true))
                        throw new Exception("Failed to load legacy plain text .epl file.");

                    if (legacyLoaded.Count != 2 || legacyLoaded[0].Port != 1234 || legacyLoaded[1].Port != 53)
                        throw new Exception("Legacy plain text endpoints were not parsed accurately.");

                    // Verify legacy file was auto-upgraded to raw binary
                    byte[] upgradedBytes = await File.ReadAllBytesAsync(legacyFile);
                    if (upgradedBytes.Length < 18 || upgradedBytes[0] != (byte)'Q' || upgradedBytes[1] != (byte)'P' ||
                        upgradedBytes[2] != (byte)'E' || upgradedBytes[3] != (byte)'P')
                    {
                        throw new Exception("Legacy file was not automatically upgraded to raw binary 'QPEP' format.");
                    }
                }
                finally
                {
                    try { File.Delete(legacyFile); } catch { }
                }

                string futureLegacyFile = Path.Combine(Path.GetTempPath(), "qp_test_future_legacy_cache_" + Guid.NewGuid().ToString("N") + ".epl");
                try
                {
                    await File.WriteAllTextAsync(futureLegacyFile, "1.2.3.4:1234\n");
                    File.SetLastWriteTimeUtc(futureLegacyFile, DateTime.UtcNow.AddHours(1));
                    if (QuicPunch.EndpointCache.TryRead(futureLegacyFile, TimeSpan.FromHours(1), out _, checkTtl: true))
                        throw new Exception("Legacy cache with implausible future timestamp was accepted.");
                }
                finally
                {
                    try { File.Delete(futureLegacyFile); } catch { }
                }

                // 4. Corrupt headers must be rejected without large allocation or partial success.
                string corruptFile = Path.Combine(Path.GetTempPath(), "qp_test_corrupt_cache_" + Guid.NewGuid().ToString("N") + ".epl");
                try
                {
                    byte[] corrupt = new byte[25];
                    corrupt[0] = (byte)'Q'; corrupt[1] = (byte)'P'; corrupt[2] = (byte)'E'; corrupt[3] = (byte)'P';
                    corrupt[4] = 1;
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(corrupt.AsSpan(6, 8), DateTime.UtcNow.Ticks);
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(14, 4), int.MaxValue);
                    await File.WriteAllBytesAsync(corruptFile, corrupt);
                    if (QuicPunch.EndpointCache.TryRead(corruptFile, TimeSpan.FromHours(1), out _, checkTtl: true))
                        throw new Exception("Cache with impossible count was accepted.");

                    byte[] truncated = bytes[..Math.Min(bytes.Length, 20)];
                    await File.WriteAllBytesAsync(corruptFile, truncated);
                    if (QuicPunch.EndpointCache.TryRead(corruptFile, TimeSpan.FromHours(1), out _, checkTtl: true))
                        throw new Exception("Truncated binary cache was accepted.");

                    byte[] future = (byte[])bytes.Clone();
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(future.AsSpan(6, 8), DateTime.UtcNow.AddHours(1).Ticks);
                    await File.WriteAllBytesAsync(corruptFile, future);
                    if (QuicPunch.EndpointCache.TryRead(corruptFile, TimeSpan.FromHours(1), out _, checkTtl: true))
                        throw new Exception("Cache with implausible future timestamp was accepted.");
                }
                finally
                {
                    try { File.Delete(corruptFile); } catch { }
                }

                Console.WriteLine("PASSED");
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }

        public static async Task RunSingleFlightTestAsync()
        {
            Console.WriteLine("==================================================");
            Console.WriteLine("   SINGLE-FLIGHT PEER+PROTOCOL VERIFICATION TEST  ");
            Console.WriteLine("==================================================");
            await TestSingleFlightConcurrentInitQuicConnection();
            await TestSingleFlightFailureCompletesFollowers();
            await TestActiveSessionReuse();
            Console.WriteLine("==================================================");
            Console.WriteLine("   SINGLE-FLIGHT TEST PASSED SUCCESSFULLY!        ");
            Console.WriteLine("==================================================");
        }

        private static async Task TestTorTokenFixedOffsetEncodingAndDecoding()
        {
            Console.Write("[TEST] Tor token fixed-offset raw encoding & zero-allocation roundtrip... ");

            byte[] certHash = new byte[32];
            Random.Shared.NextBytes(certHash);

            const string onion = "h6mwth5qlqfulm2kyo4nhid6zx423kit33urpnq7m5iakj4mthtinkid.onion";
            const int port = 49484;

            var torPeer = new PeerInfo
            {
                NetworkType = QuicPunch.QuicPunch.NetworkType.Tor,
                OnionAddress = onion,
                PortArray = [(ushort)port]
            };
            torPeer.SetCertificateHash(certHash);

            string token = Utilities.EncodeEndpointToken(torPeer);
            byte[] rawBytes = System.Buffers.Text.Base64Url.DecodeFromChars(token);

            if (rawBytes.Length != Utilities.TorTokenBinaryLength)
                throw new Exception($"Expected Tor token binary length {Utilities.TorTokenBinaryLength}, got {rawBytes.Length}");

            if (rawBytes[0] != 0x7e) throw new Exception("Missing Tor v2 layout.");
            byte[] legacy = (byte[])rawBytes.Clone();
            legacy[0] = new ConnectionFlags { IsTor = true }.RawValue;
            try
            {
                using var unexpected = Utilities.DecodeEndpointToken(System.Buffers.Text.Base64Url.EncodeToString(legacy));
                throw new Exception("Accepted a v1 Tor token.");
            }
            catch (InvalidDataException) { }

            // Offset 36..37: Port Little-Endian
            ushort encodedPort = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(rawBytes.AsSpan(36, 2));
            if (encodedPort != port)
                throw new Exception($"Expected port {port}, got {encodedPort}");

            // Offset 38..69: CertHash
            if (!CryptographicOperations.FixedTimeEquals(rawBytes.AsSpan(38, 32), certHash))
                throw new Exception("Encoded certificate hash does not match original");

            // Decode roundtrip
            var decoded = Utilities.DecodeEndpointToken(token);
            if (decoded.NetworkType != QuicPunch.QuicPunch.NetworkType.Tor)
                throw new Exception("Decoded NetworkType is not Tor");
            if (!string.Equals(decoded.OnionAddress, onion, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"Decoded onion address mismatch: expected {onion}, got {decoded.OnionAddress}");
            if (decoded.PortArray.Length != 1 || decoded.PortArray[0] != port)
                throw new Exception($"Decoded port mismatch: expected {port}, got {string.Join(", ", decoded.PortArray)}");
            if (!decoded.TryGetCertificateHash(out var decodedHash) || !CryptographicOperations.FixedTimeEquals(decodedHash, certHash))
                throw new Exception("Decoded certificate hash mismatch");

            Console.WriteLine("PASSED");
            await Task.CompletedTask;
        }

        private static async Task TestTokenMlDsaSignatureVerification()
        {
            Console.Write("[TEST] Compact token generation, Nostr ECDSA signing & verification roundtrip... ");
            string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_token_ecdsa_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                await qp.StartAsync();

                // 1. WAN compact token
                string wanToken = qp.GetWanToken();
                using var decodedWan = Utilities.DecodeEndpointToken(wanToken);

                // Token size grows with the advertised address and port list. Check compactness
                // with a deterministic single-address peer instead of the host's interfaces.
                using var compactPeer = new PeerInfo()
                {
                    Addresses = [IPAddress.Parse("192.0.2.1")],
                    PortArray = [443],
                    NetworkType = QuicPunch.QuicPunch.NetworkType.Static
                };
                compactPeer.SetCertificateHash(qp.CurrentPeer.CertHash);
                if (Utilities.EncodeEndpointToken(compactPeer).Length > 100)
                    throw new Exception("A single-address WAN token unexpectedly contains extra data.");

                byte[] wanCertPubKey = qp.CertManager.ExportPublicDevice();
                byte[] wanSignature = Utilities.SignToken(wanToken, qp.CertManager);
                if (wanSignature.Length != PqIdentity.SignatureBytes)
                    throw new Exception($"Expected ML-DSA-65 signature, got {wanSignature.Length}");

                if (!Utilities.TryVerifyTokenCertificate(wanToken, wanCertPubKey, wanSignature, out var verifiedWanHash) || verifiedWanHash == null)
                    throw new Exception("WAN token signature verification failed with valid peer public key and signature.");

                if (!CryptographicOperations.FixedTimeEquals(verifiedWanHash, decodedWan.CertHash))
                    throw new Exception("Verified WAN cert hash mismatch.");

                // 1b. Tamper check: modifying any token byte MUST fail verification
                byte[] tamperedWanSig = (byte[])wanSignature.Clone();
                tamperedWanSig[0] ^= 0xFF;
                if (Utilities.TryVerifyTokenCertificate(wanToken, wanCertPubKey, tamperedWanSig, out _))
                    throw new Exception("Tampered signature unexpectedly passed verification!");

                // 2. Tor compact token with valid signature
                qp.TorCurrentPeer.OnionAddress = "vww6ybal4bd7szmgncyruucpgfkqahzddi37ktceo3ah7ngmcopnpyyd.onion";
                qp.TorCurrentPeer.PortArray = [9050];
                qp.TorCurrentPeer.NetworkType = QuicPunch.QuicPunch.NetworkType.Tor;

                string? torToken = qp.GetTorToken();
                if (string.IsNullOrEmpty(torToken))
                    throw new Exception("Tor token generation failed.");

                using var decodedTor = Utilities.DecodeEndpointToken(torToken);
                byte[] torCertPubKey = qp.TorCertManager.ExportPublicDevice();
                byte[] torSignature = Utilities.SignToken(torToken, qp.TorCertManager);

                if (!Utilities.TryVerifyTokenCertificate(torToken, torCertPubKey, torSignature, out var verifiedTorHash) || verifiedTorHash == null)
                    throw new Exception("Tor token signature verification failed with valid peer public key.");

                // Verify Tor and WAN certificates are distinct for privacy & security
                if (CryptographicOperations.FixedTimeEquals(qp.CurrentPeer.CertHash, qp.TorCurrentPeer.CertHash))
                    throw new Exception("WAN and Tor must have distinct cryptographic certificates.");

                // 2b. Tamper check for Tor
                byte[] tamperedTorSig = (byte[])torSignature.Clone();
                tamperedTorSig[1] ^= 0xFF;
                if (Utilities.TryVerifyTokenCertificate(torToken, torCertPubKey, tamperedTorSig, out _))
                    throw new Exception("Tampered Tor signature unexpectedly passed verification!");

                // 3. Dynamic port & multi-IP WAN token
                var multiIpPeer = new PeerInfo()
                {
                    Addresses = new[] { IPAddress.Parse("1.2.3.4"), IPAddress.Parse("5.6.7.8") },
                    PortArray = Enumerable.Range(40000, 40050 - 40000 + 1).Select(p => (ushort)p).ToArray(),
                    NetworkType = QuicPunch.QuicPunch.NetworkType.DynamicPortAndAddress
                };
                multiIpPeer.SetCertificateHash(qp.CurrentPeer.CertHash);
                string multiToken = Utilities.EncodeEndpointToken(multiIpPeer);
                using var decodedMulti = Utilities.DecodeEndpointToken(multiToken);
                if (decodedMulti.PortArray.Length == 0 || decodedMulti.PortArray[0] != 40000 || decodedMulti.PortArray[^1] != 40050 || decodedMulti.Addresses.Length < 2)
                    throw new Exception("Dynamic port/multi-IP token did not preserve attributes.");

                byte[] multiSig = Utilities.SignToken(multiToken, qp.CertManager);
                if (!Utilities.TryVerifyTokenCertificate(multiToken, wanCertPubKey, multiSig, out _))
                    throw new Exception("Dynamic port token signature verification failed.");

                // 4. Prefix handling with compact tokens
                using var decodedPrefixed1 = Utilities.DecodeEndpointToken("qp://" + wanToken);
                if (!CryptographicOperations.FixedTimeEquals(decodedPrefixed1.CertHash, decodedWan.CertHash))
                    throw new Exception("Prefixed qp:// token failed to decode correctly.");

                using var decodedPrefixed2 = Utilities.DecodeEndpointToken("QPHP://" + wanToken);
                if (!CryptographicOperations.FixedTimeEquals(decodedPrefixed2.CertHash, decodedWan.CertHash))
                    throw new Exception("Prefixed QPHP:// token failed to decode correctly.");

                // 5. PeerStore persistence and decoding from token
                string peerDbPath = Path.Combine(tempDir, "test_peers.db");
                using (var peerStore = new PeerStore(peerDbPath))
                {
                    bool added = peerStore.AddOrUpdate(wanToken, autoConnect: true, save: true);
                    if (!added)
                        throw new Exception("Failed to add signed token to PeerStore.");

                    if (!peerStore.TryGet(decodedWan.CertHash, out var savedPeer) || savedPeer == null)
                        throw new Exception("PeerStore failed to retrieve peer by CertHash from signed token.");

                    if (!savedPeer.PortArray.SequenceEqual(decodedWan.PortArray))
                        throw new Exception("PeerStore saved peer port mismatch.");
                }

                await qp.StopAsync();
                Console.WriteLine("PASSED");
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static async Task TestTokenCachingAndStability()
        {
            Console.Write("Running TestTokenCachingAndStability... ");
            string tempDir = Path.Combine(Path.GetTempPath(), "qp_tok_stab_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                using var qp = Isolate(new QuicPunch.QuicPunchBuilder()
                    .WithAppDataPath(tempDir)
                    .Build());

                qp.CurrentPeer.Addresses = new[] { IPAddress.Parse("203.0.113.10") };
                qp.CurrentPeer.PortArray = [30001];

                string firstToken = qp.GetWanToken();
                for (int i = 0; i < 10; i++)
                {
                    string pollToken = qp.GetWanToken();
                    if (pollToken != firstToken)
                        throw new Exception($"GetWanToken() returned unstable/jittering token on poll {i + 1}.");
                }

                // Invalidate and change port -> new stable token
                qp.CurrentPeer.PortArray = [40002];
                qp.InvalidateTokenCache();

                string secondToken = qp.GetWanToken();
                if (secondToken == firstToken)
                    throw new Exception("Token did not update after invalidating cache and changing port.");

                for (int i = 0; i < 5; i++)
                {
                    string pollToken = qp.GetWanToken();
                    if (pollToken != secondToken)
                        throw new Exception($"GetWanToken() after update returned unstable token on poll {i + 1}.");
                }

                Console.WriteLine("PASSED");
                await Task.CompletedTask;
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static async Task TestDummyQuicConnectionTransportLeaveOpen()
        {
            Console.Write("[TEST] DummyQuicConnectionTransport leaveProviderOpen preserves provider lifecycle... ");

            var mockProvider = new MockLaneProvider();
            var connDefault = new DummyQuicConnectionTransport(mockProvider, QuicConnectionRole.Client, leaveProviderOpen: true);
            await connDefault.DisposeAsync();

            if (mockProvider.IsDisposed)
                throw new Exception("Provider should not be disposed when leaveProviderOpen is true.");

            var connClosing = new DummyQuicConnectionTransport(mockProvider, QuicConnectionRole.Client, leaveProviderOpen: false);
            await connClosing.DisposeAsync();

            if (!mockProvider.IsDisposed)
                throw new Exception("Provider should be disposed when leaveProviderOpen is false.");

            Console.WriteLine("PASSED");
        }

        private sealed class MockLaneProvider : IDummyQuicLaneProvider
        {
            public bool IsDisposed { get; private set; }

            public ValueTask<IDummyQuicLane> OpenOutboundLaneAsync(DummyQuicOpenLaneRequest request, CancellationToken cancellationToken = default) =>
                throw new NotImplementedException();

            public ValueTask<DummyQuicInboundLane> AcceptInboundLaneAsync(Guid connectionId, CancellationToken cancellationToken = default) =>
                throw new NotImplementedException();

            public ValueTask DisposeAsync()
            {
                IsDisposed = true;
                return ValueTask.CompletedTask;
            }
        }

        private static async Task TestRandomIdentityNamesAndCertificateSanitization()
        {
            Console.Write("[TEST] Random identity generation and certificate sanitization (Tor/WAN isolation)... ");
            string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_id_sanitization_" + Guid.NewGuid().ToString("N"));
            try
            {
                using var cts = new CancellationTokenSource();
                var qp = new QuicPunch.QuicPunch(cts, null, null, 0, appDataPath: tempDir) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

                string wanName = qp.CurrentPeer.Name ?? "";
                string torName = qp.TorCurrentPeer.Name ?? "";

                if (string.IsNullOrWhiteSpace(wanName) || string.IsNullOrWhiteSpace(torName))
                    throw new Exception("WAN or Tor peer name is empty.");

                if (wanName == torName)
                    throw new Exception($"WAN name ({wanName}) and Tor name ({torName}) should not be identical.");

                // Validate that neither name leaks the actual OS user or machine name
                string osUserName = Environment.UserName;
                string osMachineName = Environment.MachineName;

                if (wanName.Contains(osUserName, StringComparison.OrdinalIgnoreCase) ||
                    wanName.Contains(osMachineName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception($"WAN name '{wanName}' leaked OS credentials ({osUserName}, {osMachineName}).");
                }

                if (torName.Contains(osUserName, StringComparison.OrdinalIgnoreCase) ||
                    torName.Contains(osMachineName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception($"Tor name '{torName}' leaked OS credentials ({osUserName}, {osMachineName}).");
                }

                // Check certificate CN and SAN
                var wanCert = qp.CertManager.PeerCertificate;
                var torCert = qp.TorCertManager.PeerCertificate;

                string? wanCn = wanCert.GetNameInfo(X509NameType.SimpleName, false);
                string? torCn = torCert.GetNameInfo(X509NameType.SimpleName, false);

                if (string.IsNullOrWhiteSpace(wanCn) || string.IsNullOrWhiteSpace(torCn))
                    throw new Exception("Certificate CN is empty.");

                if (wanCn == torCn)
                    throw new Exception("WAN certificate CN and Tor certificate CN should be distinct.");

                if (wanCn.Contains(osMachineName, StringComparison.OrdinalIgnoreCase) ||
                    torCn.Contains(osMachineName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("Certificate CN leaked OS MachineName.");
                }

                // Test persistence: create a new instance with the same directory and ensure names remain stable
                var qp2 = new QuicPunch.QuicPunch(cts, null, null, 0, appDataPath: tempDir) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                if (qp2.CurrentPeer.Name != wanName)
                    throw new Exception($"WAN name did not persist across reloads: expected '{wanName}', got '{qp2.CurrentPeer.Name}'.");
                if (qp2.TorCurrentPeer.Name != torName)
                    throw new Exception($"Tor name did not persist across reloads: expected '{torName}', got '{qp2.TorCurrentPeer.Name}'.");

                Console.WriteLine("PASSED");
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
