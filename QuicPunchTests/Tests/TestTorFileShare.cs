using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuicPunch;
using QuicPunch.Helpers;

namespace QuicPunchTests.Tests;
    public static class TestTorFileShare
    {
        public static async Task RunAsync(string[]? args = null)
        {
            Console.WriteLine("==================================================");
            Console.WriteLine("  QUICPUNCH TOR TWO-NODE FILE SHARING TEST");
            Console.WriteLine("==================================================");

            string dirA = Path.Combine(Path.GetTempPath(), "qp_nodeA_" + Guid.NewGuid().ToString("N"));
            string dirB = Path.Combine(Path.GetTempPath(), "qp_nodeB_" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);

            QuicPunch.QuicPunch? nodeA = null;
            QuicPunch.QuicPunch? nodeB = null;

            try
            {
                using var ctsA = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                using var ctsB = CancellationTokenSource.CreateLinkedTokenSource(ctsA.Token);

                byte[] poolId = Encoding.UTF8.GetBytes("TorTestPool123456789");

                Console.WriteLine("\n[Node A] Initializing Node A...");
                nodeA = new QuicPunch.QuicPunch(ctsA.Token, poolId, null, 0, dirA) {
                    WanEnabled = false, EnableUpnp = false, RunNostrMailbox = false, AllowTorDownload = true,
                    PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                await nodeA.StartAsync(ctsA.Token);

                Console.WriteLine("[Node A] Starting Tor service...");
                await nodeA.StartTorAsync(0, cancellationToken: ctsA.Token);
                string onionA = nodeA.TorOnionAddress!;
                int portA = nodeA.TorHub!.VirtualPort;
                Console.WriteLine($"[Node A] Active Onion Address: {onionA}:{portA}");
                Console.WriteLine($"[Node A] WAN Cert Hash: {Convert.ToHexString(nodeA.CertManager.CertPublicHash)[..16]}... PeerId: {nodeA.CurrentPeer.Id}");
                if (nodeA.TorCertManager == null || nodeA.TorCurrentPeer == null)
                {
                    throw new InvalidOperationException("Node A Tor transport was not initialized properly.");
                }

                Console.WriteLine("\n[Node B] Initializing Node B...");
                nodeB = new QuicPunch.QuicPunch(ctsB.Token, poolId, null, 0, dirB) {
                    WanEnabled = false, EnableUpnp = false, RunNostrMailbox = false, AllowTorDownload = true,
                    PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                await nodeB.StartAsync(ctsB.Token);

                Console.WriteLine("[Node B] Starting Tor service...");
                await nodeB.StartTorAsync(0, cancellationToken: ctsB.Token);
                string onionB = nodeB.TorOnionAddress!;
                int portB = nodeB.TorHub!.VirtualPort;
                Console.WriteLine($"[Node B] Active Onion Address: {onionB}:{portB}");
                Console.WriteLine($"[Node B] WAN Cert Hash: {Convert.ToHexString(nodeB.CertManager.CertPublicHash)[..16]}... PeerId: {nodeB.CurrentPeer.Id}");
                if (nodeB.TorCertManager == null || nodeB.TorCurrentPeer == null)
                {
                    throw new InvalidOperationException("Node B Tor transport was not initialized properly.");
                }

                var receiverProtocol = new TorFileShareReceiverProtocol();
                nodeA.RegisterProtocol(receiverProtocol);
                var torA = nodeA.TorCurrentPeer;
                var torB = nodeB.TorCurrentPeer;
                torA.Name = "private profile A";
                torB.Name = "private profile B";
                nodeA.Manager.HandshakeRequested += (request, _) => Task.FromResult(new HandshakeDecision(
                    request.ProtocolId == TestTorProtocolId && request.Transport == QuicPunch.QuicPunch.TransportType.Tor &&
                    request.PeerId == torB.Id && request.CertHash is { } hash && hash.AsSpan().SequenceEqual(torB.CertHash),
                    null, CancellationToken.None));

                Console.WriteLine("\nWaiting 45s for Tor onion service descriptors to propagate across relays...");
                await Task.Delay(45000, ctsB.Token);

                Console.WriteLine($"\n[Node B] Initiating Tor connection to Node A ({onionA}:{portA})...");
                for (int attempt = 1; attempt <= 15; attempt++)
                {
                    try
                    {
                        Console.WriteLine($"[Attempt {attempt}] Connecting to Tor onion {onionA}:{portA}...");
                        await nodeB.ConnectTorAsync(onionA, checked((ushort)portA), ctsB.Token);
                        Console.WriteLine($"[Attempt {attempt}] Connected!");
                        break;
                    }
                    catch (Exception ex) when (attempt < 15 && !ctsB.IsCancellationRequested)
                    {
                        Console.WriteLine($"[Attempt {attempt} failed] {ex.Message}");
                        await Task.Delay(6000, ctsB.Token);
                    }
                }

                Console.WriteLine("Waiting for Tor peer handshake and session key exchange...");
                PeerInfo? peerA_on_B = null, peerB_on_A = null;
                for (int i = 0; i < 90; i++)
                {
                    if (i % 5 == 0)
                    {
                        Console.WriteLine($"[Loop {i}] Node B peers count: {nodeB.AvailablePeers.Count}, Node A peers count: {nodeA.AvailablePeers.Count}");
                        foreach (var kv in nodeB.AvailablePeers)
                        {
                            Console.WriteLine($"  Node B peer {kv.Key}: Name={kv.Value.Name}, Onion={kv.Value.OnionAddress}, Ready={kv.Value.IsSessionReady}");
                        }
                        foreach (var kv in nodeA.AvailablePeers)
                        {
                            Console.WriteLine($"  Node A peer {kv.Key}: Name={kv.Value.Name}, Onion={kv.Value.OnionAddress}, Ready={kv.Value.IsSessionReady}");
                        }
                    }

                    nodeB.AvailablePeers.TryGetValue(torA.Id, out peerA_on_B);
                    nodeA.AvailablePeers.TryGetValue(torB.Id, out peerB_on_A);
                    if (peerA_on_B?.IsSessionReady == true && peerB_on_A?.IsSessionReady == true)
                        break;

                    await Task.Delay(1000, ctsB.Token);
                }

                if (peerA_on_B?.IsSessionReady != true || peerB_on_A?.IsSessionReady != true ||
                    !peerA_on_B.CertHash.AsSpan().SequenceEqual(torA.CertHash) || !peerB_on_A.CertHash.AsSpan().SequenceEqual(torB.CertHash))
                    throw new InvalidOperationException("The expected Tor identities did not complete their authenticated handshake.");

                if (nodeA.IsTrustedPeer(peerB_on_A) || nodeB.IsTrustedPeer(peerA_on_B) ||
                    peerA_on_B.Name != nodeA.TorCertManager.PeerName || peerB_on_A.Name != nodeB.TorCertManager.PeerName ||
                    peerA_on_B.Addresses.Length != 0 || peerB_on_A.Addresses.Length != 0)
                    throw new InvalidOperationException("Both pending Tor peers must expose only pseudonymous transport metadata.");

                Console.WriteLine($"\n[SUCCESS] Node B established session with Node A ({peerA_on_B.Name}) over Tor!");
                Console.WriteLine($"[VERIFICATION] Peer A identified on Node B with Tor ID: {peerA_on_B.Id} (Matches Node A Tor ID: {peerA_on_B.Id == nodeA.TorCurrentPeer.Id})");

                nodeB.TrustPeer(peerA_on_B.CertHash);
                nodeA.TrustPeer(peerB_on_A.CertHash);

                byte[] testFileData = new byte[100 * 1024];
                RandomNumberGenerator.Fill(testFileData);
                byte[] originalHash = SHA256.HashData(testFileData);

                var senderProtocol = new TorFileShareSenderProtocol(testFileData);
                nodeB.RegisterProtocol(senderProtocol);

                Console.WriteLine($"\n[Node B] Transmitting {testFileData.Length} bytes payload over Tor to Node A via QUIC stream...");
                await nodeB.InitQuicConnection(senderProtocol.ProtocolId, peerA_on_B, cancellationToken: ctsB.Token);

                if (!nodeB.TryGetPeerMultiplexer(peerA_on_B.Id, out var muxB) || muxB == null || muxB.IsDisposed || muxB.TransportType != QuicPunch.QuicPunch.TransportType.Tor)
                    throw new InvalidOperationException("Node B did not retain an active Tor QuicPeerMultiplexer after opening the application session.");
                if (!nodeA.TryGetPeerMultiplexer(peerB_on_A.Id, out var muxA) || muxA == null || muxA.IsDisposed || muxA.TransportType != QuicPunch.QuicPunch.TransportType.Tor)
                    throw new InvalidOperationException("Node A did not create the matching Tor QuicPeerMultiplexer for the incoming bootstrap.");

                Console.WriteLine("[VERIFICATION] Both peers retained the shared physical Tor multiplexer.");
                Console.WriteLine("[Node A] Waiting for incoming encrypted payload and virtual QUIC datagram over Tor...");
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                byte[] receivedData = await receiverProtocol.DataReceived.Task.WaitAsync(timeoutCts.Token);
                byte[] receivedDatagram = await receiverProtocol.DatagramReceived.Task.WaitAsync(timeoutCts.Token);
                if (!TorDatagramMarker.SequenceEqual(receivedDatagram))
                    throw new InvalidOperationException("Tor virtual QUIC datagram payload did not match the expected marker.");

                byte[] receivedHash = SHA256.HashData(receivedData);
                Console.WriteLine($"[Node A] Successfully received {receivedData.Length} bytes over Tor QUIC stream!");

                if (!originalHash.SequenceEqual(receivedHash))
                    throw new InvalidOperationException("File checksum mismatch.");
                Console.WriteLine("[PASSED] Tor file transfer verified by SHA-256 and virtual QUIC datagram received.");

                byte[] pinnedIdentity = torA.CertHash.ToArray();
                await nodeA.DisposeAsync();
                nodeA = new QuicPunch.QuicPunch(ctsA.Token, poolId, null, 0, dirA) {
                    WanEnabled = false, EnableUpnp = false, RunNostrMailbox = false, AllowTorDownload = true,
                    PeerTransport = new() { AutoConnectDiscoveredPeers = false } };
                await nodeA.StartAsync(ctsA.Token);
                await nodeA.StartTorAsync(portA, cancellationToken: ctsA.Token);
                if (nodeA.TorOnionAddress != onionA || !nodeA.TorCurrentPeer.CertHash.AsSpan().SequenceEqual(pinnedIdentity))
                    throw new InvalidOperationException("Restarting Tor changed the onion or the peer's pinned identity.");
                Console.WriteLine("[PASSED] Tor restart retained the onion and pinned peer identity.");
            }
            finally
            {
                if (nodeA != null) { try { await nodeA.DisposeAsync(); } catch { } }
                if (nodeB != null) { try { await nodeB.DisposeAsync(); } catch { } }
                try { Directory.Delete(dirA, true); } catch { }
                try { Directory.Delete(dirB, true); } catch { }
            }
        }

        private static readonly Guid TestTorProtocolId = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        private static readonly byte[] TorDatagramMarker = Encoding.UTF8.GetBytes("tor-datagram-ok");

        private sealed class TorFileShareReceiverProtocol : QuicPunch.QuicPunch.IProtocolHandler
        {
            public Guid ProtocolId => TestTorProtocolId;
            public string ProtocolName => "TorFileShare";
            public ushort StreamPriority => (ushort)QuicStreamPriority.Normal;

            public TaskCompletionSource<byte[]> DataReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<byte[]> DatagramReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

            public void OnDatagramReceived(QuicConnection connection, PeerInfo peer, QuicPunch.Datagrams.QuicDatagramMessage datagram)
            {
                DatagramReceived.TrySetResult(datagram.Payload.ToArray());
            }

            public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
            {
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
                DataReceived.TrySetResult(ms.ToArray());
            }
        }

        private sealed class TorFileShareSenderProtocol : QuicPunch.QuicPunch.IProtocolHandler
        {
            private readonly byte[] _dataToSend;
            public Guid ProtocolId => TestTorProtocolId;
            public string ProtocolName => "TorFileShare";
            public ushort StreamPriority => (ushort)QuicStreamPriority.Normal;

            public TorFileShareSenderProtocol(byte[] dataToSend) => _dataToSend = dataToSend;

            public Task DeniedAsync(PeerInfo peer, CancellationToken ct) => Task.CompletedTask;

            public async Task HandleAsync(QuicConnection connection, Stream stream, PeerInfo peer, CancellationToken ct)
            {
                if (!connection.IsTor)
                    throw new InvalidOperationException("Virtual application connection did not preserve the Tor transport type.");
                if (connection.DatagramChannel == null || !connection.DatagramChannel.IsSendEnabled)
                    throw new InvalidOperationException("Tor virtual QUIC connection does not expose an emulated datagram channel.");
                if (!connection.SendDatagram(TorDatagramMarker))
                    throw new InvalidOperationException("Could not enqueue a virtual QUIC datagram over Tor.");

                await stream.WriteAsync(_dataToSend, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Close();
            }
        }
    }
