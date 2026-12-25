// Canales sobre peticiones HTTP corrientes, para redes que no dejan pasar WebSocket. /u/{sesión} y /d/{sesión} son una
// subida y una bajada que no terminan; con un número detrás, peticiones cortas que se repiten.
using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Http.Features;

namespace QuicNet.Relay;

internal sealed class HttpSessions(RelayServer server, RelayLimits limits)
{
    private readonly AddressLimiter _uploads = new(limits.ChannelsPerAddress);
    private static readonly TimeSpan PairTime = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, StreamSession> _streams = new();
    private readonly ConcurrentDictionary<string, PollingServerChannel> _polling = new();

    private sealed class StreamSession
    {
        internal readonly TaskCompletionSource<Stream> Upload = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Downloading;
    }

    private static bool Valid(string session) => session.Length == 22 && System.Buffers.Text.Base64Url.IsValid(session);

    private static void Prepare(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/octet-stream";
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = null;
        // Un canal en reposo no es un cliente lento.
        if (context.Features.Get<Microsoft.AspNetCore.Server.Kestrel.Core.Features.IHttpMinRequestBodyDataRateFeature>() is { } upload) upload.MinDataRate = null;
        if (context.Features.Get<Microsoft.AspNetCore.Server.Kestrel.Core.Features.IHttpMinResponseDataRateFeature>() is { } download) download.MinDataRate = null;
    }

    internal async Task UploadAsync(HttpContext context, string id)
    {
        if (!Valid(id) || !server.HasRoom(_streams.Count)) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        var address = server.AddressOf(context);
        if (!_uploads.TryTake(address)) { context.Response.StatusCode = StatusCodes.Status429TooManyRequests; return; }
        bool paired = false;
        try
        {
            Prepare(context);
            var session = _streams.GetOrAdd(id, _ => new());
            if (!(paired = session.Upload.TrySetResult(context.Request.Body))) { context.Response.StatusCode = StatusCodes.Status409Conflict; return; }
            // La bajada es la que atiende el canal. Si no llega a tiempo, no queda nada pendiente.
            await Task.WhenAny(session.Done.Task, Task.Delay(PairTime, context.RequestAborted)).ConfigureAwait(false);
            if (Volatile.Read(ref session.Downloading) != 0) await session.Done.Task.ConfigureAwait(false);
        }
        finally
        {
            if (paired) _streams.TryRemove(id, out _);
            _uploads.Release(address);
        }
    }

