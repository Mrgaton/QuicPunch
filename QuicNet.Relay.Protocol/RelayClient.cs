// Conexión de control de un equipo con su relé: escucha etiquetas, llama a otras y abre los circuitos resultantes.
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace QuicNet.Relay;

public sealed class RelayRejectedException(RelayReason reason) : IOException($"The relay refused: {reason}.")
{
    public RelayReason Reason { get; } = reason;
}

public sealed record RelayClientOptions
{
    public string AccessKey { get; init; } = "";
    public IReadOnlyList<RelayTransport> Transports { get; init; } = [RelayTransport.WebSocket, RelayTransport.Stream, RelayTransport.Polling];
}

public sealed class RelayClient : IAsyncDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(25), DeadAfter = TimeSpan.FromSeconds(70);
    private readonly RelayConnector _connector;
    private readonly RelayChannel _channel;
    private readonly RelaySealer _sealer;
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<RelayMessage.Circuit>> _calls = new(), _accepting = new();
    private readonly Channel<RelayIncomingCall> _incoming = Channel.CreateBounded<RelayIncomingCall>(new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _life = new();
    private Task? _closed;
    private readonly Task _receiving, _pinging;
    private uint _nextCall;
    private long _heard = Environment.TickCount64;

    private RelayClient(RelayConnector connector, RelayChannel channel, RelaySealer sealer, RelayMessage.Welcome welcome)
    {
        (_connector, _channel, _sealer, Welcome) = (connector, channel, sealer, welcome);
        _receiving = Task.Run(ReceiveAsync);
        _pinging = Task.Run(PingAsync);
    }

    public RelayMessage.Welcome Welcome { get; }
    public string Transport => _channel.Transport;
    /// <summary>Termina cuando se pierde el relé.</summary>
    public Task Closed => _receiving;
    /// <summary>El relé va a reiniciarse: conviene buscar otro o volver después.</summary>
    public bool Draining { get; private set; }

    /// <param name="http">Cliente que decide cómo se sale a la red. No se cierra al terminar.</param>
    public static async Task<RelayClient> ConnectAsync(RelayEndpoint endpoint, HttpMessageInvoker http, RelayClientOptions? options = null, CancellationToken token = default)
    {
        options ??= new();
        var connector = new RelayConnector(endpoint, http) { Allowed = options.Transports };
        var (channel, session) = await connector.ConnectAsync((c, t) => GreetAsync(c, endpoint, options, t), token).ConfigureAwait(false);
        return new(connector, channel, session.Sealer, session.Welcome);
    }

    private static async Task<(RelaySealer Sealer, RelayMessage.Welcome Welcome)> GreetAsync(RelayChannel channel, RelayEndpoint endpoint, RelayClientOptions options, CancellationToken token)
    {
        byte[] buffer = new byte[RelayChannel.MaxMessage];
        await channel.SendAsync(new byte[] { 0 }, token).ConfigureAwait(false); // Pide las claves del relé.
        int length = await channel.ReceiveAsync(buffer, token).ConfigureAwait(false);
        if (length != RelayIdentity.PublicBytes) throw new IOException("This server is not a relay.");
        using var hello = new RelayHandshake.Client(buffer.AsSpan(0, length), endpoint.Id);
        await channel.SendAsync(hello.Hello, token).ConfigureAwait(false);
        length = await channel.ReceiveAsync(buffer, token).ConfigureAwait(false);
        if (length == 0) throw new IOException("The relay closed the connection.");
        var sealer = hello.Finish(buffer.AsSpan(0, length));
        try
        {
            await channel.SendAsync(sealer.Seal(new RelayMessage.Open(options.AccessKey).Encode()), token).ConfigureAwait(false);
            length = await channel.ReceiveAsync(buffer, token).ConfigureAwait(false);
            if (length == 0) throw new IOException("The relay closed the connection.");
            return RelayMessage.Decode(sealer.Open(buffer.AsSpan(0, length))) switch
            {
                RelayMessage.Welcome welcome => (sealer, welcome),
                RelayMessage.Rejected rejected => throw new RelayRejectedException(rejected.Reason),
                _ => throw new InvalidDataException("Unexpected relay message.")
            };
        }
        catch { sealer.Dispose(); throw; }
    }

    public Task ListenAsync(IEnumerable<byte[]> tags, CancellationToken token = default) => SendTagsAsync(tags, part => new RelayMessage.Listen(part), token);
    public Task UnlistenAsync(IEnumerable<byte[]> tags, CancellationToken token = default) => SendTagsAsync(tags, part => new RelayMessage.Unlisten(part), token);

    private async Task SendTagsAsync(IEnumerable<byte[]> tags, Func<byte[][], RelayMessage> message, CancellationToken token)
    {
        foreach (byte[][] part in tags.Chunk(RelayMessage.MaxTags)) await SendAsync(message(part), token).ConfigureAwait(false);
    }

    /// <summary>La siguiente llamada recibida en alguna de las etiquetas que se escuchan.</summary>
    public ValueTask<RelayIncomingCall> ReceiveCallAsync(CancellationToken token = default) => _incoming.Reader.ReadAsync(token);

    /// <summary>Llama a una etiqueta y espera a que alguien la acepte.</summary>
    public async Task<RelayCircuit> CallAsync(byte[] tag, bool shareAddress = false, CancellationToken token = default)
    {
        uint id = Interlocked.Increment(ref _nextCall);
        return await WaitCircuitAsync(_calls, id, new RelayMessage.Call(id, tag, shareAddress), token).ConfigureAwait(false);
    }

    internal Task<RelayCircuit> AcceptAsync(uint id, bool shareAddress, CancellationToken token) =>
        WaitCircuitAsync(_accepting, id, new RelayMessage.Accept(id, shareAddress), token);

    internal Task SendAsync(RelayMessage message, CancellationToken token) => SendSealedAsync(message, token);

    private async Task<RelayCircuit> WaitCircuitAsync(ConcurrentDictionary<uint, TaskCompletionSource<RelayMessage.Circuit>> waiting, uint id, RelayMessage request, CancellationToken token)
    {
        var answer = new TaskCompletionSource<RelayMessage.Circuit>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!waiting.TryAdd(id, answer)) throw new InvalidOperationException("This call was already answered.");
        try
        {
            if (_receiving.IsCompleted) throw new IOException("The relay connection is closed.");
            await SendSealedAsync(request, token).ConfigureAwait(false);
            var circuit = await answer.Task.WaitAsync(token).ConfigureAwait(false);
            return await RelayCircuit.OpenAsync(_connector, circuit.Ticket, circuit.Peer, token).ConfigureAwait(false);
        }
        finally { waiting.TryRemove(id, out _); }
    }

    private async Task SendSealedAsync(RelayMessage message, CancellationToken token)
    {
        // El contador del sellado obliga a que se envíe todo lo que se sella: cancelar a medias inutiliza la conexión.
        await _sending.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_life.IsCancellationRequested, this);
            await _channel.SendAsync(_sealer.Seal(message.Encode()), _life.Token).ConfigureAwait(false);
        }
        finally { _sending.Release(); }
    }

    private async Task ReceiveAsync()
    {
        byte[] buffer = new byte[RelayChannel.MaxMessage];
        Exception? failure = null;
        try
        {
            while (true)
            {
                int length = await _channel.ReceiveAsync(buffer, _life.Token).ConfigureAwait(false);
                if (length == 0) break;
                Volatile.Write(ref _heard, Environment.TickCount64);
                switch (RelayMessage.Decode(_sealer.Open(buffer.AsSpan(0, length))))
                {
                    case RelayMessage.Ring ring: _incoming.Writer.TryWrite(new(this, ring.Id, ring.Tag)); break;
                    case RelayMessage.Circuit circuit:
                        if ((circuit.Incoming ? _accepting : _calls).TryGetValue(circuit.Id, out var ready)) ready.TrySetResult(circuit);
                        break;
                    case RelayMessage.Refused refused:
                        if ((refused.Incoming ? _accepting : _calls).TryGetValue(refused.Id, out var denied)) denied.TrySetException(new RelayRejectedException(refused.Reason));
                        break;
                    case RelayMessage.Draining: Draining = true; break;
                }
            }
        }
        catch (Exception e) when (RelayCircuit.IsClosure(e)) { failure = e; }
        finally
        {
            _incoming.Writer.TryComplete();
            foreach (var pending in _calls.Values.Concat(_accepting.Values)) pending.TrySetException(new IOException("The relay connection was lost.", failure));
        }
    }

    private async Task PingAsync()
    {
        try
        {
            while (!_receiving.IsCompleted)
            {
                await Task.Delay(PingInterval, _life.Token).ConfigureAwait(false);
                if (Environment.TickCount64 - Volatile.Read(ref _heard) > DeadAfter.TotalMilliseconds) { await _life.CancelAsync().ConfigureAwait(false); return; }
                await SendSealedAsync(new RelayMessage.Ping(), _life.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (RelayCircuit.IsClosure(e)) { }
    }

    public ValueTask DisposeAsync() { lock (_life) return new(_closed ??= CloseAsync()); }

    private async Task CloseAsync()
    {
        await _channel.DisposeAsync().ConfigureAwait(false);
        await _life.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_receiving, _pinging).ConfigureAwait(false);
        await _sending.WaitAsync().ConfigureAwait(false);
        _sealer.Dispose();
        _sending.Release();
    }
}

public sealed class RelayIncomingCall
{
    private readonly RelayClient _client;
    private readonly uint _id;
    internal RelayIncomingCall(RelayClient client, uint id, byte[] tag) => (_client, _id, Tag) = (client, id, tag);

    public byte[] Tag { get; }
    public Task<RelayCircuit> AcceptAsync(bool shareAddress = false, CancellationToken token = default) => _client.AcceptAsync(_id, shareAddress, token);
    public Task DeclineAsync(CancellationToken token = default) => _client.SendAsync(new RelayMessage.Decline(_id), token);
}
