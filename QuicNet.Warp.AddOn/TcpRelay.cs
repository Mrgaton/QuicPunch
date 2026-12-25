// Recibe en 127.0.0.1 las conexiones TCP desviadas y las abre por WARP hacia el destino que querían.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace QuicNet.Warp.AddOn;

internal sealed class TcpRelay : IDisposable
{
    private readonly Task<WarpClient> warp;
    private readonly bool fallback;
    private readonly CancellationTokenSource stop = new();
    private readonly TcpListener v4 = new(IPAddress.Loopback, 0);
    private readonly TcpListener? v6 = Socket.OSSupportsIPv6 ? new(IPAddress.IPv6Loopback, 0) : null;
    // El reenviador sabe a dónde iba cada conexión por el puerto de origen.
    private readonly ConcurrentDictionary<(bool V6, int Port), IPEndPoint> targets = new();

    public TcpRelay(Task<WarpClient> warp, bool fallback)
    {
        this.warp = warp;
        this.fallback = fallback;
        foreach (var listener in new[] { v4, v6 })
        {
            if (listener == null) continue;
            listener.Start(512);
            _ = AcceptAsync(listener, listener == v6);
        }
    }

    /// <summary>Where a socket that wanted <paramref name="target"/> must connect instead, or null to leave it.</summary>
    internal IPEndPoint? Redirect(nint socket, int family, IPEndPoint target)
    {
        if (Winsock.Bound(socket, family) is not { } bound ||
            !(bound.Address.Equals(IPAddress.Any) || bound.Address.Equals(IPAddress.IPv6Any) || IPAddress.IsLoopback(bound.Address)))
            return null;
        bool sixOnly = family == Winsock.V6 && Winsock.IsV6Only(socket);
        var listener = sixOnly ? v6 : v4;
        if (listener == null) return null;
        targets[(sixOnly, bound.Port)] = target;
        return (IPEndPoint)listener.LocalEndpoint;
    }

    private async Task AcceptAsync(TcpListener listener, bool six)
    {
        try
        {
            while (true) _ = ServeAsync(await listener.AcceptSocketAsync(stop.Token).ConfigureAwait(false), six);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(Socket client, bool six)
    {
        using (client)
        {
            try
            {
                if (!targets.TryRemove((six, ((IPEndPoint)client.RemoteEndPoint!).Port), out var target)) return;
                client.NoDelay = true;
                Stream remote;
                Action completeWrites;
                try { (remote, completeWrites) = await ConnectAsync(target).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
                {
                    // La aplicación ya cree estar conectada: se le corta en seco, como una conexión rechazada.
                    client.LingerState = new LingerOption(true, 0);
                    return;
                }
                await using (remote)
                {
                    await using var local = new NetworkStream(client, ownsSocket: false);
                    await WarpRouting.RelayAsync(client, local, remote, completeWrites, stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private async Task<(Stream, Action)> ConnectAsync(IPEndPoint target)
    {
        try
        {
            var client = await warp.ConfigureAwait(false);
            var stream = await client.ConnectAsync(target.Address.ToString(), target.Port, stop.Token).ConfigureAwait(false);
            return (stream, () => (stream as IHalfClose)?.CompleteWrites());
        }
        catch (Exception ex) when (fallback && ex is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning($"WARP add-on: {target} leaves directly: {ex.Message}");
            var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                Task connecting;
                Hooks.Bypass = true;
                try { connecting = socket.ConnectAsync(target, stop.Token).AsTask(); } // ConnectEx se llama aquí mismo.
                finally { Hooks.Bypass = false; }
                await connecting.ConfigureAwait(false);
                return (new NetworkStream(socket, ownsSocket: true), () => socket.Shutdown(SocketShutdown.Send));
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        v4.Stop();
        v6?.Stop();
    }
}
