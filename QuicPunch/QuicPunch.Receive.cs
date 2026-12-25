using QuicPunch.Helpers;
using QuicPunch.PacketHandler;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using static QuicPunch.QuicPunchStructures;

namespace QuicPunch
{
    // Receive loops for UDP and Tor, and packet dispatch.
    public partial class QuicPunch
    {
        public Task ProcessIncomingPacketAsync(byte[] buffer, EndPoint remoteEndPoint, TransportType transport, TorQuicConnectionManager? torChannel = null, bool isLanDiscovery = false)
        {
            if (buffer == null) return Task.CompletedTask;
            return ProcessIncomingPacketAsync(buffer, buffer.Length, remoteEndPoint, transport, torChannel, isLanDiscovery);
        }

        public async Task ProcessIncomingPacketAsync(byte[] buffer, int length, EndPoint remoteEndPoint, TransportType transport, TorQuicConnectionManager? torChannel = null, bool isLanDiscovery = false)
        {
            if (LifecycleState == QuicPunchLifecycleState.Disposed || LifecycleState == QuicPunchLifecycleState.Stopped || CancellationSource == null || CancellationSource.IsCancellationRequested)
                return;

            if (buffer == null || length < MagicHeader.Length + 1)
                return;

            if (length > buffer.Length || length > 16384) return;
            bool returnVerified = false;
            // In a room a beacon only counts when it came sealed, through a RoomOffer.
            if (isLanDiscovery && _controlExchange.Room != null && !ControlExchange.IsFrame(buffer.AsSpan(0,length))) return;
            if (transport == TransportType.Wan && ControlExchange.IsFrame(buffer.AsSpan(0,length)))
            {
                if (remoteEndPoint is not IPEndPoint source || udp is not { } controlSocket ||
                    (isLanDiscovery && !AllowLanControlPacket(source))) return;
                var incoming = await _controlExchange.ProcessAsync(controlSocket,buffer.AsMemory(0,length),
                    source,isLanDiscovery,TranslateWanTarget,LifecycleToken).ConfigureAwait(false);
                if (incoming.Record == null) return;
                buffer = incoming.Record;
                length = buffer.Length;
                isLanDiscovery = incoming.Lan;
                returnVerified = incoming.Verified;
            }

            var span = buffer.AsSpan(0, length);
            if (!span.Slice(0, MagicHeader.Length).SequenceEqual(MagicHeader))
                return;

            byte messageType = span[MagicHeader.Length];
            if (isLanDiscovery && (messageType != (byte)MessageType.Interrogation ||
                remoteEndPoint is not IPEndPoint beacon || !AllowLanControlPacket(beacon))) return;
            if (messageType is (byte)MessageType.LanChallenge or (byte)MessageType.LanChallengeReply &&
                (isLanDiscovery || transport != TransportType.Wan || remoteEndPoint is not IPEndPoint probe || !AllowLanControlPacket(probe))) return;

            using (MemoryStream ms = new MemoryStream(buffer, 0, length, writable: false))
            using (BinaryReader r = new BinaryReader(ms))
            {
                ms.Position = MagicHeader.Length + 1;

                switch (messageType)
                {
                    case (byte)MessageType.Interrogation:
                    case (byte)MessageType.Hello:
                    case (byte)MessageType.LanChallenge:
                    case (byte)MessageType.LanChallengeReply:
                        HelloHandler.HandleHello(this, r, udp, remoteEndPoint, buffer, messageType, transport, torChannel, isLanDiscovery);
                        break;

                    case (byte)MessageType.Ack:
                        // Versions up to 1.2.23 sign one after every greeting. It never carried anything we use.
                        break;

                    case (byte)MessageType.Handshake:
                        HandshakeHandler.HandleHandshake(this, r, udp, remoteEndPoint, buffer, transport, torChannel, returnVerified);
                        break;

                    case (byte)MessageType.Disconnect:
                        DisconnectHandler.HandleDisconnect(this, r, udp, remoteEndPoint, buffer, transport, torChannel);
                        break;

                    case (byte)MessageType.QuicReady:
                        HandleQuicReady(r, remoteEndPoint, buffer, transport, torChannel);
                        break;

                    case (byte)MessageType.FinalHandshake:
                        // Silently consume hole-punch burst packets arriving on the discovery socket
                        break;

                    default:
                        WriteLine($"Received unknown message type {(char)messageType} from {remoteEndPoint}");
                        break;
                }
            }
        }

