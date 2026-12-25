// SOCKS5 (RFC 1928 y 1929): CONNECT y UDP ASSOCIATE.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace QuicNet.Routing;

public sealed partial class LocalGateway
{
    private async Task ServeSocksAsync(Stream client, Action completeWrites, Func<bool> authorized, CancellationToken token)
    {
        byte[] buffer = new byte[520];
        string host;
        int port, command;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            limit.CancelAfter(Handshake);
            await client.ReadExactlyAsync(buffer.AsMemory(0, 1), limit.Token).ConfigureAwait(false);
            int count = buffer[0];
            await client.ReadExactlyAsync(buffer.AsMemory(0, count), limit.Token).ConfigureAwait(false);
            bool password = buffer.AsSpan(0, count).Contains((byte)2);
            // Con contraseña siempre que la ofrezca; si no, hay que reconocer al proceso.
            byte method = password ? (byte)2 : buffer.AsSpan(0, count).Contains((byte)0) && authorized() ? (byte)0 : (byte)0xff;
            await client.WriteAsync(new byte[] { 5, method }, limit.Token).ConfigureAwait(false);
            if (method == 0xff) return;
            if (method == 2)
            {
                string user = await ReadTextAsync(2).ConfigureAwait(false);
                string secret = await ReadTextAsync(1).ConfigureAwait(false);
                bool valid = Valid(user, secret);
                await client.WriteAsync(new byte[] { 1, valid ? (byte)0 : (byte)1 }, limit.Token).ConfigureAwait(false);
                if (!valid) return;
            }

            await client.ReadExactlyAsync(buffer.AsMemory(0, 5), limit.Token).ConfigureAwait(false);
            command = buffer[1];
            int rest = buffer[3] switch { 1 => 4 + 2 - 1, 4 => 16 + 2 - 1, 3 => buffer[4] + 2, _ => -1 };
            if (rest < 0) return;
            await client.ReadExactlyAsync(buffer.AsMemory(5, rest), limit.Token).ConfigureAwait(false);
            if (!Socks5Address.TryRead(buffer.AsSpan(3, rest + 2), out host, out port, out _)) return;

            async Task<string> ReadTextAsync(int prefix)
            {
                await client.ReadExactlyAsync(buffer.AsMemory(0, prefix), limit.Token).ConfigureAwait(false);
                int length = buffer[prefix - 1];
                await client.ReadExactlyAsync(buffer.AsMemory(0, length), limit.Token).ConfigureAwait(false);
                return Encoding.UTF8.GetString(buffer, 0, length);
            }
        }

        if (command == 3)
        {
            await AssociateAsync(client, token).ConfigureAwait(false);
            return;
        }
        if (command != 1 || port == 0)
        {
            await ReplyAsync(client, 7, null, token).ConfigureAwait(false);
            return;
        }

        TunnelConnection remote;
        RouteFlow flow;
        try { (remote, flow) = await router.ConnectAsync(Profile, host, port, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            byte reason = ex is TunnelRefusedException ? (byte)2 : ex is SocketException ? (byte)4 : (byte)1;
            await ReplyAsync(client, reason, null, token).ConfigureAwait(false);
            return;
        }
        await using (remote)
        {
            await ReplyAsync(client, 0, null, token).ConfigureAwait(false);
            await router.RelayAsync(client, completeWrites, remote, flow, token).ConfigureAwait(false);
        }
    }

    private static ValueTask ReplyAsync(Stream client, byte reply, IPEndPoint? bound, CancellationToken token) =>
        client.WriteAsync((byte[])[5, reply, 0, .. Socks5Address.Write((bound?.Address ?? IPAddress.Any).ToString(), bound?.Port ?? 0)], token);

    // La asociación vive mientras siga abierta la conexión TCP que la pidió.
    private async Task AssociateAsync(Stream client, CancellationToken token)
    {
        using var relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        relay.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        if (OperatingSystem.IsWindows()) relay.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        await ReplyAsync(client, 0, (IPEndPoint)relay.LocalEndPoint!, token).ConfigureAwait(false);
        var relaying = RelayDatagramsAsync(relay, closed.Token);
        try
        {
            byte[] ignored = new byte[64];
            while (await client.ReadAsync(ignored, token).ConfigureAwait(false) > 0) { }
        }
        finally
        {
            await closed.CancelAsync().ConfigureAwait(false);
            await relaying.ConfigureAwait(false);
        }
    }

