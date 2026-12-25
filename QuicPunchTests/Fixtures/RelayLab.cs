// Un relé en este equipo, clientes que llegan a él y un inspector de TLS como el de una empresa, con tres grados de rigor.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using QuicNet.Relay;

namespace QuicPunchTests.Fixtures;

internal sealed class RelayLab : IAsyncDisposable
{
    private readonly List<IDisposable> _owned = [];
    internal required RelayServer Server { get; init; }
    internal required RelayCertificates Certificates { get; init; }

    internal static async Task<RelayLab> StartAsync(RelayOptions? options = null)
    {
        options = (options ?? new()) with { Address = "127.0.0.1", Port = 0 };
        var certificates = new RelayCertificates(options);
        var server = new RelayServer(options, RelayIdentity.Create(), certificates);
        await server.StartAsync();
        return new() { Server = server, Certificates = certificates };
    }

    internal HttpMessageInvoker Http()
    {
        var http = CreateHttp();
        _owned.Add(http);
        return http;
    }

    /// <summary>Acepta cualquier certificado, como deberá hacer QuicNet solo para este tramo.</summary>
    internal static HttpMessageInvoker CreateHttp() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        EnableMultipleHttp2Connections = true,
        SslOptions = new() { RemoteCertificateValidationCallback = static (_, _, _, _) => true },
        ConnectCallback = static async (context, token) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try { RelaySockets.Tune(socket); await socket.ConnectAsync(context.DnsEndPoint, token); return new NetworkStream(socket, true); }
            catch { socket.Dispose(); throw; }
        }
    });

    internal RelayEndpoint Endpoint(int? port = null) => new(new Uri($"https://127.0.0.1:{port ?? Server.Port}/"), Server.Identity.Id);

    internal Task<RelayClient> ConnectAsync(CancellationToken token, int? port = null, RelayClientOptions? options = null) =>
        RelayClient.ConnectAsync(Endpoint(port), Http(), options, token);

    /// <summary>Une a dos clientes con una etiqueta nueva. El primero es quien llama.</summary>
    internal static async Task<(RelayCircuit Caller, RelayCircuit Callee)> JoinAsync(RelayClient caller, RelayClient callee, CancellationToken token, bool callerShares = false, bool calleeShares = false)
    {
        byte[] tag = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        await callee.ListenAsync([tag], token);
        // El aviso de escucha y la llamada van por conexiones distintas: una respuesta garantiza que ya se atendió.
        await Task.Delay(100, token);
        var calling = caller.CallAsync(tag, callerShares, token);
        var accepting = (await callee.ReceiveCallAsync(token)).AcceptAsync(calleeShares, token);
        await Task.WhenAll(calling, accepting); // Si se rechaza, falla en los dos.
        return (await calling, await accepting);
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        foreach (var owned in _owned) owned.Dispose();
        Server.Identity.Dispose();
        await Certificates.DisposeAsync();
    }
}

internal enum Inspection
{
    /// <summary>Descifra, mira y deja pasar.</summary>
    Watch,
    /// <summary>Además rechaza WebSocket.</summary>
    NoWebSocket,
    /// <summary>Además retiene cada petición y cada respuesta hasta tenerlas enteras, y corta las que no terminan.</summary>
    Buffer
}

