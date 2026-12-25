// Abre canales hacia un relé probando los transportes de mejor a peor. No crea sockets: usa el cliente HTTP que le dan,
// que es donde se decide si se sale directamente, por un proxy o no se sale.
using System.Buffers.Text;
using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;

namespace QuicNet.Relay;

public enum RelayTransport { WebSocket, Stream, Polling }

/// <param name="Address">Raíz del relé, por ejemplo https://relay.example/ .</param>
/// <param name="Id">Huella de sus claves. Es lo que lo identifica; el certificado web no se tiene en cuenta aquí.</param>
public sealed record RelayEndpoint(Uri Address, byte[] Id);

internal sealed class RelayConnector(RelayEndpoint endpoint, HttpMessageInvoker http)
{
    private static readonly TimeSpan Stagger = TimeSpan.FromSeconds(1.5), Patience = TimeSpan.FromSeconds(15);
    private RelayTransport? _known;

    internal IReadOnlyList<RelayTransport> Allowed { get; init; } = [RelayTransport.WebSocket, RelayTransport.Stream, RelayTransport.Polling];

    /// <summary>
    /// Abre un canal y ejecuta el saludo sobre él. Gana el primer transporte cuyo saludo termina: que la conexión se abra no
    /// basta, porque un inspector puede aceptarla y no entregar nada. Los siguientes empiezan al fallar el anterior o al tardar.
    /// </summary>
    internal async Task<(RelayChannel Channel, T Result)> ConnectAsync<T>(Func<RelayChannel, CancellationToken, Task<T>> handshake, CancellationToken token)
    {
        // Una vez que uno ha funcionado no se prueban más: dos a la vez con el mismo billete se estorbarían.
        RelayTransport[] order = _known is { } known ? [known] : [.. Allowed];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(Patience);
        var running = new Dictionary<Task<(RelayChannel, T)>, RelayTransport>();
        Exception? failure = null;
        int next = 0;
        try
        {
            while (next < order.Length || running.Count > 0)
            {
                if (next < order.Length)
                {
                    var transport = order[next++];
                    running.Add(TryAsync(transport, handshake, stop.Token), transport);
                }
                Task any = Task.WhenAny(running.Keys);
                if (next < order.Length) await Task.WhenAny(any, Task.Delay(Stagger, stop.Token)).ConfigureAwait(false);
                else await any.ConfigureAwait(false);
                foreach (var (attempt, transport) in running.Where(pair => pair.Key.IsCompleted).ToArray())
                {
                    running.Remove(attempt);
                    if (attempt.IsCompletedSuccessfully) { _known = transport; return attempt.Result; }
                    var error = attempt.Exception?.InnerException;
                    // El relé contestó que no: otro transporte daría la misma respuesta.
                    if (error is RelayRejectedException) throw error;
                    if (error is not OperationCanceledException) failure = error ?? failure;
                }
                token.ThrowIfCancellationRequested();
                if (stop.IsCancellationRequested) break;
            }
            throw new IOException("Could not reach the relay.", failure);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            foreach (var attempt in running.Keys)
                _ = attempt.ContinueWith(static async task =>
                {
                    if (task.IsCompletedSuccessfully) await task.Result.Item1.DisposeAsync().ConfigureAwait(false);
                    else _ = task.Exception;
                }, TaskScheduler.Default);
        }
    }

    private async Task<(RelayChannel, T)> TryAsync<T>(RelayTransport transport, Func<RelayChannel, CancellationToken, Task<T>> handshake, CancellationToken token)
    {
        var channel = await OpenAsync(transport, token).ConfigureAwait(false);
        try { return (channel, await handshake(channel, token).ConfigureAwait(false)); }
        catch
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<RelayChannel> OpenAsync(RelayTransport transport, CancellationToken token)
    {
        if (transport == RelayTransport.WebSocket)
        {
            var socket = new ClientWebSocket();
            try
            {
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                await socket.ConnectAsync(new UriBuilder(new Uri(endpoint.Address, "ws")) { Scheme = endpoint.Address.Scheme == "http" ? "ws" : "wss" }.Uri, http, token).ConfigureAwait(false);
                return new WebSocketChannel(socket);
            }
            catch { socket.Dispose(); throw; }
        }
        string session = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        if (transport == RelayTransport.Polling) return new PollingChannel(http, endpoint.Address, session);

        var life = new CancellationTokenSource();
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 64 * 1024, resumeWriterThreshold: 32 * 1024));
        var upload = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.Address, "u/" + session)) { Content = new EndlessContent(pipe.Reader) };
        var sending = SendAsync(upload, life.Token);
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
            // Si alguien contesta ya a la subida, que no debía terminar, este transporte no vale: no hay que esperar a la bajada.
            _ = sending.ContinueWith(_ => { try { opening.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
            var download = await SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint.Address, "d/" + session)), opening.Token).ConfigureAwait(false);
            download.EnsureSuccessStatusCode();
            return new StreamChannel(await download.Content.ReadAsStreamAsync(token).ConfigureAwait(false), pipe.Writer.AsStream(), CloseAsync);

            async Task CloseAsync()
            {
                await pipe.Writer.CompleteAsync().ConfigureAwait(false);
                life.CancelAfter(500);
                await Swallow(sending).ConfigureAwait(false);
                await life.CancelAsync().ConfigureAwait(false);
                download.Dispose();
                life.Dispose();
            }
        }
        catch
        {
            await life.CancelAsync().ConfigureAwait(false);
            await Swallow(sending).ConfigureAwait(false);
            life.Dispose();
            throw;
        }
    }

    private static async Task Swallow(Task<HttpResponseMessage> request)
    {
        try { (await request.ConfigureAwait(false)).Dispose(); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException) { }
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        request.Version = HttpVersion.Version20;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        return http.SendAsync(request, token);
    }

    // Se envía según se va escribiendo, sin largo declarado.
    private sealed class EndlessContent(PipeReader source) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, default);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            await stream.FlushAsync(token).ConfigureAwait(false);
            while (true)
            {
                var read = await source.ReadAsync(token).ConfigureAwait(false);
                foreach (var part in read.Buffer) await stream.WriteAsync(part, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                source.AdvanceTo(read.Buffer.End);
                if (read.IsCompleted) return;
            }
        }
    }
}

