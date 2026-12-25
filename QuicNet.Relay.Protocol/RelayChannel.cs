// Un canal entrega mensajes enteros y en orden entre un equipo y el relé, viajen como viajen: en un WebSocket, en una
// petición y una respuesta HTTP que no terminan, o en peticiones cortas repetidas.
using System.Buffers.Binary;
using System.Net.WebSockets;

namespace QuicNet.Relay;

public abstract class RelayChannel : IAsyncDisposable
{
    public const int MaxMessage = 16 * 1024;
    public abstract string Transport { get; }
    /// <summary>Un solo envío a la vez.</summary>
    public abstract ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken token);
    /// <summary>Un mensaje completo, o 0 si el otro lado cerró. El búfer debe admitir <see cref="MaxMessage"/>.</summary>
    public abstract ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken token);
    protected abstract Task CloseAsync();

    private readonly object _gate = new();
    private Task? _closed;
    /// <summary>Puede llamarse varias veces, también a la vez: cierra una sola vez y todas esperan.</summary>
    public ValueTask DisposeAsync() { lock (_gate) return new(_closed ??= CloseAsync()); }
}

internal sealed class WebSocketChannel(WebSocket socket) : RelayChannel
{
    public override string Transport => "websocket";

    public override ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken token) =>
        socket.SendAsync(message, WebSocketMessageType.Binary, true, token);

    public override async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken token)
    {
        int length = 0;
        while (true)
        {
            if (length >= MaxMessage) throw new InvalidDataException("Relay message too long.");
            var result = await socket.ReceiveAsync(buffer[length..MaxMessage], token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return 0;
            if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Unexpected text message.");
            length += result.Count;
            // Un mensaje vacío no significa cierre: se ignora.
            if (result.EndOfMessage && length > 0) return length;
        }
    }

    protected override async Task CloseAsync()
    {
        using var stop = new CancellationTokenSource(500);
        try { if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stop.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
        socket.Dispose();
    }
}

/// <summary>Mensajes con su largo delante sobre dos flujos HTTP, uno por sentido.</summary>
internal sealed class StreamChannel(Stream receive, Stream send, Func<Task> close) : RelayChannel
{
    private readonly byte[] _frame = new byte[MaxMessage + 2];
    public override string Transport => "stream";

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken token)
    {
        int length = Frame(message.Span, _frame);
        await send.WriteAsync(_frame.AsMemory(0, length), token).ConfigureAwait(false);
        await send.FlushAsync(token).ConfigureAwait(false);
    }

    public override ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken token) => ReadFrameAsync(receive, buffer, token);

    internal static int Frame(ReadOnlySpan<byte> message, Span<byte> destination)
    {
        if (message.Length is 0 or > MaxMessage) throw new InvalidDataException("Invalid relay message length.");
        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)message.Length);
        message.CopyTo(destination[2..]);
        return message.Length + 2;
    }

    internal static async ValueTask<int> ReadFrameAsync(Stream source, Memory<byte> buffer, CancellationToken token)
    {
        int header = await source.ReadAtLeastAsync(buffer[..2], 2, throwOnEndOfStream: false, token).ConfigureAwait(false);
        if (header == 0) return 0;
        if (header < 2) throw new EndOfStreamException();
        int length = BinaryPrimitives.ReadUInt16BigEndian(buffer.Span);
        if (length is 0 or > MaxMessage) throw new InvalidDataException("Invalid relay message length.");
        await source.ReadExactlyAsync(buffer[..length], token).ConfigureAwait(false);
        return length;
    }

    protected override Task CloseAsync() => close();
}
