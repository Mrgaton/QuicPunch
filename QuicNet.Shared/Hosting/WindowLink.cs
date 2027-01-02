// La conexión abierta entre el núcleo y una ventana, en los dos sentidos. Lleva mensajes pequeños en JSON y el vídeo tal como
// llegó de la red, sin descodificar: lo descodifica y lo pinta la ventana.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace QuicNet.Hosting;

/// <param name="Id">Une una petición con su respuesta. Cero si no se espera ninguna.</param>
internal sealed record WindowMessage(string Type, string? Text = null, long Id = 0, string? Error = null, JsonElement? Data = null);

/// <param name="Text">En UTF-8: como texto JSON, un megabyte de comillas ocuparía seis.</param>
internal sealed record WindowClipboard(long Sequence, byte[]? Text, bool Private, bool TooLarge);

/// <summary>Los mensajes que entienden los dos lados.</summary>
internal static class WindowMessages
{
    // Del núcleo a la ventana.
    internal const string Load = "load", Show = "show", Close = "close", PickVideo = "pick-video", PickFfmpeg = "pick-ffmpeg",
        Foreground = "foreground", ReadClipboard = "clipboard-read", WriteClipboard = "clipboard-write", Layout = "video-layout", Stop = "video-stop", Detect = "video-detect",
        Options = "video-options", StreamOptions = "video-stream-options", Controlled = "video-controlled", Cursor = "video-cursor";
    // De la ventana al núcleo.
    internal const string Background = "background", Closing = "closing", Failed = "failed", Log = "log",
        Capabilities = "video-capabilities", State = "video-state", KeyFrame = "video-key-frame";
    // En cualquier sentido.
    internal const string Reply = "reply";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WindowMessage))]
[JsonSerializable(typeof(WindowClipboard))]
internal sealed partial class WindowJsonContext : JsonSerializerContext { }

internal sealed class WindowLink : IDisposable
{
    private const byte MessageKind = 1, VideoKind = 2;
    private const int HeaderBytes = 5, VideoHeaderBytes = 17, MaxFrame = 4 * 1024 * 1024;
    /// <summary>Lo que puede esperar a una ventana ocupada. Más vídeo que eso ya llegaría tarde.</summary>
    internal const int VideoBudget = 8 * 1024 * 1024;
    private readonly Stream _stream;
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private readonly ConcurrentDictionary<long, TaskCompletionSource<WindowMessage>> _pending = new();
    private long _lastId;
    private int _queuedVideo;

    internal WindowLink(Stream stream) => _stream = stream;

