// Salida por un proxy SOCKS5 ya existente, como el de Tor. Los nombres se resuelven en el otro extremo.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace QuicNet.Routing;

public sealed class Socks5Tunnel(IPEndPoint server) : IAppTunnel
{
    public required string Name { get; init; }

    /// <summary>Tor encrypts up to its exit; a plain SOCKS5 server does not.</summary>
    public bool EncryptsTransport { get; init; }

    public string? UserName { get; init; }
    public string? Password { get; init; }

    public async ValueTask<TunnelConnection> ConnectAsync(string host, int port, CancellationToken token)
    {
        var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(server, token).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            await HandshakeAsync(stream, host, port, token).ConfigureAwait(false);
            return new TunnelConnection(stream, () => socket.Shutdown(SocketShutdown.Send));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task HandshakeAsync(Stream stream, string host, int port, CancellationToken token)
    {
        byte[] reply = new byte[262];
        byte method = UserName == null ? (byte)0 : (byte)2;
        await stream.WriteAsync(new byte[] { 5, 1, method }, token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(reply.AsMemory(0, 2), token).ConfigureAwait(false);
        if (reply[0] != 5 || reply[1] != method) throw new IOException("The SOCKS5 server refused the authentication method.");
        if (method == 2)
        {
            byte[] user = Encoding.UTF8.GetBytes(UserName!), password = Encoding.UTF8.GetBytes(Password ?? "");
            await stream.WriteAsync((byte[])[1, checked((byte)user.Length), .. user, checked((byte)password.Length), .. password], token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(reply.AsMemory(0, 2), token).ConfigureAwait(false);
            if (reply[1] != 0) throw new IOException("The SOCKS5 server refused the credentials.");
        }

        byte[] request = [5, 1, 0, .. Socks5Address.Write(host, port)];
        await stream.WriteAsync(request, token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(reply.AsMemory(0, 4), token).ConfigureAwait(false);
        if (reply[1] != 0) throw new TunnelRefusedException($"{Name} could not connect to {host}:{port} (reply {reply[1]}).");
        int rest = reply[3] switch { 1 => 4, 4 => 16, 3 => -1, _ => throw new IOException("Invalid SOCKS5 reply.") };
        if (rest < 0)
        {
            await stream.ReadExactlyAsync(reply.AsMemory(0, 1), token).ConfigureAwait(false);
            rest = reply[0];
        }
        await stream.ReadExactlyAsync(reply.AsMemory(0, rest + 2), token).ConfigureAwait(false);
    }
}

/// <summary>The address format of SOCKS5 (RFC 1928): type, address or name, and port.</summary>
internal static class Socks5Address
{
    internal static byte[] Write(string host, int port)
    {
        byte[] head = IPAddress.TryParse(host, out var address)
            ? [(byte)(address.AddressFamily == AddressFamily.InterNetwork ? 1 : 4), .. address.GetAddressBytes()]
            : Encoding.UTF8.GetBytes(host) is { Length: > 0 and <= 255 } name
                ? [3, (byte)name.Length, .. name]
                : throw new ArgumentException("Host name too long.", nameof(host));
        byte[] result = new byte[head.Length + 2];
        head.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(head.Length), checked((ushort)port));
        return result;
    }

    // Devuelve false si el datagrama o la petición están incompletos.
    internal static bool TryRead(ReadOnlySpan<byte> data, out string host, out int port, out int length)
    {
        host = "";
        port = length = 0;
        if (data.Length < 2) return false;
        int size = data[0] switch { 1 => 4, 4 => 16, 3 => data[1], _ => -1 };
        int start = data[0] == 3 ? 2 : 1;
        if (size <= 0 || data.Length < start + size + 2) return false;
        host = data[0] == 3 ? Encoding.UTF8.GetString(data.Slice(start, size)) : new IPAddress(data.Slice(start, size)).ToString();
        port = BinaryPrimitives.ReadUInt16BigEndian(data[(start + size)..]);
        length = start + size + 2;
        return true;
    }
}
