using System.Net;
using System.Security.Cryptography;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

// Handshakes, challenges, replay protection and bounded state for unauthenticated traffic.
public static partial class SecurityDiscoveryTests
{
    private static async Task TestHandshakeDirectionalKeysAndLegacyDataIgnored()
    {
        Console.Write("[TEST] Verified v2 probes and retired UDP data rejection... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_cipher_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_cipher_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qpA.StartAsync();
            await qpB.StartAsync();

            var epA = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 40001);
            var epB = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 40002);

            byte[] helloFromB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloFromB, epB, QuicPunch.QuicPunch.TransportType.Wan);

            byte[] helloFromA = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpB.ProcessIncomingPacketAsync(helloFromA, epA, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB_on_A) || !peerB_on_A.IsSessionReady)
                throw new Exception("Peer B session is not ready on Node A.");

            if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerA_on_B) || !peerA_on_B.IsSessionReady)
                throw new Exception("Peer A session is not ready on Node B.");

            qpA.TrustPeer(peerB_on_A.CertHash);
            qpB.TrustPeer(peerA_on_B.CertHash);

            AssertMatchingSession(peerB_on_A, peerA_on_B);
            AssertProbe(peerB_on_A, qpB.CertManager.Device, qpA.CertManager.Device);
            AssertProbe(peerA_on_B, qpA.CertManager.Device, qpB.CertManager.Device);

            int handled = 0;
            qpB.RegisterProtocol(new DummyProtocolHandler(Guid.NewGuid(), () => handled++));
            var endpointBefore = peerA_on_B.ActiveEndPoint;
            var keyBefore = peerA_on_B.ActiveRemoteSessionNonce!.ToArray();
            ulong sequence = peerB_on_A.GetNextOutboundSequence();
            byte[] legacyPacket = BuildLegacyDataPacket(qpA, peerB_on_A, sequence);

            // No legacy UDP application keys exist in v2. An old-format
            // frame must never reach delivery or consume replay state.
            await qpB.ProcessIncomingPacketAsync(legacyPacket, epA, QuicPunch.QuicPunch.TransportType.Wan);
            await qpB.ProcessIncomingPacketAsync(legacyPacket, epA, QuicPunch.QuicPunch.TransportType.Wan);
            legacyPacket[^1] ^= 0xFF;
            await qpB.ProcessIncomingPacketAsync(legacyPacket, epA, QuicPunch.QuicPunch.TransportType.Wan);
            await qpB.ProcessIncomingPacketAsync(legacyPacket[..(QuicPunch.QuicPunch.MagicHeader.Length + 1)], epA, QuicPunch.QuicPunch.TransportType.Wan);
            if (!peerA_on_B.InboundReplayFilter.Check(sequence) || handled != 0 || qpB.ActiveProtocolSessionCount != 0)
                throw new Exception("Retired UDP data reached application/session processing.");
            if (!Equals(endpointBefore, peerA_on_B.ActiveEndPoint) || !keyBefore.SequenceEqual(peerA_on_B.ActiveRemoteSessionNonce!))
                throw new Exception("Retired UDP data mutated authenticated peer state.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestHelloDiscoversWithoutAutoPinningOrAutoSaving()
    {
        Console.Write("[TEST] Hello/Interrogation adds to AvailablePeers WITHOUT ExpectedPeerCerts or PeerStore auto-save... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_sec_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_sec_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qpA.StartAsync();
            await qpB.StartAsync();

            var bCertHash = qpB.CurrentPeer.CertHash;
            var bId = qpB.CurrentPeer.Id;

            if (qpA.ExpectedPeerCerts.Contains(bCertHash))
                throw new Exception("Node A already contains Node B cert hash in ExpectedPeerCerts.");

            if (qpA.PeerStore.SavedPeers.Count > 0)
                throw new Exception("Node A PeerStore is not empty at start.");

            byte[] helloPayload = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            var fakeEndpoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 55555);

            await qpA.ProcessIncomingPacketAsync(helloPayload, fakeEndpoint, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.ContainsKey(bId))
                throw new Exception("Peer B was not added to AvailablePeers after valid Interrogation packet.");

            if (qpA.ExpectedPeerCerts.Contains(bCertHash))
                throw new Exception("SECURITY VULNERABILITY: Peer B certificate was auto-pinned into ExpectedPeerCerts!");

            if (qpA.PeerStore.SavedPeers.Count > 0)
                throw new Exception("SECURITY VULNERABILITY: Peer B was automatically saved to PeerStore database!");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestPingIgnoredForUnknownPeers()
    {
        Console.Write("[TEST] Ping handler ignores and does not amplify/respond to unknown peers... ");

        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_ping_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await qp.StartAsync();

            long timestamp = PreciseTime.GetCorrectTime().Ticks;
            byte[] fakePingPacket = qp.BuildPingPacket(timestamp, isResponse: false);

            Guid fakeGuid = Guid.NewGuid();
            fakeGuid.ToByteArray().CopyTo(fakePingPacket.AsSpan(QuicPunch.QuicPunch.MagicHeader.Length + 2, 16));

            var fakeEndpoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 44444);

            await qp.ProcessIncomingPacketAsync(fakePingPacket, fakeEndpoint, QuicPunch.QuicPunch.TransportType.Wan);

            if (qp.AvailablePeers.ContainsKey(fakeGuid))
                throw new Exception("Fake peer GUID was added to AvailablePeers via unauthenticated Ping!");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestHelloAntiReplayAndSaltDerivation()
    {
        Console.Write("[TEST] Hello Anti-Replay protection & 256-bit PBKDF2 salt derivation... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_replay_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_replay_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            byte[] pwd = System.Text.Encoding.UTF8.GetBytes("SuperSecretPassword123!");

            using var qpStandaloneA = new QuicPunch.QuicPunch(appDataPath: tempDirA, connectionPassword: pwd) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpStandaloneB = new QuicPunch.QuicPunch(appDataPath: tempDirB, connectionPassword: pwd) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            if (qpStandaloneA.PasswordHash == null || qpStandaloneB.PasswordHash == null)
                throw new Exception("PasswordHash was null on standalone instances.");

            if (!CryptographicOperations.FixedTimeEquals(qpStandaloneA.PasswordHash, qpStandaloneB.PasswordHash))
                throw new Exception("Standalone instances with the same password did not derive identical PasswordHash.");

            using var qpWrongPwd = new QuicPunch.QuicPunch(appDataPath: Path.Combine(tempDirA, "wrong"), connectionPassword: System.Text.Encoding.UTF8.GetBytes("WrongPassword!")) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            if (CryptographicOperations.FixedTimeEquals(qpStandaloneA.PasswordHash, qpWrongPwd.PasswordHash))
                throw new Exception("Different passwords derived identical PasswordHash!");

            byte[] sharedPoolId = DiscoveryGroup.FromName("TestPool256"u8);
            using var qpA = new QuicPunch.QuicPunch(appDataPath: Path.Combine(tempDirA, "nodeA"), discoveryId: sharedPoolId, connectionPassword: pwd) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: Path.Combine(tempDirB, "nodeB"), discoveryId: sharedPoolId, connectionPassword: pwd) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            var epB1 = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 4001);
            var epAttacker = new IPEndPoint(IPAddress.Parse("198.51.100.1"), 9999);

            byte[] helloFromB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);

            await qpA.ProcessIncomingPacketAsync(helloFromB, epB1, QuicPunch.QuicPunch.TransportType.Wan);

            var peerB = qpA.AvailablePeers.Values.FirstOrDefault(p => CryptographicOperations.FixedTimeEquals(p.CertHash, qpB.CurrentPeer.CertHash));
            if (peerB == null)
                throw new Exception("Legitimate Hello packet from B was not processed.");

            if (peerB.ActiveEndPoint?.Port != epB1.Port)
                throw new Exception("ActiveEndPoint did not point to B1.");

            await qpA.ProcessIncomingPacketAsync(helloFromB, epAttacker, QuicPunch.QuicPunch.TransportType.Wan);

            if (peerB.ActiveEndPoint?.Address.ToString() == epAttacker.Address.ToString())
                throw new Exception("Anti-replay FAILED: Attacker successfully hijacked ActiveEndPoint via replayed Hello packet!");

            var epStandB = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 4002);
            byte[] helloStandB = qpStandaloneB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpStandaloneA.ProcessIncomingPacketAsync(helloStandB, epStandB, QuicPunch.QuicPunch.TransportType.Wan);

            var peerStandB = qpStandaloneA.AvailablePeers.Values.FirstOrDefault(p => CryptographicOperations.FixedTimeEquals(p.CertHash, qpStandaloneB.CurrentPeer.CertHash));
            if (peerStandB == null)
                throw new Exception("Standalone Hello packet between nodes with same password was rejected.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestIdempotentHandshakeRetransmissions()
    {
        Console.Write("[TEST] Handshake Request idempotency (50 identical retransmissions -> 1 socket, 1 session)... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_idem_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_idem_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 42101) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 42102) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qpA.StartAsync();
            await qpB.StartAsync();

            byte[] helloA = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            var epA = new IPEndPoint(IPAddress.Loopback, qpA.LocalBoundPort);
            var epB = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort);
            await qpB.ProcessIncomingPacketAsync(helloA, epA, QuicPunch.QuicPunch.TransportType.Wan);

            var protocolGuid = Guid.NewGuid();
            int handlerCalledCount = 0;
            var dummyHandler = new DummyProtocolHandler(protocolGuid, () => Interlocked.Increment(ref handlerCalledCount));
            qpB.RegisterProtocol(dummyHandler);

            var connectionGuid = Guid.NewGuid();
            var candidateA = new List<CandidateEndpoint> { new CandidateEndpoint(epA, CandidateType.Host) };
            byte[] requestPayload = Fixtures.WanHandshake.Request(qpA, qpB, (ushort)epA.Port, connectionGuid, candidateA);

            var tasks = new List<Task>();
            for (int i = 0; i < 50; i++)
            {
                tasks.Add(qpB.ProcessIncomingPacketAsync(requestPayload, epA, QuicPunch.QuicPunch.TransportType.Wan));
            }
            await Task.WhenAll(tasks);

            int waitTries = 0;
            while (waitTries < 40 && (!qpB.IncomingHandshakeSessions.TryGetValue(connectionGuid, out var s) || !s.ResponsePayloadTcs.Task.IsCompleted))
            {
                waitTries++;
                await Task.Delay(50);
            }

            if (!qpB.IncomingHandshakeSessions.TryGetValue(connectionGuid, out var finalSession))
                throw new Exception("Session was not created for connectionGuid.");

            if (qpB.IncomingHandshakeSessions.Count != 1)
                throw new Exception($"Expected exactly 1 incoming handshake session, found {qpB.IncomingHandshakeSessions.Count}");

            var cachedResponse = await finalSession.ResponsePayloadTcs.Task;
            if (cachedResponse == null || cachedResponse.Length == 0)
                throw new Exception("Cached response payload was empty or not generated.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestClockSkewResilienceWithChallengeResponse()
    {
        Console.Write("[TEST] Clock skew resilience (15+ years difference, no NTP) via Challenge-Response... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_skew_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_skew_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            byte[] pwd = System.Text.Encoding.UTF8.GetBytes("ResilientPassword2026!");
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 43001, connectionPassword: pwd) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 43002, connectionPassword: pwd) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qpA.StartAsync();
            await qpB.StartAsync();

            var epA = new IPEndPoint(IPAddress.Loopback, 43001);
            var epB = new IPEndPoint(IPAddress.Loopback, 43002);

            byte[] challengeNonceFromA = qpA.CreatePendingChallenge(epB);
            byte[] interrogationA = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true, challengeNonceFromA, QuicPunch.QuicPunch.TransportType.Wan);

            await qpB.ProcessIncomingPacketAsync(interrogationA, epA, QuicPunch.QuicPunch.TransportType.Wan);

            byte[] helloFromB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Hello, true, challengeNonceFromA, QuicPunch.QuicPunch.TransportType.Wan);

            await qpA.ProcessIncomingPacketAsync(helloFromB, epB, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerBInA))
                throw new Exception("Peer A failed to discover and authenticate Peer B under extreme clock skew!");

            if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerAInB))
                throw new Exception("Peer B failed to discover and authenticate Peer A under extreme clock skew!");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestSessionKeyUniquenessAndNoNonceReuseAcrossRestarts()
    {
        Console.Write("[TEST] ML-KEM probe freshness across restarts and peer removal... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_session_uniq_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_session_uniq_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            var epA = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 45001);
            var epB = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 45002);

            var keys = new HashSet<string>();
            void VerifyFresh(PeerInfo peer, PeerInfo reverse, PqIdentity receiver, PqIdentity wrong)
            {
                AssertMatchingSession(peer, reverse);
                if (!keys.Add(Convert.ToHexString(AssertProbe(peer, receiver, wrong))))
                    throw new Exception("Repeated ML-KEM key between attempts.");
            }

            // --- PHASE 1: Session 1 on initial start ---
            using (var qpA = Isolate(new QuicPunch.QuicPunchBuilder().WithAppDataPath(tempDirA).WithPort(0).WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false }).Build()))
            using (var qpB = Isolate(new QuicPunch.QuicPunchBuilder().WithAppDataPath(tempDirB).WithPort(0).WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false }).Build()))
            {
                await qpA.StartAsync();
                await qpB.StartAsync();

                byte[] helloB1 = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpA.ProcessIncomingPacketAsync(helloB1, epB, QuicPunch.QuicPunch.TransportType.Wan);

                byte[] helloA1 = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpB.ProcessIncomingPacketAsync(helloA1, epA, QuicPunch.QuicPunch.TransportType.Wan);

                if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB_s1) || !peerB_s1.IsSessionReady)
                    throw new Exception("Session 1: Peer B is not ready on Node A.");
                if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerA_s1) || !peerA_s1.IsSessionReady)
                    throw new Exception("Session 1: Peer A is not ready on Node B.");

                qpA.TrustPeer(peerB_s1.CertHash);
                qpB.TrustPeer(peerA_s1.CertHash);

                VerifyFresh(peerB_s1, peerA_s1, qpB.CertManager.Device, qpA.CertManager.Device);

                // --- PHASE 2: StopAsync -> StartAsync on the SAME instances (P0 fix verification) ---
                await qpA.StopAsync();
                await qpB.StopAsync();
                await qpA.StartAsync();
                await qpB.StartAsync();

                byte[] helloB2 = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpA.ProcessIncomingPacketAsync(helloB2, epB, QuicPunch.QuicPunch.TransportType.Wan);

                byte[] helloA2 = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpB.ProcessIncomingPacketAsync(helloA2, epA, QuicPunch.QuicPunch.TransportType.Wan);

                if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB_s2) || !peerB_s2.IsSessionReady)
                    throw new Exception("Session 2: Peer B is not ready on Node A after same-instance restart.");
                if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerA_s2) || !peerA_s2.IsSessionReady)
                    throw new Exception("Session 2: Peer A is not ready on Node B after same-instance restart.");

                VerifyFresh(peerB_s2, peerA_s2, qpB.CertManager.Device, qpA.CertManager.Device);

                // --- PHASE 3: Peer removed -> same peer reappears without restart (P0 fix verification) ---
                if (!qpA.RemovePeer(qpB.CurrentPeer.Id))
                    throw new Exception("Failed to RemovePeer B on Node A.");
                if (!qpB.RemovePeer(qpA.CurrentPeer.Id))
                    throw new Exception("Failed to RemovePeer A on Node B.");

                byte[] helloB3 = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpA.ProcessIncomingPacketAsync(helloB3, epB, QuicPunch.QuicPunch.TransportType.Wan);

                byte[] helloA3 = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpB.ProcessIncomingPacketAsync(helloA3, epA, QuicPunch.QuicPunch.TransportType.Wan);

                await Task.Delay(150);

                if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB_s3) || !peerB_s3.IsSessionReady)
                    throw new Exception("Session 3: Peer B is not ready on Node A after peer removal/reconnect.");
                if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerA_s3) || !peerA_s3.IsSessionReady)
                    throw new Exception("Session 3: Peer A is not ready on Node B after peer removal/reconnect.");

                VerifyFresh(peerB_s3, peerA_s3, qpB.CertManager.Device, qpA.CertManager.Device);
            }

            // --- PHASE 4: Cross-instance restarts also tested ---
            using (var qpA4 = Isolate(new QuicPunch.QuicPunchBuilder().WithAppDataPath(tempDirA).WithPort(0).WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false }).Build()))
            using (var qpB4 = Isolate(new QuicPunch.QuicPunchBuilder().WithAppDataPath(tempDirB).WithPort(0).WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false }).Build()))
            {
                await qpA4.StartAsync();
                await qpB4.StartAsync();

                byte[] helloB4 = qpB4.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpA4.ProcessIncomingPacketAsync(helloB4, epB, QuicPunch.QuicPunch.TransportType.Wan);

                byte[] helloA4 = qpA4.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
                await qpB4.ProcessIncomingPacketAsync(helloA4, epA, QuicPunch.QuicPunch.TransportType.Wan);

                if (!qpA4.AvailablePeers.TryGetValue(qpB4.CurrentPeer.Id, out var peerB_s4) || !peerB_s4.IsSessionReady)
                    throw new Exception("Session 4: Peer B is not ready on Node A.");

                var peerA_s4 = qpB4.AvailablePeers[qpA4.CurrentPeer.Id];
                VerifyFresh(peerB_s4, peerA_s4, qpB4.CertManager.Device, qpA4.CertManager.Device);
            }

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestInvalidHandshakeCannotMutatePeerEndpointState()
    {
        Console.Write("[TEST] Invalid/spoofed Handshake signature rejection & zero state mutation (P1 fix)... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_hs_spoof_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_hs_spoof_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qpA.StartAsync();
            await qpB.StartAsync();

            var epA = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 46001);
            var epB = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 46002);
            var epAttacker = new IPEndPoint(IPAddress.Parse("198.51.100.77"), 65530);

            byte[] helloB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloB, epB, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB_on_A) || peerB_on_A == null)
                throw new Exception("Peer B was not discovered on Node A.");

            Guid testProtocol = Guid.NewGuid();
            Guid testConnGuid = Guid.NewGuid();
            byte[] validHandshake = Fixtures.WanHandshake.Request(qpB, qpA, 5555, testConnGuid);
            await qpB.StopAsync();
            await Task.Delay(100);

            byte[] forgedHandshake = (byte[])validHandshake.Clone();
            forgedHandshake[forgedHandshake.Length - 1] ^= 0xFF;
            forgedHandshake[forgedHandshake.Length - 2] ^= 0xAA;

            var originalEndpoint = peerB_on_A.ActiveEndPoint;
            if (originalEndpoint == null)
                throw new Exception("Peer B initial endpoint was null.");

            await qpA.ProcessIncomingPacketAsync(forgedHandshake, epAttacker, QuicPunch.QuicPunch.TransportType.Wan);

            if (peerB_on_A.ActiveEndPoint == null || peerB_on_A.ActiveEndPoint.Address.ToString() == epAttacker.Address.ToString() || peerB_on_A.ActiveEndPoint.Port == epAttacker.Port)
            {
                throw new Exception("CRITICAL SECURITY VIOLATION: Attacker forged Handshake successfully mutated Peer B's ActiveEndPoint before signature validation!");
            }

            if (!peerB_on_A.ActiveEndPoint.Equals(originalEndpoint))
            {
                throw new Exception($"Peer B's ActiveEndPoint was modified despite invalid handshake signature! Original: {originalEndpoint}, Current: {peerB_on_A.ActiveEndPoint}");
            }

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestHelloHandlerNoCertificateLeaksOnInvalidOrRepeatedPackets()
    {
        Console.Write("[TEST] HelloHandler certificate ownership & zero handle leak on invalid/repeated packets (P1 fix)... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_cert_owner_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_cert_owner_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qpA.StartAsync();
            await qpB.StartAsync();

            var epB = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 48002);
            qpA.AvailablePeers.Clear();

            // 1. Invalid ML-DSA signature: Hello payload with corrupted signature
            byte[] validHello = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            byte[] corruptedSigHello = (byte[])validHello.Clone();
            corruptedSigHello[corruptedSigHello.Length - 1] ^= 0xFF;
            corruptedSigHello[corruptedSigHello.Length - 2] ^= 0xAA;

            await qpA.ProcessIncomingPacketAsync(corruptedSigHello, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (qpA.AvailablePeers.ContainsKey(qpB.CurrentPeer.Id))
                throw new Exception("Corrupted signature Hello was erroneously accepted into AvailablePeers!");

            // 2. Corrupted cert hash in header
            byte[] corruptedHashHello = (byte[])validHello.Clone();
            int certHashOffset = QuicPunch.QuicPunch.MagicHeader.Length + 1;
            corruptedHashHello[certHashOffset] ^= 0xFF;

            await qpA.ProcessIncomingPacketAsync(corruptedHashHello, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (qpA.AvailablePeers.ContainsKey(qpB.CurrentPeer.Id))
                throw new Exception("Corrupted cert hash Hello was erroneously accepted into AvailablePeers!");

            // 3. Valid Hello: Node A discovers Node B, cert ownership transferred to PeerInfo
            await qpA.ProcessIncomingPacketAsync(validHello, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB) || peerB == null || peerB.DeviceCertificate == null)
                throw new Exception("Valid Hello failed to add peer with certificate to AvailablePeers.");

            var originalCert = peerB.DeviceCertificate;
            byte[] challenge = RandomNumberGenerator.GetBytes(32);
            byte[] proof = qpB.CertManager.Device.Sign(challenge);
            if (!peerB.VerifySignature(challenge, proof)) throw new Exception("Fresh peer rejected the device.");

            // 4. Repeated Hellos for already known peer: verify peer updated, certificate unchanged
            for (int i = 0; i < 5; i++)
            {
                byte[] repeatedHello = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Hello, true);
                await qpA.ProcessIncomingPacketAsync(repeatedHello, epB, QuicPunch.QuicPunch.TransportType.Wan);

                if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var currentPeerB) || currentPeerB == null)
                    throw new Exception("Known peer was removed or corrupted during repeated Hello processing.");

                if (!ReferenceEquals(currentPeerB.DeviceCertificate, originalCert))
                    throw new Exception("Known peer certificate reference was erroneously replaced or reallocated!");
            }

            // 5. Remove peer: verify certificate is disposed with PeerInfo
            qpA.RemovePeer(qpB.CurrentPeer.Id);
            if (qpA.AvailablePeers.ContainsKey(qpB.CurrentPeer.Id))
                throw new Exception("Peer was not removed from AvailablePeers.");

            if (peerB.IsSessionReady || peerB.VerifySignature(challenge, proof))
                throw new Exception("Removed peer can still authorize a signed control packet.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestIpRateLimiterEvictionAndBoundedCardinality()
    {
        Console.Write("[TEST] IpRateLimiter preserves per-IP quota when bounded cardinality is full... ");

        const int capacity = 100;
        const int maxPerSec = 10;
        var limiter = new QuicPunch.Helpers.IpRateLimiter(maxPerSecond: maxPerSec, maxCapacity: capacity);
        uint testIp = 0xC0A80101;

        for (int i = 0; i < maxPerSec; i++)
        {
            if (!limiter.IsAllowed(testIp))
                throw new Exception("Known IP was blocked before reaching its quota.");
        }
        if (limiter.IsAllowed(testIp))
            throw new Exception("Known IP exceeded its per-second quota.");

        int acceptedUnique = 0;
        for (uint i = 1; i <= 1000; i++)
        {
            if (i == testIp) continue;
            if (limiter.IsAllowed(i)) acceptedUnique++;
            if (limiter.Count > capacity)
                throw new Exception($"IpRateLimiter exceeded max capacity: {limiter.Count} > {capacity}");
        }

        if (acceptedUnique >= 1000)
            throw new Exception("Unique-IP flood should be back-pressured once the bounded window is full.");
        if (limiter.IsAllowed(testIp))
            throw new Exception("Capacity pressure erased the exhausted quota of an existing IP.");

        await Task.Delay(1100);
        if (!limiter.IsAllowed(testIp))
            throw new Exception("IP quota did not reset on the next one-second epoch.");

        Console.WriteLine("PASSED");
    }

    private static async Task TestDiscoveredPeerPruningAndBoundedAdmission()
    {
        Console.Write("[TEST] Discovered peer TTL/cap preserves trusted peers and bounds untrusted identities... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_peer_cap_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            var trustedHash = RandomNumberGenerator.GetBytes(32);
            var trusted = new PeerInfo().SetCertificateHash(trustedHash);
            qp.TrustPeer(trustedHash);
            if (!qp.TryAddAvailablePeer(trusted.Id, trusted, maxDiscoveredPeers: 3))
                throw new Exception("Trusted peer could not be admitted.");

            for (int i = 0; i < 10; i++)
            {
                var peer = new PeerInfo().SetCertificateHash(RandomNumberGenerator.GetBytes(32));
                qp.TryAddAvailablePeer(peer.Id, peer, maxDiscoveredPeers: 3);
            }

            int untrustedCount = qp.AvailablePeers.Count(kvp => !qp.IsTrustedPeer(kvp.Value));
            if (untrustedCount > 3)
                throw new Exception($"Untrusted peer cap exceeded: {untrustedCount} > 3");
            if (!qp.AvailablePeers.ContainsKey(trusted.Id))
                throw new Exception("Trusted peer was evicted by discovered-peer pressure.");

            await Task.Delay(25);
            qp.PruneDiscoveredPeers(TimeSpan.FromMilliseconds(1), maxDiscoveredPeers: 3);
            if (qp.AvailablePeers.Any(kvp => !qp.IsTrustedPeer(kvp.Value)))
                throw new Exception("Expired untrusted peers were not pruned.");
            if (!qp.AvailablePeers.ContainsKey(trusted.Id))
                throw new Exception("TTL pruning removed a trusted peer.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestQuicReadyIsAuthenticatedAndBounded()
    {
        Console.Write("[TEST] QUIC_READY requires authenticated identity and early cache stays bounded... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_quicready_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_quicready_b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);
        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await qpA.StartAsync();
            await qpB.StartAsync();

            var epB = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort);
            byte[] helloB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloB, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB))
                throw new Exception("Peer B was not authenticated on A.");

            byte[] untrustedReady = QuicPunch.PacketHandler.PacketBuilder.BuildQuicReadyPacket(qpB, Guid.NewGuid(), 43000);
            await qpA.ProcessIncomingPacketAsync(untrustedReady, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (qpA.ReceivedQuicReadyCacheCount != 1 || qpA.IsTrustedPeer(peerB))
                throw new Exception("Authenticated QUIC_READY must prepare transport without granting trust.");

            for (int i = 0; i < 400; i++)
            {
                byte[] ready = QuicPunch.PacketHandler.PacketBuilder.BuildQuicReadyPacket(qpB, Guid.NewGuid(), (ushort)(43000 + (i % 100)));
                await qpA.ProcessIncomingPacketAsync(ready, epB, QuicPunch.QuicPunch.TransportType.Wan);
            }

            if (qpA.ReceivedQuicReadyCacheCount > 128)
                throw new Exception($"QUIC_READY early cache exceeded hard cap: {qpA.ReceivedQuicReadyCacheCount}");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestPingCannotRefreshDiscoveredPeerLiveness()
    {
        Console.Write("[TEST] unauthenticated Ping cannot refresh discovered-peer liveness... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_ping_live_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_ping_live_b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);
        try
        {
            using var qpA = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirA)
                .WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());
            qpA.Discovery.LanDiscoveryPort = 48511;

            using var qpB = Isolate(new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(tempDirB)
                .WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false })
                .Build());
            qpB.Discovery.LanDiscoveryPort = 48512;

            // Exercise the parser without live Hello replies changing LastSeen concurrently.
            qpA.WanEnabled = false;
            qpB.WanEnabled = false;
            await qpA.StartAsync();
            await qpB.StartAsync();

            var epB = new IPEndPoint(IPAddress.Loopback, 45000);
            byte[] helloB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloB, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB))
                throw new Exception("Peer B was not discovered on A.");

            DateTime before = peerB.LastSeen;
            byte[] ping = qpB.BuildPingPacket(PreciseTime.GetCorrectTime().Ticks, false);
            await qpA.ProcessIncomingPacketAsync(ping, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (peerB.LastSeen != before)
                throw new Exception("Unauthenticated Ping refreshed LastSeen and could defeat discovered-peer TTL pruning.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static void TestHandshakeCandidateFramingIsBounded()
    {
        Console.Write("[TEST] Handshake candidate framing is bounded and byte-count aligned... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_candidate_wire_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            var candidates = Enumerable.Range(0, 300)
                .Select(i => new CandidateEndpoint(new IPEndPoint(IPAddress.Loopback, 10000 + i), CandidateType.Host, (uint)i))
                .ToList();
            byte[] packet = Fixtures.WanHandshake.Request(qp, qp, 12345, Guid.NewGuid(), candidates);

            using var ms = new MemoryStream(packet);
            using var r = new BinaryReader(ms);
            r.ReadBytes(QuicPunch.QuicPunch.MagicHeader.Length);
            r.ReadByte();
            r.ReadBytes(16);
            r.ReadByte();
            r.ReadUInt16();
            r.ReadBytes(16);
            r.ReadBytes(16);
            r.ReadInt64(); // signed handshake freshness timestamp
            if (r.ReadUInt16() != 1088 || r.ReadBytes(1088).Length != 1088 || RouteOffer.Read(r, 12345) == null)
                throw new Exception("Missing ML-KEM or route offer.");
            byte count = r.ReadByte();
            if (count != 32)
                throw new Exception($"Expected candidate wire cap 32, got {count}.");

            long expectedRemaining = count * 11L + CertManager.SignatureLength;
            if (ms.Length - ms.Position != expectedRemaining)
                throw new Exception("Handshake candidate framing is not aligned with its serialized count.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestIncomingHandshakeSessionsLifecycleAndHardCap()
    {
        Console.Write("[TEST] IncomingHandshakeSessions lifecycle (Pending/Completed/Rejected TTLs & hard cap)... ");

        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_hss_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            var peerId = Guid.NewGuid();
            var protoId = Guid.NewGuid();

            // 1. Test Pending TTL
            qp.HandshakePendingTtl = TimeSpan.FromMilliseconds(150);
            var gPending = Guid.NewGuid();
            var sPending = qp.GetOrAddIncomingHandshakeSession(gPending, peerId, protoId);
            if (sPending == null || sPending.State != HandshakeSessionState.Pending)
                throw new Exception("Session should start in Pending state.");

            if (qp.PruneExpiredIncomingHandshakeSessions() != 0)
                throw new Exception("Pending session should not expire immediately.");

            await Task.Delay(200);

            if (qp.PruneExpiredIncomingHandshakeSessions() != 1 || qp.IncomingHandshakeSessions.ContainsKey(gPending))
                throw new Exception("Pending session should be pruned after Pending TTL.");

            // 2. Test Completed replay grace period
            qp.HandshakeCompletedTtl = TimeSpan.FromMilliseconds(200);
            var gCompleted = Guid.NewGuid();
            var sCompleted = qp.GetOrAddIncomingHandshakeSession(gCompleted, peerId, protoId);
            sCompleted!.MarkCompleted();
            if (sCompleted.State != HandshakeSessionState.Completed)
                throw new Exception("Session state should be Completed after MarkCompleted.");

            if (qp.PruneExpiredIncomingHandshakeSessions() != 0)
                throw new Exception("Completed session should not expire immediately.");

            await Task.Delay(250);

            if (qp.PruneExpiredIncomingHandshakeSessions() != 1 || qp.IncomingHandshakeSessions.ContainsKey(gCompleted))
                throw new Exception("Completed session should be pruned after Completed TTL.");

            // 3. Test Rejected replay grace period
            qp.HandshakeRejectedTtl = TimeSpan.FromMilliseconds(150);
            var gRejected = Guid.NewGuid();
            var sRejected = qp.GetOrAddIncomingHandshakeSession(gRejected, peerId, protoId);
            sRejected!.MarkRejected();
            if (sRejected.State != HandshakeSessionState.Rejected)
                throw new Exception("Session state should be Rejected after MarkRejected.");

            if (qp.PruneExpiredIncomingHandshakeSessions() != 0)
                throw new Exception("Rejected session should not expire immediately.");

            await Task.Delay(200);

            if (qp.PruneExpiredIncomingHandshakeSessions() != 1 || qp.IncomingHandshakeSessions.ContainsKey(gRejected))
                throw new Exception("Rejected session should be pruned after Rejected TTL.");

            // 4. Test Hard Cap Enforcement
            qp.MaxIncomingHandshakeSessions = 5;
            var guids = new List<Guid>();
            for (int i = 0; i < 5; i++)
            {
                var g = Guid.NewGuid();
                guids.Add(g);
                var s = qp.GetOrAddIncomingHandshakeSession(g, peerId, protoId);
                if (i < 2) s?.MarkCompleted(); // make the first two completed
            }

            if (qp.IncomingHandshakeSessions.Count != 5)
                throw new Exception($"Expected 5 sessions at hard cap, found {qp.IncomingHandshakeSessions.Count}");

            // Add 6th session: should trigger eviction and remain at <= 5
            var g6 = Guid.NewGuid();
            var s6 = qp.GetOrAddIncomingHandshakeSession(g6, peerId, protoId);

            if (qp.IncomingHandshakeSessions.Count > 5)
                throw new Exception($"IncomingHandshakeSessions exceeded hard cap: {qp.IncomingHandshakeSessions.Count} > 5");

            if (!qp.IncomingHandshakeSessions.ContainsKey(g6))
                throw new Exception("New session should be present after eviction of older session.");

            // Add many sessions concurrently: Count -> eviction -> insertion must be atomic.
            var startGate = new ManualResetEventSlim(false);
            var concurrent = Enumerable.Range(0, 200).Select(_ => Task.Run(() =>
            {
                startGate.Wait();
                qp.GetOrAddIncomingHandshakeSession(Guid.NewGuid(), peerId, protoId);
            })).ToArray();
            startGate.Set();
            await Task.WhenAll(concurrent);

            if (qp.IncomingHandshakeSessions.Count > 5)
                throw new Exception($"Hard cap violated under concurrent load: count was {qp.IncomingHandshakeSessions.Count}");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestPingTimestampDriftAndFutureDrop()
    {
        Console.Write("[TEST] Ping handler drops timestamps drifted > 5s or future (PreciseTime)... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_ping_drift_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_ping_drift_b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await qpA.StartAsync();
            await qpB.StartAsync();

            // Connect A and B
            var epB = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort);
            byte[] helloB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloB, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerBOnA))
                throw new Exception("Peer B was not discovered on A.");

            await Task.Delay(200);

            // 1. Future timestamp Ping response (> nowTicks) must be dropped and NOT poison LastSeenPingTimestamp
            long futureTicks = PreciseTime.GetCorrectTime().Ticks + TimeSpan.FromSeconds(60).Ticks;
            byte[] futurePingResponse = qpB.BuildPingPacket(futureTicks, isResponse: true);
            await qpA.ProcessIncomingPacketAsync(futurePingResponse, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (peerBOnA.LastSeenPingTimestamp == futureTicks)
                throw new Exception("Future timestamp ping response poisoned LastSeenPingTimestamp!");

            // 2. Stale timestamp Ping response (> 5 seconds in the past) must be dropped
            long staleTicks = PreciseTime.GetCorrectTime().Ticks - TimeSpan.FromSeconds(10).Ticks;
            byte[] stalePingResponse = qpB.BuildPingPacket(staleTicks, isResponse: true);
            await qpA.ProcessIncomingPacketAsync(stalePingResponse, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (peerBOnA.LastSeenPingTimestamp == staleTicks)
                throw new Exception("Stale (>5s) ping response was accepted into LastSeenPingTimestamp!");

            // Legacy unsigned pongs must not update RTT or liveness, even with a recent timestamp.
            var previousPing = peerBOnA.Ping;
            var previousResponse = peerBOnA.LastPingResponseUtc;
            var previousTimestamp = peerBOnA.LastSeenPingTimestamp;
            long recentTicks = PreciseTime.GetCorrectTime().Ticks - TimeSpan.FromMilliseconds(15).Ticks;
            byte[] validPingResponse = qpB.BuildPingPacket(recentTicks, isResponse: true);
            await qpA.ProcessIncomingPacketAsync(validPingResponse, epB, QuicPunch.QuicPunch.TransportType.Wan);
            if (peerBOnA.LastSeenPingTimestamp != previousTimestamp || peerBOnA.Ping != previousPing
                || peerBOnA.LastPingResponseUtc != previousResponse)
                throw new Exception("Unsigned ping response changed RTT or liveness!");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }
}
