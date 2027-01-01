// El túnel IP de WARP (CONNECT-IP sobre HTTP/2, TCP 443): un solo flujo por el que van y vienen paquetes IP
// en cápsulas (RFC 9297). No usa QUIC porque .NET no expone sus datagramas.
using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace QuicNet.Warp;

internal sealed class Http2Tunnel : IAsyncDisposable
{
    private const byte Data = 0, Headers = 1, Reset = 3, Settings = 4, Ping = 6, GoAway = 7, WindowUpdate = 8;
    private const byte EndStream = 1, Ack = 1, EndHeaders = 4, Padded = 8;
    private const int Window = 16 * 1024 * 1024, MaxFrame = 16 * 1024, MaxCapsule = 65600;
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15), Silence = TimeSpan.FromSeconds(40);

    private readonly SslStream tls;
    private readonly Action<ReadOnlySpan<byte>> receive;
    private readonly SemaphoreSlim writing = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ArrayBufferWriter<byte> capsules = new();
    private long connectionWindow = 65535, streamWindow = 65535, initialWindow = 65535, consumed;
    private long heard = Environment.TickCount64;
    private volatile bool closed;

    private Http2Tunnel(SslStream tls, Action<ReadOnlySpan<byte>> receive)
    {
        this.tls = tls;
        this.receive = receive;
    }

    internal bool IsOpen => !closed;

    internal static async Task<Http2Tunnel> ConnectAsync(
        IPEndPoint server, SslClientAuthenticationOptions authentication, Action<ReadOnlySpan<byte>> receive, CancellationToken token)
    {
        var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        SslStream? tls = null;
        try
        {
            await socket.ConnectAsync(server, token).ConfigureAwait(false);
            tls = new SslStream(new NetworkStream(socket, ownsSocket: true));
            await tls.AuthenticateAsClientAsync(authentication, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (tls != null) await tls.DisposeAsync().ConfigureAwait(false);
            else socket.Dispose();
            if (ex is SocketException or System.Security.Authentication.AuthenticationException)
                throw new IOException($"The WARP IP tunnel to {server} could not be opened.", ex);
            throw;
        }

        var tunnel = new Http2Tunnel(tls, receive);
        try
        {
            await tunnel.StartAsync(token).ConfigureAwait(false);
            return tunnel;
        }
        catch
        {
            await tunnel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartAsync(CancellationToken token)
    {
        await tls.WriteAsync("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray(), token).ConfigureAwait(false);
        byte[] settings = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(settings, 2); // ENABLE_PUSH = 0
        BinaryPrimitives.WriteUInt16BigEndian(settings.AsSpan(6), 4); // INITIAL_WINDOW_SIZE
        BinaryPrimitives.WriteUInt32BigEndian(settings.AsSpan(8), Window);
        await WriteFrameAsync(Settings, 0, 0, settings, token).ConfigureAwait(false);
        await UpdateWindowAsync(0, Window - 65535, token).ConfigureAwait(false);

        // HPACK sin tabla dinámica: cada cabecera va como literal.
        var headers = new List<byte> { 0x02, 7 };
        headers.AddRange("CONNECT"u8);
        headers.AddRange([0x01, 20]);
        headers.AddRange("cloudflareaccess.com"u8);
        foreach (var (name, value) in new[] { ("cf-connect-proto", "cf-connect-ip"), ("pq-enabled", "false"), ("user-agent", "") })
        {
            headers.Add(0);
            headers.Add((byte)name.Length);
            headers.AddRange(Encoding.ASCII.GetBytes(name));
            headers.Add((byte)value.Length);
            headers.AddRange(Encoding.ASCII.GetBytes(value));
        }
        await WriteFrameAsync(Headers, EndHeaders, 1, headers.ToArray(), token).ConfigureAwait(false);

        _ = ReadAsync();
        await accepted.Task.WaitAsync(token).ConfigureAwait(false);
        _ = KeepAliveAsync();
    }

    /// <summary>
    /// Sends one IP packet. As on any network it can be lost: it is dropped when the server has no room for more.
    /// </summary>
    internal async ValueTask SendAsync(ReadOnlyMemory<byte> packet, CancellationToken token)
    {
        if (closed) throw new IOException("The WARP IP tunnel is closed.");
        // Cápsula DATAGRAM: tipo 0, longitud como entero de QUIC y el paquete sin más.
        int length = packet.Length < 64 ? 2 : 3;
        byte[] capsule = new byte[length + packet.Length];
        if (length == 2) capsule[1] = (byte)packet.Length;
        else BinaryPrimitives.WriteUInt16BigEndian(capsule.AsSpan(1), (ushort)(0x4000 | packet.Length));
        packet.CopyTo(capsule.AsMemory(length));

        if (Interlocked.Read(ref connectionWindow) < capsule.Length || Interlocked.Read(ref streamWindow) < capsule.Length) return;
        Interlocked.Add(ref connectionWindow, -capsule.Length);
        Interlocked.Add(ref streamWindow, -capsule.Length);
        try { await WriteFrameAsync(Data, 0, 1, capsule, token).ConfigureAwait(false); }
        // Si el túnel se cierra a la vez, la escritura acaba cancelada: también es un túnel perdido, no un plazo agotado.
        catch (Exception ex) when (ex is IOException or ObjectDisposedException ||
            ex is OperationCanceledException && stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            Close(ex);
            throw new IOException("The WARP IP tunnel was lost.", ex);
        }
    }

    private async Task ReadAsync()
    {
        byte[] head = new byte[9], payload = new byte[MaxFrame];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await tls.ReadExactlyAsync(head, stop.Token).ConfigureAwait(false);
                int length = head[0] << 16 | head[1] << 8 | head[2];
                byte type = head[3], flags = head[4];
                int stream = (int)(BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(5)) & 0x7fffffff);
                if (length > MaxFrame) throw new IOException("HTTP/2 frame too large.");
                await tls.ReadExactlyAsync(payload.AsMemory(0, length), stop.Token).ConfigureAwait(false);
                Volatile.Write(ref heard, Environment.TickCount64);
                var body = payload.AsMemory(0, length);
                if ((flags & Padded) != 0 && type is Data or Headers && length > 0 && payload[0] < length)
                    body = payload.AsMemory(1, length - 1 - payload[0]);

                switch (type)
                {
                    case Data when stream == 1:
                        Deliver(body.Span);
                        await CreditAsync(length).ConfigureAwait(false);
                        break;
                    case Headers when stream == 1 && !accepted.Task.IsCompleted:
                        if (!IsSuccess(body.Span)) throw new IOException("WARP refused the IP tunnel.");
                        accepted.TrySetResult();
                        break;
                    case Settings when (flags & Ack) == 0:
                        ApplySettings(body.Span);
                        await WriteFrameAsync(Settings, Ack, 0, default, stop.Token).ConfigureAwait(false);
                        break;
                    case Ping when (flags & Ack) == 0:
                        await WriteFrameAsync(Ping, Ack, 0, body, stop.Token).ConfigureAwait(false);
                        break;
                    case WindowUpdate when length == 4:
                        long added = BinaryPrimitives.ReadUInt32BigEndian(body.Span) & 0x7fffffff;
                        if (stream == 0) Interlocked.Add(ref connectionWindow, added);
                        else if (stream == 1) Interlocked.Add(ref streamWindow, added);
                        break;
                    case Reset when stream == 1:
                    case GoAway:
                        throw new IOException("WARP closed the IP tunnel.");
                }
                if (type is Data or Headers && stream == 1 && (flags & EndStream) != 0) throw new IOException("WARP closed the IP tunnel.");
            }
            Close(null);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Close(ex);
        }
    }

    // La respuesta empieza por :status; 200 está en la tabla fija de HPACK (índice 8).
    private static bool IsSuccess(ReadOnlySpan<byte> block)
    {
        while (block.Length > 0 && (block[0] & 0xe0) == 0x20) block = block[1..]; // Cambios de tamaño de tabla.
        return block.Length > 0 && block[0] == 0x88;
    }

    private void ApplySettings(ReadOnlySpan<byte> settings)
    {
        for (; settings.Length >= 6; settings = settings[6..])
        {
            if (BinaryPrimitives.ReadUInt16BigEndian(settings) != 4) continue;
            long value = BinaryPrimitives.ReadUInt32BigEndian(settings[2..]);
            Interlocked.Add(ref streamWindow, value - initialWindow);
            initialWindow = value;
        }
    }

    // Las cápsulas no respetan los límites de las tramas: se acumulan hasta tener una entera.
    private void Deliver(ReadOnlySpan<byte> data)
    {
        capsules.Write(data);
        var pending = capsules.WrittenSpan;
        int used = 0;
        while (TryReadCapsule(pending[used..], out ulong type, out var value, out int size))
        {
            if (type == 0) receive(value);
            used += size;
        }
        if (used == 0)
        {
            if (pending.Length > MaxCapsule) throw new IOException("Capsule too large.");
            return;
        }
        byte[] rest = pending[used..].ToArray();
        capsules.ResetWrittenCount();
        capsules.Write(rest);
    }

    private static bool TryReadCapsule(ReadOnlySpan<byte> data, out ulong type, out ReadOnlySpan<byte> value, out int size)
    {
        value = default;
        size = 0;
        int position = 0;
        if (!TryReadInteger(data, ref position, out type) || !TryReadInteger(data, ref position, out ulong length)) return false;
        if (length > MaxCapsule) throw new IOException("Capsule too large.");
        if ((ulong)(data.Length - position) < length) return false;
        value = data.Slice(position, (int)length);
        size = position + (int)length;
        return true;
    }

    private static bool TryReadInteger(ReadOnlySpan<byte> data, ref int position, out ulong value)
    {
        value = 0;
        if (position >= data.Length) return false;
        int size = 1 << (data[position] >> 6);
        if (position + size > data.Length) return false;
        value = (ulong)(data[position] & 0x3f);
        for (int i = 1; i < size; i++) value = value << 8 | data[position + i];
        position += size;
        return true;
    }

    private async Task CreditAsync(int length)
    {
        consumed += length;
        if (consumed < Window / 4) return;
        int credit = (int)consumed;
        consumed = 0;
        await UpdateWindowAsync(0, credit, stop.Token).ConfigureAwait(false);
        await UpdateWindowAsync(1, credit, stop.Token).ConfigureAwait(false);
    }

    private async Task KeepAliveAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(KeepAlive);
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                if (Environment.TickCount64 - Volatile.Read(ref heard) > Silence.TotalMilliseconds) break;
                await WriteFrameAsync(Ping, 0, 0, new byte[8], stop.Token).ConfigureAwait(false);
            }
            Close(null);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Close(ex);
        }
    }

    private Task UpdateWindowAsync(int stream, int credit, CancellationToken token)
    {
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)credit);
        return WriteFrameAsync(WindowUpdate, 0, stream, payload, token);
    }

    private async Task WriteFrameAsync(byte type, byte flags, int stream, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        byte[] frame = new byte[9 + payload.Length];
        frame[0] = (byte)(payload.Length >> 16);
        frame[1] = (byte)(payload.Length >> 8);
        frame[2] = (byte)payload.Length;
        frame[3] = type;
        frame[4] = flags;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), stream);
        payload.CopyTo(frame.AsMemory(9));
        await writing.WaitAsync(token).ConfigureAwait(false);
        // Una trama a medias rompería la conexión: la cancelación del que llama no corta la escritura.
        try { await tls.WriteAsync(frame, stop.Token).ConfigureAwait(false); }
        finally { writing.Release(); }
    }

    private void Close(Exception? reason)
    {
        if (closed) return;
        closed = true;
        accepted.TrySetException(new IOException("The WARP IP tunnel could not be opened.", reason));
        _ = accepted.Task.Exception;
        stop.Cancel();
        tls.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Close(null);
        return ValueTask.CompletedTask;
    }
}
