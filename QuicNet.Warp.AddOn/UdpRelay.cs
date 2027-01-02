// UDP desviado: cada socket de la aplicación tiene su socket virtual en WARP, y cada destino un puerto en
// 127.0.0.1. Así se sabe a dónde iba cada datagrama y de quién es cada respuesta.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace QuicNet.Warp.AddOn;

internal sealed class UdpRelay : IDisposable
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(1);

    private readonly Task<WarpClient> warp;
    private readonly bool fallback;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentDictionary<(bool V6, int Port), AppSocket> apps = new();
    private readonly ConcurrentDictionary<(bool V6, int Port), IPEndPoint> legs = new(); // Puerto local -> destino real.
    // Quien escribió directamente a un socket recibe las respuestas en directo: la aplicación hace de servidor.
    private readonly ConcurrentDictionary<(int Port, IPEndPoint Peer), bool> direct = new();

    public UdpRelay(Task<WarpClient> warp, bool fallback)
    {
        this.warp = warp;
        this.fallback = fallback;
        _ = SweepAsync();
    }

    /// <summary>Where a datagram from <paramref name="socket"/> to <paramref name="target"/> must go instead, or null.</summary>
    internal IPEndPoint? Redirect(nint socket, int family, IPEndPoint target)
    {
        if (Winsock.Bound(socket, family) is not { } bound ||
            !(bound.Address.Equals(IPAddress.Any) || bound.Address.Equals(IPAddress.IPv6Any) || IPAddress.IsLoopback(bound.Address)) ||
            direct.ContainsKey((bound.Port, target)))
            return null;
        bool six = family == Winsock.V6 && Winsock.IsV6Only(socket);
        var app = apps.GetOrAdd((six, bound.Port), key => new AppSocket(this, key.V6, key.Port));
        return app.Leg(target).Local;
    }

    // Se llama en cada recepción con la dirección que rellenó Windows.
    internal unsafe void Restore(nint socket, byte* name)
    {
        int family = *(ushort*)name;
        if (Winsock.Read(name, family == Winsock.V4 ? 16 : Winsock.AddressSize) is not { } source) return;
        if (IPAddress.IsLoopback(source.Address))
        {
            if (legs.TryGetValue((source.AddressFamily == AddressFamily.InterNetworkV6, source.Port), out var real))
                Winsock.Write(name, family, real);
            return;
        }
        if (!Hooks.ShouldRedirect(source)) return;
        byte* local = stackalloc byte[Winsock.AddressSize];
        int length = Winsock.AddressSize;
        if (Winsock.getsockname(socket, local, &length) == 0) direct[(local[2] << 8 | local[3], source)] = true;
    }

    private async Task SweepAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                foreach (var (key, app) in apps)
                    if (Environment.TickCount64 - app.Used > Idle.TotalMilliseconds && apps.TryRemove(key, out _)) app.Dispose();
                if (direct.Count > 4096) direct.Clear();
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        stop.Cancel();
        foreach (var app in apps.Values) app.Dispose();
        apps.Clear();
    }

    private sealed class Leg(Socket socket)
    {
        public Socket Socket { get; } = socket;
        public IPEndPoint Local { get; } = (IPEndPoint)socket.LocalEndPoint!;
    }

    // La salida de un socket de la aplicación: WARP o, si no responde y se permite, un socket directo.
    private sealed class AppSocket : IDisposable
    {
        private readonly UdpRelay relay;
        private readonly bool six;
        private readonly IPEndPoint application;
        private readonly ConcurrentDictionary<IPEndPoint, Lazy<Leg>> destinations = new();
        private readonly Channel<(byte[] Data, IPEndPoint Target)> outgoing =
            Channel.CreateBounded<(byte[], IPEndPoint)>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropWrite });
        private readonly CancellationTokenSource closed;
        private long used = Environment.TickCount64;

        public AppSocket(UdpRelay relay, bool six, int port)
        {
            this.relay = relay;
            this.six = six;
            application = new IPEndPoint(six ? IPAddress.IPv6Loopback : IPAddress.Loopback, port);
            closed = CancellationTokenSource.CreateLinkedTokenSource(relay.stop.Token);
            _ = Task.Run(RunAsync);
        }

        public long Used => Volatile.Read(ref used);

        public Leg Leg(IPEndPoint target)
        {
            Volatile.Write(ref used, Environment.TickCount64);
            return destinations.GetOrAdd(target, key => new Lazy<Leg>(() => Open(key))).Value;
        }

        private Leg Open(IPEndPoint target)
        {
            var socket = new Socket(application.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(application.Address, 0));
            socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null); // Sin errores por puerto cerrado.
            var leg = new Leg(socket);
            relay.legs[(six, leg.Local.Port)] = target;
            _ = FromApplicationAsync(leg, target);
            return leg;
        }

        private async Task FromApplicationAsync(Leg leg, IPEndPoint target)
        {
            byte[] buffer = new byte[65536];
            var any = new IPEndPoint(six ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
            try
            {
                while (true)
                {
                    var read = await leg.Socket.ReceiveFromAsync(buffer, any, closed.Token).ConfigureAwait(false);
                    if (((IPEndPoint)read.RemoteEndPoint).Port != application.Port) continue;
                    Volatile.Write(ref used, Environment.TickCount64);
                    outgoing.Writer.TryWrite((buffer.AsSpan(0, read.ReceivedBytes).ToArray(), target));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        private async Task RunAsync()
        {
            WarpUdp? tunnel = null;
            Socket? plain = null;
            try
            {
                tunnel = await OpenAsync().ConfigureAwait(false);
                if (tunnel == null && relay.fallback)
                {
                    plain = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
                    plain.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
                }
                var receiving = tunnel != null ? FromWarpAsync(tunnel) : plain != null ? FromNetworkAsync(plain) : null;
                long retry = Environment.TickCount64 + (long)RetryPause.TotalMilliseconds;
                await foreach (var (data, target) in outgoing.Reader.ReadAllAsync(closed.Token).ConfigureAwait(false))
                {
                    try
                    {
                        if (plain != null)
                        {
                            SendDirect(plain, data, target);
                            continue;
                        }
                        // Sin paso directo el socket sigue esperando a WARP: sus datagramas se pierden mientras tanto.
                        if (tunnel == null)
                        {
                            if (Environment.TickCount64 < retry) continue;
                            tunnel = await OpenAsync().ConfigureAwait(false);
                            retry = Environment.TickCount64 + (long)RetryPause.TotalMilliseconds;
                            if (tunnel == null) continue;
                            receiving = FromWarpAsync(tunnel);
                        }
                        await tunnel.SendAsync(data, target, closed.Token).ConfigureAwait(false);
                    }
                    // Como en cualquier red, un datagrama que no sale se pierde.
                    catch (Exception ex) when (ex is IOException or TimeoutException or SocketException) { }
                }
                if (receiving != null) await receiving.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException or TimeoutException) { }
            finally
            {
                plain?.Dispose();
                if (tunnel != null) await tunnel.DisposeAsync().ConfigureAwait(false);
            }
        }

        // Null si ahora no se puede usar WARP.
        private async Task<WarpUdp?> OpenAsync()
        {
            try { return await (await relay.warp.ConfigureAwait(false)).OpenUdpAsync(closed.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning("WARP add-on cannot carry UDP: " + ex.Message);
                return null;
            }
        }

        private static void SendDirect(Socket socket, byte[] data, IPEndPoint target)
        {
            Hooks.Bypass = true;
            try { socket.SendTo(data, new IPEndPoint(target.Address.MapToIPv6(), target.Port)); }
            finally { Hooks.Bypass = false; }
        }

        private async Task FromWarpAsync(WarpUdp tunnel)
        {
            while (true)
            {
                var datagram = await tunnel.ReceiveAsync(closed.Token).ConfigureAwait(false);
                await ToApplicationAsync(datagram.Data, datagram.Source).ConfigureAwait(false);
            }
        }

        private async Task FromNetworkAsync(Socket socket)
        {
            byte[] buffer = new byte[65536];
            var any = new IPEndPoint(IPAddress.IPv6Any, 0);
            while (true)
            {
                var read = await socket.ReceiveFromAsync(buffer, any, closed.Token).ConfigureAwait(false);
                var source = (IPEndPoint)read.RemoteEndPoint;
                if (source.Address.IsIPv4MappedToIPv6) source = new IPEndPoint(source.Address.MapToIPv4(), source.Port);
                await ToApplicationAsync(buffer.AsMemory(0, read.ReceivedBytes), source).ConfigureAwait(false);
            }
        }

        private async Task ToApplicationAsync(ReadOnlyMemory<byte> data, IPEndPoint source)
        {
            Volatile.Write(ref used, Environment.TickCount64);
            var leg = Leg(source);
            await leg.Socket.SendToAsync(data, application, closed.Token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            closed.Cancel();
            foreach (var lazy in destinations.Values)
            {
                if (!lazy.IsValueCreated) continue;
                relay.legs.TryRemove((six, lazy.Value.Local.Port), out _);
                lazy.Value.Socket.Dispose();
            }
        }
    }
}
