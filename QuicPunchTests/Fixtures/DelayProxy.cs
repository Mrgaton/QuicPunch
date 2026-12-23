// UDP relay on loopback that adds delay and packet loss between two QUIC endpoints.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace QuicPunchTests.Fixtures;

internal sealed class DelayProxy : IAsyncDisposable
{
    readonly UdpClient front = new(new IPEndPoint(IPAddress.Loopback, 0)), back = new(new IPEndPoint(IPAddress.Loopback, 0));
    readonly CancellationTokenSource stop = new();
    readonly Task[] tasks;
    IPEndPoint? client;
    public volatile bool LossEnabled;
    public long UpBytes;
    public long UpPackets, DownPackets, UpDropped, DownDropped, Overflow;
    public IPEndPoint EndPoint => (IPEndPoint)front.Client.LocalEndPoint!;
    /// <param name="lossEvery">Drops one packet of every N.</param>
    /// <param name="lossRatio">Drops packets at random, once <see cref="LossEnabled"/> is set.</param>
    public DelayProxy(IPEndPoint server, TimeSpan delay, int lossEvery = 0, double lossRatio = 0)
    {
        back.Connect(server);
        long delayTicks = (long)(delay.TotalSeconds * Stopwatch.Frequency);
        var options = new BoundedChannelOptions(16_384) { SingleReader = true, SingleWriter = true };
        var up = Channel.CreateBounded<(byte[] Bytes, long Due)>(options);
        var down = Channel.CreateBounded<(byte[] Bytes, long Due)>(options);
        tasks = [Read(front, up.Writer, true), Read(back, down.Writer, false), Write(up.Reader, back, false), Write(down.Reader, front, true)];
        async Task Read(UdpClient socket, ChannelWriter<(byte[], long)> queue, bool fromClient)
        {
            int packetCount = 0;
            var random = new Random(fromClient ? 71 : 72);
            try
            {
                while (true)
                {
                    UdpReceiveResult packet;
                    try { packet = await socket.ReceiveAsync(stop.Token); }
                    // Windows reports ICMP port-unreachable as ConnectionReset when
                    // the QUIC endpoint closes before this UDP delay proxy.
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
                    { stop.Token.ThrowIfCancellationRequested(); continue; }
                    if (fromClient) { Interlocked.Increment(ref UpPackets); Interlocked.Add(ref UpBytes, packet.Buffer.Length); }
                    else Interlocked.Increment(ref DownPackets);
                    if (lossEvery > 0 && ++packetCount % lossEvery == 0 || LossEnabled && random.NextDouble() < lossRatio)
                    {
                        if (fromClient) Interlocked.Increment(ref UpDropped); else Interlocked.Increment(ref DownDropped);
                        continue;
                    }
                    if (fromClient) Volatile.Write(ref client, packet.RemoteEndPoint);
                    if (!queue.TryWrite((packet.Buffer, Stopwatch.GetTimestamp() + delayTicks)))
                        Interlocked.Increment(ref Overflow);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            finally { queue.TryComplete(); }
        }
        async Task Write(ChannelReader<(byte[] Bytes, long Due)> queue, UdpClient socket, bool toClient)
        {
            try
            {
                await foreach (var packet in queue.ReadAllAsync(stop.Token))
                {
                    var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), packet.Due);
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, stop.Token);
                    if (!toClient) await socket.SendAsync(packet.Bytes, stop.Token);
                    else if (Volatile.Read(ref client) is { } endpoint)
                        await socket.SendAsync(packet.Bytes, endpoint, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException e) when (stop.IsCancellationRequested && e.SocketErrorCode == SocketError.ConnectionReset) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        front.Dispose();
        back.Dispose();
        try { await Task.WhenAll(tasks); }
        finally { stop.Dispose(); }
    }
}
