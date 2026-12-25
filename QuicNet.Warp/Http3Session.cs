// Cliente HTTP/3 mínimo para CONNECT sobre QUIC (RFC 9114): una sesión con WARP que lleva muchas conexiones TCP.
// .NET no deja abrir un CONNECT con HttpClient. Los flujos están en Http3Session.Stream.cs.
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;

namespace QuicNet.Warp;

internal sealed partial class Http3Session : IAsyncDisposable
{
    private const long DataFrame = 0, HeadersFrame = 1;
    private const long NoError = 0x100, RequestCancelled = 0x10c;
    private const int MaxHeaderBlock = 64 * 1024;

    private readonly QuicConnection connection;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<QuicStream> control = [];
    private volatile bool closed;

    private Http3Session(QuicConnection connection) => this.connection = connection;

    internal static async Task<Http3Session> ConnectAsync(IPEndPoint server, SslClientAuthenticationOptions security, CancellationToken token)
    {
        var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = server,
            ClientAuthenticationOptions = security,
            DefaultStreamErrorCode = RequestCancelled,
            DefaultCloseErrorCode = NoError,
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 8,
            IdleTimeout = TimeSpan.FromSeconds(40),
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            InitialReceiveWindowSizes = new QuicReceiveWindowSizes
            {
                Connection = 1 << 24,
                LocallyInitiatedBidirectionalStream = 1 << 20,
                RemotelyInitiatedBidirectionalStream = 1 << 20,
                UnidirectionalStream = 1 << 16
            }
        }, token).ConfigureAwait(false);

        var session = new Http3Session(connection);
        try
        {
            // Flujo de control con un SETTINGS vacío: los valores por defecto bastan para CONNECT.
            var outbound = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, token).ConfigureAwait(false);
            session.control.Add(outbound);
            await outbound.WriteAsync(new byte[] { 0x00, 0x04, 0x00 }, token).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        _ = session.AcceptAsync();
        return session;
    }

    internal bool IsOpen => !closed;

    /// <summary>Opens a TCP connection from Cloudflare to <paramref name="authority"/> (<c>address:port</c>).</summary>
    internal async Task<Stream> OpenAsync(string authority, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        QuicStream? quic = null;
        Http3Stream? stream = null;
        try
        {
            quic = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, limit.Token).ConfigureAwait(false);
            stream = new Http3Stream(quic);
            await quic.WriteAsync(CreateRequest(authority), limit.Token).ConfigureAwait(false);
            int status = await stream.ReadStatusAsync(limit.Token).ConfigureAwait(false);
            if (status is < 200 or > 299) throw new WarpConnectException(authority, status);
            return stream;
        }
        catch (Exception ex)
        {
            if (stream != null) await stream.DisposeAsync().ConfigureAwait(false);
            // Un flujo rechazado o cancelado no estropea la sesión; lo demás sí.
            // Un rechazo del certificado del dispositivo llega aquí, al usar la sesión, como AuthenticationException.
            bool lost = ex is QuicException { QuicError: not QuicError.StreamAborted } || lifetime.IsCancellationRequested ||
                        ex is ObjectDisposedException or AuthenticationException;
            if (!lost)
            {
                if (ex is QuicException) throw new WarpConnectException(authority, 0);
                throw;
            }
            closed = true;
            throw new IOException("The WARP connection was lost.", ex);
        }
    }

    // Prefijo de sección vacío, «:method CONNECT» (estática 15) y «:authority» (nombre estático 0, valor literal).
    internal static byte[] CreateRequest(string authority)
    {
        List<byte> block = [0x00, 0x00, 0xcf, 0x50];
        Qpack.WriteInteger(block, 0, 7, Encoding.ASCII.GetByteCount(authority));
        block.AddRange(Encoding.ASCII.GetBytes(authority));

        List<byte> frame = [(byte)HeadersFrame];
        Qpack.WriteVariableInteger(frame, block.Count);
        frame.AddRange(block);
        return [.. frame];
    }

    // Los flujos de control y QPACK del servidor hay que leerlos, aunque no se use nada de ellos.
    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var stream = await connection.AcceptInboundStreamAsync(lifetime.Token).ConfigureAwait(false);
                lock (control) control.Add(stream);
                _ = DrainAsync(stream);
            }
        }
        catch (Exception ex) when (ex is QuicException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
        {
            closed = true;
        }
    }

    private async Task DrainAsync(QuicStream stream)
    {
        byte[] buffer = new byte[512];
        try
        {
            while (await stream.ReadAsync(buffer, lifetime.Token).ConfigureAwait(false) > 0) { }
        }
        catch (Exception ex) when (ex is QuicException or AuthenticationException or OperationCanceledException or ObjectDisposedException) { closed = true; }
    }

    public async ValueTask DisposeAsync()
    {
        closed = true;
        await lifetime.CancelAsync().ConfigureAwait(false);
        try { await connection.CloseAsync(NoError).ConfigureAwait(false); }
        catch (Exception ex) when (ex is QuicException or ObjectDisposedException or OperationCanceledException) { }
        QuicStream[] streams;
        lock (control) streams = [.. control];
        foreach (var stream in streams) await stream.DisposeAsync().ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }
}