    private async Task RelayDatagramsAsync(Socket relay, CancellationToken token)
    {
        var sockets = new Dictionary<string, (ITunnelDatagrams? Socket, string Tunnel)>(StringComparer.OrdinalIgnoreCase);
        var flows = new ConcurrentDictionary<IPEndPoint, RouteFlow>();
        var receiving = new List<Task>();
        IPEndPoint? owner = null;
        byte[] buffer = new byte[65535];
        try
        {
            while (true)
            {
                var read = await relay.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Loopback, 0), token).ConfigureAwait(false);
                var from = (IPEndPoint)read.RemoteEndPoint;
                // El primer emisor es el dueño de la asociación; los demás programas locales no entran.
                owner ??= from;
                var data = buffer.AsMemory(0, read.ReceivedBytes);
                if (!from.Equals(owner) || data.Length < 4 || data.Span[2] != 0 ||
                    !Socks5Address.TryRead(data.Span[3..], out string host, out int port, out int length) || port == 0) continue;
                string name = Profile.Select(host, port);
                // Solo direcciones: resolver aquí un nombre lo delataría a la red local.
                if (!IPAddress.TryParse(host, out var address))
                {
                    router.Fail(new() { Profile = Profile.Name, Protocol = "udp", Destination = $"{host}:{port}", Tunnel = name },
                        FlowState.Blocked, "UDP by name is not carried.");
                    continue;
                }
                var target = new IPEndPoint(address, port);
                if (!sockets.TryGetValue(name, out var link))
                {
                    link = name.Equals(RouteProfile.Block, StringComparison.OrdinalIgnoreCase)
                        ? (null, name) : await router.OpenDatagramsAsync(Profile, name, token).ConfigureAwait(false);
                    if (link.Socket != null) receiving.Add(ReplyDatagramsAsync(relay, link.Socket, owner, flows, token));
                    if (link.Socket != null || name.Equals(RouteProfile.Block, StringComparison.OrdinalIgnoreCase)) sockets[name] = link;
                }
                if (!flows.TryGetValue(target, out var flow))
                {
                    flow = new() { Profile = Profile.Name, Protocol = "udp", Destination = target.ToString(), Tunnel = link.Tunnel };
                    if (link.Socket == null)
                        router.Fail(flow, FlowState.Blocked, $"{name} does not carry UDP to this destination.");
                    else router.Metrics.Add(flow);
                    if (flows.Count < 4096) flows[target] = flow;
                }
                if (link.Socket == null) continue;
                var payload = data[(3 + length)..];
                try
                {
                    await link.Socket.SendAsync(payload, target, token).ConfigureAwait(false);
                    Interlocked.Add(ref flow.up, payload.Length);
                }
                // Como en cualquier red, un datagrama que no sale se pierde.
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException) { flow.Error = ex.Message; }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or TimeoutException) { }
        finally
        {
            foreach (var (socket, _) in sockets.Values)
                if (socket != null) await socket.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(receiving).ConfigureAwait(false);
            foreach (var flow in flows.Values.Where(flow => flow.State == FlowState.Open)) router.Metrics.Close(flow);
        }
    }

    private static async Task ReplyDatagramsAsync(Socket relay, ITunnelDatagrams link, IPEndPoint owner,
        ConcurrentDictionary<IPEndPoint, RouteFlow> flows, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var datagram = await link.ReceiveAsync(token).ConfigureAwait(false);
                // Solo vuelve lo que responde a un destino al que la aplicación escribió.
                if (!flows.TryGetValue(datagram.Source, out var flow)) continue;
                byte[] packet = [0, 0, 0, .. Socks5Address.Write(datagram.Source.Address.ToString(), datagram.Source.Port), .. datagram.Data.Span];
                await relay.SendToAsync(packet, owner, token).ConfigureAwait(false);
                Interlocked.Add(ref flow.down, datagram.Data.Length);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException
                                    or System.Threading.Channels.ChannelClosedException) { }
    }
}
