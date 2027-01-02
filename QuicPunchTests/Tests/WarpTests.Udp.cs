// UDP por WARP contra un túnel IP simulado (HTTP/2 sobre TLS con cápsulas) y la comprobación real.
using System.Buffers.Binary;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using QuicNet.Warp;

namespace QuicPunchTests.Tests;

public static partial class WarpTests
{
    private static async Task TestUdpAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = limit.Token;
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var serverCertificate = CreateCertificate("warp.test");
        await using var server = new FakeIpTunnel(serverCertificate, device.ExportSubjectPublicKeyInfo());
        var account = new WarpAccount
        {
            DeviceId = "test", Token = "test", PrivateKey = device.ExportPkcs8PrivateKey(),
            ServerPublicKey = serverCertificate.PublicKey.ExportSubjectPublicKeyInfo(),
            Addresses = ["172.16.0.2", "2606:4700:110::2"]
        };
        var options = new WarpOptions { TunnelEndpoints = [server.EndPoint], ConnectTimeout = TimeSpan.FromSeconds(5) };

        await using var warp = new WarpClient(account, options);
        await using var first = await warp.OpenUdpAsync(token);
        await using var second = await warp.OpenUdpAsync(token);
        Check(first.Port != second.Port, "Each socket has its own port.");

        var remote = new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5000);
        var remote6 = new IPEndPoint(IPAddress.Parse("2001:db8::7"), 5001);
        foreach (var (socket, destination, size) in new[] { (first, remote, 4), (second, remote, 1252), (first, remote6, 1232), (first, remote, 0) })
        {
            byte[] sent = RandomNumberGenerator.GetBytes(size);
            await socket.SendAsync(sent, destination, token);
            var echoed = await socket.ReceiveAsync(token);
            Check(echoed.Data.AsSpan().SequenceEqual(sent) && echoed.Source.Equals(destination), $"{size} bytes to {destination} must come back.");
        }
        Check(server.BadPackets == 0, "Every packet has valid headers and checksums.");
        await ExpectAsync<SocketException>(() => first.SendAsync(new byte[1253], remote, token).AsTask(), "Nothing is fragmented.");

        await using (var v4Only = new WarpClient(account with { Addresses = [] }, options))
        await using (var socket = await v4Only.OpenUdpAsync(token))
        {
            await socket.SendAsync("v4"u8.ToArray(), remote, token);
            Check((await socket.ReceiveAsync(token)).Data.AsSpan().SequenceEqual("v4"u8), "IPv4 works without stored addresses.");
            await ExpectAsync<SocketException>(() => socket.SendAsync("v6"u8.ToArray(), remote6, token).AsTask(), "IPv6 needs the address of the device.");
        }

        // El reenviador: un socket corriente habla con 127.0.0.1 y le responde el destino remoto.
        await using (var forward = await warp.ForwardUdpAsync(remote, token))
        {
            using var local = new UdpClient(AddressFamily.InterNetwork);
            await local.SendAsync("hola"u8.ToArray(), forward.Local, token);
            var reply = await local.ReceiveAsync(token);
            Check(reply.Buffer.AsSpan().SequenceEqual("hola"u8) && reply.RemoteEndPoint.Equals(forward.Local), "The forwarder relays both ways.");
        }

        // Si el servidor corta, el siguiente envío abre otro túnel.
        server.DropConnections();
        bool recovered = false;
        for (int attempt = 0; attempt < 20 && !recovered; attempt++)
        {
            try
            {
                await first.SendAsync("again"u8.ToArray(), remote, token);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(500);
                recovered = (await first.ReceiveAsync(wait.Token)).Data.AsSpan().SequenceEqual("again"u8);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException && !token.IsCancellationRequested) { }
        }
        Check(recovered && server.Connections >= 3, "A lost tunnel is opened again.");

        using var other = CreateCertificate("other.test");
        await using var impostor = new WarpClient(account with { ServerPublicKey = other.PublicKey.ExportSubjectPublicKeyInfo() }, options);
        await ExpectAsync<IOException>(() => impostor.OpenUdpAsync(token), "The server key is pinned for UDP too.");
    }

    // UDP real: DNS por IPv4 e IPv6, y una conexión QUIC de msquic a través del reenviador.
    private static async Task CheckLiveUdpAsync(WarpClient warp, bool hasIPv6, CancellationToken token)
    {
        byte[] query = [0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 7, .. "example"u8, 3, .. "com"u8, 0, 0, 1, 0, 1];
        await using var udp = await warp.OpenUdpAsync(token);
        foreach (string resolver in hasIPv6 ? ["1.1.1.1", "8.8.8.8", "2606:4700:4700::1111"] : new[] { "1.1.1.1", "8.8.8.8" })
        {
            await udp.SendAsync(query, new IPEndPoint(IPAddress.Parse(resolver), 53), token);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(8));
            var answer = await udp.ReceiveAsync(wait.Token);
            Check(answer.Data.Length > 12 && answer.Data.AsSpan(0, 2).SequenceEqual(query.AsSpan(0, 2)), "No DNS answer over UDP from " + resolver);
            Console.WriteLine($"OK DNS over UDP to {resolver}");
        }

        await using var forward = await warp.ForwardUdpAsync(new IPEndPoint((await Dns.GetHostAddressesAsync("cloudflare-quic.com", AddressFamily.InterNetwork, token))[0], 443), token);
        await using var quic = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = forward.Local,
            DefaultStreamErrorCode = 0x10c,
            DefaultCloseErrorCode = 0x100,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions { TargetHost = "cloudflare-quic.com", ApplicationProtocols = [SslApplicationProtocol.Http3] }
        }, token);
        Console.WriteLine("OK QUIC through the UDP forwarder");
    }

    private sealed class FakeIpTunnel : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly List<TcpClient> clients = [];
        private readonly X509Certificate2 certificate;
        private readonly byte[] deviceKey;
        private readonly Task accepting;
        private int badPackets, connections;

        public FakeIpTunnel(X509Certificate2 certificate, byte[] deviceKey)
        {
            this.certificate = certificate;
            this.deviceKey = deviceKey;
            listener.Start();
            EndPoint = (IPEndPoint)listener.LocalEndpoint;
            accepting = AcceptAsync();
        }

        public IPEndPoint EndPoint { get; }
        /// <summary>Cuts every new connection at once, as a server that cannot be reached.</summary>
        public volatile bool Refusing;
        public int BadPackets => Volatile.Read(ref badPackets);
        public int Connections => Volatile.Read(ref connections);

        public void DropConnections()
        {
            lock (clients)
            {
                foreach (var client in clients) client.Dispose();
                clients.Clear();
            }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    if (Refusing)
                    {
                        client.Dispose();
                        continue;
                    }
                    lock (clients) clients.Add(client);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                await using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = true,
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                    RemoteCertificateValidationCallback = (_, presented, _, _) =>
                        presented is X509Certificate2 c && c.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(deviceKey)
                }, stop.Token);
                Interlocked.Increment(ref connections);
                await tls.ReadExactlyAsync(new byte[24], stop.Token); // Prefacio.
                await WriteAsync(tls, 4, 0, 0, []);
                byte[] head = new byte[9];
                while (true)
                {
                    await tls.ReadExactlyAsync(head, stop.Token);
                    byte[] payload = new byte[head[0] << 16 | head[1] << 8 | head[2]];
                    await tls.ReadExactlyAsync(payload, stop.Token);
                    if (head[3] == 1) await WriteAsync(tls, 1, 4, 1, [0x88]);
                    else if (head[3] == 0) await EchoAsync(tls, payload);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or System.Security.Authentication.AuthenticationException) { }
        }

        // Devuelve el datagrama con las direcciones cambiadas, con la cápsula partida en dos tramas como hace WARP.
        private async Task EchoAsync(Stream tls, byte[] capsule)
        {
            int header = capsule[1] < 64 ? 2 : 3;
            byte[] packet = capsule[header..];
            bool v4 = packet[0] >> 4 == 4;
            var source = new IPAddress(packet.AsSpan(v4 ? 12 : 8, v4 ? 4 : 16));
            var destination = new IPAddress(packet.AsSpan(v4 ? 16 : 24, v4 ? 4 : 16));
            int ip = v4 ? 20 : 40;
            int sourcePort = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(ip)), port = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(ip + 2));
            uint pseudo = 17u + (uint)(packet.Length - ip);
            foreach (var bytes in new[] { source.GetAddressBytes(), destination.GetAddressBytes() })
                for (int i = 0; i < bytes.Length; i += 2) pseudo += BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i));
            if (capsule[0] != 0 || IpPackets.Checksum(packet.AsSpan(ip), pseudo) != 0 || (v4 && IpPackets.Checksum(packet.AsSpan(0, 20)) != 0))
                Interlocked.Increment(ref badPackets);

            byte[] reply = IpPackets.BuildUdp(new IPEndPoint(destination, port), new IPEndPoint(source, sourcePort), packet.AsSpan(ip + 8));
            byte[] prefix = reply.Length < 64 ? [0, (byte)reply.Length] : [0, (byte)(0x40 | reply.Length >> 8), (byte)reply.Length];
            await WriteAsync(tls, 0, 0, 1, prefix);
            await WriteAsync(tls, 0, 0, 1, reply);
        }

        private async Task WriteAsync(Stream tls, byte type, byte flags, int stream, byte[] payload)
        {
            byte[] frame = [(byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length, type, flags, 0, 0, 0, (byte)stream, .. payload];
            await tls.WriteAsync(frame, stop.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
            DropConnections();
            await accepting;
        }
    }
}
