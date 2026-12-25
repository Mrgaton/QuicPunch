// Salida a Internet a través de un contacto: este lado la usa como un túnel más del encaminamiento por aplicación.
using System.Buffers.Binary;
using System.Text;
using QuicNet.Routing;
using QuicPunch.Multiplexer;
using QuicConnection = QuicPunch.QuicConnection;

namespace QuicNet.Protocols;

/// <summary>
/// Sends an application's connections to a contact over QuicNet's encrypted QUIC connection; they reach the
/// Internet from there, and the names are resolved there. Without that connection nothing goes out. TCP only.
/// </summary>
public sealed class PeerTunnel(Func<CancellationToken, ValueTask<QuicPeerMultiplexer?>> contact) : IAppTunnel, IAsyncDisposable
{
    private readonly SemaphoreSlim opening = new(1, 1);
    private (QuicConnection Connection, Stream Control)? session;
    private bool disposed;

    public string Name { get; init; } = "peer";
    public bool EncryptsTransport => true;

    public async ValueTask<TunnelConnection> ConnectAsync(string host, int port, CancellationToken token)
    {
        byte[] name = Encoding.UTF8.GetBytes(host);
        if (name.Length is 0 or > 255) throw new ArgumentException("Host name too long.", nameof(host));
        byte[] request = new byte[name.Length + 3];
        request[0] = (byte)name.Length;
        name.CopyTo(request, 1);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(1 + name.Length), checked((ushort)port));

        for (bool retry = true; ; retry = false)
        {
            var current = await GetSessionAsync(token).ConfigureAwait(false);
            Stream? stream = null;
            try
            {
                var opened = await current.OpenOutboundStreamAsync(QuicPunch.QuicStreamType.Bidirectional, token).ConfigureAwait(false);
                stream = opened;
                await opened.WriteAsync(request, token).ConfigureAwait(false);
                byte[] status = new byte[1];
                await opened.ReadExactlyAsync(status, token).ConfigureAwait(false);
                if (status[0] == ExitTunnelHandler.Opened) return new TunnelConnection(opened, opened.CompleteWrites);
                await opened.DisposeAsync().ConfigureAwait(false);
                throw status[0] == ExitTunnelHandler.Refused
                    ? new TunnelRefusedException($"The contact does not allow {host}:{port}.")
                    : new IOException($"The contact could not connect to {host}:{port}.");
            }
            catch (Exception ex) when (stream == null && retry && ex is IOException or ObjectDisposedException or InvalidOperationException
                                        or System.Net.Quic.QuicException)
            {
                // La sesión había muerto sin saberlo: una nueva, una sola vez.
                await DropAsync(current).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<QuicConnection> GetSessionAsync(CancellationToken token)
    {
        await opening.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session is { } open) return open.Connection;
            var multiplexer = await contact(token).ConfigureAwait(false);
            if (multiplexer is not { IsDisposed: false }) throw new IOException("The contact is not connected.");
            QuicConnection? connection = null;
            try
            {
                connection = await multiplexer.OpenVirtualSessionAsync(ExitTunnelHandler.Id, token).ConfigureAwait(false);
                var control = await connection.OpenOutboundStreamAsync(QuicPunch.QuicStreamType.Bidirectional, token).ConfigureAwait(false);
                byte[] hello = [ExitTunnelHandler.Version];
                await control.WriteAsync(hello, token).ConfigureAwait(false);
                await control.ReadExactlyAsync(hello, token).ConfigureAwait(false);
                session = (connection, control);
                return connection;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
                throw new TunnelRefusedException("The contact does not offer an exit to this device: " + ex.Message);
            }
        }
        finally { opening.Release(); }
    }

    private async Task DropAsync(QuicConnection broken)
    {
        await opening.WaitAsync().ConfigureAwait(false);
        try
        {
            if (session is not { } open || open.Connection != broken) return;
            session = null;
            await open.Control.DisposeAsync().ConfigureAwait(false);
            await open.Connection.DisposeAsync().ConfigureAwait(false);
        }
        finally { opening.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        if (session is { } open) await DropAsync(open.Connection).ConfigureAwait(false);
    }
}
