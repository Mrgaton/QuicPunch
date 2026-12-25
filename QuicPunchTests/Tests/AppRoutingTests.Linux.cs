// Linux: un programa en su propio espacio de red no tiene otra salida que la que se le da. No pide root.
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using QuicNet.Routing;
using QuicNet.Routing.Cli.Linux;
using QuicNet.Warp;

namespace QuicPunchTests.Tests;

public static partial class AppRoutingTests
{
    private static readonly IPEndPoint Unreachable = new(IPAddress.Parse("203.0.113.7"), 9999);

    // Dentro del espacio con proxy: lo directo no existe y lo que usa el proxy sale.
    private static async Task<int> IsolatedAsync(CancellationToken token)
    {
        if (NetworkInterface.GetAllNetworkInterfaces().Any(card => card.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                card.OperationalStatus == OperationalStatus.Up)) return 10;
        using (var socket = new Socket(SocketType.Stream, ProtocolType.Tcp))
        {
            try { await socket.ConnectAsync(Unreachable, token); return 11; }
            catch (SocketException) { }
        }
        if (Geteuid() == 0) return 12;
        using var http = new HttpClient();
        return (await http.GetStringAsync($"http://{Site}/isolated", token)).Contains("/isolated", StringComparison.Ordinal) ? 0 : 13;
    }

    // Dentro del espacio con TUN: un programa que no sabe nada de proxies.
    private static async Task<int> RawAsync(CancellationToken token)
    {
        if (!(await File.ReadAllTextAsync("/etc/resolv.conf", token)).Contains("nameserver 1.1.1.1", StringComparison.Ordinal)) return 20;
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        for (int i = 0; i < 20; i++)
        {
            await udp.SendAsync("raw-packet"u8.ToArray(), Unreachable, token);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(500);
            try
            {
                var answer = await udp.ReceiveAsync(wait.Token);
                return answer.RemoteEndPoint.Equals(Unreachable) && answer.Buffer.AsSpan().SequenceEqual("raw-packet"u8) ? 0 : 21;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        return 22;
    }

    private static async Task TestNamespacesAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) { Console.WriteLine("SKIP network namespaces: Linux only"); return; }
        try
        {
            using var check = Process.Start(new ProcessStartInfo("unshare", ["--user", "--net", "--", "true"]) { RedirectStandardError = true })!;
            await check.WaitForExitAsync(token);
            if (check.ExitCode != 0) { Console.WriteLine("SKIP network namespaces: this system forbids them to users"); return; }
        }
        catch (System.ComponentModel.Win32Exception) { Console.WriteLine("SKIP network namespaces: no unshare"); return; }

        string[] self = [Environment.ProcessPath!, Self];
        string[] Probe(string mode) => [Environment.ProcessPath!, .. SelfArguments(mode)];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));

        await using var server = new Echo();
        var exit = new FakeExit(server.Port);
        await using var gateway = new LocalGateway(new AppRouter(exit), new RouteProfile { Name = "isolated", Tunnel = "fake" });
        int code = await NamespaceHost.RunProxyAsync(gateway, Probe("isolated"), self, token: limit.Token);
        Check(code == 0 && exit.Asked.Contains($"{Site}:80"), $"Isolated application with proxy ({code}).");
        Console.WriteLine("PASS Linux isolation: no interface but loopback, no privileges, proxy traffic gets out");

        var tunnel = new FakePackets();
        code = await NamespaceHost.RunTransparentAsync(tunnel, Probe("raw"), self, token: limit.Token);
        Check(code == 0 && tunnel.Seen.Contains(Unreachable.ToString()), $"Transparent application ({code}).");
        Console.WriteLine("PASS Linux transparent capture: packets and DNS of a program without proxy go through the tunnel");
    }

    /// <summary>A packet tunnel that answers every UDP datagram with itself.</summary>
    private sealed class FakePackets : IPacketTunnel, IPacketLink
    {
        private Action<ReadOnlyMemory<byte>> receive = _ => { };

        public System.Collections.Concurrent.ConcurrentQueue<string> Seen { get; } = new();
        public IReadOnlyList<IPAddress> Addresses { get; } = [IPAddress.Parse("172.16.0.2")];
        public int Mtu => 1280;
        public bool IsOpen => true;

        public Task<IPacketLink> OpenAsync(Action<ReadOnlyMemory<byte>> receive, CancellationToken token)
        {
            this.receive = receive;
            return Task.FromResult<IPacketLink>(this);
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> packet, CancellationToken token)
        {
            var bytes = packet.Span;
            if (bytes.Length < 28 || bytes[0] >> 4 != 4 || bytes[9] != 17) return ValueTask.CompletedTask;
            int header = (bytes[0] & 15) * 4;
            var source = new IPEndPoint(new IPAddress(bytes.Slice(12, 4)), bytes[header] << 8 | bytes[header + 1]);
            var destination = new IPEndPoint(new IPAddress(bytes.Slice(16, 4)), bytes[header + 2] << 8 | bytes[header + 3]);
            Seen.Enqueue(destination.ToString());
            if (source.Address.Equals(Addresses[0])) receive(IpPackets.BuildUdp(destination, source, bytes[(header + 8)..]));
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint Geteuid();
}