    internal void Send(WindowMessage message)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(message, WindowJsonContext.Default.WindowMessage);
        byte[] frame = new byte[HeaderBytes + json.Length];
        WriteHeader(frame, MessageKind);
        json.CopyTo(frame, HeaderBytes);
        _outgoing.Writer.TryWrite(frame);
    }

    internal void Send(string type, string? text = null) => Send(new WindowMessage(type, text));

    /// <summary>Falso si la ventana va retrasada: el fotograma no se envía.</summary>
    internal bool SendVideo(Guid peer, byte codec, ReadOnlySpan<byte> packet)
    {
        int length = HeaderBytes + VideoHeaderBytes + packet.Length;
        if (length > MaxFrame || Interlocked.Add(ref _queuedVideo, length) > VideoBudget)
        {
            if (length <= MaxFrame) Interlocked.Add(ref _queuedVideo, -length);
            return false;
        }
        byte[] frame = new byte[length];
        WriteHeader(frame, VideoKind);
        peer.TryWriteBytes(frame.AsSpan(HeaderBytes));
        frame[HeaderBytes + 16] = codec;
        packet.CopyTo(frame.AsSpan(HeaderBytes + VideoHeaderBytes));
        if (_outgoing.Writer.TryWrite(frame)) return true;
        Interlocked.Add(ref _queuedVideo, -length);
        return false;
    }

    private static void WriteHeader(byte[] frame, byte kind)
    {
        BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length - HeaderBytes);
        frame[4] = kind;
    }

    /// <summary>Espera la respuesta del otro lado. Si este falla, lanza lo mismo que habría lanzado aquí.</summary>
    internal async Task<WindowMessage> RequestAsync(string type, string? text = null, JsonElement? data = null, CancellationToken token = default)
    {
        long id = Interlocked.Increment(ref _lastId);
        var reply = new TaskCompletionSource<WindowMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            Send(new WindowMessage(type, text, id, Data: data));
            if (_outgoing.Reader.Completion.IsCompleted) throw new IOException("La ventana se ha cerrado.");
            var answer = await reply.Task.WaitAsync(token).ConfigureAwait(false);
            if (answer.Error is not { } error) return answer;
            throw answer.Text == nameof(ArgumentException) ? new ArgumentException(error) : new InvalidOperationException(error);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    /// <summary>Atiende una petición y contesta, también si falla. No retrasa lo que llega después.</summary>
    internal async Task AnswerAsync(WindowMessage request, Func<Task<(string? Text, JsonElement? Data)>> work)
    {
        try
        {
            var (text, data) = await work().ConfigureAwait(false);
            Send(new WindowMessage(WindowMessages.Reply, text, request.Id, Data: data));
        }
        catch (Exception ex)
        {
            Send(new WindowMessage(WindowMessages.Reply, ex is ArgumentException ? nameof(ArgumentException) : null, request.Id, ex.Message));
        }
    }

    /// <summary>Envía y recibe hasta que se corte la conexión. No lanza por un corte.</summary>
    internal async Task RunAsync(Action<WindowMessage> received, Action<Guid, byte, byte[]>? video, CancellationToken stop)
    {
        // Escribir no depende de «stop»: lo último que se dijo, como una despedida, todavía tiene que salir.
        using var ended = new CancellationTokenSource();
        Task writing = WriteAsync(ended.Token);
        try { await ReadAsync(received, video, stop).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        finally
        {
            _outgoing.Writer.TryComplete();
            try { await writing.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch (TimeoutException) { }
            await ended.CancelAsync().ConfigureAwait(false);
            foreach (var reply in _pending.Values) reply.TrySetException(new IOException("La ventana se ha cerrado."));
        }
    }

    private async Task ReadAsync(Action<WindowMessage> received, Action<Guid, byte, byte[]>? video, CancellationToken stop)
    {
        byte[] header = new byte[HeaderBytes];
        while (true)
        {
            await _stream.ReadExactlyAsync(header, stop).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is <= 0 or > MaxFrame) throw new IOException("Mensaje de ventana no válido.");
            if (header[4] == VideoKind && length > VideoHeaderBytes)
            {
                byte[] start = new byte[VideoHeaderBytes], packet = new byte[length - VideoHeaderBytes];
                await _stream.ReadExactlyAsync(start, stop).ConfigureAwait(false);
                await _stream.ReadExactlyAsync(packet, stop).ConfigureAwait(false);
                video?.Invoke(new Guid(start.AsSpan(0, 16)), start[16], packet);
                continue;
            }
            byte[] json = new byte[length];
            await _stream.ReadExactlyAsync(json, stop).ConfigureAwait(false);
            WindowMessage? message;
            try { message = header[4] == MessageKind ? JsonSerializer.Deserialize(json, WindowJsonContext.Default.WindowMessage) : null; }
            catch (JsonException) { throw new IOException("Mensaje de ventana no válido."); }
            if (message?.Type == null) continue;
            if (message.Type == WindowMessages.Reply)
            {
                if (_pending.TryGetValue(message.Id, out var reply)) reply.TrySetResult(message);
            }
            else received(message);
        }
    }

    private async Task WriteAsync(CancellationToken stop)
    {
        try
        {
            await foreach (byte[] frame in _outgoing.Reader.ReadAllAsync(stop).ConfigureAwait(false))
            {
                await _stream.WriteAsync(frame, stop).ConfigureAwait(false);
                if (frame[4] == VideoKind) Interlocked.Add(ref _queuedVideo, -frame.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Quien lee se entera del corte; aquí solo queda no guardar más.
            _outgoing.Writer.TryComplete();
            while (_outgoing.Reader.TryRead(out _)) { }
        }
    }

    /// <summary>Termina lo que haya en curso: el otro lado ve el corte.</summary>
    public void Dispose()
    {
        _outgoing.Writer.TryComplete();
        _stream.Dispose();
    }
}