/// <summary>
/// Peticiones cortas numeradas. Cada una termina, así que pasa por inspectores que retienen la respuesta hasta tenerla
/// entera. Lo que se acumula mientras una petición viaja sale junto en la siguiente.
/// </summary>
internal sealed class PollingChannel : RelayChannel
{
    internal const int MaxBatch = 64 * 1024;
    private static readonly TimeSpan RequestTime = TimeSpan.FromSeconds(30); // El relé contesta como tarde a los 15.
    private readonly HttpMessageInvoker _http;
    private readonly Uri _root;
    private readonly string _session;
    private readonly CancellationTokenSource _life = new();
    private readonly Pipe _outgoing = new(new PipeOptions(pauseWriterThreshold: MaxBatch, resumeWriterThreshold: MaxBatch / 2));
    private readonly Pipe _incoming = new(new PipeOptions(pauseWriterThreshold: MaxBatch * 2, resumeWriterThreshold: MaxBatch));
    private readonly byte[] _frame = new byte[MaxMessage + 2];
    private readonly Task _up, _down;
    private readonly Stream _reader;

    internal PollingChannel(HttpMessageInvoker http, Uri root, string session)
    {
        (_http, _root, _session) = (http, root, session);
        _reader = _incoming.Reader.AsStream();
        _up = UploadAsync();
        _down = DownloadAsync();
    }

    public override string Transport => "polling";

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken token)
    {
        int length = StreamChannel.Frame(message.Span, _frame);
        if ((await _outgoing.Writer.WriteAsync(_frame.AsMemory(0, length), token).ConfigureAwait(false)).IsCompleted) throw new IOException("The relay closed the session.");
    }

    public override ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken token) => StreamChannel.ReadFrameAsync(_reader, buffer, token);

    private async Task UploadAsync()
    {
        Exception? failure = null;
        try
        {
            for (uint number = 0; ; number++)
            {
                var read = await _outgoing.Reader.ReadAsync(_life.Token).ConfigureAwait(false);
                byte[] batch = System.Buffers.BuffersExtensions.ToArray(read.Buffer.Slice(0, Math.Min(read.Buffer.Length, MaxBatch)));
                await RequestAsync(HttpMethod.Post, $"u/{_session}/{number}", batch).ConfigureAwait(false);
                if (batch.Length == 0) return; // Un envío vacío despide la sesión: sin él, el relé tardaría en darse cuenta.
                _outgoing.Reader.AdvanceTo(read.Buffer.GetPosition(batch.Length));
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { failure = e; }
        finally { await _outgoing.Reader.CompleteAsync(failure).ConfigureAwait(false); }
    }

    private async Task DownloadAsync()
    {
        Exception? failure = null;
        try
        {
            for (uint number = 0; ; number++)
            {
                byte[]? batch = await RequestAsync(HttpMethod.Get, $"d/{_session}/{number}", null).ConfigureAwait(false);
                if (batch == null) return; // El relé dio la sesión por terminada.
                if (batch.Length > 0) await _incoming.Writer.WriteAsync(batch, _life.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { failure = _life.IsCancellationRequested ? null : e; }
        finally { await _incoming.Writer.CompleteAsync(failure).ConfigureAwait(false); }
    }

    // El número hace segura la repetición: el relé descarta un envío ya recibido y vuelve a entregar la última respuesta.
    private async Task<byte[]?> RequestAsync(HttpMethod method, string path, byte[]? body)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var time = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            time.CancelAfter(RequestTime);
            try
            {
                using var request = new HttpRequestMessage(method, new Uri(_root, path)) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
                if (body != null) request.Content = new ByteArrayContent(body);
                using var response = await _http.SendAsync(request, time.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Gone) return null;
                if ((int)response.StatusCode < 500) response.EnsureSuccessStatusCode();
                if (response.IsSuccessStatusCode) return await response.Content.ReadAsByteArrayAsync(time.Token).ConfigureAwait(false);
                if (attempt >= 2) response.EnsureSuccessStatusCode();
            }
            catch (Exception e) when (attempt < 2 && !_life.IsCancellationRequested && e is (IOException or OperationCanceledException or HttpRequestException { StatusCode: null })) { }
            await Task.Delay(200 << attempt, _life.Token).ConfigureAwait(false);
        }
    }

    protected override async Task CloseAsync()
    {
        await _outgoing.Writer.CompleteAsync().ConfigureAwait(false);
        await Task.WhenAny(_up, Task.Delay(500)).ConfigureAwait(false);
        await _life.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_up, _down).ConfigureAwait(false);
        _life.Dispose();
    }
}
