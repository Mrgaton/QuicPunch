// El SOCKS5 interno de WarpRouting (RFC 1928 y 1929): solo CONNECT, con contraseña y solo en 127.0.0.1.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace QuicNet.Warp;

public sealed partial class WarpRouting
{
    private const byte Succeeded = 0, Failed = 1, HostUnreachable = 4, Refused = 5, NotSupported = 7;
    private static readonly TimeSpan Handshake = TimeSpan.FromSeconds(10);

    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var local = client.GetStream();
                string host;
                int port;
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    limit.CancelAfter(Handshake);
                    if (await ReadRequestAsync(local, limit.Token).ConfigureAwait(false) is not { } request) return;
                    (host, port) = request;
                }

                Stream remote;
                Action completeWrites;
                try { (remote, completeWrites) = await ConnectUpstreamAsync(host, port, stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    byte reason = ex is WarpConnectException ? Refused : ex is SocketException ? HostUnreachable : Failed;
                    await ReplyAsync(local, reason, stop.Token).ConfigureAwait(false);
                    return;
                }

                await using (remote)
                {
                    await ReplyAsync(local, Succeeded, stop.Token).ConfigureAwait(false);
                    await RelayAsync(client.Client, local, remote, completeWrites, stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    // Devuelve el destino, o null si lo que llega no es un CONNECT autenticado.
    private async Task<(string Host, int Port)?> ReadRequestAsync(Stream local, CancellationToken token)
    {
        byte[] buffer = new byte[520];
        await local.ReadExactlyAsync(buffer.AsMemory(0, 2), token).ConfigureAwait(false);
        if (buffer[0] != 5) return null;
        int methods = buffer[1];
        await local.ReadExactlyAsync(buffer.AsMemory(0, methods), token).ConfigureAwait(false);
        bool offered = buffer.AsSpan(0, methods).Contains((byte)2);
        await local.WriteAsync(new byte[] { 5, offered ? (byte)2 : (byte)0xff }, token).ConfigureAwait(false);
        if (!offered) return null;

        string user = await ReadTextAsync(2).ConfigureAwait(false);
        string password = await ReadTextAsync(1).ConfigureAwait(false);
        bool valid = user == Credential.UserName &&
                     CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(Credential.Password));
        await local.WriteAsync(new byte[] { 1, valid ? (byte)0 : (byte)1 }, token).ConfigureAwait(false);
        if (!valid) return null;

        await local.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
        var (command, type) = (buffer[1], buffer[3]);
        string host;
        if (type == 3) host = await ReadTextAsync(1).ConfigureAwait(false);
        else if (type is 1 or 4)
        {
            int length = type == 1 ? 4 : 16;
            await local.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
            host = new IPAddress(buffer.AsSpan(0, length)).ToString();
        }
        else return null;
        await local.ReadExactlyAsync(buffer.AsMemory(0, 2), token).ConfigureAwait(false);
        int port = BinaryPrimitives.ReadUInt16BigEndian(buffer);

        if (command == 1 && port > 0 && host.Length > 0) return (host, port);
        await ReplyAsync(local, NotSupported, token).ConfigureAwait(false);
        return null;

        // Lee «longitud y texto», saltando antes los octetos fijos que la preceden.
        async Task<string> ReadTextAsync(int prefix)
        {
            await local.ReadExactlyAsync(buffer.AsMemory(0, prefix), token).ConfigureAwait(false);
            int length = buffer[prefix - 1];
            await local.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
            return Encoding.UTF8.GetString(buffer, 0, length);
        }
    }

    private static ValueTask ReplyAsync(Stream local, byte reply, CancellationToken token) =>
        local.WriteAsync(new byte[] { 5, reply, 0, 1, 0, 0, 0, 0, 0, 0 }, token);

    internal async Task<(Stream Stream, Action CompleteWrites)> ConnectUpstreamAsync(string host, int port, CancellationToken token)
    {
        try
        {
            var stream = await warp.ConnectAsync(host, port, token).ConfigureAwait(false);
            return (stream, () => (stream as IHalfClose)?.CompleteWrites());
        }
        catch (Exception ex) when (options.FallbackToDirect && ex is not WarpConnectException &&
                                   ex is IOException or TimeoutException or PlatformNotSupportedException)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(host, port, token).ConfigureAwait(false);
                return (new NetworkStream(socket, ownsSocket: true), () => socket.Shutdown(SocketShutdown.Send));
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    // Cada sentido termina por su cuenta, para respetar los cierres a medias; un error corta los dos.
    internal static async Task RelayAsync(Socket socket, Stream local, Stream remote, Action completeWrites, CancellationToken token)
    {
        using var broken = CancellationTokenSource.CreateLinkedTokenSource(token);
        await Task.WhenAll(
            PumpAsync(local, remote, completeWrites),
            PumpAsync(remote, local, () => socket.Shutdown(SocketShutdown.Send))).ConfigureAwait(false);

        async Task PumpAsync(Stream from, Stream to, Action finished)
        {
            try
            {
                await from.CopyToAsync(to, broken.Token).ConfigureAwait(false);
                finished();
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                await broken.CancelAsync().ConfigureAwait(false);
            }
        }
    }
}
