// Camino de paquetes entre dos equipos a través del relé. Se comporta como UDP: puede perder y desordenar, nunca bloquea al
// que envía. El cifrado es cosa de quien lo usa.
using System.Net;
using System.Security.Cryptography;

namespace QuicNet.Relay;

public sealed class RelayCircuit : IAsyncDisposable
{
    public const int MaxPacket = PacketQueue.MaxPacket;
    private const int QueueBytes = 1024 * 1024;
    private readonly PacketQueue _outgoing = new(QueueBytes), _incoming = new(QueueBytes);
    private readonly RelayChannel _channel;
    private readonly CancellationTokenSource _life = new();
    private Task? _closed;
    private readonly Task _running;

    private RelayCircuit(RelayChannel channel, IPAddress? peer)
    {
        (_channel, PeerAddress) = (channel, peer);
        _running = RunAsync();
    }

    /// <summary>Dirección que el relé ve del otro equipo, solo si los dos la comparten. Sirve para probar la ruta directa.</summary>
    public IPAddress? PeerAddress { get; }
    public string Transport => _channel.Transport;
    /// <summary>Termina cuando el circuito deja de funcionar.</summary>
    public Task Closed => _running;
    public long Dropped => _outgoing.Dropped + _incoming.Dropped;

    internal static async Task<RelayCircuit> OpenAsync(RelayConnector connector, byte[] ticket, IPAddress? peer, CancellationToken token)
    {
        var (channel, _) = await connector.ConnectAsync(async (channel, stop) =>
        {
            await channel.SendAsync(ticket, stop).ConfigureAwait(false);
            byte[] buffer = new byte[RelayChannel.MaxMessage];
            // El relé contesta un byte cuando el billete vale. Sin eso no se sabría si el transporte entrega.
            return await channel.ReceiveAsync(buffer, stop).ConfigureAwait(false) == 1 && buffer[0] == 1
                ? true : throw new IOException("The relay did not accept the circuit.");
        }, token).ConfigureAwait(false);
        return new(channel, peer);
    }

    public void Send(ReadOnlySpan<byte> packet) => _outgoing.Enqueue(packet);

    /// <summary>
    /// Uno o más paquetes, cada uno precedido de su largo en dos bytes. Devuelve 0 cuando el circuito termina.
    /// </summary>
    public async ValueTask<int> ReceiveBatchAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(token, _life.Token);
            return await _incoming.DequeueAsync(buffer, both.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return 0; }
    }

    private async Task RunAsync()
    {
        try { await Task.WhenAll(SendAsync(), ReceiveAsync()).ConfigureAwait(false); }
        finally { await _life.CancelAsync().ConfigureAwait(false); }
    }

    private async Task SendAsync()
    {
        byte[] batch = new byte[RelayChannel.MaxMessage];
        try
        {
            while (true)
            {
                int length = await _outgoing.DequeueAsync(batch, _life.Token).ConfigureAwait(false);
                await _channel.SendAsync(batch.AsMemory(0, length), _life.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (IsClosure(e)) { await _life.CancelAsync().ConfigureAwait(false); }
    }

    private async Task ReceiveAsync()
    {
        byte[] buffer = new byte[RelayChannel.MaxMessage];
        try
        {
            int length;
            while ((length = await _channel.ReceiveAsync(buffer, _life.Token).ConfigureAwait(false)) > 0)
                if (!PacketQueue.Split(buffer.AsSpan(0, length), _incoming)) break;
        }
        catch (Exception e) when (IsClosure(e)) { }
        await _life.CancelAsync().ConfigureAwait(false);
    }

    internal static bool IsClosure(Exception e) => e is IOException or OperationCanceledException or InvalidDataException or CryptographicException
        or System.Net.WebSockets.WebSocketException or HttpRequestException or ObjectDisposedException or InvalidOperationException;

    public ValueTask DisposeAsync() { lock (_life) return new(_closed ??= CloseAsync()); }

    private async Task CloseAsync()
    {
        await _life.CancelAsync().ConfigureAwait(false);
        await _channel.DisposeAsync().ConfigureAwait(false);
        await _running.ConfigureAwait(false);
    }
}