        private async Task ReceiveUdpLoopAsync(UdpClient socket, CancellationToken ct)
        {
            byte[] receiveBuffer = ArrayPool<byte>.Shared.Rent(65536);
            int failures = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        EndPoint remoteEndPoint = socket.Client.AddressFamily == AddressFamily.InterNetworkV6
                            ? new IPEndPoint(IPAddress.IPv6Any, 0)
                            : new IPEndPoint(IPAddress.Any, 0);

                        SocketReceiveFromResult result = await socket.Client.ReceiveFromAsync(
                            receiveBuffer.AsMemory(0, 65536),
                            SocketFlags.None,
                            remoteEndPoint,
                            ct).ConfigureAwait(false);

                        failures = 0;
                        int bytesRead = result.ReceivedBytes;
                        if (bytesRead <= 0) continue;

                        var remoteEp = EndpointAddressCodec.Normalize((IPEndPoint)result.RemoteEndPoint);

                        if (NatCoordinator.TryProcessIncoming(receiveBuffer.AsSpan(0, bytesRead), remoteEp))
                        {
                            continue;
                        }

                        if (!_rateLimiter.IsAllowed(remoteEp.Address))
                            continue;

                        if (bytesRead > 1024 && !ControlExchange.IsFrame(receiveBuffer.AsSpan(0,bytesRead))) continue;
                        await ProcessIncomingPacketAsync(receiveBuffer, bytesRead, remoteEp, TransportType.Wan).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException sex)
                    {
                        if (ct.IsCancellationRequested || !ReferenceEquals(udp, socket)) break;
                        // These are about one destination, not about the socket.
                        if (sex.SocketErrorCode is SocketError.ConnectionReset or SocketError.NetworkReset or SocketError.MessageSize && failures < 100) { failures++; continue; }
                        // The rest repeat at full speed if nothing changes: wait a little longer each time, then open the port again.
                        if (++failures >= 6 || sex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted or SocketError.InvalidArgument or SocketError.NotSocket)
                        {
                            QuicPunchLog.Info($"[WAN] The UDP port stopped receiving ({sex.SocketErrorCode}). Opening it again.");
                            _ = Task.Run(() => ReopenListenerAsync(socket, ct), CancellationToken.None);
                            break;
                        }
                        try { await Task.Delay(25 << failures, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                    }
                    catch (Exception ex) when (Diagnostics.MalformedPacketLog.IsMalformed(ex))
                    {
                        Diagnostics.MalformedPacketLog.Report("UDP", ex);
                    }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested)
                            break;
                        QuicPunchLog.Error($"[ReceiveUdpLoopAsync] Error processing packet: {ex.Message}", ex);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(receiveBuffer);
            }
        }
            
        private async Task ReopenListenerAsync(UdpClient failed, CancellationToken ct)
        {
            try
            {
                for (int seconds = 1; !ct.IsCancellationRequested && ReferenceEquals(udp, failed); seconds = Math.Min(seconds * 2, 60))
                {
                    if (RebindListenerPort((ushort)LocalPort)) return;
                    await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        }

        internal void StartTorReceiveLoop(TorQuicConnectionManager channel, CancellationToken token = default)
        {
            foreach (var completed in _torReceiveLoopTasks.Where(kvp => kvp.Value.IsCompleted).ToArray())
                _torReceiveLoopTasks.TryRemove(completed.Key, out _);

            CancellationToken loopToken = _torLoopCts?.Token ?? LifecycleToken;
            var task = Task.Run(async () =>
            {
                try { await ReceiveTorConnectionLoopAsync(channel, loopToken).ConfigureAwait(false); }
                catch (Exception swallowed) { QuicPunchLog.Recovered("Tor control receive loop failed", swallowed); }
            }, CancellationToken.None);
            _torReceiveLoopTasks[channel.ConnectionId] = task;
        }

        private async Task AwaitTorWorkersAsync()
        {
            var tasks = _torReceiveLoopTasks.Values
                .Concat(_torAcceptLoopTask != null ? new[] { _torAcceptLoopTask } : Array.Empty<Task>())
                .Distinct()
                .ToArray();
            if (tasks.Length > 0)
            {
                try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            }
            _torReceiveLoopTasks.Clear();
            _torAcceptLoopTask = null;
            try { _torLoopCts?.Dispose(); } catch { }
            _torLoopCts = null;
        }

        private async Task ReceiveTorConnectionLoopAsync(TorQuicConnectionManager channel, CancellationToken token)
        {
            try
            {
                string onionHost = !string.IsNullOrEmpty(channel.RemoteOnion) ? channel.RemoteOnion : "127.0.0.1";
                var endPoint = channel.RemoteEndPoint ?? new DnsEndPoint(onionHost, channel.RemoteVirtualPort > 0 ? channel.RemoteVirtualPort : 443);
                while (!token.IsCancellationRequested && !channel.IsClosed)
                {
                    try
                    {
                        var messageMemory = await channel.ReceiveMessageAsync(token).ConfigureAwait(false);
                        byte[] message = messageMemory.ToArray();
                        if (message.Length > 0)
                        {
                            await ProcessIncomingPacketAsync(message, endPoint, TransportType.Tor, channel).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        if (channel.IsClosed || token.IsCancellationRequested)
                            break;
                        QuicPunchLog.Error("Error processing packet in ReceiveTorConnectionLoopAsync", ex);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    QuicPunchLog.Error("Error in ReceiveTorConnectionLoopAsync", ex);
            }
            finally
            {
                foreach (var peer in AvailablePeers.Values)
                {
                    if (!ReferenceEquals(peer.TorChannel, channel)) continue;
                    if (TryGetPeerMultiplexer(peer.Id, out var mux) && mux is { IsDisposed: false } &&
                        mux.PhysicalConnection.IsTor && ReferenceEquals(peer.TorChannel, channel))
                        await mux.DisposeAsync().ConfigureAwait(false);
                }
                await channel.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task AcceptTorLoopAsync(CancellationToken token)
        {
            var hub = TorHub;
            if (hub == null) return;
            QuicPunchLog.Info($"[AcceptTorLoopAsync] Starting loop for node {TorCurrentPeer.Name}...");
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var channel = await TorQuicConnectionManager.AcceptAsync(hub, cancellationToken: token).ConfigureAwait(false);
                    QuicPunchLog.Info($"[ACCEPT TOR LOOP] Accepted incoming Tor channel {channel.ConnectionId} from {channel.RemoteOnion}");
                    StartTorReceiveLoop(channel, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (ChannelClosedException swallowed) { QuicPunchLog.Recovered("Tor control channel closed", swallowed); }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    QuicPunchLog.Info($"Notice in AcceptTorLoopAsync: {ex.Message}");
            }
        }
    }
}
