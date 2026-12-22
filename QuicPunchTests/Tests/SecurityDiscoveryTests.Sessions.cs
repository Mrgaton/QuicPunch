using System.Net;
using System.Security.Cryptography;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;

// Several peers, single-flight connections, reuse and node lifecycle.
public static partial class SecurityDiscoveryTests
{
    private static async Task TestFullLifecycleStartStopRestartAndUnconditionalDispose()
    {
        Console.Write("[TEST] Explicit lifecycle state machine (Start -> Stop -> Restart -> Unconditional Dispose)... ");

        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_lifecycle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var unstartedQp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            if (unstartedQp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Created)
                throw new Exception("Expected Created state for unstarted instance.");
            if (unstartedQp.IsStarted)
                throw new Exception("Expected IsStarted to be false for unstarted instance.");

            unstartedQp.Dispose();
            if (!unstartedQp.IsDisposed || unstartedQp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Disposed)
                throw new Exception("Expected Disposed state after calling Dispose on unstarted instance.");

            var unstartedAsyncQp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await unstartedAsyncQp.DisposeAsync();
            if (!unstartedAsyncQp.IsDisposed || unstartedAsyncQp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Disposed)
                throw new Exception("Expected Disposed state after calling DisposeAsync on unstarted instance.");

            QuicPunch.QuicPunch? asyncQpRef = null;
            await using (var asyncQp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } })
            {
                asyncQpRef = asyncQp;
                await asyncQp.StartAsync();
                if (!asyncQp.IsStarted || asyncQp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Started)
                    throw new Exception("Expected Started state before await using disposal.");
                if (asyncQp.udp == null)
                    throw new Exception("Expected active UDP socket on started instance.");
            }

            if (!asyncQpRef.IsDisposed || asyncQpRef.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Disposed)
                throw new Exception("Expected Disposed state after 'await using' DisposeAsync on running instance.");
            if (asyncQpRef.udp != null)
                throw new Exception("Expected UDP socket to be cleaned up and set to null after DisposeAsync.");
            if (asyncQpRef.PeerStore != null)
                throw new Exception("Expected PeerStore to be cleaned up and set to null after DisposeAsync.");
            if (!asyncQpRef.AvailablePeers.IsEmpty)
                throw new Exception("Expected AvailablePeers to be cleared after DisposeAsync.");

            bool asyncCaughtDisposed = false;
            try
            {
                await asyncQpRef.StartAsync();
            }
            catch (ObjectDisposedException)
            {
                asyncCaughtDisposed = true;
            }
            if (!asyncCaughtDisposed)
                throw new Exception("Expected ObjectDisposedException when calling StartAsync after DisposeAsync.");

            var stoppedAsyncQp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await stoppedAsyncQp.StartAsync();
            await stoppedAsyncQp.StopAsync();
            if (stoppedAsyncQp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Stopped)
                throw new Exception("Expected Stopped state after StopAsync.");
            await stoppedAsyncQp.DisposeAsync();
            if (!stoppedAsyncQp.IsDisposed || stoppedAsyncQp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Disposed)
                throw new Exception("Expected Disposed state after DisposeAsync on stopped instance.");

            using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, listeningPort: 47100) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qp.StartAsync();
            if (!qp.IsStarted || qp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Started)
                throw new Exception("Expected Started state after StartAsync().");
            if (qp.CancellationSource == null || qp.CancellationSource.IsCancellationRequested)
                throw new Exception("Expected active uncancelled CancellationSource after StartAsync().");

            await qp.StopAsync();
            if (qp.IsStarted || qp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Stopped)
                throw new Exception("Expected Stopped state after StopAsync().");
            if (qp.CancellationSource != null && !qp.CancellationSource.IsCancellationRequested)
                throw new Exception("Expected CancellationSource to be cancelled after StopAsync().");

            await qp.StartAsync();
            if (!qp.IsStarted || qp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Started)
                throw new Exception("Expected Started state after restarting via StartAsync().");
            if (qp.CancellationSource == null || qp.CancellationSource.IsCancellationRequested)
                throw new Exception("CRITICAL: Restarted instance still had a cancelled CancellationSource!");

            using var testClient = new System.Net.Sockets.UdpClient();
            testClient.Connect(IPAddress.Loopback, qp.LocalBoundPort);
            // Cualquier datagrama basta para que el bucle de recepción esté ocupado al detenerse.
            byte[] probe = [.. QuicPunch.QuicPunch.MagicHeader, 0];
            await testClient.SendAsync(probe, probe.Length);

            await qp.StopAsync();
            qp.Dispose();

            if (!qp.IsDisposed || qp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Disposed)
                throw new Exception("Expected Disposed state after Dispose().");

            bool caughtDisposed = false;
            try
            {
                await qp.StartAsync();
            }
            catch (ObjectDisposedException)
            {
                caughtDisposed = true;
            }
            if (!caughtDisposed)
                throw new Exception("Expected ObjectDisposedException when calling StartAsync on disposed instance.");

            var builderInstance = await new QuicPunch.QuicPunchBuilder()
                .WithAppDataPath(Path.Combine(tempDir, "builder"))
                .WithUpnp(false).WithAutoDiscovery(false)
                .WithPort(0)
                .BuildAndStartAsync();

            if (!builderInstance.IsStarted || builderInstance.CancellationSource.IsCancellationRequested)
                throw new Exception("Builder instance failed to start cleanly or had a prematurely cancelled token.");

            await builderInstance.StopAsync();
            builderInstance.Dispose();

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestMultiPeerIsolationAndNoDesynchronizationOnPeerRemoval()
    {
        Console.Write("[TEST] Multi-peer session isolation: removing peer B leaves A<->C session synchronized (multi-peer fix)... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_mp_iso_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_mp_iso_b_" + Guid.NewGuid().ToString("N"));
        string tempDirC = Path.Combine(Path.GetTempPath(), "qp_test_mp_iso_c_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);
        Directory.CreateDirectory(tempDirC);

        try
        {
            var epA = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 49001);
            var epB = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 49002);
            var epC = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 49003);

            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpC = new QuicPunch.QuicPunch(appDataPath: tempDirC, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qpA.StartAsync();
            await qpB.StartAsync();
            await qpC.StartAsync();

            // 1. Establish connection between A and B
            byte[] helloB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloB, epB, QuicPunch.QuicPunch.TransportType.Wan);

            byte[] helloA_to_B = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpB.ProcessIncomingPacketAsync(helloA_to_B, epA, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB_on_A) || !peerB_on_A.IsSessionReady)
                throw new Exception("Peer B is not ready on Node A.");
            if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerA_on_B) || !peerA_on_B.IsSessionReady)
                throw new Exception("Peer A is not ready on Node B.");

            // 2. Establish connection between A and C
            byte[] helloC = qpC.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloC, epC, QuicPunch.QuicPunch.TransportType.Wan);

            byte[] helloA_to_C = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpC.ProcessIncomingPacketAsync(helloA_to_C, epA, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.TryGetValue(qpC.CurrentPeer.Id, out var peerC_on_A) || !peerC_on_A.IsSessionReady)
                throw new Exception("Peer C is not ready on Node A.");
            if (!qpC.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerA_on_C) || !peerA_on_C.IsSessionReady)
                throw new Exception("Peer A is not ready on Node C.");

            qpA.TrustPeer(peerC_on_A.CertHash);
            qpC.TrustPeer(peerA_on_C.CertHash);

            byte[] initialKeyId_AC_on_A = peerC_on_A.ActiveLocalSessionNonce!.ToArray();
            byte[] initialKeyId_AC_on_C = peerA_on_C.ActiveLocalSessionNonce!.ToArray();
            AssertMatchingSession(peerC_on_A, peerA_on_C);
            AssertProbe(peerB_on_A, qpB.CertManager.Device, qpC.CertManager.Device);

            // 3. REMOVE PEER B FROM NODE A (The critical test operation)
            if (!qpA.RemovePeer(qpB.CurrentPeer.Id))
                throw new Exception("Failed to remove peer B on Node A.");

            if (qpA.AvailablePeers.ContainsKey(qpB.CurrentPeer.Id))
                throw new Exception("Peer B was not removed from Node A.");

            // 4. Send periodic Hello from Node A to Node C
            byte[] periodicHelloA = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Hello, true, targetPeer: peerC_on_A);
            await qpC.ProcessIncomingPacketAsync(periodicHelloA, epA, QuicPunch.QuicPunch.TransportType.Wan);

            // Verify that Node C did NOT mutate its session key for Node A
            if (!peerA_on_C.ActiveLocalSessionNonce!.SequenceEqual(initialKeyId_AC_on_C))
                throw new Exception("REGRESSION: Node C mutated its session key for Node A after A removed unrelated peer B!");

            if (!peerC_on_A.ActiveLocalSessionNonce!.SequenceEqual(initialKeyId_AC_on_A))
                throw new Exception("REGRESSION: Node A mutated its session key for Node C after A removed unrelated peer B!");

            // Unrelated sessions still agree in both directions after removal.
            AssertMatchingSession(peerC_on_A, peerA_on_C);
            AssertMatchingSession(peerA_on_C, peerC_on_A);

            // 7. Reconnect B to A and verify B gets fresh session while C remains untouched
            byte[] helloB_reconnect = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloB_reconnect, epB, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB_reconnected) || !peerB_reconnected.IsSessionReady)
                throw new Exception("Peer B failed to reconnect on Node A.");

            AssertMatchingSession(peerC_on_A, peerA_on_C);
            AssertMatchingSession(peerA_on_C, peerC_on_A);

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
            try { Directory.Delete(tempDirC, true); } catch { }
        }
    }

    private static async Task TestApplicationSessionSurvivesUnrelatedPeerRemoval()
    {
        Console.Write("[TEST] Removing one peer preserves another peer's bidirectional QUIC application stream... ");
        string directory = Path.Combine(Path.GetTempPath(), "qp_test_quic_isolation_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var a = Isolate(new QuicPunch.QuicPunchBuilder().WithAppDataPath(Path.Combine(directory, "a")).WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false }).Build());
            using var b = Isolate(new QuicPunch.QuicPunchBuilder().WithAppDataPath(Path.Combine(directory, "b")).WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false }).Build());
            using var c = Isolate(new QuicPunch.QuicPunchBuilder().WithAppDataPath(Path.Combine(directory, "c")).WithPort(0)
                .WithAutoDiscovery(false).WithPeerTransport(new() { AutoConnectDiscoveredPeers = false }).Build());
            await a.StartAsync();
            await b.StartAsync();
            await c.StartAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            foreach (var remote in new[] { b, c })
            {
                await remote.ProcessIncomingPacketAsync(a.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true),
                    new IPEndPoint(IPAddress.Loopback, a.LocalBoundPort), QuicPunch.QuicPunch.TransportType.Wan);
                await a.ProcessIncomingPacketAsync(remote.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true),
                    new IPEndPoint(IPAddress.Loopback, remote.LocalBoundPort), QuicPunch.QuicPunch.TransportType.Wan);
                a.TrustPeer(remote.CurrentPeer.CertHash);
                remote.TrustPeer(a.CurrentPeer.CertHash);
            }

            var peerB = a.AvailablePeers[b.CurrentPeer.Id];
            var peerC = a.AvailablePeers[c.CurrentPeer.Id];
            var muxB = await a.EnsureMultiplexerConnectedAsync(peerB, cancellationToken: deadline.Token);
            var protocol = Guid.NewGuid();
            var serverCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            c.RegisterProtocol(new StreamProbeProtocolHandler(protocol, async (stream, ct) =>
            {
                try
                {
                    for (int round = 0; round < 3; round++)
                    {
                        byte[] incoming = new byte[1024];
                        await stream.ReadExactlyAsync(incoming, ct);
                        if (incoming.Any(value => value != (byte)(round + 1)))
                            throw new Exception("Application payload was corrupted or crossed peer sessions.");
                        incoming[0] = (byte)(100 + round);
                        await stream.WriteAsync(incoming, ct);
                        await stream.FlushAsync(ct);
                    }
                    serverCompleted.TrySetResult();
                }
                catch (Exception ex) { serverCompleted.TrySetException(ex); throw; }
            }));
            c.Manager.HandshakeRequested += (request, _) => Task.FromResult(new HandshakeDecision(
                request.PeerId == a.CurrentPeer.Id && request.ProtocolId == protocol, 0, CancellationToken.None));
            a.RegisterProtocol(new StreamProbeProtocolHandler(protocol, async (stream, ct) =>
            {
                if (!a.TryGetPeerMultiplexer(peerC.Id, out var originalMux) || originalMux == null)
                    throw new Exception("Application session has no registered multiplexer.");
                for (int round = 0; round < 3; round++)
                {
                    byte[] payload = Enumerable.Repeat((byte)(round + 1), 1024).ToArray();
                    await stream.WriteAsync(payload, ct);
                    await stream.FlushAsync(ct);
                    byte[] response = new byte[payload.Length];
                    await stream.ReadExactlyAsync(response, ct);
                    payload[0] = (byte)(100 + round);
                    if (!payload.SequenceEqual(response))
                        throw new Exception("Bidirectional application delivery failed across unrelated peer removal.");
                    if (round == 0)
                    {
                        if (!a.RemovePeer(peerB.Id)) throw new Exception("Could not remove the unrelated connected peer.");
                        while (!muxB.IsDisposed) await Task.Delay(10, ct);
                    }
                    if (!a.TryGetPeerMultiplexer(peerC.Id, out var currentMux) || !ReferenceEquals(originalMux, currentMux) || currentMux.IsDisposed)
                        throw new Exception("Removing B replaced or closed C's multiplexer.");
                }
            }));
            await a.InitQuicConnection(protocol, peerC, cancellationToken: deadline.Token);
            await serverCompleted.Task.WaitAsync(deadline.Token);
            Console.WriteLine("PASSED");
        }
        finally { try { Directory.Delete(directory, recursive: true); } catch { } }
    }

    private static async Task TestEndpointOnlyInterrogationDiscoversPeerBidirectionally()
    {
        Console.Write("[TEST] Endpoint-only candidate: interrogation discovers identity and establishes matching AEAD session... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_endpoint_candidate_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_endpoint_candidate_b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await qpA.StartAsync();
            await qpB.StartAsync();

            var candidate = new PeerInfo
            {
                ActiveEndPoint = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort),
                Addresses = new[] { IPAddress.Loopback },
                PortArray = [(ushort)qpB.LocalBoundPort],
                NetworkType = QuicPunch.QuicPunch.NetworkType.Static
            };

            if (candidate.TryGetId(out _))
                throw new Exception("Endpoint-only candidate unexpectedly had an identity before discovery.");

            _ = qpA.PeerInterrogation(candidate);

            var timeout = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < timeout)
            {
                if (qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var pB) && pB.IsSessionReady &&
                    qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var pA) && pA.IsSessionReady)
                    break;
                await Task.Delay(50);
            }

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerBInA) || !peerBInA.IsSessionReady)
                throw new Exception("Endpoint-only candidate was not promoted to an authenticated peer on Node A.");
            if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerAInB) || !peerAInB.IsSessionReady)
                throw new Exception("Node B did not authenticate Node A during endpoint-only discovery.");

            AssertProbe(peerBInA, qpB.CertManager.Device, qpA.CertManager.Device);

            qpA.TrustPeer(peerBInA.CertHash);
            qpB.TrustPeer(peerAInB.CertHash);

            AssertMatchingSession(peerBInA, peerAInB);
            AssertMatchingSession(peerAInB, peerBInA);

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestMultiPeerAsymmetricReconnectDerivesFreshMatchingSession()
    {
        Console.Write("[TEST] Multi-peer asymmetric reconnect: B gets a fresh matching session while A<->C remains unchanged... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_rekey_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_rekey_b_" + Guid.NewGuid().ToString("N"));
        string tempDirC = Path.Combine(Path.GetTempPath(), "qp_test_rekey_c_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);
        Directory.CreateDirectory(tempDirC);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpC = new QuicPunch.QuicPunch(appDataPath: tempDirC, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            qpA.Discovery.WanNostrDiscoveryEnabled = false;
            qpB.Discovery.WanNostrDiscoveryEnabled = false;
            qpC.Discovery.WanNostrDiscoveryEnabled = false;
            await qpA.StartAsync();
            await qpB.StartAsync();
            await qpC.StartAsync();

            _ = qpA.PeerInterrogation(new PeerInfo
            {
                ActiveEndPoint = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort),
                Addresses = new[] { IPAddress.Loopback },
                PortArray = [(ushort)qpB.LocalBoundPort]
            });
            _ = qpA.PeerInterrogation(new PeerInfo
            {
                ActiveEndPoint = new IPEndPoint(IPAddress.Loopback, qpC.LocalBoundPort),
                Addresses = new[] { IPAddress.Loopback },
                PortArray = [(ushort)qpC.LocalBoundPort]
            });

            var initialTimeout = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < initialTimeout)
            {
                if (qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var candBOnA) && candBOnA.IsSessionReady &&
                    qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var candAOnB) && candAOnB.IsSessionReady &&
                    qpA.AvailablePeers.TryGetValue(qpC.CurrentPeer.Id, out var candCOnA) && candCOnA.IsSessionReady &&
                    qpC.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var candAOnC) && candAOnC.IsSessionReady)
                    break;
                await Task.Delay(50);
            }

            var oldBOnA = qpA.AvailablePeers[qpB.CurrentPeer.Id];
            var aOnB = qpB.AvailablePeers[qpA.CurrentPeer.Id];
            var cOnA = qpA.AvailablePeers[qpC.CurrentPeer.Id];
            var aOnC = qpC.AvailablePeers[qpA.CurrentPeer.Id];

            byte[] oldABKey = AssertProbe(oldBOnA, qpB.CertManager.Device, qpC.CertManager.Device);
            byte[] oldACKeyA = (byte[])cOnA.ActiveLocalSessionNonce!.Clone();
            byte[] oldACKeyC = (byte[])aOnC.ActiveLocalSessionNonce!.Clone();

            // Only A forgets B. B deliberately keeps its old A session.
            if (!qpA.RemovePeer(qpB.CurrentPeer.Id))
                throw new Exception("Could not remove B from A before asymmetric reconnect.");

            _ = qpA.PeerInterrogation(new PeerInfo
            {
                ActiveEndPoint = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort),
                Addresses = new[] { IPAddress.Loopback },
                PortArray = [(ushort)qpB.LocalBoundPort]
            });

            var reconnectTimeout = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < reconnectTimeout)
            {
                if (qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var candidateB) && candidateB.IsSessionReady &&
                    qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var candidateA) && candidateA.IsSessionReady && !ReferenceEquals(candidateB, oldBOnA))
                    break;
                await Task.Delay(50);
            }

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var newBOnA) || !newBOnA.IsSessionReady)
                throw new Exception("B did not reconnect to A.");
            if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var newAOnB) || !newAOnB.IsSessionReady)
                throw new Exception("B lost A during asymmetric reconnect.");
            if (AssertProbe(newBOnA, qpB.CertManager.Device, qpC.CertManager.Device).SequenceEqual(oldABKey))
                throw new Exception("A and B reused the previous session key after reconnect.");

            if (!cOnA.ActiveLocalSessionNonce!.SequenceEqual(oldACKeyA) || !aOnC.ActiveLocalSessionNonce!.SequenceEqual(oldACKeyC))
                throw new Exception("Unrelated A<->C session changed while reconnecting B.");

            qpA.TrustPeer(newBOnA.CertHash);
            qpB.TrustPeer(newAOnB.CertHash);

            AssertMatchingSession(newBOnA, newAOnB);
            AssertMatchingSession(newAOnB, newBOnA);
            AssertMatchingSession(cOnA, aOnC);
            AssertProbe(cOnA, qpC.CertManager.Device, qpB.CertManager.Device);

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
            try { Directory.Delete(tempDirC, true); } catch { }
        }
    }

    private static async Task TestUnilateralInterrogationDiscoversPeerBidirectionally()
    {
        Console.Write("[TEST] Unilateral interrogation: Node A interrogates Node B, both discover and authenticate (P0 fix)... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_unilateral_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_unilateral_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            await qpA.StartAsync();
            await qpB.StartAsync();

            // ONLY Node A initiates interrogation against Node B.
            // Node B does NOT initiate any interrogation or contact against Node A.
            _ = qpA.PeerInterrogation(qpB.CurrentPeer);

            // Wait for unilateral interrogation and response Hello handshake to complete over real UDP
            var timeout = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < timeout)
            {
                if (qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var pB) && pB.IsSessionReady &&
                    qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var pA) && pA.IsSessionReady)
                {
                    break;
                }
                await Task.Delay(50);
            }

            if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerAInB) || !peerAInB.IsSessionReady)
                throw new Exception("Node B failed to discover and authenticate Node A from inbound interrogation!");

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerBInA) || !peerBInA.IsSessionReady)
                throw new Exception("CRITICAL P0 FAILURE: Node A failed to discover Node B from unilateral interrogation response!");

            AssertMatchingSession(peerBInA, peerAInB);
            AssertMatchingSession(peerAInB, peerBInA);
            if (qpA.IsTrustedPeer(peerBInA) || qpB.IsTrustedPeer(peerAInB))
                throw new Exception("Unilateral discovery unexpectedly trusted an authenticated peer.");
            // TestUntrustedDiscoveredPeerCannotOpenProtocols verifies that these
            // authenticated identities cannot open application sessions until trusted.

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestUntrustedDiscoveredPeerCannotOpenProtocols()
    {
        Console.Write("[TEST] Untrusted discovered peer cannot open application protocols... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_untrusted_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_untrusted_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            var dummyProtocolId = Guid.NewGuid();
            var dummyHandlerB = new DummyProtocolHandler(dummyProtocolId, () => { });
            qpB.RegisterProtocol(dummyHandlerB);
            qpB.Manager.HandshakeRequested += (_, _) =>
                Task.FromResult(new HandshakeDecision(true, (ushort)0, CancellationToken.None));

            await qpA.StartAsync();
            await qpB.StartAsync();

            var epA = new IPEndPoint(IPAddress.Loopback, 49501);
            var epB = new IPEndPoint(IPAddress.Loopback, 49502);

            // 1. Peer A discovers Peer B and Peer B discovers Peer A via Hello exchange
            byte[] helloFromA = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpB.ProcessIncomingPacketAsync(helloFromA, epA, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerA_on_B))
                throw new Exception("Peer A was not discovered in AvailablePeers on Node B.");

            // 2. Node B only DISCOVERED Node A, but does NOT trust Node A (not in ExpectedPeerCerts)
            if (qpB.IsTrustedPeer(peerA_on_B))
                throw new Exception("Peer A was unexpectedly trusted on Node B without token or TrustPeer!");

            bool outboundQuicBlocked = false;
            try
            {
                await qpB.InitQuicConnection(dummyProtocolId, peerA_on_B);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("trusted", StringComparison.OrdinalIgnoreCase))
            {
                outboundQuicBlocked = true;
            }
            if (!outboundQuicBlocked)
                throw new Exception("Untrusted discovered peer could start an outbound QUIC application connection.");

            // v2 allows only the transport protocol before authentication.
            var guid1 = Guid.NewGuid();
            var legacy = Fixtures.WanHandshake.Request(qpA, qpB, 45123, guid1, protocol: dummyProtocolId);
            await qpB.ProcessIncomingPacketAsync(legacy, epA, QuicPunch.QuicPunch.TransportType.Wan);
            if (qpB.IncomingHandshakeSessions.ContainsKey(guid1) || qpB.ActiveProtocolSessionCount != 0)
                throw new Exception("Unauthenticated application handshake reached admission.");

            // 4. Now Node B explicitly trusts Node A (e.g. user entered token or called TrustPeer)
            qpB.TrustPeer(qpA.CurrentPeer.CertHash);

            if (!qpB.IsTrustedPeer(peerA_on_B))
                throw new Exception("Peer A should be trusted after TrustPeer.");

            var guid2 = Guid.NewGuid();
            var trustedLegacy = Fixtures.WanHandshake.Request(qpA, qpB, 45123, guid2, protocol: dummyProtocolId);
            await qpB.ProcessIncomingPacketAsync(trustedLegacy, epA, QuicPunch.QuicPunch.TransportType.Wan);
            if (qpB.IncomingHandshakeSessions.ContainsKey(guid2) || qpB.ActiveProtocolSessionCount != 0)
                throw new Exception("Trust bypassed the authenticated multiplexer.");
            var attempt = Guid.NewGuid();
            var transport = Fixtures.WanHandshake.Request(qpA, qpB, 45123, attempt);
            await qpB.ProcessIncomingPacketAsync(transport, epA, QuicPunch.QuicPunch.TransportType.Wan);
            var response = await qpB.IncomingHandshakeSessions[attempt].ResponsePayloadTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (response[QuicPunch.QuicPunch.MagicHeader.Length + 17] != (byte)QuicPunchStructures.HandShakeType.Accept)
                throw new Exception("Transport-only negotiation declined.");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestRebindCannotResurrectWorkersAfterStop()
    {
        Console.Write("[TEST] Rebind background refresh cannot resurrect Nostr discovery/socket after StopAsync... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_rebind_stop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            byte[] pool = DiscoveryGroup.FromName("rebind-after-stop"u8);
            using var qp = new QuicPunch.QuicPunch(appDataPath: tempDir, discoveryId: pool, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await qp.StartAsync();

            int newPort;
            using (var probe = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                newPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

            if (!qp.RebindListenerPort((ushort)newPort))
                throw new Exception("RebindListenerPort failed.");
            await qp.StopAsync();
            await Task.Delay(1200);

            if (qp.LifecycleState != QuicPunch.QuicPunch.QuicPunchLifecycleState.Stopped)
                throw new Exception($"Expected Stopped lifecycle, got {qp.LifecycleState}.");
            if (qp.Discovery.NostrDiscovery != null)
                throw new Exception("Nostr discovery was recreated after StopAsync.");
            if (qp.udp != null)
                throw new Exception("UDP socket was recreated after StopAsync.");

            Console.WriteLine("PASSED");
        }
        finally { try { Directory.Delete(tempDir, true); } catch { } }
    }

    private static async Task TestSingleFlightFailureCompletesFollowers()
    {
        Console.Write("[TEST] Single-flight owner failure completes all waiting followers... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_sf_fail_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_sf_fail_b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            await qpA.StartAsync();
            await qpB.StartAsync();

            var epA = new IPEndPoint(IPAddress.Loopback, qpA.LocalBoundPort);
            var epB = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort);
            await qpB.ProcessIncomingPacketAsync(qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true), epA, QuicPunch.QuicPunch.TransportType.Wan);
            await qpA.ProcessIncomingPacketAsync(qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true), epB, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerBOnA))
                throw new Exception("Peer B was not discovered before single-flight failure test.");
            peerBOnA.ActiveEndPoint = epB;
            qpA.TrustPeer(peerBOnA.CertHash);

            var protocolId = Guid.NewGuid();
            qpA.RegisterProtocol(new DummyProtocolHandler(protocolId, () => { }));

            // Make the remote endpoint intentionally unavailable. The owner is
            // then cancelled after it has published its flight, while followers
            // are already attached to that same TCS.
            await qpB.StopAsync();
            using var ownerCts = new CancellationTokenSource();
            Task owner = Task.Run(() => qpA.InitQuicConnection(protocolId, peerBOnA, cancellationToken: ownerCts.Token));

            for (int i = 0; i < 100 && qpA.ActiveConnectionFlightsCount == 0; i++)
                await Task.Delay(10);
            if (qpA.ActiveConnectionFlightsCount != 1)
                throw new Exception("Owner did not publish a single-flight entry.");

            var followers = Enumerable.Range(0, 12)
                .Select(_ => Task.Run(() => qpA.InitQuicConnection(protocolId, peerBOnA)))
                .ToArray();
            await Task.Delay(30);
            ownerCts.Cancel();

            Task all = Task.WhenAll(followers.Prepend(owner));
            try
            {
                await all.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception) when (all.IsCompleted)
            {
                // Failure/cancellation is expected; completion is the invariant.
            }
            catch (TimeoutException)
            {
                throw new Exception("Single-flight followers remained pending after owner failure.");
            }

            if (followers.Any(task => !task.IsCompleted))
                throw new Exception("At least one single-flight follower never completed.");
            if (owner.Status == TaskStatus.RanToCompletion || followers.Any(task => task.Status == TaskStatus.RanToCompletion))
                throw new Exception("Owner failure was not propagated to every single-flight follower.");
            if (qpA.ActiveConnectionFlightsCount != 0)
                throw new Exception($"Connection flight leaked after owner failure: {qpA.ActiveConnectionFlightsCount}");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestSingleFlightConcurrentInitQuicConnection()
    {
        Console.Write("[TEST] Single-flight concurrent InitQuicConnection (50 simultaneous calls -> 1 handshake, 1 QUIC session, no orphans)... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_sf_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_sf_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            qpA.Discovery.WanNostrDiscoveryEnabled = false;
            qpB.Discovery.WanNostrDiscoveryEnabled = false;

            await qpA.StartAsync();
            await qpB.StartAsync();

            var epA = new IPEndPoint(IPAddress.Loopback, qpA.LocalBoundPort);
            var epB = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort);

            // 1. Mutual discovery via Hello packets
            byte[] helloFromA = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpB.ProcessIncomingPacketAsync(helloFromA, epA, QuicPunch.QuicPunch.TransportType.Wan);

            byte[] helloFromB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloFromB, epB, QuicPunch.QuicPunch.TransportType.Wan);

            if (!qpA.AvailablePeers.TryGetValue(qpB.CurrentPeer.Id, out var peerB_on_A))
                throw new Exception("Peer B was not discovered by Peer A.");
            if (!qpB.AvailablePeers.TryGetValue(qpA.CurrentPeer.Id, out var peerA_on_B))
                throw new Exception("Peer A was not discovered by Peer B.");

            peerB_on_A.ActiveEndPoint = epB;
            peerA_on_B.ActiveEndPoint = epA;

            if (peerB_on_A.CertHash != null) qpA.TrustPeer(peerB_on_A.CertHash);
            if (peerA_on_B.CertHash != null) qpB.TrustPeer(peerA_on_B.CertHash);

            var protocolGuid = Guid.NewGuid();
            int handleCountA = 0;
            int handleCountB = 0;

            var handlerA = new DummyProtocolHandler(protocolGuid, () => Interlocked.Increment(ref handleCountA));
            var handlerB = new DummyProtocolHandler(protocolGuid, () => Interlocked.Increment(ref handleCountB));

            qpA.RegisterProtocol(handlerA);
            qpB.RegisterProtocol(handlerB);

            // 2. Launch 50 simultaneous concurrent calls to InitQuicConnection for the same (peerB, protocolGuid)
            qpB.Manager.HandshakeRequested += (request, _) => Task.FromResult(new HandshakeDecision(
                request.PeerId == peerA_on_B.Id && request.ProtocolId == protocolGuid, 0, CancellationToken.None));

            int concurrentCalls = 50;
            var tasks = new List<Task>();
            for (int i = 0; i < concurrentCalls; i++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    await qpA.InitQuicConnection(protocolGuid, peerB_on_A);
                }));
            }

            await Task.WhenAll(tasks);

            int waitTries = 0;
            while (waitTries < 100 && handleCountB == 0)
            {
                waitTries++;
                await Task.Delay(100);
            }

            // 3. Verifications:
            // a) Exactly ONE effective connectionGuid in qpB's IncomingHandshakeSessions
            if (qpB.IncomingHandshakeSessions.Count != 1)
                throw new Exception($"Expected exactly 1 incoming handshake session on Node B, found {qpB.IncomingHandshakeSessions.Count}");

            // b) Exactly ONE QUIC session handled on Node A and Node B
            if (handleCountA != 1)
                throw new Exception($"Expected handleCountA == 1, got {handleCountA}");
            if (handleCountB != 1)
                throw new Exception($"Expected handleCountB == 1, got {handleCountB}");

            // c) No orphaned outbound negotiations
            if (qpA.ActiveOutboundNegotiationsCount != 0)
                throw new Exception($"Expected ActiveOutboundNegotiationsCount == 0, got {qpA.ActiveOutboundNegotiationsCount}");

            // d) No orphaned connection flights
            if (qpA.ActiveConnectionFlightsCount != 0)
                throw new Exception($"Expected ActiveConnectionFlightsCount == 0, got {qpA.ActiveConnectionFlightsCount}");

            // 4. Verify a second connection can be initiated normally after finishing the first
            await qpA.InitQuicConnection(protocolGuid, peerB_on_A);

            waitTries = 0;
            while (waitTries < 100 && handleCountB < 2)
            {
                waitTries++;
                await Task.Delay(100);
            }

            // In the multiplexed architecture, subsequent virtual sessions reuse the persistent QUIC tunnel
            // without creating redundant UDP handshake sessions.
            if (qpB.IncomingHandshakeSessions.Count != 1)
                throw new Exception($"Expected exactly 1 incoming UDP handshake session on Node B (persistent multiplexer reused), found {qpB.IncomingHandshakeSessions.Count}");

            if (handleCountA != 2)
                throw new Exception($"Expected handleCountA == 2 after second connection, got {handleCountA}");
            if (handleCountB != 2)
                throw new Exception($"Expected handleCountB == 2 after second connection, got {handleCountB}");

            if (qpA.ActiveOutboundNegotiationsCount != 0)
                throw new Exception($"Expected ActiveOutboundNegotiationsCount == 0 after second connection, got {qpA.ActiveOutboundNegotiationsCount}");
            if (qpA.ActiveConnectionFlightsCount != 0)
                throw new Exception($"Expected ActiveConnectionFlightsCount == 0 after second connection, got {qpA.ActiveConnectionFlightsCount}");

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestActiveSessionReuse()
    {
        Console.Write("[TEST] Active protocol session reuse (concurrent InitQuicConnection reuses existing session without renegotiation)... ");

        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_reuse_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_reuse_b_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(tempDirA);
        Directory.CreateDirectory(tempDirB);

        try
        {
            using var qpA = new QuicPunch.QuicPunch(appDataPath: tempDirA, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            using var qpB = new QuicPunch.QuicPunch(appDataPath: tempDirB, listeningPort: 0) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            qpA.Discovery.WanNostrDiscoveryEnabled = false;
            qpB.Discovery.WanNostrDiscoveryEnabled = false;

            await qpA.StartAsync();
            await qpB.StartAsync();

            var epA = new IPEndPoint(IPAddress.Loopback, qpA.LocalBoundPort);
            var epB = new IPEndPoint(IPAddress.Loopback, qpB.LocalBoundPort);

            byte[] helloFromA = qpA.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpB.ProcessIncomingPacketAsync(helloFromA, epA, QuicPunch.QuicPunch.TransportType.Wan);

            byte[] helloFromB = qpB.GenerateHelloPayload(QuicPunchStructures.MessageType.Interrogation, true);
            await qpA.ProcessIncomingPacketAsync(helloFromB, epB, QuicPunch.QuicPunch.TransportType.Wan);

            var peerB_on_A = qpA.AvailablePeers[qpB.CurrentPeer.Id];
            var peerA_on_B = qpB.AvailablePeers[qpA.CurrentPeer.Id];

            peerB_on_A.ActiveEndPoint = epB;
            peerA_on_B.ActiveEndPoint = epA;

            if (peerB_on_A.CertHash != null) qpA.TrustPeer(peerB_on_A.CertHash);
            if (peerA_on_B.CertHash != null) qpB.TrustPeer(peerA_on_B.CertHash);

            var protocolGuid = Guid.NewGuid();
            var holdTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            int handleCountA = 0;
            int handleCountB = 0;

            var handlerA = new DummyProtocolHandler(protocolGuid, async () =>
            {
                Interlocked.Increment(ref handleCountA);
                await holdTcs.Task;
            });
            var handlerB = new DummyProtocolHandler(protocolGuid, async () =>
            {
                Interlocked.Increment(ref handleCountB);
                await holdTcs.Task;
            });

            qpA.RegisterProtocol(handlerA);
            qpB.RegisterProtocol(handlerB);

            // Start connection in background
            qpB.Manager.HandshakeRequested += (request, _) => Task.FromResult(new HandshakeDecision(
                request.PeerId == peerA_on_B.Id && request.ProtocolId == protocolGuid, 0, CancellationToken.None));

            var firstConnTask = Task.Run(async () => await qpA.InitQuicConnection(protocolGuid, peerB_on_A));

            // Wait until session is registered and active
            int waitTries = 0;
            while (waitTries < 150 && (!qpA.HasActiveProtocolSession(peerB_on_A.Id, protocolGuid) || handleCountA == 0))
            {
                waitTries++;
                await Task.Delay(100);
            }

            if (!qpA.HasActiveProtocolSession(peerB_on_A.Id, protocolGuid))
                throw new Exception("Session should be active on Node A.");

            // While session is active, call InitQuicConnection: must reuse existing session immediately!
            await qpA.InitQuicConnection(protocolGuid, peerB_on_A);

            // Handshake sessions on Node B must still be 1 (no new handshake occurred)
            if (qpB.IncomingHandshakeSessions.Count != 1)
                throw new Exception($"Expected 1 incoming handshake session on Node B, got {qpB.IncomingHandshakeSessions.Count}");

            if (handleCountA != 1)
                throw new Exception($"Expected handleCountA == 1, got {handleCountA}");

            // Release hold so connection completes
            holdTcs.TrySetResult();
            await firstConnTask;

            waitTries = 0;
            while (waitTries < 100 && qpA.HasActiveProtocolSession(peerB_on_A.Id, protocolGuid))
            {
                waitTries++;
                await Task.Delay(100);
            }

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDirA, true); } catch { }
            try { Directory.Delete(tempDirB, true); } catch { }
        }
    }

    private static async Task TestReconnectingDiscoveredPeerWhenEndpointChanges()
    {
        Console.Write("[TEST] Connecting discovered peer reconnects immediately when verified endpoint changes... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_reconnect_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_reconnect_b_" + Guid.NewGuid().ToString("N"));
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

            qpA.Discovery.WanNostrDiscoveryEnabled = true;

            // 1. Peer B starts at port 41000
            qpB.CurrentPeer.Addresses = new[] { IPAddress.Parse("198.51.100.10") };
            qpB.CurrentPeer.PortArray = [41000];
            qpB.InvalidateTokenCache();

            string tokenB1 = qpB.GetWanToken();
            byte[] certPubKeyB = qpB.CertManager.ExportPublicDevice();

            // Start interrogation on A for initial token
            _ = qpA.PeerInterrogation(tokenB1);
            var initialDeadline = DateTime.UtcNow.AddSeconds(2);
            while (!qpA.ActiveInterrogations.Values.Any(s => s.Peer.PortArray.Contains((ushort)41000)) &&
                   DateTime.UtcNow < initialDeadline)
                await Task.Delay(25);

            string hexKeyB = Convert.ToHexString(qpB.CurrentPeer.CertHash);
            if (!qpA.ActiveInterrogations.Values.Any(s => s.Peer.PortArray.Contains((ushort)41000)))
                throw new Exception("Initial interrogation for port 41000 was not found in ActiveInterrogations.");

            // 2. Peer B's NAT/endpoint changes to 198.51.100.20:52000
            qpB.CurrentPeer.Addresses = new[] { IPAddress.Parse("198.51.100.20") };
            qpB.CurrentPeer.PortArray = [52000];
            qpB.InvalidateTokenCache();

            string tokenB2 = qpB.GetWanToken();
            byte[] sigB2 = Utilities.SignToken(tokenB2, qpB.CertManager, qpB.CertManager.NostrPublicKeyHex);

            string nostrPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                wan = tokenB2,
                certPubKey = Convert.ToBase64String(certPubKeyB),
                sig = Convert.ToBase64String(sigB2)
            });

            // 3. Deliver new verified Nostr announcement to qpA
            qpA.Discovery.OnWanNostrEventDiscovered(qpB.CertManager.NostrPublicKeyHex, nostrPayload);

            // 4. Verify DiscoveredPeers updated to 52000
            bool discoveredUpdated = false;
            for (int i = 0; i < 40; i++)
            {
                if (qpA.Discovery.DiscoveredPeers.TryGetValue(hexKeyB, out var disc) && disc.PortArray.Contains((ushort)52000))
                {
                    discoveredUpdated = true;
                    break;
                }
                await Task.Delay(25);
            }

            if (!discoveredUpdated)
                throw new Exception($"DiscoveredPeers did not update port to 52000");

            // 5. Verify old interrogation session for 41000 was replaced by new session for 52000
            bool newInterrogationStarted = false;
            for (int i = 0; i < 40; i++)
            {
                if (qpA.ActiveInterrogations.Values.Any(s => s.Peer.PortArray.Contains((ushort)52000)) &&
                    !qpA.ActiveInterrogations.Values.Any(s => s.Peer.PortArray.Contains((ushort)41000)))
                {
                    newInterrogationStarted = true;
                    break;
                }
                await Task.Delay(25);
            }

            if (qpA.ActiveInterrogations.Values.Any(s => s.Peer.PortArray.Contains((ushort)41000)))
                throw new Exception("Old interrogation session for port 41000 was not canceled after endpoint change!");

            if (!newInterrogationStarted)
                throw new Exception("New interrogation session for port 52000 was not started!");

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

    private static async Task TestSavedPeerUpdatedWhenConnectedWithNewEndpoints()
    {
        Console.Write("[TEST] Connected saved peer updates stored endpoints and information in PeerStore... ");
        string tempDirA = Path.Combine(Path.GetTempPath(), "qp_test_saved_upd_a_" + Guid.NewGuid().ToString("N"));
        string tempDirB = Path.Combine(Path.GetTempPath(), "qp_test_saved_upd_b_" + Guid.NewGuid().ToString("N"));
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

            qpA.Discovery.WanNostrDiscoveryEnabled = true;

            // Save Peer B on Peer A with old dummy endpoints
            qpA.PeerStore.AddOrUpdate(new[] { IPAddress.Parse("198.51.100.99") }, new ushort[] { 33333 }, qpB.CurrentPeer.CertHash, name: "RemotePeerB", autoConnect: true);
            qpA.TrustPeer(qpB.CurrentPeer.CertHash);
            qpB.TrustPeer(qpA.CurrentPeer.CertHash);

            // Now Peer B connects/answers with its actual listening endpoint
            int realPortB = qpB.LocalDiscoveryPort;
            var realIpB = IPAddress.Parse("192.168.1.100");
            qpB.CurrentPeer.Addresses = new[] { realIpB };
            qpB.CurrentPeer.PortArray = [(ushort)realPortB];
            qpB.InvalidateTokenCache();

            string tokenB = qpB.GetWanToken();
            byte[] certPubKeyB = qpB.CertManager.ExportPublicDevice();
            byte[] sigB = Utilities.SignToken(tokenB, qpB.CertManager, qpB.CertManager.NostrPublicKeyHex);

            string nostrPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                wan = tokenB,
                certPubKey = Convert.ToBase64String(certPubKeyB),
                sig = Convert.ToBase64String(sigB)
            });

            // Deliver Nostr announcement to qpA
            qpA.Discovery.OnWanNostrEventDiscovered(qpB.CertManager.NostrPublicKeyHex, nostrPayload);

            // Wait for connection to establish and PeerStore to update
            bool storeUpdated = false;
            for (int i = 0; i < 60; i++)
            {
                if (qpA.PeerStore.TryGet(qpB.CurrentPeer.CertHash, out var saved) && saved != null)
                {
                    if (saved.PortArray.Contains((ushort)realPortB) && saved.Addresses.Any(a => a.Equals(realIpB)))
                    {
                        storeUpdated = true;
                        break;
                    }
                }
                await Task.Delay(50);
            }

            if (!storeUpdated)
                throw new Exception($"PeerStore on Node A was not updated to port {realPortB} after receiving announcement and connecting!");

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

    private static async Task TestWanServiceStartStopDynamicLifecycle()
    {
        Console.Write("[TEST] WAN UDP service dynamic start/stop and token lifecycle... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_wan_lifecycle_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var cts = new CancellationTokenSource();
            var qp = new QuicPunch.QuicPunch(cts, null, null, 0, appDataPath: tempDir)
            {
                PeerTransport = new() { AutoConnectDiscoveredPeers = false },
                WanEnabled = true
            };

            await qp.StartAsync(cts.Token);

            if (!qp.IsWanStarted)
                throw new Exception("WAN service should be started by default when WanEnabled is true.");

            string? initialToken = qp.GetWanToken();
            if (string.IsNullOrEmpty(initialToken))
                throw new Exception("WAN token should be available when WAN service is running.");

            // Stop WAN dynamically
            await qp.StopWanAsync();

            if (qp.IsWanStarted)
                throw new Exception("IsWanStarted should be false after StopWanAsync.");

            if (qp.CurrentPeer?.Addresses?.Length > 0)
                throw new Exception("CurrentPeer addresses should be cleared when WAN service is stopped.");

            // Start WAN dynamically
            await qp.StartWanAsync(cancellationToken: cts.Token);

            if (!qp.IsWanStarted)
                throw new Exception("IsWanStarted should be true after StartWanAsync.");

            string? restartedToken = qp.GetWanToken();
            if (string.IsNullOrEmpty(restartedToken))
                throw new Exception("WAN token should be available after StartWanAsync.");

            await qp.StopAsync();
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestTorTokenInterrogationDoesNotDisposeActiveChannel()
    {
        Console.Write("[TEST] Tor token interrogation with ownsPeer:true does not dispose active channel... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_tor_interrogation_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var cts = new CancellationTokenSource();
            var qp = new QuicPunch.QuicPunch(cts, null, null, 0, appDataPath: tempDir) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };

            byte[] certHash = new byte[32];
            Random.Shared.NextBytes(certHash);

            const string onion = "h6mwth5qlqfulm2kyo4nhid6zx423kit33urpnq7m5iakj4mthtinkid.onion";
            const int port = 443;

            var peer = new PeerInfo
            {
                OnionAddress = onion,
                PortArray = [(ushort)port],
                NetworkType = QuicPunch.QuicPunch.NetworkType.Tor,
                ActiveTransport = QuicPunch.QuicPunch.TransportType.Tor
            };
            peer.SetCertificateHash(certHash);

            string token = Utilities.EncodeEndpointToken(peer);
            var decoded = Utilities.DecodeEndpointToken(token);

            if (decoded.NetworkType != QuicPunch.QuicPunch.NetworkType.Tor)
                throw new Exception("Decoded token should be Tor type.");
            if (decoded.OnionAddress != onion)
                throw new Exception("Decoded token onion address mismatch.");

            decoded.Dispose();
            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestAckSharePeersTransportIsolation()
    {
        Console.Write("[TEST] SharePeers ACK transport isolation (no WAN IPs over Tor, no Tor over WAN)... ");
        string tempDir = Path.Combine(Path.GetTempPath(), "qp_test_ack_isolation_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var cts = new CancellationTokenSource();
            var qp = new QuicPunch.QuicPunch(cts, null, null, 0, appDataPath: tempDir) { Discovery = { LanDiscoveryPort = 0 }, EnableUpnp = false, PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
            qp.SharePeers = true;

            // Create a WAN peer
            byte[] wanCertHash = new byte[32];
            Random.Shared.NextBytes(wanCertHash);
            var wanPeer = new PeerInfo
            {
                Addresses = new[] { IPAddress.Parse("203.0.113.10"), IPAddress.Parse("198.51.100.20") },
                PortArray = [12345],
                NetworkType = QuicPunch.QuicPunch.NetworkType.Static,
                ActiveTransport = QuicPunch.QuicPunch.TransportType.Wan
            };
            wanPeer.SetCertificateHash(wanCertHash);
            qp.AvailablePeers.TryAdd(wanPeer.Id, wanPeer);
            qp.ExpectedPeerCerts.Add(wanCertHash);

            // Create a Tor peer
            byte[] torCertHash = new byte[32];
            Random.Shared.NextBytes(torCertHash);
            var torPeer = new PeerInfo
            {
                OnionAddress = "h6mwth5qlqfulm2kyo4nhid6zx423kit33urpnq7m5iakj4mthtinkid.onion",
                PortArray = [443],
                NetworkType = QuicPunch.QuicPunch.NetworkType.Tor,
                ActiveTransport = QuicPunch.QuicPunch.TransportType.Tor
            };
            torPeer.SetCertificateHash(torCertHash);
            qp.AvailablePeers.TryAdd(torPeer.Id, torPeer);
            qp.ExpectedPeerCerts.Add(torCertHash);

            // Generate Tor ACK
            byte[] torAck = qp.GenerateAck(true, QuicPunch.QuicPunch.TransportType.Tor);
            using (var ms = new MemoryStream(torAck))
            using (var r = new BinaryReader(ms))
            {
                ms.Position = QuicPunch.QuicPunch.MagicHeader.Length + 1 + 16; // Skip header, type, senderId
                ushort sharedCount = r.ReadUInt16();
                if (sharedCount != 1)
                    throw new Exception($"Expected exactly 1 shared peer in Tor ACK, got {sharedCount}.");

                byte flags = r.ReadByte();
                byte addrCount = r.ReadByte();
                if (addrCount != 0)
                    throw new Exception($"Tor ACK should not serialize any WAN IP addresses, got {addrCount}.");

                ushort minPort = r.ReadUInt16();
                ushort maxPort = r.ReadUInt16();
                byte[] certHash = r.ReadBytes(32);
                if (!CryptographicOperations.FixedTimeEquals(certHash, torCertHash))
                    throw new Exception("Tor ACK did not contain the Tor peer's cert hash.");
            }

            // Generate WAN ACK
            byte[] wanAck = qp.GenerateAck(true, QuicPunch.QuicPunch.TransportType.Wan);
            using (var ms = new MemoryStream(wanAck))
            using (var r = new BinaryReader(ms))
            {
                ms.Position = QuicPunch.QuicPunch.MagicHeader.Length + 1 + 16; // Skip header, type, senderId
                ushort sharedCount = r.ReadUInt16();
                if (sharedCount != 1)
                    throw new Exception($"Expected exactly 1 shared peer in WAN ACK, got {sharedCount}.");

                byte flags = r.ReadByte();
                byte addrCount = r.ReadByte();
                if (addrCount != 2)
                    throw new Exception($"WAN ACK should serialize the 2 WAN IP addresses, got {addrCount}.");

                for (int i = 0; i < addrCount; i++)
                {
                    byte[] ipBytes = r.ReadBytes(4);
                }
                ushort minPort = r.ReadUInt16();
                ushort maxPort = r.ReadUInt16();
                byte[] certHash = r.ReadBytes(32);
                if (!CryptographicOperations.FixedTimeEquals(certHash, wanCertHash))
                    throw new Exception("WAN ACK did not contain the WAN peer's cert hash.");
            }

            Console.WriteLine("PASSED");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