    internal async Task DownloadAsync(HttpContext context, string id)
    {
        if (!Valid(id) || !server.HasRoom(_streams.Count)) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        var session = _streams.GetOrAdd(id, _ => new());
        if (Interlocked.Exchange(ref session.Downloading, 1) != 0) { context.Response.StatusCode = StatusCodes.Status409Conflict; return; }
        try
        {
            if (!server.TryEnter(context, out var address)) return;
            try
            {
                Prepare(context);
                context.Response.Headers["X-Accel-Buffering"] = "no";
                await context.Response.StartAsync(context.RequestAborted).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                var upload = await session.Upload.Task.WaitAsync(PairTime, context.RequestAborted).ConfigureAwait(false);
                await server.RunAsync(new StreamChannel(upload, context.Response.Body, () => { context.Abort(); return Task.CompletedTask; }), address, context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TimeoutException || RelayCircuit.IsClosure(e)) { context.Abort(); }
            finally { server.Leave(address); }
        }
        finally
        {
            session.Done.TrySetResult();
            _streams.TryRemove(id, out _);
        }
    }

    internal async Task PollAsync(HttpContext context, string id, bool upload)
    {
        if (!Valid(id) || !uint.TryParse(context.Request.RouteValues["number"] as string, System.Globalization.NumberStyles.None, null, out uint number))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!_polling.TryGetValue(id, out var channel))
        {
            // Solo la primera petición crea la sesión: una repetida de otra ya cerrada no debe revivirla.
            if (number != 0) { context.Response.StatusCode = StatusCodes.Status410Gone; return; }
            if (!server.HasRoom(_polling.Count) || !server.TryEnter(context, out var address)) { if (!context.Response.HasStarted && context.Response.StatusCode == 200) context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }
            var created = new PollingServerChannel();
            channel = _polling.GetOrAdd(id, created);
            if (channel == created) _ = ServeAsync(id, created, address);
            else server.Leave(address);
        }
        Prepare(context);
        try
        {
            if (upload)
            {
                using var body = new MemoryStream();
                byte[] part = ArrayPool<byte>.Shared.Rent(16 * 1024);
                try
                {
                    int read;
                    while ((read = await context.Request.Body.ReadAsync(part, context.RequestAborted).ConfigureAwait(false)) > 0)
                    {
                        if (body.Length + read > PollingChannel.MaxBatch) { context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge; return; }
                        body.Write(part, 0, read);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(part); }
                context.Response.StatusCode = await channel.PutAsync(number, body.GetBuffer().AsMemory(0, (int)body.Length), context.RequestAborted).ConfigureAwait(false);
            }
            else
            {
                var (status, batch) = await channel.TakeAsync(number, context.RequestAborted).ConfigureAwait(false);
                context.Response.StatusCode = status;
                context.Response.ContentLength = batch.Length;
                await context.Response.Body.WriteAsync(batch, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (RelayCircuit.IsClosure(e)) { if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status410Gone; }
    }

    private async Task ServeAsync(string id, PollingServerChannel channel, IPAddress address)
    {
        await Task.Yield();
        try { await server.RunAsync(channel, address, channel.Closing).ConfigureAwait(false); }
        finally
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            server.Leave(address);
            // Un momento más, para que el cliente recoja lo último y sepa que terminó.
            await Task.Delay(2000).ConfigureAwait(false);
            _polling.TryRemove(id, out _);
        }
    }

    internal void Maintain(long now)
    {
        foreach (var channel in _polling.Values) if (channel.Abandoned(now)) _ = channel.DisposeAsync().AsTask();
    }
}

internal sealed class PollingServerChannel : RelayChannel
{
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(15);
    private const int AbandonedAfter = 40_000;
    private readonly Pipe _incoming = new(new PipeOptions(pauseWriterThreshold: 2 * PollingChannel.MaxBatch, resumeWriterThreshold: PollingChannel.MaxBatch));
    private readonly Pipe _outgoing = new(new PipeOptions(pauseWriterThreshold: PollingChannel.MaxBatch, resumeWriterThreshold: PollingChannel.MaxBatch / 2));
    private readonly SemaphoreSlim _putting = new(1, 1), _taking = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private readonly byte[] _frame = new byte[MaxMessage + 2];
    private readonly Stream _reader;
    private byte[] _last = [];
    private uint _nextPut, _nextTake;
    private long _seen = Environment.TickCount64;

    internal PollingServerChannel() => _reader = _incoming.Reader.AsStream();
    internal CancellationToken Closing => _closing.Token;
    internal bool Abandoned(long now) => now - Volatile.Read(ref _seen) > AbandonedAfter;
    public override string Transport => "polling";

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken token)
    {
        int length = StreamChannel.Frame(message.Span, _frame);
        await _outgoing.Writer.WriteAsync(_frame.AsMemory(0, length), token).ConfigureAwait(false);
    }

    public override ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken token) => StreamChannel.ReadFrameAsync(_reader, buffer, token);

    internal async Task<int> PutAsync(uint number, ReadOnlyMemory<byte> batch, CancellationToken token)
    {
        Volatile.Write(ref _seen, Environment.TickCount64);
        await _putting.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_closing.IsCancellationRequested) return StatusCodes.Status410Gone;
            if (_nextPut > 0 && number == _nextPut - 1) return StatusCodes.Status200OK; // Repetido: ya está.
            if (number != _nextPut) return StatusCodes.Status400BadRequest;
            // Se cuenta antes de esperar: si la petición se corta aquí, los datos ya están dentro y repetirlos los duplicaría.
            _nextPut++;
            if (batch.IsEmpty) { await _incoming.Writer.CompleteAsync().ConfigureAwait(false); return StatusCodes.Status200OK; }
            await _incoming.Writer.WriteAsync(batch, _closing.Token).ConfigureAwait(false);
            return StatusCodes.Status200OK;
        }
        finally { _putting.Release(); }
    }

    internal async Task<(int Status, byte[] Batch)> TakeAsync(uint number, CancellationToken token)
    {
        Volatile.Write(ref _seen, Environment.TickCount64);
        await _taking.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_nextTake > 0 && number == _nextTake - 1) return (StatusCodes.Status200OK, _last);
            if (number != _nextTake) return (StatusCodes.Status400BadRequest, []);
            byte[] batch = [];
            using var hold = CancellationTokenSource.CreateLinkedTokenSource(token);
            hold.CancelAfter(Hold);
            try
            {
                var read = await _outgoing.Reader.ReadAsync(hold.Token).ConfigureAwait(false);
                batch = read.Buffer.Slice(0, Math.Min(read.Buffer.Length, PollingChannel.MaxBatch)).ToArray();
                _outgoing.Reader.AdvanceTo(read.Buffer.GetPosition(batch.Length));
                if (batch.Length == 0 && read.IsCompleted) return (StatusCodes.Status410Gone, []);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { } // Nada nuevo: respuesta vacía.
            _last = batch;
            _nextTake++;
            return (StatusCodes.Status200OK, batch);
        }
        finally { Volatile.Write(ref _seen, Environment.TickCount64); _taking.Release(); }
    }

    protected override async Task CloseAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        await _outgoing.Writer.CompleteAsync().ConfigureAwait(false);
        await _incoming.Writer.CompleteAsync().ConfigureAwait(false);
    }
}
