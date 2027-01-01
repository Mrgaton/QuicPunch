// Un extremo que sale por una interfaz concreta, sin depender de la ruta predeterminada ni cambiarla. Solo Linux.
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace QuicPunch.NatLab;

internal sealed class InterfaceNode : LabNode
{
    private readonly ConcurrentDictionary<int, Lazy<Socket?>> sockets = new();
    private readonly CancellationTokenSource stop = new();
    private readonly IPAddress address;

    internal InterfaceNode(string name) : base(name)
    {
        var found = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(i => i.Name == name) ?? throw new InvalidOperationException($"No interface {name}.");
        address = found.GetIPProperties().UnicastAddresses.Select(u => u.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException($"{name} has no IPv4 address.");
    }

    internal override async ValueTask SendAsync(int localPort, IPEndPoint target, ReadOnlyMemory<byte> data)
    {
        // Un puerto ya ocupado en el equipo es un flujo menos, no un error.
        if (sockets.GetOrAdd(localPort, port => new Lazy<Socket?>(() => Open(port))).Value is not { } socket) return;
        Count();
        try { await socket.SendToAsync(data, target, stop.Token); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    /// <summary>A packet that dies after <paramref name="ttl"/> hops: it opens the nearest NAT and never reaches the next one.</summary>
    internal async Task SendShortAsync(int localPort, IPEndPoint target, ReadOnlyMemory<byte> data, short ttl)
    {
        if (sockets.GetOrAdd(localPort, port => new Lazy<Socket?>(() => Open(port))).Value is not { } socket) return;
        short usual = socket.Ttl;
        socket.Ttl = ttl;
        try { await SendAsync(localPort, target, data); }
        finally { socket.Ttl = usual; }
    }

    // SO_BINDTODEVICE
    internal static void Bind(Socket socket, string name) => socket.SetRawSocketOption(1, 25, Encoding.ASCII.GetBytes(name + "\0"));

    private Socket? Open(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            Bind(socket, Name);
            socket.Bind(new IPEndPoint(address, port));
        }
        catch (SocketException) { socket.Dispose(); return null; }
        _ = ReceiveAsync(socket, port);
        return socket;
    }

    private async Task ReceiveAsync(Socket socket, int port)
    {
        byte[] buffer = new byte[2048];
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var read = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                Deliver(port, (IPEndPoint)read.RemoteEndPoint, buffer.AsSpan(0, read.ReceivedBytes));
            }
            catch (SocketException) { }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException) { return; }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        foreach (var socket in sockets.Values) socket.Value?.Dispose();
    }
}
