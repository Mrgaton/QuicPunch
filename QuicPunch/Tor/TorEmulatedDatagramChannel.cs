#nullable enable

using System;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using QuicPunch.Helpers;

namespace QuicPunch;

/// <summary>
/// QUIC-datagram compatibility channel for the Tor-backed dummy QUIC transport.
/// Tor is stream-only, so datagrams are carried as independently framed messages on
/// the persistent Tor message lane.  Delivery is therefore reliable/ordered at the
/// Tor/TCP layer, but the synchronous QUIC datagram API keeps bounded/drop-on-pressure
/// semantics so real-time callers are never forced to block.
/// </summary>
internal sealed class TorEmulatedDatagramChannel : IQuicDatagramChannel
{
    private const int QueueCapacity = 64;
    private static readonly System.Diagnostics.Metrics.Meter TrafficMeter = new("QuicPunch.Tor");
    private static readonly System.Diagnostics.Metrics.Counter<long> Drops = TrafficMeter.CreateCounter<long>("quicpunch.tor.local_drops");
    private static void CountDrop(string reason) =>
        Drops.Add(1, new System.Collections.Generic.KeyValuePair<string, object?>("reason", reason));

    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _sendAsync;
    private readonly Channel<(byte[] Data, long At)> _outgoing;
    private readonly Channel<byte[]> _incoming;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _sendPump;

    private int _sendFailed;
    private int _disposed;

    public TorEmulatedDatagramChannel(
        ushort maxSendDatagramLength,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendAsync)
    {
        if (maxSendDatagramLength == 0)
            throw new ArgumentOutOfRangeException(nameof(maxSendDatagramLength));

        _sendAsync = sendAsync ?? throw new ArgumentNullException(nameof(sendAsync));
        MaxSendDatagramLength = maxSendDatagramLength;

        _outgoing = Channel.CreateBounded<(byte[] Data, long At)>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        }, static _ => CountDrop("outgoing_queue_full"));

        _incoming = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        }, static _ => CountDrop("incoming_queue_full"));

        _sendPump = Task.Run(SendPumpAsync);
    }

    public bool IsSendEnabled =>
        Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _sendFailed) == 0;

    public bool IsReceiveEnabled => Volatile.Read(ref _disposed) == 0;

    public ushort MaxSendDatagramLength { get; }

    public Channel<byte[]> IncomingDatagrams => _incoming;

    public event Action<byte[]>? OnDatagramReceived;

    // A Tor onion connection has no meaningful IP path migration event.
    public event Action<IPEndPoint>? OnPeerAddressChanged
    {
        add { }
        remove { }
    }

    public bool Send(ReadOnlySpan<byte> datagram)
    {
        if (!IsSendEnabled || datagram.Length == 0 || datagram.Length > MaxSendDatagramLength)
            return false;

        // IQuicDatagramChannel.Send is synchronous.  Queue the immutable copy and
        // discard the oldest queued unit under pressure instead of blocking the caller.
        return _outgoing.Writer.TryWrite((datagram.ToArray(), Environment.TickCount64));
    }

    internal void Dispatch(byte[] datagram)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (datagram.Length == 0 || datagram.Length > MaxSendDatagramLength)
            return;

        _incoming.Writer.TryWrite(datagram);

        try
        {
            OnDatagramReceived?.Invoke(datagram);
        }
        catch (Exception ex)
        {
            // Application callbacks must not terminate the shared Tor message pump.
            QuicPunchLog.Error("[TorDatagram] Datagram receive callback failed.", ex);
        }
    }

    private async Task SendPumpAsync()
    {
        try
        {
            await foreach (var datagram in _outgoing.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                if (Environment.TickCount64 - datagram.At >= 250) { CountDrop("expired"); continue; }
                await _sendAsync(datagram.Data, _shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _sendFailed, 1);
            CountDrop("transport_error");
            _outgoing.Writer.TryComplete(ex);
            QuicPunchLog.Error("[TorDatagram] Datagram send pump failed.", ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _outgoing.Writer.TryComplete();
        _incoming.Writer.TryComplete();
        _shutdown.Cancel();

        _ = _sendPump.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            _shutdown,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
