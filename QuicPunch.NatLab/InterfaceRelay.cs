// Lleva el túnel TCP de WARP por una interfaz concreta, sin tocar las rutas del equipo ni la librería.
using System.Net;
using System.Net.Sockets;

namespace QuicPunch.NatLab;

internal sealed class InterfaceRelay : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly IPEndPoint target;
    private readonly string device;

    internal InterfaceRelay(IPEndPoint target, string device)
    {
        this.target = target;
        this.device = device;
        listener.Start();
        _ = AcceptAsync();
    }

    internal IPEndPoint Local => (IPEndPoint)listener.LocalEndpoint;

    private async Task AcceptAsync()
    {
        try { while (true) _ = RelayAsync(await listener.AcceptSocketAsync()); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    private async Task RelayAsync(Socket near)
    {
        using var far = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        near.NoDelay = true;
        try
        {
            InterfaceNode.Bind(far, device);
            await far.ConnectAsync(target);
            await Task.WhenAny(CopyAsync(near, far), CopyAsync(far, near));
        }
        catch (SocketException) { }
        finally { near.Dispose(); }
    }

    private static async Task CopyAsync(Socket from, Socket to)
    {
        byte[] buffer = new byte[65536];
        try { for (int n; (n = await from.ReceiveAsync(buffer)) > 0;) await to.SendAsync(buffer.AsMemory(0, n)); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
    }

    public void Dispose() => listener.Dispose();
}
