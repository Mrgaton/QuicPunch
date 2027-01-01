using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using QuicPunch.Helpers;

namespace QuicPunchTests.Fixtures;

/// <summary>A UDP path with delay, losses and, for the packets of the client, a narrow link with its own queue.</summary>
internal sealed class DelayProxy : IAsyncDisposable
{
    readonly UdpClient front = new(new IPEndPoint(IPAddress.Loopback, 0)), back = new(new IPEndPoint(IPAddress.Loopback, 0));
    readonly CancellationTokenSource stop = new();
    readonly Task[] tasks;
    IPEndPoint? client;
    public volatile bool LossEnabled;
    /// <summary>Capacity of the link in bits per second; zero does not limit it.</summary>
    public double UpBitsPerSecond;
    /// <summary>How much the link queues before it drops packets.</summary>
    public double UpQueueMs = 300;
    /// <summary>Each packet waits a random time up to this one, and never overtakes the previous one.</summary>
    public double JitterMs;
    public long UpBytes;
    public long UpPackets, DownPackets, UpDropped, DownDropped, Overflow;
    public IPEndPoint EndPoint => (IPEndPoint)front.Client.LocalEndPoint!;
    /// <param name="lossEvery">Drops one packet of every N.</param>
    /// <param name="lossRatio">Drops packets at random, once <see cref="LossEnabled"/> is set.</param>
    public DelayProxy(IPEndPoint server, TimeSpan delay, int lossEvery = 0, double lossRatio = 0)
    {
        back.Connect(server);
        long delayTicks = (long)(delay.TotalSeconds * Stopwatch.Frequency);
        var up = new BlockingCollection<(byte[] Bytes, long Due)>(16_384);
        var down = new BlockingCollection<(byte[] Bytes, long Due)>(16_384);
        tasks = [Read(front, up, true), Read(back, down, false),
            Task.Factory.StartNew(() => Write(up, back, false), TaskCreationOptions.LongRunning),
            Task.Factory.StartNew(() => Write(down, front, true), TaskCreationOptions.LongRunning)];
        async Task Read(UdpClient socket, BlockingCollection<(byte[], long)> queue, bool fromClient)
        {
            int packetCount = 0;
            long linkFree = 0, lastDue = 0;
            var random = new Random(fromClient ? 71 : 72);
            try
            {
                while (true)
                {
                    UdpReceiveResult packet;
                    try { packet = await socket.ReceiveAsync(stop.Token); }
                    catch (SocketException e) when (PeerClosed(e))
                    { stop.Token.ThrowIfCancellationRequested(); continue; }
                    if (fromClient) { Interlocked.Increment(ref UpPackets); Interlocked.Add(ref UpBytes, packet.Buffer.Length); }
                    else Interlocked.Increment(ref DownPackets);
                    long now = Stopwatch.GetTimestamp(), sent = now;
                    double capacity = fromClient ? Volatile.Read(ref UpBitsPerSecond) : 0;
                    bool full = capacity > 0 && (linkFree - now) * 1000.0 / Stopwatch.Frequency > UpQueueMs;
                    if (full || lossEvery > 0 && ++packetCount % lossEvery == 0 || LossEnabled && random.NextDouble() < lossRatio)
                    {
                        if (fromClient) Interlocked.Increment(ref UpDropped); else Interlocked.Increment(ref DownDropped);
                        continue;
                    }
                    if (capacity > 0)
                        sent = linkFree = Math.Max(now, linkFree) + (long)((packet.Buffer.Length + 28) * 8 / capacity * Stopwatch.Frequency);
                    if (fromClient) Volatile.Write(ref client, packet.RemoteEndPoint);
                    lastDue = Math.Max(lastDue, sent + delayTicks + (long)(random.NextDouble() * JitterMs / 1000 * Stopwatch.Frequency));
                    if (!queue.TryAdd((packet.Buffer, lastDue)))
                        Interlocked.Increment(ref Overflow);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            finally { queue.CompleteAdding(); }
        }
        void Write(BlockingCollection<(byte[] Bytes, long Due)> queue, UdpClient socket, bool toClient)
        {
            using var clock = new PreciseWait();
            try
            {
                foreach (var packet in queue.GetConsumingEnumerable(stop.Token))
                {
                    double remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), packet.Due).TotalMilliseconds;
                    if (remaining > 0 && clock.Wait(stop.Token.WaitHandle, remaining)) return;
                    try
                    {
                        if (!toClient) socket.Client.Send(packet.Bytes);
                        else if (Volatile.Read(ref client) is { } endpoint) socket.Client.SendTo(packet.Bytes, endpoint);
                    }
                    catch (SocketException e) when (PeerClosed(e)) { }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }
    }

    // ICMP port-unreachable, when the QUIC endpoint closes before this UDP delay proxy:
    // Windows reports it as ConnectionReset and Linux as ConnectionRefused.
    private static bool PeerClosed(SocketException error) =>
        error.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused;

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        front.Dispose();
        back.Dispose();
        try { await Task.WhenAll(tasks); }
        finally { stop.Dispose(); }
    }
}
