// El añadido: sockets corrientes, sin saber nada de WARP, contra los WARP simulados. Los ganchos afectan a todo
// el proceso, así que va en su propia suite.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using QuicNet.Warp;
using QuicNet.Warp.AddOn;

namespace QuicPunchTests.Tests;

public static partial class WarpTests
{
    [DllImport("ws2_32", EntryPoint = "connect", SetLastError = true)]
    private static extern int NativeConnect(nint socket, byte[] name, int length);

    public static async Task RunAddOnAsync()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 || !WarpClient.IsSupported)
        {
            Console.WriteLine("SKIP: the add-on needs Windows x64 with QUIC");
            return;
        }
        TestInstructionLengths();

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = limit.Token;
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var serverCertificate = CreateCertificate("warp.test");
        await using var echo = new EchoServer();
        await using var server = await FakeWarp.StartAsync(0, serverCertificate, device.ExportSubjectPublicKeyInfo(), echo.Port);
        await using var tunnel = new FakeIpTunnel(serverCertificate, device.ExportSubjectPublicKeyInfo());
        var account = new WarpAccount
        {
            DeviceId = "test", Token = "test", PrivateKey = device.ExportPkcs8PrivateKey(),
            ServerPublicKey = serverCertificate.PublicKey.ExportSubjectPublicKeyInfo(),
            Addresses = ["172.16.0.2", "2606:4700:110::2"]
        };
        await using var warp = new WarpClient(account, new WarpOptions
        {
            Endpoints = [new IPEndPoint(IPAddress.Loopback, server.Port)],
            TunnelEndpoints = [tunnel.EndPoint],
            ConnectTimeout = TimeSpan.FromSeconds(5)
        });

        Check(WarpAddOn.Start(() => Task.FromResult(warp), new WarpAddOnOptions
        {
            FallbackToDirect = false,
            Direct = address => address.Equals(IPAddress.Parse("192.0.2.99"))
        }), "The add-on must start.");
        try
        {
            await TestAddOnTcpAsync(server, token);
            await TestAddOnUdpRecoveryAsync(tunnel, token);
            await TestAddOnUdpAsync(token);
            Check(tunnel.BadPackets == 0, "Every packet has valid headers and checksums.");
        }
        finally { WarpAddOn.Stop(); }

        // Parado, los ganchos siguen puestos pero no tocan nada.
        using var after = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        int connections = tunnel.Connections;
        after.SendTo("x"u8, new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5000));
        await Task.Delay(300, token);
        Check(after.Available == 0 && tunnel.Connections == connections, "Once stopped nothing is redirected.");
        await RunOnWindowsThreadPoolAsync(token);
    }

    // Las aplicaciones AOT completan la E/S en el grupo de hilos de Windows: se repite todo así en otro proceso.
    private static async Task RunOnWindowsThreadPoolAsync(CancellationToken token)
    {
        const string Variable = "DOTNET_ThreadPool_UseWindowsThreadPool";
        if (Environment.GetEnvironmentVariable(Variable) == "1") return;
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add("--test-warp-addon");
        start.Environment[Variable] = "1";
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync(token);
        Check(child.ExitCode == 0, "The add-on must also work with the Windows thread pool.");
    }

    private static async Task TestAddOnTcpAsync(FakeWarp server, CancellationToken token)
    {
        var target = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 7001);

        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            await socket.ConnectAsync(target, token);
            await RoundTripAsync(new NetworkStream(socket), 512 * 1024, token);
        }
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            socket.Connect(target.Address, 7002);
            await RoundTripAsync(new NetworkStream(socket), 1000, token);
        }
        using (var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)) // IPv6 en modo doble.
        {
            await socket.ConnectAsync(target.Address, 7003, token);
            await RoundTripAsync(new NetworkStream(socket), 1000, token);
        }
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            byte[] name = [2, 0, 7004 >> 8, 7004 & 0xff, 192, 0, 2, 1, 0, 0, 0, 0, 0, 0, 0, 0];
            Check(NativeConnect(socket.SafeHandle.DangerousGetHandle(), name, name.Length) == 0, "A native connect works.");
            using var again = new Socket(socket.SafeHandle);
            await RoundTripAsync(new NetworkStream(again), 1000, token);
        }
        using (var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }))
            await ExpectAsync<HttpRequestException>(() => http.GetAsync("http://192.0.2.1:7005/", token), "The echo is not HTTP.");

        foreach (int port in new[] { 7001, 7002, 7003, 7004, 7005 })
            Check(server.Authorities.Contains($"192.0.2.1:{port}"), $"The connection to port {port} must go through WARP.");
    }

    // Sin túnel y sin paso directo no sale nada, pero el mismo socket tiene que servir cuando el túnel vuelve.
    private static async Task TestAddOnUdpRecoveryAsync(FakeIpTunnel tunnel, CancellationToken token)
    {
        var target = new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5000);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        tunnel.Refusing = true;
        socket.SendTo("lost"u8, target);
        await Task.Delay(500, token);
        Check(socket.Available == 0, "Without a tunnel nothing comes back.");

        tunnel.Refusing = false;
        for (int attempt = 0; attempt < 20 && socket.Available == 0; attempt++)
        {
            socket.SendTo("again"u8, target);
            await Task.Delay(250, token);
        }
        Check(socket.Available > 0, "The same socket must work once the tunnel is back.");
    }

    private static async Task TestAddOnUdpAsync(CancellationToken token)
    {
        var target = new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5000);
        var target6 = new IPEndPoint(IPAddress.Parse("2001:db8::7"), 5001);
        byte[] buffer = new byte[2048];
        void Echoed(int count, EndPoint from, IPEndPoint expected, byte[] sent, string how) =>
            Check(buffer.AsSpan(0, count).SequenceEqual(sent) && from is IPEndPoint source &&
                  source.Port == expected.Port && (source.Address.IsIPv4MappedToIPv6 ? source.Address.MapToIPv4() : source.Address).Equals(expected.Address),
                $"{how}: the answer must come from {expected}, got {count} bytes from {from}.");

        // Síncrono, sin atar el socket.
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 10000 })
        {
            byte[] sent = "sync"u8.ToArray();
            socket.SendTo(sent, target);
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int count = socket.ReceiveFrom(buffer, ref from);
            Echoed(count, from, target, sent, "SendTo");
        }

        // Asíncrono: la recepción espera antes del envío y se completa por la cola del sistema.
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            for (int i = 0; i < 20; i++)
            {
                byte[] sent = Encoding.ASCII.GetBytes("async " + i);
                var receiving = socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), token).AsTask();
                await socket.SendToAsync(sent, target, token);
                var read = await receiving;
                Echoed(read.ReceivedBytes, read.RemoteEndPoint, target, sent, "ReceiveFromAsync");
            }
            byte[] last = "message"u8.ToArray();
            var message = socket.ReceiveMessageFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), token).AsTask();
            await socket.SendToAsync(last, target, token);
            var result = await message;
            Echoed(result.ReceivedBytes, result.RemoteEndPoint, target, last, "ReceiveMessageFromAsync");
        }

        // Conectado, con socket de modo doble, y destino IPv6.
        foreach (var destination in new[] { target, target6 })
        {
            using var socket = new Socket(SocketType.Dgram, ProtocolType.Udp);
            await socket.ConnectAsync(destination, token);
            byte[] sent = "connected"u8.ToArray();
            await socket.SendAsync(sent, token);
            var read = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.IPv6Any, 0), token);
            Echoed(read.ReceivedBytes, read.RemoteEndPoint, destination, sent, "Connected");
        }

        using var excluded = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        excluded.SendTo("x"u8, new IPEndPoint(IPAddress.Parse("192.0.2.99"), 5000));
        await Task.Delay(300, token);
        Check(excluded.Available == 0, "An excluded destination stays direct.");
    }

    // El parcheado depende de medir bien las instrucciones con las que empiezan las funciones de Windows.
    private static unsafe void TestInstructionLengths()
    {
        foreach (var (hex, expected, relative) in new (string, int, int)[]
        {
            ("48895C2408", 5, -1), ("4889742410", 5, -1), ("57", 1, -1), ("4154", 2, -1), ("4883EC20", 4, -1), ("4881EC88000000", 7, -1),
            ("488BC4", 3, -1), ("4C8BDC", 3, -1), ("488B0511223344", 7, 3), ("488D6C2401", 5, -1), ("33C0", 2, -1), ("B801000000", 5, -1),
            ("0F1F4000", 4, -1), ("C744242001000000", 8, -1)
        })
        {
            byte[] code = [.. Convert.FromHexString(hex), .. new byte[8]];
            fixed (byte* first = code)
            {
                int length = Detour.Length(first, out int found);
                Check(length == expected && found == relative, $"Instruction {hex}: {length} bytes, relative at {found}.");
            }
        }
    }
}