internal sealed class TlsInspector : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2 _certificate = X509CertificateLoader.LoadPkcs12(RelayCertificates.CreateSelfSigned("inspector"), null);
    private readonly HttpClient _forward = new(new SocketsHttpHandler { UseProxy = false, SslOptions = new() { RemoteCertificateValidationCallback = static (_, _, _, _) => true } }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly Inspection _mode;
    private readonly int _target;
    private readonly Task _accepting;
    private readonly object _gate = new();
    private readonly MemoryStream _seen = new();

    internal TlsInspector(Inspection mode, int target)
    {
        (_mode, _target) = (mode, target);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    /// <summary>Todo lo que el inspector ha podido leer.</summary>
    internal byte[] Seen { get { lock (_gate) return _seen.ToArray(); } }
    private void Note(ReadOnlySpan<byte> data) { lock (_gate) if (_seen.Length < 32 << 20) _seen.Write(data); }

    private async Task AcceptAsync()
    {
        try { while (true) _ = InspectAsync(await _listener.AcceptSocketAsync(_stop.Token)); }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task InspectAsync(Socket socket)
    {
        try
        {
            socket.NoDelay = true;
            await using var client = new SslStream(new NetworkStream(socket, true));
            await client.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, ApplicationProtocols = [SslApplicationProtocol.Http11] }, _stop.Token);
            string head = await ReadHeadAsync(client);
            if (_mode != Inspection.Watch && head.Contains("Upgrade: websocket", StringComparison.OrdinalIgnoreCase))
            {
                await client.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), _stop.Token);
                return;
            }
            if (_mode == Inspection.Buffer) { await BufferAsync(client, head); return; }
            var outgoing = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await outgoing.ConnectAsync(IPAddress.Loopback, _target, _stop.Token);
            await using var server = new SslStream(new NetworkStream(outgoing, true), false, static (_, _, _, _) => true);
            await server.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", ApplicationProtocols = [SslApplicationProtocol.Http11] }, _stop.Token);
            await server.WriteAsync(Encoding.Latin1.GetBytes(head), _stop.Token);
            await Task.WhenAny(CopyAsync(client, server), CopyAsync(server, client));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException or AuthenticationException or HttpRequestException) { }
    }

    private async Task CopyAsync(Stream from, Stream to)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0)
            {
                Note(buffer.AsSpan(0, read));
                await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                await to.FlushAsync(_stop.Token);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task<string> ReadHeadAsync(Stream stream)
    {
        var head = new StringBuilder();
        byte[] one = new byte[1];
        while (head.Length < 16 * 1024)
        {
            if (await stream.ReadAsync(one, _stop.Token) == 0) throw new IOException("Closed.");
            head.Append((char)one[0]);
            if (one[0] == '\n' && head.ToString(Math.Max(0, head.Length - 4), Math.Min(4, head.Length)) == "\r\n\r\n") break;
        }
        Note(Encoding.Latin1.GetBytes(head.ToString()));
        return head.ToString();
    }

    private async Task BufferAsync(Stream client, string head)
    {
        while (true)
        {
            string[] lines = head.Split("\r\n");
            string[] first = lines[0].Split(' ');
            string? Header(string name) => lines.FirstOrDefault(line => line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();
            // Una subida sin tamaño conocido no termina nunca: aquí se rechaza en vez de esperar.
            if (Header("Transfer-Encoding") != null) { await client.WriteAsync("HTTP/1.1 411 Length Required\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), _stop.Token); return; }
            byte[] body = new byte[int.Parse(Header("Content-Length") ?? "0")];
            await client.ReadExactlyAsync(body, _stop.Token);
            Note(body);
            using var request = new HttpRequestMessage(new HttpMethod(first[0]), $"https://127.0.0.1:{_target}{first[1]}");
            if (first[0] == "POST") request.Content = new ByteArrayContent(body);
            using var response = await _forward.SendAsync(request, _stop.Token);
            byte[] answer = await response.Content.ReadAsByteArrayAsync(_stop.Token);
            Note(answer);
            await client.WriteAsync(Encoding.Latin1.GetBytes($"HTTP/1.1 {(int)response.StatusCode} Inspected\r\nContent-Length: {answer.Length}\r\n\r\n"), _stop.Token);
            await client.WriteAsync(answer, _stop.Token);
            await client.FlushAsync(_stop.Token);
            head = await ReadHeadAsync(client);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _forward.Dispose();
    }
}

/// <summary>
/// Une un circuito con el QUIC de QuicNet, que habla UDP: un puerto local hace de otro extremo. Es lo que hará QuicNet al
/// integrarlo, igual que ya hace con Tor.
/// </summary>
internal sealed class CircuitTunnel : IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop = new();
    private readonly RelayCircuit _circuit;
    private readonly Func<byte[], bool>? _alter;
    private EndPoint? _target;
    private readonly Task _running;

    /// <param name="target">El QUIC que escucha, o nulo si el QUIC local es quien se conecta a <see cref="Local"/>.</param>
    /// <param name="alter">Permite a la prueba estropear lo recibido, como haría un relé malicioso.</param>
    internal CircuitTunnel(RelayCircuit circuit, IPEndPoint? target, Func<byte[], bool>? alter = null)
    {
        (_circuit, _target, _alter) = (circuit, target, alter);
        _socket.ReceiveBufferSize = _socket.SendBufferSize = 4 << 20;
        if (OperatingSystem.IsWindows()) _socket.IOControl(-1744830452, [0, 0, 0, 0], null); // SIO_UDP_CONNRESET
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _running = Task.WhenAll(OutAsync(), InAsync());
    }

    internal IPEndPoint Local => (IPEndPoint)_socket.LocalEndPoint!;
    internal int Altered;

    private async Task OutAsync()
    {
        byte[] buffer = GC.AllocateArray<byte>(4096, pinned: true);
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        try
        {
            while (true)
            {
                var received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token);
                if (_target == null || !_target.Equals(received.RemoteEndPoint)) _target = received.RemoteEndPoint;
                _circuit.Send(buffer.AsSpan(0, received.ReceivedBytes));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task InAsync()
    {
        byte[] buffer = GC.AllocateArray<byte>(RelayChannel.MaxMessage, pinned: true);
        try
        {
            int length;
            while ((length = await _circuit.ReceiveBatchAsync(buffer, _stop.Token)) > 0)
                for (int at = 0; at < length;)
                {
                    int size = buffer[at] << 8 | buffer[at + 1];
                    var packet = buffer.AsMemory(at + 2, size);
                    at += 2 + size;
                    if (_alter != null)
                    {
                        byte[] copy = packet.ToArray();
                        if (_alter(copy)) { Altered++; packet = copy; }
                    }
                    if (_target is { } target) await _socket.SendToAsync(packet, SocketFlags.None, target, _stop.Token);
                }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running;
        _socket.Dispose();
    }
}
